use std::collections::HashMap;
use std::sync::Arc;
use std::time::{Duration, Instant};

use portico_core::CoreError;
use portico_core::ai::{ApprovalWaitOutcome, classify_command};
use portico_core::ai::remote_dev::{resolve_workspace_and_path, wrap_command_with_env};
use portico_core::ai::remote_dev_win::wrap_win_command_with_env;
use portico_core::sftp::open_exec_channel_for_host;
use portico_core::ssh::resolve_host_auth;
use portico_protocol::{
    AiAsyncJobStartRequest, AiAsyncJobStatus, AiExecStatus, ApprovalState, Host, RiskLevel,
};
use russh::ChannelMsg;
use serde::Deserialize;
use serde_json::Value;
use tokio::sync::{Mutex, Notify};
use tokio::task::JoinHandle;
use uuid::Uuid;

use crate::ai_dispatch::{is_host_windows, resolve_host_fuzzy};
use crate::state::DaemonState;

const MAX_STORED_JOBS: usize = 32;
const MAX_LINES_PER_JOB: usize = 4000;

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
    let custom_rules = state.commands.read().await.list_policy_rules().to_vec();
    let eval = classify_command(&req.command, &custom_rules);
    let approval_mode = *state.ai_approval_mode.read().await;

    if approval_mode.requires_portico_approval(eval.risk) {
        if let Some(approval_id) = req.approval_id {
            match state
                .approvals
                .verify_and_consume(approval_id, &host.name, &req.command)
                .await?
            {
                ApprovalState::Approved => {}
                ApprovalState::HandedOver => {
                    return Ok(AiAsyncJobStatus {
                        job_id: String::new(),
                        host: host.name,
                        status: AiExecStatus::HandedOver,
                        risk: eval.risk,
                        running: false,
                        exit_code: None,
                        elapsed_ms: 0,
                        cursor: 0,
                        next_cursor: 0,
                        total_lines: 0,
                        lines: Vec::new(),
                        approval_id: Some(approval_id),
                        reason: Some("User took over this command in an interactive terminal.".into()),
                        action_hint: Some(
                            "Wait for the user to finish in their terminal, then verify read-only; do not re-run."
                                .into(),
                        ),
                    });
                }
                ApprovalState::Rejected => {
                    return Ok(AiAsyncJobStatus {
                        job_id: String::new(),
                        host: host.name,
                        status: AiExecStatus::Rejected,
                        risk: eval.risk,
                        running: false,
                        exit_code: None,
                        elapsed_ms: 0,
                        cursor: 0,
                        next_cursor: 0,
                        total_lines: 0,
                        lines: Vec::new(),
                        approval_id: Some(approval_id),
                        reason: Some("Command was rejected by user.".into()),
                        action_hint: Some("Do not retry rejected commands without user permission.".into()),
                    });
                }
                ApprovalState::Pending => {
                    return Ok(AiAsyncJobStatus {
                        job_id: String::new(),
                        host: host.name,
                        status: AiExecStatus::PendingApproval,
                        risk: eval.risk,
                        running: false,
                        exit_code: None,
                        elapsed_ms: 0,
                        cursor: 0,
                        next_cursor: 0,
                        total_lines: 0,
                        lines: Vec::new(),
                        approval_id: Some(approval_id),
                        reason: Some(eval.reason),
                        action_hint: Some("Approval is still pending.".into()),
                    });
                }
                ApprovalState::Expired => {
                    return Err(CoreError::InvalidInput("approval_id expired".into()));
                }
            }
        } else {
            let wait_secs = req.wait_approval_secs.unwrap_or(0).min(300);
            match state
                .approvals
                .create_and_wait(
                    host.name.clone(),
                    req.command.clone(),
                    eval.risk,
                    eval.reason.clone(),
                    host.profile.cautions.clone(),
                    req.source.clone(),
                    Duration::from_secs(wait_secs),
                )
                .await
            {
                ApprovalWaitOutcome::Approved(_) => {}
                ApprovalWaitOutcome::HandedOver(rec) => {
                    return Ok(AiAsyncJobStatus {
                        job_id: String::new(),
                        host: host.name,
                        status: AiExecStatus::HandedOver,
                        risk: eval.risk,
                        running: false,
                        exit_code: None,
                        elapsed_ms: 0,
                        cursor: 0,
                        next_cursor: 0,
                        total_lines: 0,
                        lines: Vec::new(),
                        approval_id: Some(rec.id),
                        reason: Some("User took over this command in an interactive terminal.".into()),
                        action_hint: Some(
                            "Wait for the user to finish in their terminal, then verify read-only; do not re-run."
                                .into(),
                        ),
                    });
                }
                ApprovalWaitOutcome::Rejected(rec) => {
                    return Ok(AiAsyncJobStatus {
                        job_id: String::new(),
                        host: host.name,
                        status: AiExecStatus::Rejected,
                        risk: eval.risk,
                        running: false,
                        exit_code: None,
                        elapsed_ms: 0,
                        cursor: 0,
                        next_cursor: 0,
                        total_lines: 0,
                        lines: Vec::new(),
                        approval_id: Some(rec.id),
                        reason: Some("Command was rejected by user.".into()),
                        action_hint: Some(
                            "User rejected this command; do not retry without asking."
                                .into(),
                        ),
                    });
                }
                ApprovalWaitOutcome::TimedOut(rec) => {
                    return Ok(AiAsyncJobStatus {
                        job_id: String::new(),
                        host: host.name,
                        status: AiExecStatus::PendingApproval,
                        risk: eval.risk,
                        running: false,
                        exit_code: None,
                        elapsed_ms: 0,
                        cursor: 0,
                        next_cursor: 0,
                        total_lines: 0,
                        lines: Vec::new(),
                        approval_id: Some(rec.id),
                        reason: Some(eval.reason),
                        action_hint: Some(format!(
                            "Approve in Portico popup or run `portico approval approve {}`, then re-run with --approval-id {}.",
                            rec.id, rec.id
                        )),
                    });
                }
            }
        }
    }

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
    let exec_cmd = if is_host_windows(state, &host).await {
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
    let timeout = Duration::from_secs(req.timeout_secs.unwrap_or(900).clamp(5, 3600));
    let (job_id, _done) = spawn_streaming_job(state, &host, &exec_cmd, eval.risk, timeout).await?;

    Ok(AiAsyncJobStatus {
        job_id,
        host: host.name,
        status: AiExecStatus::Ok,
        risk: eval.risk,
        running: true,
        exit_code: None,
        elapsed_ms: 0,
        cursor: 0,
        next_cursor: 0,
        total_lines: 0,
        lines: Vec::new(),
        approval_id: req.approval_id,
        reason: None,
        action_hint: Some("Poll incremental output via `portico_exec_poll` / `exec.poll` with job_id and cursor=next_cursor.".into()),
    })
}

/// Spawns a streaming background SSH exec job registered in `state.async_jobs`, returning
/// `(job_id, done_notify)` so callers can either detach immediately (`exec.start`) or wait
/// briefly and auto-promote to async if still running (`exec.run` with `auto_async=true`).
pub(crate) async fn spawn_streaming_job(
    state: &Arc<DaemonState>,
    host: &Host,
    exec_cmd: &str,
    risk: RiskLevel,
    timeout: Duration,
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
                handle: None,
            },
        );
    }

    let handle = tokio::spawn(async move {
        let deadline = tokio::time::Instant::now() + timeout;
        let mut exit_code: Option<i32> = None;
        let mut timed_out = false;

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
                    let text = String::from_utf8_lossy(&data);
                    let mut map = state_bg.async_jobs.jobs.lock().await;
                    if let Some(entry) = map.get_mut(&job_id_bg) {
                        if entry.raw_stdout.len() < 2 * 1024 * 1024 {
                            entry.raw_stdout.extend_from_slice(&data);
                        }
                        push_streaming_text(entry, &text);
                    }
                }
                ChannelMsg::ExtendedData { data, ext } => {
                    let text = String::from_utf8_lossy(&data);
                    let mut map = state_bg.async_jobs.jobs.lock().await;
                    if let Some(entry) = map.get_mut(&job_id_bg) {
                        if ext == 1 && entry.raw_stderr.len() < 2 * 1024 * 1024 {
                            entry.raw_stderr.extend_from_slice(&data);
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

        if timed_out {
            let _ = channel.close().await;
        }

        {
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
                if timed_out {
                    entry.error_reason = Some(format!("timed out after {}s", timeout.as_secs()));
                }
            }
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
