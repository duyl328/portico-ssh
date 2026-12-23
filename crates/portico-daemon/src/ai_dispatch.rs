use std::sync::Arc;
use std::time::Duration;

use portico_core::agent::{detect_agents, install_agents, uninstall_agents, user_home_dir};
use portico_core::ai::remote_dev::{resolve_workspace_and_path, wrap_command_with_env};
use portico_core::ai::remote_dev_win::{strip_powershell_clixml, wrap_win_command_payload};
use portico_core::ai::win_shell_compat::EncodedRemoteCommand;
use portico_core::ai::{PolicyActionKind, classify_command, compact_output_with_options};
use portico_core::ssh::resolve_host_auth;
use portico_core::{CommandStore, CoreError};
use portico_protocol::{
    AiExecRequest, AiExecResponse, AiExecStatus, AiRunAtomicRequest, CreateAtomicCommandInput,
    CreatePlaybookInput, Host, HostServicesFilter, PolicyEffect, PolicyScope, RiskLevel,
    TransportMode,
};
use serde::Deserialize;
use serde_json::Value;
use uuid::Uuid;

use crate::ai_fs_dispatch::{
    handle_ai_fs_list, handle_ai_fs_read, handle_ai_inspect, handle_ai_overview, handle_ai_service,
    handle_ai_services,
};
use crate::state::policy_gate::{GateOutcome, GateRequest};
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
            let resp =
                handle_ai_fs_list(state, &p.host, p.path.as_deref(), p.workspace.as_deref())
                    .await?;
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
            let resp = handle_ai_fs_read(
                state,
                &p.host,
                &p.path,
                p.workspace.as_deref(),
                p.start,
                p.count,
            )
            .await?;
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
                #[serde(default)]
                scope: PolicyScope,
                #[serde(default)]
                effect: Option<PolicyEffect>,
            }
            let p: Params = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let rule = cmds.add_scoped_policy_rule(
                p.pattern,
                p.risk_level,
                p.reason,
                p.scope,
                p.effect,
            )?;
            Ok(serde_json::to_value(rule)?)
        }
        "cmd.policy_update" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
                pattern: String,
                risk_level: RiskLevel,
                #[serde(default)]
                reason: Option<String>,
                #[serde(default)]
                scope: PolicyScope,
                #[serde(default)]
                effect: Option<PolicyEffect>,
            }
            let p: Params = parse_params(params)?;
            let mut cmds = state.commands.write().await;
            let rule = cmds.update_policy_rule(
                p.id,
                p.pattern,
                p.risk_level,
                p.reason,
                p.scope,
                p.effect,
            )?;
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
        "cmd.suggestion_list"
        | "cmd.suggestion_accept"
        | "cmd.suggestion_dismiss"
        | "cmd.suggestion_export_script" => {
            crate::suggestion_dispatch::dispatch(state, method, params).await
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
            task: req.task,
            wait_approval_secs: req.wait_approval_secs,
            session_id: None,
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
    let host_rules = state.commands.read().await.policy_rules_for_host(&host);
    let eval = classify_command(&req.command, &host_rules);

    let base_risk = match min_risk_floor {
        Some(floor) if floor > eval.risk => floor,
        _ => eval.risk,
    };

    let effective_cwd = req
        .cwd
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .or_else(|| host.profile.work_dir.as_deref().map(str::trim).filter(|s| !s.is_empty()));

    let gate = state
        .policy_gate
        .evaluate_and_gate(
            state,
            GateRequest {
                host: &host,
                action: PolicyActionKind::Exec,
                command: &req.command,
                approval_key: None,
                base_risk,
                target_paths: &[],
                cwd: effective_cwd,
                reason_override: Some(eval.reason.clone()),
                approval_id: req.approval_id,
                source: req.source.clone(),
                task: req.task.clone(),
                wait_approval_secs: req.wait_approval_secs,
            },
        )
        .await?;

    let (effective_risk, resolved_approval_id, use_touch_id_sudo_pipe, sudo_password_override) =
        match gate {
            GateOutcome::Allowed(ok) => (
                ok.decision.effective_risk,
                ok.approval_id,
                ok.use_touch_id_sudo_pipe,
                ok.sudo_password_override,
            ),
        GateOutcome::Denied { decision } => {
            return Ok(exec_policy_denied_response(
                host.name,
                decision.effective_risk,
                decision.matched_rule.as_deref(),
                decision.reason,
            ));
        }
        GateOutcome::HandedOver { record, decision } => {
            return Ok(exec_gate_response(
                AiExecStatus::HandedOver,
                host.name,
                decision.effective_risk,
                "User took over this command in an interactive terminal.".into(),
                record.id,
                decision.reason,
                "User is running this command interactively in their terminal (e.g. for sudo/password). Wait for them to finish, then verify with a read-only check; do not re-run the mutating command.".into(),
            ));
        }
        GateOutcome::HandoverCompleted {
            record,
            decision,
            exit_code,
        } => {
            let ok = exit_code.map(|c| c == 0).unwrap_or(true);
            let status = if ok {
                AiExecStatus::Ok
            } else {
                AiExecStatus::Error
            };
            let code_u32 = exit_code.and_then(|c| u32::try_from(c).ok());
            let code_label = exit_code
                .map(|c| c.to_string())
                .unwrap_or_else(|| "unknown".into());
            let mut resp = exec_gate_response(
                status,
                host.name,
                decision.effective_risk,
                format!(
                    "User completed this command in their interactive terminal (exit_code={code_label}). Output stayed private in the user's terminal."
                ),
                record.id,
                decision.reason,
                if ok {
                    "Command already ran in the user's terminal and succeeded; continue with your next step or run a read-only check if needed (do not re-run the mutating command).".into()
                } else {
                    format!(
                        "Command finished in the user's terminal with non-zero exit code {code_label}. Inspect state read-only or ask the user before retrying."
                    )
                },
            );
            resp.exit_code = code_u32;
            return Ok(resp);
        }
        GateOutcome::Rejected { record, decision } => {
            return Ok(exec_gate_response(
                AiExecStatus::Rejected,
                host.name,
                decision.effective_risk,
                "Command was rejected by the user.".into(),
                record.id,
                decision.reason,
                "User rejected this operation; do not retry or attempt workarounds.".into(),
            ));
        }
        GateOutcome::PendingApproval { record, decision } => {
            let hint = if let Some(secs) = decision.countdown_secs {
                format!(
                    "L2 countdown auto-approve active ({secs}s). Reject/handover in Portico or wait/approve via `portico approval approve {}`.",
                    record.id
                )
            } else if decision.effect == PolicyEffect::HandoverOnly {
                format!(
                    "Operation requires interactive terminal handover: run `portico approval handover {}`.",
                    record.id
                )
            } else if decision.requires_touch_id {
                format!(
                    "Touch ID sudo approval required in Portico Desktop, or hand over via `portico approval handover {}`.",
                    record.id
                )
            } else {
                format!(
                    "Confirm in Portico popup, or CLI-only: `portico approval prompt {}` / `portico approval approve {}`.",
                    record.id, record.id
                )
            };
            return Ok(exec_gate_response(
                AiExecStatus::PendingApproval,
                host.name,
                decision.effective_risk,
                format!(
                    "Approval required ({:?}, effect={}) before executing on host.",
                    decision.effective_risk,
                    decision.effect.as_str()
                ),
                record.id,
                decision.reason,
                hint,
            ));
        }
        GateOutcome::Expired {
            approval_id,
            decision,
        } => {
            return Ok(exec_gate_response(
                AiExecStatus::Error,
                host.name,
                decision.effective_risk,
                "Approval expired.".into(),
                approval_id,
                "approval request timed out".into(),
                "Re-submit the request to create a fresh approval.".into(),
            ));
        }
    };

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
    let exec_payload = if is_windows {
        wrap_win_command_payload(
            &req.command,
            ctx.as_ref().and_then(|c| c.cwd.as_deref()),
            ctx.as_ref().and_then(|c| c.env_bootstrap.as_deref()),
            &req.env,
        )
    } else {
        EncodedRemoteCommand::inline(wrap_command_with_env(
            &req.command,
            ctx.as_ref().and_then(|c| c.cwd.as_deref()),
            ctx.as_ref().and_then(|c| c.env_bootstrap.as_deref()),
            &req.env,
        ))
    };

    let is_bastion = matches!(host.transport_mode, TransportMode::BastionShell { .. });
    let exec_result = if use_touch_id_sudo_pipe || sudo_password_override.is_some() {
        if is_windows {
            Err(CoreError::InvalidInput(
                "controlled sudo -S pipe is only supported on POSIX hosts".into(),
            ))
        } else if is_bastion {
            Err(CoreError::InvalidInput(
                "controlled sudo -S pipe is not supported on BastionShell hosts; use interactive terminal handover instead".into(),
            ))
        } else {
            crate::state::policy_gate::sudo_pipe::run_controlled_sudo_ssh_with_password(
                state,
                &host,
                &req.command,
                ctx.as_ref().and_then(|c| c.cwd.as_deref()),
                ctx.as_ref().and_then(|c| c.env_bootstrap.as_deref()),
                &req.env,
                timeout,
                sudo_password_override,
            )
            .await
        }
    } else if req.auto_async == Some(true) && !is_bastion {
        // Keep long-running background commands alive like a real open console (up to 4 hours).
        let bg_timeout = Duration::from_secs(14_400);
        match crate::async_exec::spawn_streaming_job_with_stdin(
            state,
            &host,
            &exec_payload.command,
            exec_payload.stdin.clone(),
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
                    crate::async_exec::arm_job_for_distill(
                        state,
                        &job_id,
                        crate::async_exec::AsyncDistillMeta {
                            session_id: req.session_id.clone(),
                            host_name: host.name.clone(),
                            workspace: req.workspace.clone().or(req.cwd.clone()),
                            raw_command: req.command.clone(),
                            task: req.task.clone(),
                        },
                    )
                    .await;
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
                        approval_id: resolved_approval_id,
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
        run_raw_ssh_partial_with_stdin(
            state,
            &host,
            &exec_payload.command,
            exec_payload.stdin.as_deref(),
            timeout,
        )
        .await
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
                    approval_id: resolved_approval_id,
                    reason: Some("remote command timed out".into()),
                    action_hint: Some(hint),
                });
            }
            let action_hint = if compacted.truncated {
                output_ref.as_ref().map(|ref_id| {
                    format!(
                        "Output truncated; inspect via `portico_read_output(output_ref=\"{ref_id}\", start_line=1, count=80)` or `pssh out {ref_id} --start 1 --count 80`."
                    )
                })
            } else {
                None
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
                approval_id: resolved_approval_id,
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
            approval_id: resolved_approval_id,
            reason: None,
            action_hint: Some(build_error_hint(&err.to_string())),
        }),
    }
}

fn exec_policy_denied_response(
    host: String,
    risk: RiskLevel,
    matched_rule: Option<&str>,
    reason: String,
) -> AiExecResponse {
    AiExecResponse {
        status: AiExecStatus::Rejected,
        host,
        risk,
        exit_code: None,
        summary: Some(format!(
            "Policy denied ({}): {}",
            matched_rule.unwrap_or("policy"),
            reason
        )),
        errors: Vec::new(),
        lines: Vec::new(),
        total_lines: 0,
        truncated: false,
        output_ref: None,
        content_hash: None,
        job_id: None,
        next_cursor: None,
        approval_id: None,
        reason: Some(reason),
        action_hint: Some(
            "Operation blocked by Portico security policy; do not retry or attempt workarounds."
                .into(),
        ),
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

pub(crate) async fn run_raw_ssh_partial_with_stdin(
    state: &Arc<DaemonState>,
    host: &Host,
    command: &str,
    stdin_payload: Option<&[u8]>,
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
        .exec_on_host_partial_timeout_with_stdin(
            host,
            endpoint.endpoint_id,
            &endpoint.address,
            endpoint.port,
            &auth,
            command,
            stdin_payload,
            timeout,
        )
        .await?;
    if host.fingerprint.is_none() && !fp.is_empty() {
        let mut hosts = state.hosts.write().await;
        let _ = hosts.update_auth_and_fingerprint(host.id, None, Some(fp));
    }
    Ok((out.stdout, out.stderr, out.exit_code, out.timed_out))
}

pub(crate) async fn run_raw_ssh_with_stdin(
    state: &Arc<DaemonState>,
    host: &Host,
    command: &str,
    stdin_payload: Option<&[u8]>,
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
        .exec_on_host_with_stdin(
            host,
            endpoint.endpoint_id,
            &endpoint.address,
            endpoint.port,
            &auth,
            command,
            stdin_payload,
            timeout,
        )
        .await?;
    if host.fingerprint.is_none() && !fp.is_empty() {
        let mut hosts = state.hosts.write().await;
        let _ = hosts.update_auth_and_fingerprint(host.id, None, Some(fp));
    }
    Ok((out.stdout, out.stderr, out.exit_code))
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

pub(crate) fn build_error_hint(err: &str) -> String {
    let lower = err.to_ascii_lowercase();
    if lower.contains("vault is locked") {
        "Vault is locked; ask the user to unlock it in Portico Desktop or via `portico vault unlock`.".into()
    } else if lower.contains("bastion") && lower.contains("timed out") {
        "Bastion menu step timed out; verify each BastionStep expect pattern, timeout_ms, and ready_prompt match the bastion output.".into()
    } else if lower.contains("bastion") {
        "BastionShell error; verify bastion menu steps (max 20, no plaintext passwords/OTP) and target shell readiness.".into()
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
