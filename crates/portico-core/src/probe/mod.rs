use std::time::Duration;

use chrono::Utc;
use portico_protocol::{ContainerSummary, EndpointHit, Host, HostSnapshot, SystemInfo};

use crate::ssh::{ResolvedAuth, SshSessionPool, resolve_host_auth, select_endpoint};
use crate::{CoreError, VaultManager};

pub mod docker;
pub mod parser;
pub mod ports;
pub mod script;

pub use docker::{
    DockerAction, inspect_container_with_auth, run_docker_action_with_auth,
};
pub use parser::{parse_probe_output, parse_probe_output_with_state};
pub use ports::{
    build_listening_ports_script, parse_listening_ports_output, probe_listening_ports_with_auth,
};
pub use script::{ProbeScriptOptions, build_probe_script, build_probe_script_with_options};

/// Cached runtime hints passed from daemon memory to enable 0ms CPU delta sampling,
/// static hardware reuse, and decoupled `docker stats`.
#[derive(Debug, Default)]
pub struct ProbeRuntimeHint<'a> {
    pub prev_cpu_sample: Option<(u64, u64)>,
    pub cached_system_info: Option<&'a SystemInfo>,
    pub prev_containers: Option<&'a [ContainerSummary]>,
    pub collect_docker_stats: bool,
    pub refresh_static_hw: bool,
    pub probe_timeout_ms: Option<u64>,
    pub connect_timeout_secs: Option<u64>,
}

/// Probes a host end-to-end:
/// 1. Concurrently probes candidate endpoints to pick the fastest reachable route.
/// 2. Reuses a persistent SSH session to execute the strict read-only whitelist probe script.
/// 3. Parses metrics into a normalized `HostSnapshot` (never fails hard on partial metric absence).
pub async fn probe_host_snapshot(
    host: &Host,
    pool: &SshSessionPool,
    vault: &VaultManager,
) -> (HostSnapshot, Option<String>) {
    let resolved_auth = resolve_host_auth(host, vault);
    probe_host_snapshot_with_auth(host, pool, resolved_auth).await
}

/// Same as `probe_host_snapshot`, but accepts pre-resolved auth so callers (like `porticod`)
/// do not need to hold a `VaultManager` read lock across network I/O.
pub async fn probe_host_snapshot_with_auth(
    host: &Host,
    pool: &SshSessionPool,
    resolved_auth: Result<ResolvedAuth, CoreError>,
) -> (HostSnapshot, Option<String>) {
    let (snap, fp, _) = probe_host_snapshot_with_hint(
        host,
        pool,
        resolved_auth,
        ProbeRuntimeHint {
            collect_docker_stats: true,
            refresh_static_hw: true,
            ..Default::default()
        },
    )
    .await;
    (snap, fp)
}

/// Fast-path probe supporting daemon-side 0ms `/proc/stat` CPU delta cache, static hardware
/// reuse, and on-demand `docker stats --no-stream` toggling.
pub async fn probe_host_snapshot_with_hint(
    host: &Host,
    pool: &SshSessionPool,
    resolved_auth: Result<ResolvedAuth, CoreError>,
    hint: ProbeRuntimeHint<'_>,
) -> (HostSnapshot, Option<String>, Option<(u64, u64)>) {
    let ep_timeout = Duration::from_millis(hint.probe_timeout_ms.unwrap_or(1200).clamp(400, 10_000));
    let selection = select_endpoint(host, Some(ep_timeout)).await;
    let Some(ep) = selection.selected else {
        let diag = selection
            .candidates
            .iter()
            .map(|c| {
                format!(
                    "{} ({}:{}): {}",
                    c.label,
                    c.address,
                    c.port,
                    c.error.as_deref().unwrap_or("unreachable")
                )
            })
            .collect::<Vec<_>>()
            .join("; ");
        return (
            HostSnapshot {
                host_id: host.id,
                reachable: false,
                active_endpoint: None,
                system_info: hint.cached_system_info.cloned(),
                cpu_percent: None,
                memory: None,
                disks: Vec::new(),
                gpus: Vec::new(),
                containers: Vec::new(),
                docker_error: None,
                error: Some(if diag.is_empty() {
                    "no endpoints configured".into()
                } else {
                    diag
                }),
                sampled_at: Utc::now(),
            },
            None,
            hint.prev_cpu_sample,
        );
    };

    let endpoint_hit = EndpointHit {
        endpoint_id: ep.endpoint_id,
        label: ep.label.clone(),
        address: ep.address.clone(),
        port: ep.port,
        rtt_ms: ep.rtt_ms.unwrap_or(0),
    };

    let auth = match resolved_auth {
        Ok(a) => a,
        Err(err) => {
            return (
                HostSnapshot {
                    host_id: host.id,
                    reachable: true,
                    active_endpoint: Some(endpoint_hit),
                    system_info: hint.cached_system_info.cloned(),
                    cpu_percent: None,
                    memory: None,
                    disks: Vec::new(),
                    gpus: Vec::new(),
                    containers: Vec::new(),
                    docker_error: None,
                    error: Some(err.to_string()),
                    sampled_at: Utc::now(),
                },
                None,
                hint.prev_cpu_sample,
            );
        }
    };

    let include_static_hw = hint.refresh_static_hw || hint.cached_system_info.is_none();
    let collect_docker_stats = host.probe_policy.collect_docker && hint.collect_docker_stats;
    let script = build_probe_script_with_options(ProbeScriptOptions {
        collect_gpu: host.probe_policy.collect_gpu,
        collect_docker: host.probe_policy.collect_docker,
        collect_docker_stats,
        include_static_hw,
        has_prev_cpu_sample: hint.prev_cpu_sample.is_some(),
    });

    let exec_timeout = Duration::from_secs(hint.connect_timeout_secs.unwrap_or(8).clamp(3, 60));
    match pool
        .exec_on_host(
            host,
            ep.endpoint_id,
            &ep.address,
            ep.port,
            &auth,
            &script,
            exec_timeout,
        )
        .await
    {
        Ok((out, fp)) => {
            // Guard against restricted/non-shell SSH endpoints (e.g., Gitea/GitHub Git-only SSH
            // or broken login shells) that accept TCP + SSH auth but reject POSIX shell commands.
            if !out.stdout.contains("---PORTICO:") {
                let raw_msg = [out.stderr.trim(), out.stdout.trim()]
                    .into_iter()
                    .filter(|s| !s.is_empty())
                    .collect::<Vec<_>>()
                    .join(" ")
                    .replace('\n', " ");
                let snippet: String = raw_msg.chars().take(180).collect();
                let lower = snippet.to_ascii_lowercase();
                let reason = if lower.contains("gitea")
                    || lower.contains("does not provide shell")
                    || lower.contains("no shell access")
                    || lower.contains("git shell")
                    || lower.contains("successfully authenticated, but")
                {
                    if snippet.is_empty() {
                        "该 SSH 端口仅支持 Git / 受限通道，不提供 Shell 登录".to_string()
                    } else {
                        format!("该 SSH 端口仅支持 Git / 受限通道，不提供 Shell 登录（{snippet}）")
                    }
                } else if snippet.is_empty() {
                    let code = out
                        .exit_code
                        .map(|c| c.to_string())
                        .unwrap_or_else(|| "-".into());
                    format!("SSH 端口可达但远端未执行 Shell 探测（退出码 {code}）")
                } else {
                    let code = out
                        .exit_code
                        .map(|c| c.to_string())
                        .unwrap_or_else(|| "-".into());
                    format!("SSH 端口可达但无法执行远端 Shell（退出码 {code}）：{snippet}")
                };

                return (
                    HostSnapshot {
                        host_id: host.id,
                        reachable: false,
                        active_endpoint: Some(endpoint_hit),
                        system_info: None,
                        cpu_percent: None,
                        memory: None,
                        disks: Vec::new(),
                        gpus: Vec::new(),
                        containers: Vec::new(),
                        docker_error: None,
                        error: Some(reason),
                        sampled_at: Utc::now(),
                    },
                    if fp.is_empty() { None } else { Some(fp) },
                    None,
                );
            }

            let (mut snapshot, next_cpu_sample) = parse_probe_output_with_state(
                host.id,
                &out.stdout,
                hint.prev_cpu_sample,
                hint.cached_system_info,
                hint.prev_containers,
                collect_docker_stats,
            );
            snapshot.reachable = true;
            snapshot.active_endpoint = Some(endpoint_hit);
            (
                snapshot,
                if fp.is_empty() { None } else { Some(fp) },
                next_cpu_sample,
            )
        }
        Err(err) => (
            HostSnapshot {
                host_id: host.id,
                reachable: true,
                active_endpoint: Some(endpoint_hit),
                system_info: hint.cached_system_info.cloned(),
                cpu_percent: None,
                memory: None,
                disks: Vec::new(),
                gpus: Vec::new(),
                containers: Vec::new(),
                docker_error: None,
                error: Some(err.to_string()),
                sampled_at: Utc::now(),
            },
            None,
            hint.prev_cpu_sample,
        ),
    }
}
