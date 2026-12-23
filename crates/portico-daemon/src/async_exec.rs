use std::collections::HashMap;
use std::sync::Arc;
use std::time::{Duration, Instant};

use portico_core::CoreError;
use portico_core::ai::remote_dev::{resolve_workspace_and_path, wrap_command_with_env};
use portico_core::ai::remote_dev_win::wrap_win_command_payload;
use portico_core::ai::win_shell_compat::EncodedRemoteCommand;
use portico_core::ai::sudo_exec::{SudoStdinResponder, SudoStreamKind};
use portico_core::ai::{PolicyActionKind, classify_command};
use portico_core::sftp::open_exec_channel_for_host;
use portico_core::ssh::resolve_host_auth;
use portico_protocol::{
    AiAsyncJobStartRequest, AiAsyncJobStatus, AiExecStatus, Host, PolicyEffect, RiskLevel,
};
use russh::ChannelMsg;
use serde::Deserialize;
use serde_json::Value;
use tokio::sync::{Mutex, Notify};
use tokio::task::JoinHandle;
use uuid::Uuid;

use crate::ai_dispatch::{is_host_windows, resolve_host_fuzzy};
use crate::state::policy_gate::sudo_pipe::prepare_touch_id_sudo_execution;
use crate::state::policy_gate::{GateOutcome, GateRequest};
use crate::state::DaemonState;

const MAX_STORED_JOBS: usize = 32;
const MAX_LINES_PER_JOB: usize = 4000;

#[derive(Debug, Clone)]
pub(crate) struct AsyncDistillMeta {
    pub session_id: Option<String>,
    pub host_name: String,
    pub workspace: Option<String>,
    pub raw_command: String,
    pub task: Option<String>,
}

struct AsyncJobEntry {
    job_id: String,
    host: String,
    risk: RiskLevel,
    started: Instant,
    finished_elapsed_ms: Option<u64>,
    running: bool,
    exit_code: Option<i32>,
    timed_out: bool,
    lines: Vec<String>,
    pending_line: String,
    raw_stdout: Vec<u8>,
    raw_stderr: Vec<u8>,
    error_reason: Option<String>,
    distill_meta: Option<AsyncDistillMeta>,
    distill_recorded: bool,
    handle: Option<JoinHandle<()>>,
}

#[derive(Default)]
pub struct AsyncJobRegistry {
    jobs: Mutex<HashMap<String, AsyncJobEntry>>,
}

impl AsyncJobRegistry {
    pub fn new() -> Self {
        Self::default()
    }

    pub async fn active_count(&self) -> usize {
        self.jobs
            .lock()
            .await
            .values()
            .filter(|e| e.running)
            .count()
    }

    pub async fn meta_for_job(&self, job_id: &str) -> Option<(String, String, Option<String>)> {
        let map = self.jobs.lock().await;
        let entry = map.get(job_id)?;
        let raw_cmd = entry
            .distill_meta
            .as_ref()
            .map(|m| m.raw_command.clone())
            .unwrap_or_default();
        let ws = entry
            .distill_meta
            .as_ref()
            .and_then(|m| m.workspace.clone());
        Some((entry.host.clone(), raw_cmd, ws))
    }

    pub async fn cancel_all(&self) {
        let mut map = self.jobs.lock().await;
        for entry in map.values_mut() {
            if let Some(h) = entry.handle.take() {
                h.abort();
            }
            entry.running = false;
        }
    }
}

pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        "ai.exec_start" => {
            let req: AiAsyncJobStartRequest = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid ai.exec_start params: {e}")))?;
            let resp = handle_start(state, req).await?;
            Ok(serde_json::to_value(resp)?)
        }
        "ai.exec_poll" => {
            #[derive(Deserialize)]
            struct P {
                job_id: String,
                #[serde(default)]
                cursor: usize,
                #[serde(default = "default_poll_lines")]
                max_lines: usize,
            }
            let p: P = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid ai.exec_poll params: {e}")))?;
            let resp = handle_poll(state, &p.job_id, p.cursor, p.max_lines.clamp(1, 500)).await?;
            Ok(serde_json::to_value(resp)?)
        }
        "ai.exec_cancel" => {
            #[derive(Deserialize)]
            struct P {
                job_id: String,
            }
            let p: P = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid ai.exec_cancel params: {e}")))?;
            let resp = handle_cancel(state, &p.job_id).await?;
            Ok(serde_json::to_value(resp)?)
        }
        _ => Err(CoreError::InvalidInput(format!("unknown method '{method}'"))),
    }
}

fn default_poll_lines() -> usize {
    80
}

async fn handle_start(
    state: &Arc<DaemonState>,
    req: AiAsyncJobStartRequest,
) -> Result<AiAsyncJobStatus, CoreError> {
    let host = resolve_host_fuzzy(state, &req.host).await?;
    let host_rules = state.commands.read().await.policy_rules_for_host(&host);
    let eval = classify_command(&req.command, &host_rules);

    let gate = state
        .policy_gate
        .evaluate_and_gate(
            state,
            GateRequest {
                host: &host,
                action: PolicyActionKind::ExecStart,
                command: &req.command,
                approval_key: None,
                base_risk: eval.risk,
                target_paths: &[],
                cwd: req.cwd.as_deref(),
                reason_override: Some(eval.reason.clone()),
                approval_id: req.approval_id,
                source: req.source.clone(),
                task: req.task.clone(),
                wait_approval_secs: req.wait_approval_secs,
            },
        )
        .await?;

    let (effective_risk, resolved_approval_id, use_touch_id_sudo_pipe) = match gate {
        GateOutcome::Allowed(ok) => (
            ok.decision.effective_risk,
            ok.approval_id,
            ok.use_touch_id_sudo_pipe,
        ),
        GateOutcome::Denied { decision } => {
            return Ok(async_gate_status(
                host.name,
                AiExecStatus::Rejected,
                decision.effective_risk,
                None,
                format!(
                    "Policy denied ({}): {}",
                    decision.matched_rule.as_deref().unwrap_or("policy"),
                    decision.reason
                ),
                "Operation blocked by Portico security policy; do not retry or attempt workarounds.".into(),
            ));
        }
        GateOutcome::HandedOver { record, decision } => {
            return Ok(async_gate_status(
                host.name,
                AiExecStatus::HandedOver,
                decision.effective_risk,
                Some(record.id),
                "User took over this command in an interactive terminal.".into(),
                "Wait for the user to finish in their terminal, then verify read-only; do not re-run.".into(),
            ));
        }
        GateOutcome::HandoverCompleted {
            record,
            decision,
            exit_code,
        } => {
            let ok = exit_code.map(|c| c == 0).unwrap_or(true);
            let code_label = exit_code
                .map(|c| c.to_string())
                .unwrap_or_else(|| "unknown".into());
            return Ok(async_gate_status(
                host.name,
                if ok { AiExecStatus::Ok } else { AiExecStatus::Error },
                decision.effective_risk,
                Some(record.id),
                format!("User completed this command in their interactive terminal (exit_code={code_label})."),
                if ok {
                    "Command already ran in the user's terminal and succeeded; continue without re-running.".into()
                } else {
                    format!("Command exited with {code_label} in the user's terminal; verify read-only before retrying.")
                },
            ));
        }
        GateOutcome::Rejected { record, decision } => {
            return Ok(async_gate_status(
                host.name,
                AiExecStatus::Rejected,
                decision.effective_risk,
                Some(record.id),
                "Command was rejected by user.".into(),
                "User rejected this command; do not retry without asking.".into(),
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
                    "Approve in Portico popup or run `portico approval approve {}`, then re-run with --approval-id {}.",
                    record.id, record.id
                )
            };
            return Ok(async_gate_status(
                host.name,
                AiExecStatus::PendingApproval,
                decision.effective_risk,
                Some(record.id),
                decision.reason,
                hint,
            ));
        }
        GateOutcome::Expired { .. } => {
            return Err(CoreError::InvalidInput("approval_id expired".into()));
        }
    };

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
    let (raw_for_wrap, sudo_responder) = if use_touch_id_sudo_pipe {
        if is_windows {
            return Err(CoreError::InvalidInput(
                "controlled sudo -S pipe is only supported on POSIX hosts".into(),
            ));
        }
        let (prepared, responder) = prepare_touch_id_sudo_execution(state, &host, &req.command).await?;
        (prepared.rewritten_command, Some(responder))
    } else {
        (req.command.clone(), None)
    };
    let exec_payload = if is_windows {
        wrap_win_command_payload(
            &raw_for_wrap,
            ctx.as_ref().and_then(|c| c.cwd.as_deref()),
            ctx.as_ref().and_then(|c| c.env_bootstrap.as_deref()),
            &req.env,
        )
    } else {
        EncodedRemoteCommand::inline(wrap_command_with_env(
            &raw_for_wrap,
            ctx.as_ref().and_then(|c| c.cwd.as_deref()),
            ctx.as_ref().and_then(|c| c.env_bootstrap.as_deref()),
            &req.env,
        ))
    };
    let timeout = Duration::from_secs(req.timeout_secs.unwrap_or(3600).clamp(5, 14_400));
    let distill_meta = Some(AsyncDistillMeta {
        session_id: req.session_id.clone(),
        host_name: host.name.clone(),
        workspace: req.workspace.clone().or(req.cwd.clone()),
        raw_command: req.command.clone(),
        task: req.task.clone(),
    });
    let (job_id, _done) = spawn_streaming_job_inner(
        state,
        &host,
        &exec_payload.command,
        exec_payload.stdin,
        effective_risk,
        timeout,
        sudo_responder,
        distill_meta,
    )
    .await?;

    Ok(AiAsyncJobStatus {
        job_id,
        host: host.name,
        status: AiExecStatus::Ok,
        risk: effective_risk,
        running: true,
        exit_code: None,
        elapsed_ms: 0,
        cursor: 0,
        next_cursor: 0,
        total_lines: 0,
        lines: Vec::new(),
        approval_id: resolved_approval_id,
        reason: None,
        action_hint: Some("Poll incremental output via `portico_exec_poll` / `exec.poll` with job_id and cursor=next_cursor.".into()),
    })
}

fn async_gate_status(
    host: String,
    status: AiExecStatus,
    risk: RiskLevel,
    approval_id: Option<Uuid>,
    reason: String,
    action_hint: String,
) -> AiAsyncJobStatus {
    AiAsyncJobStatus {
        job_id: String::new(),
        host,
        status,
        risk,
        running: false,
        exit_code: None,
        elapsed_ms: 0,
        cursor: 0,
        next_cursor: 0,
        total_lines: 0,
        lines: Vec::new(),
        approval_id,
        reason: Some(reason),
        action_hint: Some(action_hint),
    }
}

/// Spawns a streaming background SSH exec job registered in `state.async_jobs`, returning
/// `(job_id, done_notify)` so callers can either detach immediately (`exec.start`) or wait
/// briefly and auto-promote to async if still running (`exec.run` with `auto_async=true`).
pub(crate) async fn spawn_streaming_job_with_stdin(
    state: &Arc<DaemonState>,
    host: &Host,
    exec_cmd: &str,
    stdin_payload: Option<Vec<u8>>,
    risk: RiskLevel,
    timeout: Duration,
) -> Result<(String, Arc<Notify>), CoreError> {
    spawn_streaming_job_inner(state, host, exec_cmd, stdin_payload, risk, timeout, None, None).await
}

/// Arms an auto-promoted async `ai.exec` job so its completion feeds FrictionRadar &
/// CommandDistiller exactly once (including if it finished right before arming).
pub(crate) async fn arm_job_for_distill(
    state: &Arc<DaemonState>,
    job_id: &str,
    meta: AsyncDistillMeta,
) {
    let already_finished = {
        let mut map = state.async_jobs.jobs.lock().await;
        let Some(entry) = map.get_mut(job_id) else {
            return;
        };
        if !entry.running && !entry.distill_recorded {
            entry.distill_recorded = true;
            let succeeded =
                !entry.timed_out && entry.error_reason.is_none() && entry.exit_code == Some(0);
            let err_text = build_async_error_text(entry);
            Some((meta, succeeded, entry.exit_code.map(i64::from), err_text))
        } else {
            entry.distill_meta = Some(meta);
            None
        }
    };
    if let Some((m, succeeded, code, err_text)) = already_finished {
        crate::activity_hook::record_exec_outcome_for_dictionary(
            state,
            m.session_id.as_deref(),
            Some(&m.host_name),
            m.workspace.as_deref(),
            &m.raw_command,
            m.task.as_deref(),
            succeeded,
            code,
            &err_text,
        )
        .await;
    }
}

#[allow(clippy::too_many_arguments)]
async fn spawn_streaming_job_inner(
    state: &Arc<DaemonState>,
    host: &Host,
    exec_cmd: &str,
    stdin_payload: Option<Vec<u8>>,
    risk: RiskLevel,
    timeout: Duration,
    mut sudo_responder: Option<SudoStdinResponder>,
    distill_meta: Option<AsyncDistillMeta>,
) -> Result<(String, Arc<Notify>), CoreError> {
    let auth = {
        let vault = state.vault.read().await;
        resolve_host_auth(host, &vault)?
    };
    let mut channel =
        open_exec_channel_for_host(host, &state.ssh_pool, &auth, Duration::from_secs(15)).await?;
    channel
        .exec(true, exec_cmd.as_bytes())
        .await
        .map_err(|e| CoreError::Ssh(format!("failed to start async remote exec: {e}")))?;

    if let Some(payload) = stdin_payload {
        for chunk in payload.chunks(16 * 1024) {
            channel
                .data(chunk)
                .await
                .map_err(|e| CoreError::Ssh(format!("failed to write async stdin payload: {e}")))?;
        }
        let _ = channel.eof().await;
    }

    let job_id = format!("job_{}", &Uuid::new_v4().simple().to_string()[..8]);
    let job_id_bg = job_id.clone();
    let state_bg = Arc::clone(state);
    let done_notify = Arc::new(Notify::new());
    let done_bg = Arc::clone(&done_notify);

    {
        let mut map = state.async_jobs.jobs.lock().await;
        if map.len() >= MAX_STORED_JOBS {
            if let Some(oldest_done) = map
                .iter()
                .filter(|(_, e)| !e.running)
                .min_by_key(|(_, e)| e.started)
                .map(|(k, _)| k.clone())
            {
                map.remove(&oldest_done);
            }
        }
        map.insert(
            job_id.clone(),
            AsyncJobEntry {
                job_id: job_id.clone(),
                host: host.name.clone(),
                risk,
                started: Instant::now(),
                finished_elapsed_ms: None,
                running: true,
                exit_code: None,
                timed_out: false,
                lines: Vec::new(),
                pending_line: String::new(),
                raw_stdout: Vec::new(),
                raw_stderr: Vec::new(),
                error_reason: None,
                distill_meta,
                distill_recorded: false,
                handle: None,
            },
        );
    }

    let handle = tokio::spawn(async move {
        let deadline = tokio::time::Instant::now() + timeout;
        let mut exit_code: Option<i32> = None;
        let mut timed_out = false;
        let mut sudo_repeat_blocked = false;

        loop {
            let msg = match tokio::time::timeout_at(deadline, channel.wait()).await {
                Ok(m) => m,
                Err(_) => {
                    timed_out = true;
                    break;
                }
            };
            let Some(msg) = msg else {
                break;
            };
            match msg {
                ChannelMsg::Data { data } => {
                    let bytes_out = if let Some(ref mut resp) = sudo_responder {
                        let outcome = resp.feed_chunk(SudoStreamKind::Stdout, &data);
                        if let Some(payload) = outcome.stdin_payload {
                            let _ = channel.data(payload.as_slice()).await;
                            drop(payload); // Zeroizing<Vec<u8>> zeroizes buffer immediately on drop
                        }
                        if outcome.repeat_prompt_blocked {
                            sudo_repeat_blocked = true;
                            break;
                        }
                        outcome.cleaned_output
                    } else {
                        data.to_vec()
                    };
                    let text = String::from_utf8_lossy(&bytes_out);
                    let mut map = state_bg.async_jobs.jobs.lock().await;
                    if let Some(entry) = map.get_mut(&job_id_bg) {
                        if entry.raw_stdout.len() < 2 * 1024 * 1024 {
                            entry.raw_stdout.extend_from_slice(&bytes_out);
                        }
                        push_streaming_text(entry, &text);
                    }
                }
                ChannelMsg::ExtendedData { data, ext } => {
                    let bytes_out = if ext == 1 {
                        if let Some(ref mut resp) = sudo_responder {
                            let outcome = resp.feed_chunk(SudoStreamKind::Stderr, &data);
                            if let Some(payload) = outcome.stdin_payload {
                                let _ = channel.data(payload.as_slice()).await;
                                drop(payload); // Zeroizing<Vec<u8>> zeroizes buffer immediately on drop
                            }
                            if outcome.repeat_prompt_blocked {
                                sudo_repeat_blocked = true;
                                break;
                            }
                            outcome.cleaned_output
                        } else {
                            data.to_vec()
                        }
                    } else {
                        data.to_vec()
                    };
                    let text = String::from_utf8_lossy(&bytes_out);
                    let mut map = state_bg.async_jobs.jobs.lock().await;
                    if let Some(entry) = map.get_mut(&job_id_bg) {
                        if ext == 1 && entry.raw_stderr.len() < 2 * 1024 * 1024 {
                            entry.raw_stderr.extend_from_slice(&bytes_out);
                        }
                        push_streaming_text(entry, &text);
                    }
                }
                ChannelMsg::ExitStatus { exit_status } => {
                    exit_code = Some(exit_status as i32);
                }
                ChannelMsg::Eof => {}
                ChannelMsg::Close => break,
                _ => {}
            }
        }

        if let Some(ref mut resp) = sudo_responder {
            let (stdout_tail, stderr_tail) = resp.finish();
            if !stdout_tail.is_empty() || !stderr_tail.is_empty() {
                let mut map = state_bg.async_jobs.jobs.lock().await;
                if let Some(entry) = map.get_mut(&job_id_bg) {
                    if !stdout_tail.is_empty() {
                        entry.raw_stdout.extend_from_slice(&stdout_tail);
                        push_streaming_text(entry, &String::from_utf8_lossy(&stdout_tail));
                    }
                    if !stderr_tail.is_empty() {
                        entry.raw_stderr.extend_from_slice(&stderr_tail);
                        push_streaming_text(entry, &String::from_utf8_lossy(&stderr_tail));
                    }
                }
            }
        }

        if timed_out || sudo_repeat_blocked {
            let _ = channel.close().await;
        }

        let finish_distill = {
            let mut map = state_bg.async_jobs.jobs.lock().await;
            if let Some(entry) = map.get_mut(&job_id_bg) {
                if !entry.pending_line.trim().is_empty() {
                    let tail = std::mem::take(&mut entry.pending_line);
                    if entry.lines.len() < MAX_LINES_PER_JOB {
                        entry.lines.push(tail);
                    }
                }
                entry.running = false;
                entry.exit_code = exit_code;
                entry.timed_out = timed_out;
                entry.finished_elapsed_ms = Some(entry.started.elapsed().as_millis() as u64);
                if sudo_repeat_blocked {
                    entry.error_reason = Some(
                        "sudo rejected the stored password or prompted twice; aborted without retry".into(),
                    );
                } else if timed_out {
                    entry.error_reason = Some(format!("timed out after {}s", timeout.as_secs()));
                }
                if !entry.distill_recorded {
                    if let Some(meta) = entry.distill_meta.take() {
                        entry.distill_recorded = true;
                        let succeeded =
                            !timed_out && !sudo_repeat_blocked && exit_code == Some(0);
                        let err_text = build_async_error_text(entry);
                        Some((meta, succeeded, exit_code.map(i64::from), err_text))
                    } else {
                        None
                    }
                } else {
                    None
                }
            } else {
                None
            }
        };
        if let Some((meta, succeeded, code, err_text)) = finish_distill {
            crate::activity_hook::record_exec_outcome_for_dictionary(
                &state_bg,
                meta.session_id.as_deref(),
                Some(&meta.host_name),
                meta.workspace.as_deref(),
                &meta.raw_command,
                meta.task.as_deref(),
                succeeded,
                code,
                &err_text,
            )
            .await;
        }
        done_bg.notify_waiters();
    });

    {
        let mut map = state.async_jobs.jobs.lock().await;
        if let Some(entry) = map.get_mut(&job_id) {
            entry.handle = Some(handle);
        }
    }

    Ok((job_id, done_notify))
}

/// Removes and returns raw `(stdout, stderr, exit_code, timed_out)` if `job_id` has already finished.
pub(crate) async fn take_finished_output(
    state: &Arc<DaemonState>,
    job_id: &str,
) -> Option<(String, String, Option<u32>, bool)> {
    let mut map = state.async_jobs.jobs.lock().await;
    if map.get(job_id).map(|e| !e.running).unwrap_or(false) {
        let entry = map.remove(job_id)?;
        return Some((
            String::from_utf8_lossy(&entry.raw_stdout).into_owned(),
            String::from_utf8_lossy(&entry.raw_stderr).into_owned(),
            entry.exit_code.map(|c| c as u32),
            entry.timed_out,
        ));
    }
    None
}

/// Snapshots buffered lines for a still-running job without mutating its cursor state.
pub(crate) async fn snapshot_running_job(
    state: &Arc<DaemonState>,
    job_id: &str,
    max_lines: usize,
) -> Option<(Vec<String>, usize)> {
    let map = state.async_jobs.jobs.lock().await;
    let entry = map.get(job_id)?;
    let total = entry.lines.len();
    let start = total.saturating_sub(max_lines);
    Some((entry.lines[start..total].to_vec(), total))
}

async fn handle_poll(
    state: &Arc<DaemonState>,
    job_id: &str,
    cursor: usize,
    max_lines: usize,
) -> Result<AiAsyncJobStatus, CoreError> {
    let map = state.async_jobs.jobs.lock().await;
    let entry = map
        .get(job_id)
        .ok_or_else(|| {
            CoreError::NotFound(format!(
                "async job '{job_id}' (in-memory job expired or porticod restarted)"
            ))
        })?;
    let total = entry.lines.len();
    let start = cursor.min(total);
    let end = (start + max_lines).min(total);
    let slice = entry.lines[start..end].to_vec();
    let elapsed_ms = entry
        .finished_elapsed_ms
        .unwrap_or_else(|| entry.started.elapsed().as_millis() as u64);
    Ok(AiAsyncJobStatus {
        job_id: entry.job_id.clone(),
        host: entry.host.clone(),
        status: if entry.error_reason.is_some() {
            AiExecStatus::Error
        } else {
            AiExecStatus::Ok
        },
        risk: entry.risk,
        running: entry.running,
        exit_code: entry.exit_code,
        elapsed_ms,
        cursor: start,
        next_cursor: end,
        total_lines: total,
        lines: slice,
        approval_id: None,
        reason: entry.error_reason.clone(),
        action_hint: if entry.running {
            Some("Job still running; poll again with cursor=next_cursor.".into())
        } else if end < total {
            Some("More buffered lines available; poll with cursor=next_cursor.".into())
        } else {
            None
        },
    })
}

async fn handle_cancel(
    state: &Arc<DaemonState>,
    job_id: &str,
) -> Result<AiAsyncJobStatus, CoreError> {
    {
        let mut map = state.async_jobs.jobs.lock().await;
        let entry = map
            .get_mut(job_id)
            .ok_or_else(|| {
            CoreError::NotFound(format!(
                "async job '{job_id}' (in-memory job expired or porticod restarted)"
            ))
        })?;
        if let Some(h) = entry.handle.take() {
            h.abort();
        }
        entry.running = false;
        entry.finished_elapsed_ms = Some(entry.started.elapsed().as_millis() as u64);
        entry.error_reason = Some("cancelled by caller".into());
    }
    handle_poll(state, job_id, 0, 20).await
}

fn build_async_error_text(entry: &AsyncJobEntry) -> String {
    let mut parts = Vec::new();
    if let Some(ref reason) = entry.error_reason {
        parts.push(reason.clone());
    }
    let stderr = String::from_utf8_lossy(&entry.raw_stderr);
    for line in stderr.lines().rev().take(8) {
        parts.push(line.to_string());
    }
    for line in entry.lines.iter().rev().take(8) {
        parts.push(line.clone());
    }
    parts.join("\n")
}

fn push_streaming_text(entry: &mut AsyncJobEntry, chunk: &str) {
    for ch in chunk.chars() {
        if ch == '\n' {
            let line = std::mem::take(&mut entry.pending_line)
                .trim_end_matches('\r')
                .to_string();
            if entry.lines.len() < MAX_LINES_PER_JOB {
                entry.lines.push(line);
            }
        } else if ch != '\r' {
            if entry.pending_line.len() < 4096 {
                entry.pending_line.push(ch);
            }
        }
    }
}
