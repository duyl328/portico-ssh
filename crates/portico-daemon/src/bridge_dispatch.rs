use std::sync::Arc;
use std::time::Duration;

use portico_core::CoreError;
use portico_core::ai::ApprovalWaitOutcome;
use portico_core::ai::remote_dev::{
    apply_text_patch, build_atomic_write_b64_command, build_fs_fetch_b64_command,
    build_fs_search_command, build_fs_undo_command, build_repo_status_command, decode_fetched_b64,
    default_backup_path, local_content_hash, parse_fs_search_output, parse_repo_status_output,
    resolve_workspace_and_path, split_hash_prefix,
};
use portico_core::ai::remote_dev_win::{
    build_win_atomic_write_b64_command, build_win_fs_fetch_b64_command, build_win_fs_search_command,
    build_win_fs_undo_command, build_win_repo_status_command,
};
use portico_core::ssh::resolve_host_auth;
use portico_protocol::{
    AiExecStatus, AiFsPatchRequest, AiFsPatchResponse, AiFsSearchRequest, AiFsSearchResponse,
    AiFsUndoRequest, AiRepoStatusResponse, AiTunnelOpenRequest, ApprovalState, RiskLevel,
    WorkspaceProfile,
};
use serde::Deserialize;
use serde_json::Value;

use crate::ai_dispatch::{is_host_windows, resolve_host_fuzzy, run_raw_ssh};
use crate::state::DaemonState;

/// Handles IDE / Coding Agent Remote Dev Bridge RPC methods:
/// - `ai.tunnel_open`, `ai.tunnel_list`, `ai.tunnel_close`
/// - `ai.fs_search`, `ai.fs_patch`, `ai.fs_undo`, `ai.repo_status`
/// - `host.workspace_set`, `host.workspace_remove`
pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        "ai.tunnel_open" => {
            let req: AiTunnelOpenRequest = parse_params(params)?;
            let info = handle_tunnel_open(state, req).await?;
            Ok(serde_json::to_value(info)?)
        }
        "ai.tunnel_list" => {
            let list = state.tunnels.list().await;
            Ok(serde_json::to_value(list)?)
        }
        "ai.tunnel_close" => {
            #[derive(Deserialize)]
            struct Params {
                id: String,
            }
            let p: Params = parse_params(params)?;
            let closed = state.tunnels.close(&p.id).await?;
            Ok(serde_json::to_value(closed)?)
        }
        "ai.fs_search" => {
            let req: AiFsSearchRequest = parse_params(params)?;
            let resp = handle_fs_search(state, req).await?;
            Ok(serde_json::to_value(resp)?)
        }
        "ai.fs_patch" => {
            let req: AiFsPatchRequest = parse_params(params)?;
            let resp = handle_fs_patch(state, req).await?;
            Ok(serde_json::to_value(resp)?)
        }
        "ai.fs_undo" => {
            let req: AiFsUndoRequest = parse_params(params)?;
            let resp = handle_fs_undo(state, req).await?;
            Ok(serde_json::to_value(resp)?)
        }
        "ai.repo_status" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(default)]
                path: Option<String>,
                #[serde(default)]
                workspace: Option<String>,
            }
            let p: Params = parse_params(params)?;
            let resp = handle_repo_status(
                state,
                &p.host,
                p.workspace.as_deref(),
                p.path.as_deref(),
            )
            .await?;
            Ok(serde_json::to_value(resp)?)
        }
        "host.workspace_set" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(flatten)]
                workspace: WorkspaceProfile,
            }
            let p: Params = parse_params(params)?;
            let host = resolve_host_fuzzy(state, &p.host).await?;
            let mut hosts = state.hosts.write().await;
            let updated = hosts.upsert_workspace(&host.id.to_string(), p.workspace)?;
            Ok(serde_json::to_value(updated)?)
        }
        "host.workspace_remove" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                name: String,
            }
            let p: Params = parse_params(params)?;
            let host = resolve_host_fuzzy(state, &p.host).await?;
            let mut hosts = state.hosts.write().await;
            let updated = hosts.remove_workspace(&host.id.to_string(), &p.name)?;
            Ok(serde_json::to_value(updated)?)
        }
        _ => Err(CoreError::InvalidInput(format!("unknown bridge method '{method}'"))),
    }
}

async fn handle_tunnel_open(
    state: &Arc<DaemonState>,
    req: AiTunnelOpenRequest,
) -> Result<portico_protocol::AiTunnelInfo, CoreError> {
    let host = resolve_host_fuzzy(state, &req.host).await?;
    let selection = state
        .ssh_pool
        .select_endpoint(&host, Some(Duration::from_millis(2500)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;
    let auth = {
        let vault = state.vault.read().await;
        resolve_host_auth(&host, &vault)?
    };
    state
        .tunnels
        .open_local_forward(
            Arc::clone(&state.ssh_pool),
            host,
            endpoint.endpoint_id,
            endpoint.address,
            endpoint.port,
            auth,
            req.remote_host,
            req.remote_port,
            req.local_port,
            req.ttl_secs,
            req.label,
        )
        .await
}

async fn handle_fs_search(
    state: &Arc<DaemonState>,
    req: AiFsSearchRequest,
) -> Result<AiFsSearchResponse, CoreError> {
    if req.pattern.trim().is_empty() {
        return Err(CoreError::InvalidInput("search pattern cannot be empty".into()));
    }
    let host = resolve_host_fuzzy(state, &req.host).await?;
    let ctx = resolve_workspace_and_path(
        &host,
        req.workspace.as_deref(),
        None,
        req.path.as_deref(),
    )?;
    let max_results = req.max_results.unwrap_or(40).clamp(1, 200);
    let cmd = if is_host_windows(state, &host).await {
        build_win_fs_search_command(
            &ctx.target_path,
            &req.pattern,
            req.glob.as_deref(),
            max_results,
        )
    } else {
        build_fs_search_command(
            &ctx.target_path,
            &req.pattern,
            req.glob.as_deref(),
            max_results,
        )
    };
    let (stdout, _stderr, _exit) = run_raw_ssh(state, &host, &cmd, Duration::from_secs(12)).await?;
    let (tool_used, hits, truncated) = parse_fs_search_output(&stdout, max_results);
    Ok(AiFsSearchResponse {
        host: host.name,
        root: ctx.target_path,
        tool_used,
        total_hits: hits.len(),
        truncated,
        hits,
    })
}

async fn handle_repo_status(
    state: &Arc<DaemonState>,
    host_query: &str,
    workspace: Option<&str>,
    path: Option<&str>,
) -> Result<AiRepoStatusResponse, CoreError> {
    let host = resolve_host_fuzzy(state, host_query).await?;
    let ctx = resolve_workspace_and_path(&host, workspace, None, path)?;
    let cmd = if is_host_windows(state, &host).await {
        build_win_repo_status_command(&ctx.target_path)
    } else {
        build_repo_status_command(&ctx.target_path)
    };
    let (stdout, stderr, exit) = run_raw_ssh(state, &host, &cmd, Duration::from_secs(10)).await?;
    if exit.unwrap_or(0) != 0 && stdout.trim().is_empty() {
        return Err(CoreError::Ssh(format!(
            "repo_status failed on '{}' ({}): {}",
            host.name,
            ctx.target_path,
            stderr.trim()
        )));
    }
    let (branch, dirty_files, diff_stat, tree) = parse_repo_status_output(&stdout);
    Ok(AiRepoStatusResponse {
        host: host.name,
        root: ctx.target_path,
        branch,
        dirty_files,
        diff_stat,
        tree,
    })
}

async fn handle_fs_patch(
    state: &Arc<DaemonState>,
    req: AiFsPatchRequest,
) -> Result<AiFsPatchResponse, CoreError> {
    let host = resolve_host_fuzzy(state, &req.host).await?;
    let ctx = resolve_workspace_and_path(
        &host,
        req.workspace.as_deref(),
        None,
        Some(&req.path),
    )?;
    let target_path = ctx.target_path;
    let backup_path = default_backup_path(&target_path);

    let is_win = is_host_windows(state, &host).await;

    // 1. Fetch current remote file & hash safely via base64.
    let fetch_cmd = if is_win {
        build_win_fs_fetch_b64_command(&target_path)
    } else {
        build_fs_fetch_b64_command(&target_path)
    };
    let (stdout, stderr, exit) =
        run_raw_ssh(state, &host, &fetch_cmd, Duration::from_secs(12)).await?;
    if exit.unwrap_or(0) != 0 {
        return Ok(AiFsPatchResponse {
            status: AiExecStatus::Error,
            host: host.name,
            path: target_path,
            backup_path: None,
            old_hash: None,
            new_hash: None,
            replacements: 0,
            diff_preview: Vec::new(),
            approval_id: req.approval_id,
            reason: Some(stderr.trim().to_string()),
            action_hint: Some("Verify file path and permissions before patching.".into()),
        });
    }

    let (old_hash, original) = decode_fetched_b64(&stdout)?;
    if let (Some(expected), Some(actual)) = (req.expected_hash.as_deref(), old_hash.as_deref()) {
        if !actual.starts_with(expected.trim()) && !expected.trim().starts_with(actual) {
            return Ok(AiFsPatchResponse {
                status: AiExecStatus::Error,
                host: host.name,
                path: target_path,
                backup_path: None,
                old_hash: Some(actual.to_string()),
                new_hash: None,
                replacements: 0,
                diff_preview: Vec::new(),
                approval_id: req.approval_id,
                reason: Some(format!(
                    "optimistic lock conflict: expected hash '{expected}' but remote file is '{actual}'"
                )),
                action_hint: Some(
                    "Remote file changed since last read; re-read via fs_read and re-submit patch."
                        .into(),
                ),
            });
        }
    }

    // 2. Apply exact search-replace locally and generate compact Unified Diff preview.
    let (updated, replacements, diff_preview) =
        match apply_text_patch(&original, &req.old_text, &req.new_text, req.replace_all) {
            Ok(v) => v,
            Err(err) => {
                return Ok(AiFsPatchResponse {
                    status: AiExecStatus::Error,
                    host: host.name,
                    path: target_path,
                    backup_path: None,
                    old_hash,
                    new_hash: None,
                    replacements: 0,
                    diff_preview: Vec::new(),
                    approval_id: req.approval_id,
                    reason: Some(err.to_string()),
                    action_hint: Some("Re-read the file via fs_read and adjust old_text.".into()),
                });
            }
        };

    // 3. Enforce L2 approval gate when Portico is in Strict mode; in GuardHighRisk / DelegateToAgent
    //    modes, routine L2 file patches are delegated to the user's host Agent (Codex/Claude).
    let approval_mode = *state.ai_approval_mode.read().await;
    if approval_mode.requires_portico_approval(RiskLevel::Controlled) {
        let edit_sig = local_content_hash(format!("{}\0{}", req.old_text, req.new_text).as_bytes());
        let short_sig = &edit_sig[..10.min(edit_sig.len())];
        let approval_key = format!(
            "fs_patch {} ({} replacement(s), hash={}, edit={})",
            target_path,
            replacements,
            old_hash.as_deref().unwrap_or("none"),
            short_sig
        );
        if let Some(approval_id) = req.approval_id {
            match state
                .approvals
                .verify_and_consume(approval_id, &host.name, &approval_key)
                .await?
            {
                ApprovalState::Approved => {}
                ApprovalState::HandedOver => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::HandedOver,
                        host: host.name,
                        path: target_path,
                        backup_path: None,
                        old_hash,
                        new_hash: None,
                        replacements,
                        diff_preview,
                        approval_id: Some(approval_id),
                        reason: Some("User took over this action in an interactive terminal.".into()),
                        action_hint: Some("Wait for the user to finish in their terminal, then verify read-only.".into()),
                    });
                }
                ApprovalState::Rejected => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::Rejected,
                        host: host.name,
                        path: target_path,
                        backup_path: None,
                        old_hash,
                        new_hash: None,
                        replacements,
                        diff_preview,
                        approval_id: Some(approval_id),
                        reason: Some("Patch was rejected by the user.".into()),
                        action_hint: Some("Do not retry rejected patches.".into()),
                    });
                }
                ApprovalState::Pending => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::PendingApproval,
                        host: host.name,
                        path: target_path,
                        backup_path: None,
                        old_hash,
                        new_hash: None,
                        replacements,
                        diff_preview,
                        approval_id: Some(approval_id),
                        reason: Some("Waiting for user approval on remote file patch.".into()),
                        action_hint: Some(format!(
                            "Ask user to approve via `portico approval approve {approval_id}`."
                        )),
                    });
                }
                ApprovalState::Expired => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::Error,
                        host: host.name,
                        path: target_path,
                        backup_path: None,
                        old_hash,
                        new_hash: None,
                        replacements,
                        diff_preview,
                        approval_id: Some(approval_id),
                        reason: Some("Approval expired.".into()),
                        action_hint: Some("Re-submit fs_patch to request a fresh approval.".into()),
                    });
                }
            }
        } else {
            let wait_secs = req.wait_approval_secs.unwrap_or(0).min(300);
            match state
                .approvals
                .create_and_wait(
                    host.name.clone(),
                    approval_key,
                    RiskLevel::Controlled,
                    format!("Patch remote file '{target_path}' ({replacements} replacement(s))"),
                    host.profile.cautions.clone(),
                    req.source.clone(),
                    Duration::from_secs(wait_secs),
                )
                .await
            {
                ApprovalWaitOutcome::Approved(_) => {}
                ApprovalWaitOutcome::HandedOver(rec) => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::HandedOver,
                        host: host.name,
                        path: target_path,
                        backup_path: None,
                        old_hash,
                        new_hash: None,
                        replacements,
                        diff_preview,
                        approval_id: Some(rec.id),
                        reason: Some("User took over this action in an interactive terminal.".into()),
                        action_hint: Some("Wait for the user to finish in their terminal, then verify read-only.".into()),
                    });
                }
                ApprovalWaitOutcome::Rejected(rec) => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::Rejected,
                        host: host.name,
                        path: target_path,
                        backup_path: None,
                        old_hash,
                        new_hash: None,
                        replacements,
                        diff_preview,
                        approval_id: Some(rec.id),
                        reason: Some("Patch was rejected by the user.".into()),
                        action_hint: Some("Do not retry rejected patches.".into()),
                    });
                }
                ApprovalWaitOutcome::TimedOut(rec) => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::PendingApproval,
                        host: host.name,
                        path: target_path,
                        backup_path: Some(backup_path),
                        old_hash,
                        new_hash: None,
                        replacements,
                        diff_preview,
                        approval_id: Some(rec.id),
                        reason: Some("L2 approval required to modify remote file.".into()),
                        action_hint: Some(format!(
                            "Approve in Portico popup or run `portico approval approve {}`, then re-run fs_patch with approval_id={}.",
                            rec.id, rec.id
                        )),
                    });
                }
            }
        }
    }

    // 4. Write atomically with `.portico.bak` backup.
    let write_cmd = if is_win {
        build_win_atomic_write_b64_command(&target_path, updated.as_bytes(), &backup_path)
    } else {
        build_atomic_write_b64_command(&target_path, updated.as_bytes(), &backup_path)
    };
    let (w_out, w_err, w_exit) =
        run_raw_ssh(state, &host, &write_cmd, Duration::from_secs(12)).await?;
    if w_exit.unwrap_or(0) != 0 {
        return Ok(AiFsPatchResponse {
            status: AiExecStatus::Error,
            host: host.name,
            path: target_path,
            backup_path: Some(backup_path),
            old_hash,
            new_hash: None,
            replacements,
            diff_preview,
            approval_id: req.approval_id,
            reason: Some(format!("atomic write failed: {}", w_err.trim())),
            action_hint: Some("Original file remains intact or backed up at backup_path.".into()),
        });
    }
    let (new_hash, _) = split_hash_prefix(&w_out);
    Ok(AiFsPatchResponse {
        status: AiExecStatus::Ok,
        host: host.name,
        path: target_path,
        backup_path: Some(backup_path),
        old_hash,
        new_hash,
        replacements,
        diff_preview,
        approval_id: req.approval_id,
        reason: None,
        action_hint: Some("Patch applied atomically; call fs_undo if rollback is needed.".into()),
    })
}

async fn handle_fs_undo(
    state: &Arc<DaemonState>,
    req: AiFsUndoRequest,
) -> Result<AiFsPatchResponse, CoreError> {
    let host = resolve_host_fuzzy(state, &req.host).await?;
    let ctx = resolve_workspace_and_path(
        &host,
        req.workspace.as_deref(),
        None,
        Some(&req.path),
    )?;
    let target_path = ctx.target_path;
    let backup_path = req
        .backup_path
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| default_backup_path(&target_path));

    let approval_mode = *state.ai_approval_mode.read().await;
    if approval_mode.requires_portico_approval(RiskLevel::Controlled) {
        let approval_key = format!("fs_undo {target_path} <- {backup_path}");
        if let Some(approval_id) = req.approval_id {
            match state
                .approvals
                .verify_and_consume(approval_id, &host.name, &approval_key)
                .await?
            {
                ApprovalState::Approved => {}
                ApprovalState::HandedOver => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::HandedOver,
                        host: host.name,
                        path: target_path,
                        backup_path: Some(backup_path),
                        old_hash: None,
                        new_hash: None,
                        replacements: 0,
                        diff_preview: Vec::new(),
                        approval_id: Some(approval_id),
                        reason: Some("User took over this undo in an interactive terminal.".into()),
                        action_hint: Some("Wait for the user to finish in their terminal, then verify read-only.".into()),
                    });
                }
                ApprovalState::Rejected => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::Rejected,
                        host: host.name,
                        path: target_path,
                        backup_path: Some(backup_path),
                        old_hash: None,
                        new_hash: None,
                        replacements: 0,
                        diff_preview: Vec::new(),
                        approval_id: Some(approval_id),
                        reason: Some("Undo was rejected by user.".into()),
                        action_hint: None,
                    });
                }
                ApprovalState::Pending => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::PendingApproval,
                        host: host.name,
                        path: target_path,
                        backup_path: Some(backup_path),
                        old_hash: None,
                        new_hash: None,
                        replacements: 0,
                        diff_preview: Vec::new(),
                        approval_id: Some(approval_id),
                        reason: Some("Waiting for user approval on fs_undo.".into()),
                        action_hint: Some(format!(
                            "Ask user to approve via `portico approval approve {approval_id}`."
                        )),
                    });
                }
                ApprovalState::Expired => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::Error,
                        host: host.name,
                        path: target_path,
                        backup_path: Some(backup_path),
                        old_hash: None,
                        new_hash: None,
                        replacements: 0,
                        diff_preview: Vec::new(),
                        approval_id: Some(approval_id),
                        reason: Some("Approval expired.".into()),
                        action_hint: None,
                    });
                }
            }
        } else {
            let wait_secs = req.wait_approval_secs.unwrap_or(0).min(300);
            match state
                .approvals
                .create_and_wait(
                    host.name.clone(),
                    approval_key,
                    RiskLevel::Controlled,
                    format!("Restore '{target_path}' from backup '{backup_path}'"),
                    host.profile.cautions.clone(),
                    req.source.clone(),
                    Duration::from_secs(wait_secs),
                )
                .await
            {
                ApprovalWaitOutcome::Approved(_) => {}
                ApprovalWaitOutcome::HandedOver(rec) => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::HandedOver,
                        host: host.name,
                        path: target_path,
                        backup_path: Some(backup_path),
                        old_hash: None,
                        new_hash: None,
                        replacements: 0,
                        diff_preview: Vec::new(),
                        approval_id: Some(rec.id),
                        reason: Some("User took over this undo in an interactive terminal.".into()),
                        action_hint: Some("Wait for the user to finish in their terminal, then verify read-only.".into()),
                    });
                }
                ApprovalWaitOutcome::Rejected(rec) => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::Rejected,
                        host: host.name,
                        path: target_path,
                        backup_path: Some(backup_path),
                        old_hash: None,
                        new_hash: None,
                        replacements: 0,
                        diff_preview: Vec::new(),
                        approval_id: Some(rec.id),
                        reason: Some("Undo was rejected by user.".into()),
                        action_hint: None,
                    });
                }
                ApprovalWaitOutcome::TimedOut(rec) => {
                    return Ok(AiFsPatchResponse {
                        status: AiExecStatus::PendingApproval,
                        host: host.name,
                        path: target_path,
                        backup_path: Some(backup_path),
                        old_hash: None,
                        new_hash: None,
                        replacements: 0,
                        diff_preview: Vec::new(),
                        approval_id: Some(rec.id),
                        reason: Some("L2 approval required to restore remote backup.".into()),
                        action_hint: Some(format!(
                            "Approve in Portico popup or run `portico approval approve {}` and re-run with approval_id.",
                            rec.id
                        )),
                    });
                }
            }
        }
    }

    let cmd = if is_host_windows(state, &host).await {
        build_win_fs_undo_command(&target_path, &backup_path)
    } else {
        build_fs_undo_command(&target_path, &backup_path)
    };
    let (stdout, stderr, exit) = run_raw_ssh(state, &host, &cmd, Duration::from_secs(10)).await?;
    if exit.unwrap_or(0) != 0 {
        return Ok(AiFsPatchResponse {
            status: AiExecStatus::Error,
            host: host.name,
            path: target_path,
            backup_path: Some(backup_path),
            old_hash: None,
            new_hash: None,
            replacements: 0,
            diff_preview: Vec::new(),
            approval_id: req.approval_id,
            reason: Some(stderr.trim().to_string()),
            action_hint: None,
        });
    }
    let (new_hash, _) = split_hash_prefix(&stdout);
    Ok(AiFsPatchResponse {
        status: AiExecStatus::Ok,
        host: host.name,
        path: target_path,
        backup_path: Some(backup_path),
        old_hash: None,
        new_hash,
        replacements: 1,
        diff_preview: Vec::new(),
        approval_id: req.approval_id,
        reason: None,
        action_hint: Some("Restored file from backup.".into()),
    })
}

fn parse_params<T: for<'de> Deserialize<'de>>(params: Value) -> Result<T, CoreError> {
    serde_json::from_value(params)
        .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}
