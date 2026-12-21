use std::sync::Arc;
use std::time::Duration;

use portico_core::agent::{detect_agents, install_agents, uninstall_agents, user_home_dir};
use portico_core::ai::remote_dev::{
    build_fs_read_with_hash_command, build_service_probe_command, resolve_workspace_and_path,
    split_hash_prefix, wrap_command_with_env,
};
use portico_core::ai::remote_dev_win::{
    build_win_fs_list_command, build_win_fs_read_with_hash_command, build_win_service_command,
    strip_powershell_clixml, wrap_win_command_with_env,
};
use portico_core::ai::{
    ApprovalWaitOutcome, build_handover_remote_command, classify_command, compact_output,
    compact_output_with_options,
};
use portico_core::probe::{filter_services, probe_host_services_with_auth};
use portico_core::ssh::terminal::{launch_external_terminal, shell_quote};
use portico_core::ssh::resolve_host_auth;
use portico_core::{CommandStore, CoreError};
use portico_protocol::{
    AiAtomicBrief, AiContainerBrief, AiExecRequest, AiExecResponse, AiExecStatus, AiFleetOverview,
    AiHostBrief, AiHostInspect, AiHostServicesReport, AiPlaybookBrief, AiRunAtomicRequest,
    AiServiceBrief, AiServiceReport, ApprovalHandoverResult, ApprovalState,
    CreateAtomicCommandInput, CreatePlaybookInput, Host, HostServiceEntry, HostServicesFilter,
    HostSnapshot, ProbeMode, RiskLevel, ServiceRuntimeState, TerminalApp,
};
use serde::Deserialize;
use serde_json::Value;
use uuid::Uuid;

use crate::dispatch::{build_connect_plan, run_and_cache_probe};
use crate::state::DaemonState;

pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        // --- AI Token-Efficient Read & Intent Verbs ---
        "ai.overview" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default)]
                refresh: bool,
            }
            let p: Params = parse_params_or_default(params)?;
            let overview = handle_ai_overview(state, p.refresh).await;
            Ok(serde_json::to_value(overview)?)
        }
        "ai.inspect" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(default = "default_true")]
                refresh: bool,
                #[serde(default)]
                full_containers: bool,
            }
            let p: Params = parse_params(params)?;
            let inspect = handle_ai_inspect(state, &p.host, p.refresh, p.full_containers).await?;
            Ok(serde_json::to_value(inspect)?)
        }
        "ai.service" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                service: String,
            }
            let p: Params = parse_params(params)?;
            let report = handle_ai_service(state, &p.host, &p.service).await?;
            Ok(serde_json::to_value(report)?)
        }
        "ai.services" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(default)]
                mode: HostServicesFilter,
                #[serde(default)]
                include_system: bool,
                #[serde(default)]
                query: Option<String>,
                #[serde(default)]
                max_items: Option<usize>,
            }
            let p: Params = parse_params(params)?;
            let report = handle_ai_services(
                state,
                &p.host,
                p.mode,
                p.include_system,
                p.query.as_deref(),
                p.max_items.unwrap_or(80).clamp(1, 300),
            )
            .await?;
            Ok(serde_json::to_value(report)?)
        }
        "ai.fs_list" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(default)]
                path: Option<String>,
                #[serde(default)]
                workspace: Option<String>,
            }
            let p: Params = parse_params(params)?;
            let host_obj = resolve_host_fuzzy(state, &p.host).await?;
            let ctx = resolve_workspace_and_path(
                &host_obj,
                p.workspace.as_deref(),
                None,
                p.path.as_deref(),
            )?;
            let cmd = if is_host_windows(state, &host_obj).await {
                build_win_fs_list_command(&ctx.target_path)
            } else {
                format!("ls -la {}", shell_quote(&ctx.target_path))
            };
            let (stdout, stderr, exit_code) =
                run_raw_ssh(state, &host_obj, &cmd, Duration::from_secs(8)).await?;
            let resp = build_readonly_fs_response(
                state,
                host_obj.name,
                stdout,
                stderr,
                exit_code,
                60,
                None,
                format!("path={}", ctx.target_path),
            )
            .await;
            Ok(serde_json::to_value(resp)?)
        }
        "ai.fs_read" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                path: String,
                #[serde(default)]
                workspace: Option<String>,
                #[serde(default = "default_one")]
                start: usize,
                #[serde(default = "default_eighty")]
                count: usize,
            }
            let p: Params = parse_params(params)?;
            let host_obj = resolve_host_fuzzy(state, &p.host).await?;
            let ctx = resolve_workspace_and_path(
                &host_obj,
                p.workspace.as_deref(),
                None,
                Some(&p.path),
            )?;
            let start = p.start.max(1);
            let count = p.count.clamp(1, 200);
            let end = start + count - 1;
            let cmd = if is_host_windows(state, &host_obj).await {
                build_win_fs_read_with_hash_command(&ctx.target_path, start, end)
            } else {
                build_fs_read_with_hash_command(&ctx.target_path, start, end)
            };
            let (stdout, stderr, exit_code) =
                run_raw_ssh(state, &host_obj, &cmd, Duration::from_secs(8)).await?;
            let (content_hash, body) = split_hash_prefix(&stdout);
            let resp = build_readonly_fs_response(
                state,
                host_obj.name,
                body,
                stderr,
                exit_code,
                count,
                content_hash,
                format!("path={} start={}", ctx.target_path, start),
            )
            .await;
            Ok(serde_json::to_value(resp)?)
        }
        "ai.exec" => {
            let req: AiExecRequest = parse_params(params)?;
            let resp = execute_controlled(state, req, None).await?;
            Ok(serde_json::to_value(resp)?)
        }
        "ai.run_atomic" => {
            let req: AiRunAtomicRequest = parse_params(params)?;
            let resp = handle_run_atomic(state, req).await?;
            Ok(serde_json::to_value(resp)?)
        }
        "ai.read_output" => {
            #[derive(Deserialize)]
            struct Params {
                output_ref: String,
                #[serde(default = "default_one")]
                start_line: usize,
                #[serde(default = "default_sixty")]
                count: usize,
            }
            let p: Params = parse_params(params)?;
            let page = state
                .output_buffer
                .read_page(&p.output_ref, p.start_line, p.count)
                .await?;
            state.telemetry.record_ai_output_page_read();
            Ok(serde_json::to_value(page)?)
        }

        // --- Atomic Commands, Playbooks & Custom Policy Rules ---
        "cmd.list" => {
            let cmds = state.commands.read().await;
            Ok(serde_json::to_value(cmds.list_commands())?)
        }
        "cmd.add" => {
            let input: CreateAtomicCommandInput = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let created = cmds.add_command(input)?;
            Ok(serde_json::to_value(created)?)
        }
        "cmd.update" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
                #[serde(flatten)]
                input: CreateAtomicCommandInput,
            }
            let p: Params = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let updated = cmds.update_command(&p.query, p.input)?;
            Ok(serde_json::to_value(updated)?)
        }
        "cmd.remove" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
            }
            let p: Params = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let removed = cmds.remove_command(&p.query)?;
            Ok(serde_json::to_value(removed)?)
        }
        "cmd.playbook_list" => {
            let cmds = state.commands.read().await;
            Ok(serde_json::to_value(cmds.list_playbooks())?)
        }
        "cmd.playbook_add" => {
            let input: CreatePlaybookInput = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let created = cmds.add_playbook(input)?;
            Ok(serde_json::to_value(created)?)
        }
        "cmd.playbook_update" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
                #[serde(flatten)]
                input: CreatePlaybookInput,
            }
            let p: Params = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let updated = cmds.update_playbook(&p.query, p.input)?;
            Ok(serde_json::to_value(updated)?)
        }
        "cmd.playbook_remove" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
            }
            let p: Params = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let removed = cmds.remove_playbook(&p.query)?;
            Ok(serde_json::to_value(removed)?)
        }
        "cmd.policy_list" => {
            let cmds = state.commands.read().await;
            Ok(serde_json::to_value(cmds.list_policy_rules())?)
        }
        "cmd.policy_add" => {
            #[derive(Deserialize)]
            struct Params {
                pattern: String,
                risk_level: RiskLevel,
                #[serde(default)]
                reason: Option<String>,
            }
            let p: Params = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let rule = cmds.add_policy_rule(p.pattern, p.risk_level, p.reason)?;
            Ok(serde_json::to_value(rule)?)
        }
        "cmd.policy_remove" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
            }
            let p: Params = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let removed = cmds.remove_policy_rule(p.id)?;
            Ok(serde_json::to_value(removed)?)
        }

        // --- Approval Queue (shared with Desktop UI & CLI) ---
        "approval.list" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default = "default_true")]
                only_pending: bool,
            }
            let p: Params = parse_params_or_default(params)?;
            let list = state.approvals.list(p.only_pending).await;
            Ok(serde_json::to_value(list)?)
        }
        "approval.get" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default)]
                id: Option<Uuid>,
            }
            let p: Params = parse_params_or_default(params)?;
            let rec = match p.id {
                Some(id) => state
                    .approvals
                    .get(id)
                    .await
                    .ok_or_else(|| CoreError::NotFound(format!("approval '{id}'")))?,
                None => state
                    .approvals
                    .latest_pending()
                    .await
                    .ok_or_else(|| CoreError::NotFound("no pending approvals".into()))?,
            };
            Ok(serde_json::to_value(rec)?)
        }
        "approval.decide" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
                approve: bool,
            }
            let p: Params = parse_params(params)?;
            let rec = state.approvals.decide(p.id, p.approve).await?;
            state
                .telemetry
                .record_approval_outcome(if p.approve { "approved" } else { "rejected" });
            Ok(serde_json::to_value(rec)?)
        }
        "approval.handover" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default)]
                id: Option<Uuid>,
                #[serde(default)]
                terminal: TerminalApp,
            }
            let p: Params = parse_params_or_default(params)?;
            let rec = match p.id {
                Some(id) => state
                    .approvals
                    .get(id)
                    .await
                    .ok_or_else(|| CoreError::NotFound(format!("approval '{id}'")))?,
                None => state
                    .approvals
                    .latest_pending()
                    .await
                    .ok_or_else(|| CoreError::NotFound("no pending approvals".into()))?,
            };
            // Mark pending request as handed over to the human's interactive SSH terminal so waiting
            // AI callers receive `status=handed_over` instead of `rejected` and avoid double-running it.
            let final_rec = if rec.state == ApprovalState::Pending {
                state.approvals.handover(rec.id).await?
            } else {
                rec
            };
            state.telemetry.record_approval_outcome("handover");

            let remote_cmd = build_handover_remote_command(&final_rec.command);
            let plan = build_connect_plan(
                state,
                &final_rec.host_name,
                None,
                Some(&remote_cmd),
            )
            .await?;
            let terminal_used = launch_external_terminal(
                &plan,
                p.terminal,
                &state.portico_bin,
                &state.paths.data_dir().to_string_lossy(),
                &state.paths.ipc_endpoint(),
            )?;
            let res = ApprovalHandoverResult {
                approval: final_rec,
                launched: true,
                terminal_used,
                host_name: plan.host_name,
                endpoint_label: plan.endpoint.label,
                endpoint_address: plan.endpoint.address,
            };
            Ok(serde_json::to_value(res)?)
        }

        // --- Auto-Detection & Incremental Agent Installer ---
        "agent.detect" => {
            let home = user_home_dir()?;
            Ok(serde_json::to_value(detect_agents(&home))?)
        }
        "agent.install" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default)]
                targets: Vec<String>,
                #[serde(default = "default_true")]
                include_mcp: bool,
            }
            let p: Params = parse_params_or_default(params)?;
            let home = user_home_dir()?;
            let report = install_agents(&home, &state.portico_bin, &p.targets, p.include_mcp)?;
            Ok(serde_json::to_value(report)?)
        }
        "agent.uninstall" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default)]
                targets: Vec<String>,
            }
            let p: Params = parse_params_or_default(params)?;
            let home = user_home_dir()?;
            let report = uninstall_agents(&home, &p.targets)?;
            Ok(serde_json::to_value(report)?)
        }

        _ => Err(CoreError::InvalidInput(format!("unknown method '{method}'"))),
    }
}

async fn handle_ai_overview(state: &Arc<DaemonState>, refresh: bool) -> AiFleetOverview {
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

async fn handle_ai_inspect(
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

    let (atomic_commands, playbooks) = {
        let store = state.commands.read().await;
        let cmds = store
            .commands_for_tags(&host.tags)
            .into_iter()
            .map(|c| AiAtomicBrief {
                name: c.name,
                description: c.description,
                risk: c.risk_level,
                params: c.params.into_iter().map(|p| p.name).collect(),
            })
            .collect();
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

    let action_hint = snap.error.as_deref().map(build_error_hint);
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
    let remote_shell = Some(if is_win {
        "powershell-5.1 (auto-wrapped; use ';' not '&&', no nested powershell)".into()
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

async fn handle_ai_service(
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

async fn handle_ai_services(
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

async fn handle_run_atomic(
    state: &Arc<DaemonState>,
    req: AiRunAtomicRequest,
) -> Result<AiExecResponse, CoreError> {
    let (rendered_cmd, declared_risk) = {
        let store = state.commands.read().await;
        if let Some(cmd) = store.find_command(&req.command) {
            let rendered = CommandStore::render_command(cmd, &req.params)?;
            (rendered, cmd.risk_level)
        } else if let Some(pb) = store.find_playbook(&req.command) {
            let mut parts = Vec::with_capacity(pb.steps.len());
            let mut max_risk = RiskLevel::ReadOnly;
            for step in &pb.steps {
                let step_cmd = store
                    .find_command(&step.command_id.to_string())
                    .ok_or_else(|| {
                        CoreError::NotFound(format!("playbook step '{}'", step.command_id))
                    })?;
                if step_cmd.risk_level > max_risk {
                    max_risk = step_cmd.risk_level;
                }
                parts.push(CommandStore::render_command(step_cmd, &req.params)?);
            }
            (parts.join(" && "), max_risk)
        } else {
            return Err(CoreError::NotFound(format!(
                "atomic command or playbook '{}'",
                req.command
            )));
        }
    };

    execute_controlled(
        state,
        AiExecRequest {
            host: req.host,
            command: rendered_cmd,
            cwd: None,
            workspace: None,
            sample_secs: Some(12),
            max_lines: Some(50),
            raw: false,
            env: Default::default(),
            auto_async: None,
            approval_id: req.approval_id,
            source: req.source.or_else(|| Some(format!("atomic:{}", req.command))),
            wait_approval_secs: req.wait_approval_secs,
        },
        Some(declared_risk),
    )
    .await
}

async fn execute_controlled(
    state: &Arc<DaemonState>,
    req: AiExecRequest,
    min_risk_floor: Option<RiskLevel>,
) -> Result<AiExecResponse, CoreError> {
    let host = resolve_host_fuzzy(state, &req.host).await?;
    let policy_rules = state.commands.read().await.list_policy_rules().to_vec();
    let eval = classify_command(&req.command, &policy_rules);

    let effective_risk = match min_risk_floor {
        Some(floor) if floor > eval.risk => floor,
        _ => eval.risk,
    };

    // Enforce Portico approval gate according to configured AiApprovalMode
    // (Strict: L2+L3; GuardHighRisk: L3 fuse only, L2 delegated to host Agent; DelegateToAgent: pure bridge).
    let approval_mode = *state.ai_approval_mode.read().await;
    if approval_mode.requires_portico_approval(effective_risk) {
        if let Some(approval_id) = req.approval_id {
            match state
                .approvals
                .verify_and_consume(approval_id, &host.name, &req.command)
                .await?
            {
                ApprovalState::Approved => {}
                ApprovalState::HandedOver => {
                    return Ok(exec_gate_response(
                        AiExecStatus::HandedOver,
                        host.name,
                        effective_risk,
                        "User took over this command in an interactive terminal.".into(),
                        approval_id,
                        eval.reason,
                        "User is running this command interactively in their terminal (e.g. for sudo/password). Wait for them to finish, then verify with a read-only check; do not re-run the mutating command.".into(),
                    ));
                }
                ApprovalState::Rejected => {
                    return Ok(exec_gate_response(
                        AiExecStatus::Rejected,
                        host.name,
                        effective_risk,
                        "Command was rejected by the user.".into(),
                        approval_id,
                        eval.reason,
                        "User rejected this operation; do not retry or attempt workarounds.".into(),
                    ));
                }
                ApprovalState::Pending => {
                    return Ok(exec_gate_response(
                        AiExecStatus::PendingApproval,
                        host.name,
                        effective_risk,
                        "Still waiting for user approval.".into(),
                        approval_id,
                        eval.reason,
                        format!(
                            "Confirm in Portico popup, or CLI-only: `portico approval prompt {approval_id}` / `portico approval approve {approval_id}`."
                        ),
                    ));
                }
                ApprovalState::Expired => {
                    return Ok(exec_gate_response(
                        AiExecStatus::Error,
                        host.name,
                        effective_risk,
                        "Approval expired.".into(),
                        approval_id,
                        "approval request timed out".into(),
                        "Re-submit the request to create a fresh approval.".into(),
                    ));
                }
            }
        } else {
            let wait_secs = req.wait_approval_secs.unwrap_or(0).min(300);
            state.telemetry.record_approval_outcome("pending");
            match state
                .approvals
                .create_and_wait(
                    host.name.clone(),
                    req.command.clone(),
                    effective_risk,
                    eval.reason.clone(),
                    host.profile.cautions.clone(),
                    req.source.clone(),
                    Duration::from_secs(wait_secs),
                )
                .await
            {
                ApprovalWaitOutcome::Approved(_) => {}
                ApprovalWaitOutcome::HandedOver(rec) => {
                    return Ok(exec_gate_response(
                        AiExecStatus::HandedOver,
                        host.name,
                        effective_risk,
                        "User took over this command in an interactive terminal.".into(),
                        rec.id,
                        eval.reason,
                        "User is running this command interactively in their terminal (e.g. for sudo/password). Wait for them to finish, then verify with a read-only check; do not re-run the mutating command.".into(),
                    ));
                }
                ApprovalWaitOutcome::Rejected(rec) => {
                    return Ok(exec_gate_response(
                        AiExecStatus::Rejected,
                        host.name,
                        effective_risk,
                        "User rejected AI execution.".into(),
                        rec.id,
                        eval.reason,
                        "User rejected this operation; do not retry or attempt workarounds.".into(),
                    ));
                }
                ApprovalWaitOutcome::TimedOut(rec) => {
                    return Ok(exec_gate_response(
                        AiExecStatus::PendingApproval,
                        host.name,
                        effective_risk,
                        format!("Approval required ({:?}) before executing on host.", effective_risk),
                        rec.id,
                        eval.reason,
                        format!(
                            "Confirm in Portico popup, or CLI-only: `portico approval prompt {}` / `portico approval approve {}`.",
                            rec.id, rec.id
                        ),
                    ));
                }
            }
        }
    }

    let timeout = Duration::from_secs(req.sample_secs.unwrap_or(15).clamp(1, 300));
    let ctx = if req.cwd.is_some() || req.workspace.is_some() {
        Some(resolve_workspace_and_path(
            &host,
            req.workspace.as_deref(),
            req.cwd.as_deref(),
            None,
        )?)
    } else {
        None
    };
    let is_windows = is_host_windows(state, &host).await;
    let exec_cmd = if is_windows {
        wrap_win_command_with_env(
            &req.command,
            ctx.as_ref().and_then(|c| c.cwd.as_deref()),
            ctx.as_ref().and_then(|c| c.env_bootstrap.as_deref()),
            &req.env,
        )
    } else {
        wrap_command_with_env(
            &req.command,
            ctx.as_ref().and_then(|c| c.cwd.as_deref()),
            ctx.as_ref().and_then(|c| c.env_bootstrap.as_deref()),
            &req.env,
        )
    };

    // Seamless sync-to-async promotion: when `auto_async == Some(true)`, start a streaming job
    // and wait up to `timeout`. Fast commands return immediately as `status="ok"`; long builds
    // stay alive in the background and return `status="running"` with `job_id` + `next_cursor`.
    let exec_result = if req.auto_async == Some(true) {
        let bg_timeout = Duration::from_secs(900);
        match crate::async_exec::spawn_streaming_job(
            state,
            &host,
            &exec_cmd,
            effective_risk,
            bg_timeout,
        )
        .await
        {
            Ok((job_id, done_notify)) => {
                let notified = done_notify.notified();
                let finished = crate::async_exec::take_finished_output(state, &job_id).await;
                let completed = if let Some(out) = finished {
                    Some(out)
                } else {
                    let _ = tokio::time::timeout(timeout, notified).await;
                    crate::async_exec::take_finished_output(state, &job_id).await
                };
                if let Some(out) = completed {
                    Ok(out)
                } else {
                    let (lines, total_lines) = crate::async_exec::snapshot_running_job(
                        state,
                        &job_id,
                        req.max_lines.unwrap_or(28).clamp(5, 100),
                    )
                    .await
                    .unwrap_or_default();
                    return Ok(AiExecResponse {
                        status: AiExecStatus::Running,
                        host: host.name,
                        risk: effective_risk,
                        exit_code: None,
                        summary: Some(format!(
                            "running in background ({}s elapsed, {} lines buffered); promoted to async job {}",
                            timeout.as_secs(),
                            total_lines,
                            job_id
                        )),
                        errors: Vec::new(),
                        lines,
                        total_lines,
                        truncated: false,
                        output_ref: None,
                        content_hash: None,
                        job_id: Some(job_id.clone()),
                        next_cursor: Some(total_lines),
                        approval_id: req.approval_id,
                        reason: None,
                        action_hint: Some(format!(
                            "Command is still running in background; poll incremental output via `portico_exec_poll(job_id=\"{job_id}\", cursor={total_lines})` or `pssh poll {job_id} --cursor {total_lines}`."
                        )),
                    });
                }
            }
            Err(err) => Err(err),
        }
    } else {
        run_raw_ssh_partial(state, &host, &exec_cmd, timeout).await
    };

    match exec_result {
        Ok((stdout_raw, stderr_raw, exit_code, timed_out)) => {
            let stdout = if is_windows {
                strip_powershell_clixml(&stdout_raw)
            } else {
                stdout_raw
            };
            let stderr = if is_windows {
                strip_powershell_clixml(&stderr_raw)
            } else {
                stderr_raw
            };
            let combined = if stderr.trim().is_empty() {
                stdout
            } else if stdout.trim().is_empty() {
                stderr
            } else {
                format!("{stdout}\n--- stderr ---\n{stderr}")
            };
            let effective_max_lines = req.max_lines.or(if req.raw { Some(240) } else { None });
            let compacted = compact_output_with_options(&combined, effective_max_lines, req.raw);
            if !req.raw {
                let compacted_bytes: usize = compacted.lines.iter().map(|l| l.len() + 1).sum();
                let spikes = compacted.lines.iter().filter(|l| l.contains("[spike:")).count();
                state
                    .telemetry
                    .record_ai_compaction(combined.len(), compacted_bytes, spikes);
            }
            let output_ref = if compacted.truncated || compacted.total_lines > 20 || (timed_out && compacted.total_lines > 0) {
                Some(state.output_buffer.store(compacted.full_cleaned_lines).await)
            } else {
                None
            };
            if timed_out {
                let mut errors = compacted.errors;
                errors.push(format!(
                    "remote command timed out after {}ms (partial output preserved)",
                    timeout.as_millis()
                ));
                let hint = if let Some(ref ref_id) = output_ref {
                    format!(
                        "Command timed out (host is reachable). Inspect partial output via `portico_read_output(output_ref=\"{ref_id}\", start_line=1, count=80)` or `pssh read-output {ref_id} --start 1 --count 80`, increase --sample-secs (up to 300), or use `portico_exec_start` / `pssh exec-start` + `exec-poll`."
                    )
                } else {
                    "Command timed out (host is reachable). Increase --sample-secs (up to 300) or use `portico ai exec-start` + `ai exec-poll` for long-running commands.".into()
                };
                return Ok(AiExecResponse {
                    status: AiExecStatus::Error,
                    host: host.name,
                    risk: effective_risk,
                    exit_code: None,
                    summary: Some(format!(
                        "timed out after {}s; captured {} lines{}",
                        timeout.as_secs(),
                        compacted.total_lines,
                        if compacted.truncated { " (compacted)" } else { "" }
                    )),
                    errors,
                    lines: compacted.lines,
                    total_lines: compacted.total_lines,
                    truncated: compacted.truncated,
                    output_ref,
                    content_hash: None,
                    job_id: None,
                    next_cursor: None,
                    approval_id: req.approval_id,
                    reason: Some("remote command timed out".into()),
                    action_hint: Some(hint),
                });
            }
            let win_and_and_hint = if is_windows
                && exit_code.unwrap_or(0) != 0
                && req.command.contains("&&")
            {
                Some("Windows PowerShell 5.1 does not support `&&`; replace `&&` with `;` (and check `$LASTEXITCODE` if fail-fast is needed).".to_string())
            } else {
                None
            };
            let action_hint = if compacted.truncated {
                let page_hint = output_ref.as_ref().map(|ref_id| {
                    format!(
                        "Output truncated; inspect via `portico_read_output(output_ref=\"{ref_id}\", start_line=1, count=80)` or `pssh out {ref_id} --start 1 --count 80`."
                    )
                });
                match (win_and_and_hint, page_hint) {
                    (Some(w), Some(p)) => Some(format!("{w} {p}")),
                    (Some(w), None) => Some(w),
                    (None, p) => p,
                }
            } else {
                win_and_and_hint
            };
            // In `--raw` mode with exit=0, `lines` already carries every cleaned line verbatim;
            // duplicating matched lines into `errors` doubles token payload (e.g., reading JSONL logs).
            let errors = if req.raw && exit_code.unwrap_or(0) == 0 {
                Vec::new()
            } else {
                compacted.errors
            };
            Ok(AiExecResponse {
                status: AiExecStatus::Ok,
                host: host.name,
                risk: effective_risk,
                exit_code,
                summary: Some(format!(
                    "exit={} lines={}{}",
                    exit_code.map(|c| c.to_string()).unwrap_or_else(|| "none".into()),
                    compacted.total_lines,
                    if compacted.truncated { " (compacted)" } else { "" }
                )),
                errors,
                lines: compacted.lines,
                total_lines: compacted.total_lines,
                truncated: compacted.truncated,
                output_ref,
                content_hash: None,
                job_id: None,
                next_cursor: None,
                approval_id: req.approval_id,
                reason: None,
                action_hint,
            })
        }
        Err(err) => Ok(AiExecResponse {
            status: AiExecStatus::Error,
            host: host.name,
            risk: effective_risk,
            exit_code: None,
            summary: Some(err.to_string()),
            errors: vec![err.to_string()],
            lines: Vec::new(),
            total_lines: 0,
            truncated: false,
            output_ref: None,
            content_hash: None,
            job_id: None,
            next_cursor: None,
            approval_id: req.approval_id,
            reason: None,
            action_hint: Some(build_error_hint(&err.to_string())),
        }),
    }
}

fn exec_gate_response(
    status: AiExecStatus,
    host: String,
    risk: RiskLevel,
    summary: String,
    approval_id: Uuid,
    reason: String,
    action_hint: String,
) -> AiExecResponse {
    AiExecResponse {
        status,
        host,
        risk,
        exit_code: None,
        summary: Some(summary),
        errors: Vec::new(),
        lines: Vec::new(),
        total_lines: 0,
        truncated: false,
        output_ref: None,
        content_hash: None,
        job_id: None,
        next_cursor: None,
        approval_id: Some(approval_id),
        reason: Some(reason),
        action_hint: Some(action_hint),
    }
}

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

pub(crate) async fn is_host_windows(state: &Arc<DaemonState>, host: &Host) -> bool {
    if host
        .profile
        .os_hint
        .as_deref()
        .map(|o| o.to_ascii_lowercase().contains("windows"))
        .unwrap_or(false)
    {
        return true;
    }
    if let Some(os_name) = state
        .snapshots
        .read()
        .await
        .get(&host.id)
        .and_then(|s| s.system_info.as_ref())
        .and_then(|i| i.os_name.as_deref())
        .map(|s| s.to_ascii_lowercase())
    {
        return os_name.contains("windows");
    }
    state
        .ssh_pool
        .select_endpoint(host, Some(Duration::from_millis(1200)))
        .await
        .selected
        .and_then(|ep| ep.ssh_banner)
        .map(|b| b.to_ascii_lowercase().contains("windows"))
        .unwrap_or(false)
}

pub(crate) async fn run_raw_ssh_partial(
    state: &Arc<DaemonState>,
    host: &Host,
    command: &str,
    timeout: Duration,
) -> Result<(String, String, Option<u32>, bool), CoreError> {
    let selection = state
        .ssh_pool
        .select_endpoint(host, Some(Duration::from_millis(2000)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;
    let auth = {
        let vault = state.vault.read().await;
        resolve_host_auth(host, &vault)?
    };
    let (out, fp) = state
        .ssh_pool
        .exec_on_host_partial_timeout(
            host,
            endpoint.endpoint_id,
            &endpoint.address,
            endpoint.port,
            &auth,
            command,
            timeout,
        )
        .await?;
    if host.fingerprint.is_none() && !fp.is_empty() {
        let mut hosts = state.hosts.write().await;
        let _ = hosts.update_auth_and_fingerprint(host.id, None, Some(fp));
    }
    Ok((out.stdout, out.stderr, out.exit_code, out.timed_out))
}

pub(crate) async fn run_raw_ssh(
    state: &Arc<DaemonState>,
    host: &Host,
    command: &str,
    timeout: Duration,
) -> Result<(String, String, Option<u32>), CoreError> {
    let selection = state
        .ssh_pool
        .select_endpoint(host, Some(Duration::from_millis(2000)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;
    let auth = {
        let vault = state.vault.read().await;
        resolve_host_auth(host, &vault)?
    };
    let (out, fp) = state
        .ssh_pool
        .exec_on_host(
            host,
            endpoint.endpoint_id,
            &endpoint.address,
            endpoint.port,
            &auth,
            command,
            timeout,
        )
        .await?;
    if host.fingerprint.is_none() && !fp.is_empty() {
        let mut hosts = state.hosts.write().await;
        let _ = hosts.update_auth_and_fingerprint(host.id, None, Some(fp));
    }
    Ok((out.stdout, out.stderr, out.exit_code))
}

pub(crate) async fn resolve_host_fuzzy(state: &Arc<DaemonState>, query: &str) -> Result<Host, CoreError> {
    let hosts = state.hosts.read().await;
    if let Some(exact) = hosts.find(query) {
        return Ok(exact.clone());
    }
    let needle = query.trim().to_ascii_lowercase();
    let matches: Vec<&Host> = hosts
        .list()
        .iter()
        .filter(|h| {
            h.name.to_ascii_lowercase().contains(&needle)
                || h.alias
                    .as_deref()
                    .map(|a| a.to_ascii_lowercase().contains(&needle))
                    .unwrap_or(false)
        })
        .collect();
    match matches.len() {
        1 => Ok(matches[0].clone()),
        0 => {
            let names: Vec<String> = hosts
                .list()
                .iter()
                .map(|h| h.name.clone())
                .take(20)
                .collect();
            if names.is_empty() {
                Err(CoreError::NotFound(format!(
                    "host '{query}' not found (no hosts configured yet; ask the user to add hosts or import ~/.ssh/config in Portico)"
                )))
            } else {
                Err(CoreError::NotFound(format!(
                    "host '{query}' not found; available_hosts: [{}] (if this is a new server, add it or import ~/.ssh/config in Portico)",
                    names.join(", ")
                )))
            }
        }
        _ => {
            let names = matches
                .iter()
                .map(|h| h.name.as_str())
                .collect::<Vec<_>>()
                .join(", ");
            Err(CoreError::InvalidInput(format!(
                "ambiguous host '{query}'; matches: {names}"
            )))
        }
    }
}

fn build_host_brief(host: &Host, snap: Option<&HostSnapshot>) -> AiHostBrief {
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
        warn,
        err: s.error.clone(),
    }
}

fn build_error_hint(err: &str) -> String {
    let lower = err.to_ascii_lowercase();
    if lower.contains("vault is locked") {
        "Vault is locked; ask the user to unlock it in Portico Desktop or via `portico vault unlock`.".into()
    } else if lower.contains("remote command timed out") || lower.contains("command timed out") {
        "Remote command timed out (host is reachable). Increase --sample-secs (up to 300) or use `portico ai exec-start` + `ai exec-poll` for long-running tasks.".into()
    } else if lower.contains("unreachable") || lower.contains("timed out") {
        "Host unreachable on all configured endpoints; check network/VPN or ask user.".into()
    } else if lower.contains("fingerprint mismatch") {
        "Host fingerprint changed (possible IP reuse or MITM); alert user before reconnecting.".into()
    } else {
        "Inspect error details and report clearly to the user before retrying.".into()
    }
}

#[cfg(test)]
mod error_hint_tests {
    use super::build_error_hint;

    #[test]
    fn command_timeout_hint_does_not_claim_host_unreachable() {
        let hint = build_error_hint("ssh error: remote command timed out after 240000ms");
        assert!(hint.contains("host is reachable"));
        assert!(hint.contains("exec-start"));
        assert!(!hint.contains("Host unreachable"));
    }

    #[test]
    fn unreachable_hint_remains_network_focused() {
        let hint = build_error_hint("no reachable endpoint for host 'macmini'; unreachable");
        assert!(hint.contains("Host unreachable"));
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

fn parse_params<T: for<'de> Deserialize<'de>>(params: Value) -> Result<T, CoreError> {
    serde_json::from_value(params)
        .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}

fn parse_params_or_default<T: for<'de> Deserialize<'de> + Default>(
    params: Value,
) -> Result<T, CoreError> {
    if params.is_null() {
        return Ok(T::default());
    }
    serde_json::from_value(params)
        .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}

const fn default_true() -> bool { true }
const fn default_one() -> usize { 1 }
const fn default_sixty() -> usize { 60 }
const fn default_eighty() -> usize { 80 }
