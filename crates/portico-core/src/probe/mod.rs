use std::time::Duration;

use chrono::Utc;
use portico_protocol::{EndpointHit, Host, HostSnapshot};

use crate::ssh::{ResolvedAuth, SshSessionPool, resolve_host_auth, select_endpoint};
use crate::{CoreError, VaultManager};

pub mod parser;
pub mod script;

pub use parser::parse_probe_output;
pub use script::build_probe_script;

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
    let selection = select_endpoint(host, Some(Duration::from_millis(1200))).await;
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
                system_info: None,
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
                    system_info: None,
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
            );
        }
    };

    let script = build_probe_script(host.probe_policy.collect_gpu, host.probe_policy.collect_docker);
    match pool
        .exec_on_host(
            host,
            ep.endpoint_id,
            &ep.address,
            ep.port,
            &auth,
            &script,
            Duration::from_secs(8),
        )
        .await
    {
        Ok((out, fp)) => {
            let mut snapshot = parse_probe_output(host.id, &out.stdout);
            snapshot.reachable = true;
            snapshot.active_endpoint = Some(endpoint_hit);
            (snapshot, if fp.is_empty() { None } else { Some(fp) })
        }
        Err(err) => (
            HostSnapshot {
                host_id: host.id,
                reachable: true,
                active_endpoint: Some(endpoint_hit),
                system_info: None,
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
        ),
    }
}
