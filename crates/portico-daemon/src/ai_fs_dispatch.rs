use std::sync::Arc;
use std::time::Duration;

use chrono::Utc;
use portico_core::CoreError;
use portico_core::ai::remote_dev::{
    build_fs_read_with_hash_command, build_service_probe_command, resolve_workspace_and_path,
    shell_quote_path, split_hash_prefix,
};
use portico_core::ai::remote_dev_win::{
    build_win_fs_list_command, build_win_fs_read_with_hash_command, build_win_service_command,
};
use portico_core::ai::{
    compact_output, compact_output_with_options, detect_dossier_drift, infer_edge_hardware_hint,
    normalize_os_family,
};
use portico_core::probe::{filter_services, probe_host_services_with_auth};
use portico_core::ssh::resolve_host_auth;
use portico_protocol::{
    AiAtomicBrief, AiContainerBrief, AiExecResponse, AiExecStatus, AiFleetOverview, AiHostBrief,
    AiHostInspect, AiHostServicesReport, AiPlaybookBrief, AiServiceBrief, AiServiceReport, Host,
    HostServiceEntry, HostServicesFilter, HostSnapshot, ProbeMode, RiskLevel, ServiceRuntimeState,
};

use crate::ai_dispatch::{build_error_hint, is_host_windows, resolve_host_fuzzy, run_raw_ssh};
use crate::dispatch::run_and_cache_probe;
use crate::state::DaemonState;

pub(crate) async fn handle_ai_fs_list(
    state: &Arc<DaemonState>,
    host: &str,
    path: Option<&str>,
    workspace: Option<&str>,
) -> Result<AiExecResponse, CoreError> {
    let host_obj = resolve_host_fuzzy(state, host).await?;
    let ctx = resolve_workspace_and_path(&host_obj, workspace, None, path)?;
    let cmd = if is_host_windows(state, &host_obj).await {
        build_win_fs_list_command(&ctx.target_path)
    } else {
        format!("ls -la {}", shell_quote_path(&ctx.target_path))
    };
    let (stdout, stderr, exit_code) =
        run_raw_ssh(state, &host_obj, &cmd, Duration::from_secs(8)).await?;
    Ok(build_readonly_fs_response(
        state,
        host_obj.name,
        stdout,
        stderr,
        exit_code,
        60,
        None,
        format!("path={}", ctx.target_path),
    )
    .await)
}

pub(crate) async fn handle_ai_fs_read(
    state: &Arc<DaemonState>,
    host: &str,
    path: &str,
    workspace: Option<&str>,
    start: usize,
    count: usize,
) -> Result<AiExecResponse, CoreError> {
    let host_obj = resolve_host_fuzzy(state, host).await?;
    let ctx = resolve_workspace_and_path(&host_obj, workspace, None, Some(path))?;
    let start = start.max(1);
    let count = count.clamp(1, 200);
    let end = start + count - 1;
    let cmd = if is_host_windows(state, &host_obj).await {
        build_win_fs_read_with_hash_command(&ctx.target_path, start, end)
    } else {
        build_fs_read_with_hash_command(&ctx.target_path, start, end)
    };
    let (stdout, stderr, exit_code) =
        run_raw_ssh(state, &host_obj, &cmd, Duration::from_secs(8)).await?;
    let (content_hash, body) = split_hash_prefix(&stdout);
    Ok(build_readonly_fs_response(
        state,
        host_obj.name,
        body,
        stderr,
        exit_code,
        count,
        content_hash,
        format!("path={} start={}", ctx.target_path, start),
    )
    .await)
}

pub(crate) async fn handle_ai_overview(
    state: &Arc<DaemonState>,
    refresh: bool,
) -> AiFleetOverview {
    let hosts: Vec<Host> = state.hosts.read().await.list().to_vec();
    let existing = state.snapshots.read().await.clone();

    let mut to_probe = Vec::new();
    for h in &hosts {
        if h.probe_policy.mode != ProbeMode::Off && (refresh || !existing.contains_key(&h.id)) {
            to_probe.push(h.clone());
        }
    }

    let mut handles = Vec::with_capacity(to_probe.len());
    for h in to_probe {
        let st = Arc::clone(state);
        handles.push(tokio::spawn(async move {
            run_and_cache_probe(&st, &h, false, false).await
        }));
    }
    for handle in handles {
        let _ = handle.await;
    }

    let snaps = state.snapshots.read().await;
    let mut briefs = Vec::with_capacity(hosts.len());
    let mut online = 0usize;

    for h in &hosts {
        let snap = snaps.get(&h.id);
        let brief = build_host_brief(h, snap);
        if brief.up {
            online += 1;
        }
        briefs.push(brief);
    }

    let vault_locked = {
        let v = state.vault.read().await;
        v.is_initialized() && !v.is_unlocked()
    };
    let action_hint = if vault_locked {
        Some("Portico vault is locked; ask the user to unlock it in Portico Desktop if key-based hosts fail auth.".into())
    } else if hosts.is_empty() {
        Some("No hosts configured yet. Ask the user to add hosts or import ~/.ssh/config in Portico.".into())
    } else {
        None
    };

    AiFleetOverview {
        total: hosts.len(),
        online,
        hosts: briefs,
        action_hint,
    }
}

pub(crate) async fn handle_ai_inspect(
    state: &Arc<DaemonState>,
    host_query: &str,
    refresh: bool,
    full_containers: bool,
) -> Result<AiHostInspect, CoreError> {
    let host = resolve_host_fuzzy(state, host_query).await?;
    let snap = if refresh {
        run_and_cache_probe(state, &host, true, true).await
    } else if let Some(cached) = state.snapshots.read().await.get(&host.id).cloned() {
        cached
    } else {
        run_and_cache_probe(state, &host, true, true).await
    };

    let os_resolved = snap
        .system_info
        .as_ref()
        .and_then(|s| s.os_name.clone())
        .or(host.profile.os_hint.clone());
    let is_win = os_resolved
        .as_deref()
        .map(|s| s.to_ascii_lowercase().contains("windows"))
        .unwrap_or(false)
        || is_host_windows(state, &host).await;
    let os_family = if is_win {
        "windows".to_string()
    } else {
        normalize_os_family(os_resolved.as_deref().unwrap_or(""))
    };

    const INSPECT_TOP_K_COMMANDS: usize = 5;
    let (atomic_commands, playbooks) = {
        let store = state.commands.read().await;
        let mut matched_cmds = store.commands_for_host(&host, Some(&os_family));
        // Progressive Disclosure: prioritize human-authored commands over auto-tagged ones and cap Top-K.
        matched_cmds.sort_by_key(|c| {
            c.target_tags
                .iter()
                .any(|t| t.eq_ignore_ascii_case("auto"))
        });
        let cmds = matched_cmds
            .into_iter()
            .take(INSPECT_TOP_K_COMMANDS)
            .map(|c| {
                let sig_parts: Vec<String> = c
                    .params
                    .iter()
                    .map(|p| match p.default_value.as_deref() {
                        Some(def) if !def.is_empty() => format!("{}=\"{}\"", p.name, def),
                        _ => p.name.clone(),
                    })
                    .collect();
                let signature = Some(format!("{}({})", c.name, sig_parts.join(", ")));
                AiAtomicBrief {
                    name: c.name,
                    description: c.description,
                    risk: c.risk_level,
                    params: c.params.into_iter().map(|p| p.name).collect(),
                    signature,
                }
            })
            .collect::<Vec<_>>();
        let pbs = store
            .playbooks_for_tags(&host.tags)
            .into_iter()
            .map(|p| AiPlaybookBrief {
                name: p.name,
                description: p.description,
                step_count: p.steps.len(),
            })
            .collect();
        (cmds, pbs)
    };

    let via = snap
        .active_endpoint
        .as_ref()
        .map(|e| format!("{} {}ms", e.label, e.rtt_ms));
    let mem_summary = snap.memory.as_ref().map(|m| {
        format!(
            "{}/{} ({:.0}%)",
            short_bytes(m.used_bytes),
            short_bytes(m.total_bytes),
            pct(m.used_bytes, m.total_bytes)
        )
    });
    let disks = snap
        .disks
        .iter()
        .map(|d| {
            format!(
                "{}: {}/{} ({:.0}%)",
                d.mount_point,
                short_bytes(d.used_bytes),
                short_bytes(d.total_bytes),
                pct(d.used_bytes, d.total_bytes)
            )
        })
        .collect();
    let gpus = snap
        .gpus
        .iter()
        .map(|g| {
            let mut parts = vec![g.name.clone()];
            if let Some(u) = g.utilization_percent {
                parts.push(format!("{u:.0}%"));
            }
            if let Some(t) = g.temperature_celsius {
                parts.push(format!("{t:.0}C"));
            }
            parts.join(" ")
        })
        .collect();
    let running_count = snap.containers.iter().filter(|c| c.state == "running").count();
    let containers_summary = if snap.containers.is_empty() {
        None
    } else {
        Some(format!("{running_count}/{} running", snap.containers.len()))
    };

    let mut unhealthy_containers = Vec::new();
    let mut running_containers = Vec::new();
    let mut full_list = Vec::new();

    for c in &snap.containers {
        let brief = AiContainerBrief {
            name: c.name.clone(),
            state: c.state.clone(),
            status: c.status.clone(),
            cpu: c.cpu_percent,
        };
        if full_containers {
            full_list.push(brief);
        } else if c.state != "running" || c.status.to_ascii_lowercase().contains("unhealthy") {
            unhealthy_containers.push(brief);
        } else if let Some(cpu) = c.cpu_percent.filter(|v| *v >= 1.0) {
            running_containers.push(format!("{} ({cpu:.1}%)", c.name));
        } else {
            running_containers.push(c.name.clone());
        }
    }

    let action_hint = snap
        .error
        .as_deref()
        .map(build_error_hint)
        .or_else(|| detect_dossier_drift(&host, &snap, Utc::now()))
        .or_else(|| infer_edge_hardware_hint(&host, &snap))
        .or_else(|| {
            if atomic_commands.is_empty() {
                None
            } else {
                let preview: Vec<&str> = atomic_commands
                    .iter()
                    .take(4)
                    .map(|c| c.signature.as_deref().unwrap_or(c.name.as_str()))
                    .collect();
                Some(format!(
                    "Saved atomic commands available for this host: {}. Prefer `portico_run_atomic` when a saved command fits.",
                    preview.join(", ")
                ))
            }
        });
    let remote_shell = Some(if is_win {
        "windows-powershell (Portico compat: UTF-8/CP65001, &&/|| chaining, stdin long-scripts, cwd/env auto-handled)".into()
    } else {
        "posix-sh".into()
    });

    Ok(AiHostInspect {
        name: host.name,
        up: snap.reachable && snap.error.is_none(),
        via,
        os: os_resolved,
        remote_shell,
        cpu_pct: snap.cpu_percent.map(|v| (v * 10.0).round() / 10.0),
        mem_summary,
        disks,
        gpus,
        containers_summary,
        unhealthy_containers,
        running_containers,
        containers: full_list,
        profile: host.profile,
        atomic_commands,
        playbooks,
        err: snap.error,
        action_hint,
    })
}

pub(crate) async fn handle_ai_service(
    state: &Arc<DaemonState>,
    host_query: &str,
    service: &str,
) -> Result<AiServiceReport, CoreError> {
    let host = resolve_host_fuzzy(state, host_query).await?;
    let svc = service.trim();
    if svc.is_empty() {
        return Err(CoreError::InvalidInput("service name cannot be empty".into()));
    }
    let script = if is_host_windows(state, &host).await {
        build_win_service_command(svc)
    } else {
        build_service_probe_command(svc)
    };

    let (stdout, stderr, _exit) = run_raw_ssh(state, &host, &script, Duration::from_secs(10)).await?;
    let mut kind = "unknown".to_string();
    let mut svc_state = "unknown".to_string();
    let mut detail = None;
    let logs_raw = if let Some((head, tail)) = stdout.split_once("---LOGS---") {
        for line in head.lines() {
            if let Some(v) = line.strip_prefix("KIND=") {
                kind = v.trim().to_string();
            } else if let Some(v) = line.strip_prefix("STATE=") {
                svc_state = v.trim().to_string();
            } else if let Some(v) = line.strip_prefix("DETAIL=") {
                let trimmed = v.trim();
                if !trimmed.is_empty() {
                    detail = Some(trimmed.to_string());
                }
            }
        }
        tail.trim_start_matches('\n').to_string()
    } else {
        format!("{stdout}\n{stderr}")
    };

    let compacted = compact_output(&logs_raw, Some(25));
    let compacted_bytes: usize = compacted.lines.iter().map(|l| l.len() + 1).sum();
    let spikes = compacted.lines.iter().filter(|l| l.contains("[spike:")).count();
    state
        .telemetry
        .record_ai_compaction(logs_raw.len(), compacted_bytes, spikes);
    let output_ref = if compacted.total_lines > 0 {
        Some(state.output_buffer.store(compacted.full_cleaned_lines).await)
    } else {
        None
    };

    let action_hint = if svc_state == "not_found" {
        Some("Service not matched directly; inspect host.profile.key_services or run `ai exec <host> \"ps aux | grep -i <name>\"`.".into())
    } else if compacted.truncated {
        Some("Logs compacted; use read-output with output_ref to inspect more lines.".into())
    } else {
        None
    };

    Ok(AiServiceReport {
        host: host.name,
        service: svc.to_string(),
        kind,
        state: svc_state,
        detail,
        errors_recent: compacted.errors,
        tail: compacted.lines,
        output_ref,
        total_lines: compacted.total_lines,
        action_hint,
    })
}

pub(crate) async fn handle_ai_services(
    state: &Arc<DaemonState>,
    host_query: &str,
    mode: HostServicesFilter,
    include_system: bool,
    query: Option<&str>,
    max_items: usize,
) -> Result<AiHostServicesReport, CoreError> {
    let host = resolve_host_fuzzy(state, host_query).await?;
    let resolved_auth = {
        let vault = state.vault.read().await;
        resolve_host_auth(&host, &vault)
    };
    let policy = *state.network_policy.read().await;
    let report = probe_host_services_with_auth(
        &host,
        &state.ssh_pool,
        resolved_auth,
        policy.probe_timeout_ms,
        policy.connect_timeout_secs,
    )
    .await?;

    let starting: Vec<AiServiceBrief> = report
        .services
        .iter()
        .filter(|s| s.state == ServiceRuntimeState::Starting)
        .take(25)
        .map(to_ai_service_brief)
        .collect();
    let failed: Vec<AiServiceBrief> = report
        .services
        .iter()
        .filter(|s| s.state == ServiceRuntimeState::Failed)
        .take(25)
        .map(to_ai_service_brief)
        .collect();

    let filtered = filter_services(&report.services, mode, include_system, query);
    let truncated = filtered.len() > max_items;
    let services = filtered
        .iter()
        .take(max_items)
        .map(to_ai_service_brief)
        .collect();

    Ok(AiHostServicesReport {
        host: report.host_name,
        mode: mode.as_str().to_string(),
        managers: report.managers,
        summary: report.summary,
        starting,
        failed,
        services,
        truncated,
        warnings: report.warnings,
    })
}

fn to_ai_service_brief(e: &HostServiceEntry) -> AiServiceBrief {
    AiServiceBrief {
        name: e.name.clone(),
        state: e.state,
        auto_start: e.auto_start,
        auto_start_state: e.auto_start_state,
        manager: e.manager.clone(),
        scope: e.scope.clone(),
        raw_state: e.raw_state.clone(),
        pid: e.pid,
        description: e.description.clone(),
    }
}

#[allow(clippy::too_many_arguments)]
async fn build_readonly_fs_response(
    state: &Arc<DaemonState>,
    host_name: String,
    body: String,
    stderr: String,
    exit_code: Option<u32>,
    max_lines: usize,
    content_hash: Option<String>,
    summary_prefix: String,
) -> AiExecResponse {
    let combined = if stderr.trim().is_empty() {
        body
    } else if body.trim().is_empty() {
        stderr
    } else {
        format!("{body}\n--- stderr ---\n{stderr}")
    };
    let compacted = compact_output_with_options(&combined, Some(max_lines), true);
    let output_ref = if compacted.truncated || compacted.total_lines > 20 {
        Some(state.output_buffer.store(compacted.full_cleaned_lines).await)
    } else {
        None
    };
    let action_hint = if compacted.truncated {
        output_ref.as_ref().map(|ref_id| {
            format!(
                "Output truncated; inspect via `portico_read_output(output_ref=\"{ref_id}\", start_line=1, count=80)` or `pssh out {ref_id} --start 1 --count 80`."
            )
        })
    } else {
        None
    };
    AiExecResponse {
        status: if exit_code.unwrap_or(0) == 0 {
            AiExecStatus::Ok
        } else {
            AiExecStatus::Error
        },
        host: host_name,
        risk: RiskLevel::ReadOnly,
        exit_code,
        summary: Some(format!("{summary_prefix} lines={}", compacted.total_lines)),
        errors: if exit_code.unwrap_or(0) == 0 {
            Vec::new()
        } else {
            compacted.errors
        },
        lines: compacted.lines,
        total_lines: compacted.total_lines,
        truncated: compacted.truncated,
        output_ref,
        content_hash,
        job_id: None,
        next_cursor: None,
        approval_id: None,
        reason: None,
        action_hint,
    }
}

fn build_host_brief(host: &Host, snap: Option<&HostSnapshot>) -> AiHostBrief {
    let purpose = host
        .profile
        .purpose
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|s| {
            if s.chars().count() > 72 {
                let mut clipped: String = s.chars().take(71).collect();
                clipped.push('…');
                clipped
            } else {
                s.to_string()
            }
        });

    let Some(s) = snap else {
        return AiHostBrief {
            name: host.name.clone(),
            group: host.group.clone(),
            up: false,
            via: None,
            cpu: None,
            mem: None,
            disk: None,
            gpu: None,
            docker: None,
            hw: host.profile.hardware.clone(),
            purpose,
            warn: Vec::new(),
            err: Some("not probed yet".into()),
        };
    };

    let up = s.reachable && s.error.is_none();
    let via = s
        .active_endpoint
        .as_ref()
        .map(|e| format!("{} {}ms", e.label, e.rtt_ms));
    let cpu = s.cpu_percent.map(|v| v.round().clamp(0.0, 100.0) as u8);
    let mem = s
        .memory
        .as_ref()
        .map(|m| pct(m.used_bytes, m.total_bytes).round().clamp(0.0, 100.0) as u8);
    let root_disk = s
        .disks
        .iter()
        .find(|d| d.mount_point == "/")
        .or_else(|| s.disks.first());
    let disk = root_disk.map(|d| pct(d.used_bytes, d.total_bytes).round().clamp(0.0, 100.0) as u8);
    let gpu = s.gpus.first().map(|g| {
        let u = g
            .utilization_percent
            .map(|v| format!("{v:.0}%"))
            .unwrap_or_else(|| "-".into());
        let t = g
            .temperature_celsius
            .map(|v| format!(" {v:.0}C"))
            .unwrap_or_default();
        format!("{u}{t}")
    });
    let docker = if s.containers.is_empty() {
        None
    } else {
        let running = s.containers.iter().filter(|c| c.state == "running").count();
        Some(format!("{running}/{}", s.containers.len()))
    };

    let mut warn = Vec::new();
    if cpu.unwrap_or(0) >= 85 {
        warn.push(format!("high cpu {}%", cpu.unwrap()));
    }
    if mem.unwrap_or(0) >= 90 {
        warn.push(format!("high mem {}%", mem.unwrap()));
    }
    if disk.unwrap_or(0) >= 90 {
        warn.push(format!("high disk {}%", disk.unwrap()));
    }
    for c in &s.containers {
        if c.state != "running" {
            warn.push(format!("container {} {}", c.name, c.state));
        }
    }

    let group = host
        .group
        .as_deref()
        .filter(|g| !g.eq_ignore_ascii_case("imported"))
        .map(str::to_string);

    AiHostBrief {
        name: host.name.clone(),
        group,
        up,
        via,
        cpu,
        mem,
        disk,
        gpu,
        docker,
        hw: host.profile.hardware.clone(),
        purpose,
        warn,
        err: s.error.clone(),
    }
}

fn pct(used: u64, total: u64) -> f64 {
    if total == 0 {
        0.0
    } else {
        (used as f64 / total as f64) * 100.0
    }
}

fn short_bytes(bytes: u64) -> String {
    const GIB: f64 = 1024.0 * 1024.0 * 1024.0;
    const MIB: f64 = 1024.0 * 1024.0;
    let b = bytes as f64;
    if b >= GIB {
        format!("{:.1}G", b / GIB)
    } else if b >= MIB {
        format!("{:.0}M", b / MIB)
    } else {
        format!("{bytes}B")
    }
}
