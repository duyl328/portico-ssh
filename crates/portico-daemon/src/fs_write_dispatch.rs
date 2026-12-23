use std::sync::Arc;
use std::time::Duration;

use portico_core::CoreError;
use portico_core::ai::PolicyActionKind;
use portico_core::ai::remote_dev::{
    build_atomic_write_stdin_command, default_backup_path, local_content_hash, parse_write_hashes,
    resolve_workspace_and_path,
};
use portico_core::ai::remote_dev_win::build_win_atomic_write_stdin_command;
use portico_protocol::{AiExecStatus, AiFsPatchResponse, AiFsWriteRequest, PolicyEffect, RiskLevel};

use crate::ai_dispatch::{is_host_windows, resolve_host_fuzzy, run_raw_ssh_with_stdin};
use crate::state::policy_gate::{GateOutcome, GateRequest};
use crate::state::DaemonState;

const MAX_FS_WRITE_BYTES: usize = 1_048_576; // 1 MiB

/// Creates a new remote file or atomically overwrites an existing one (with `.portico.bak` backup,
/// optimistic lock support, parent directory creation, and 4D PolicyGate enforcement).
pub(crate) async fn handle_fs_write(
    state: &Arc<DaemonState>,
    req: AiFsWriteRequest,
) -> Result<AiFsPatchResponse, CoreError> {
    if req.content.len() > MAX_FS_WRITE_BYTES {
        return Err(CoreError::InvalidInput(format!(
            "content exceeds 1 MiB fs_write limit ({} bytes); use portico_cp or portico_sync for larger files",
            req.content.len()
        )));
    }

    let host = resolve_host_fuzzy(state, &req.host).await?;
    let ctx = resolve_workspace_and_path(&host, req.workspace.as_deref(), None, Some(&req.path))?;
    let target_path = ctx.target_path;
    let backup_path = default_backup_path(&target_path);
    let target_paths = vec![target_path.clone()];
    let write_cmd_label = format!("fs_write {target_path}");

    // 1. Enforce unified 4D PolicyGate (ReadOnly, /etc, ~/.ssh, deny_paths, allowed_write_paths, JIT/Countdown).
    let content_sig = local_content_hash(req.content.as_bytes());
    let short_sig = &content_sig[..10.min(content_sig.len())];
    let approval_key = format!(
        "fs_write {} ({} bytes, overwrite={}, sig={})",
        target_path,
        req.content.len(),
        req.overwrite,
        short_sig
    );
    let resolved_approval_id = match state
        .policy_gate
        .evaluate_and_gate(
            state,
            GateRequest {
                host: &host,
                action: PolicyActionKind::FsPatch,
                command: &write_cmd_label,
                approval_key: Some(&approval_key),
                base_risk: RiskLevel::Controlled,
                target_paths: &target_paths,
                cwd: None,
                reason_override: Some(format!(
                    "Write remote file '{target_path}' ({} bytes, overwrite={})",
                    req.content.len(),
                    req.overwrite
                )),
                approval_id: req.approval_id,
                source: req.source.clone(),
                task: req.task.clone(),
                wait_approval_secs: req.wait_approval_secs,
            },
        )
        .await?
    {
        GateOutcome::Allowed(ok) => ok.approval_id,
        GateOutcome::Denied { decision } => {
            return Ok(AiFsPatchResponse {
                status: AiExecStatus::Rejected,
                host: host.name,
                path: target_path,
                backup_path: None,
                old_hash: None,
                new_hash: None,
                replacements: 0,
                diff_preview: Vec::new(),
                approval_id: None,
                reason: Some(format!(
                    "Policy denied ({}): {}",
                    decision.matched_rule.as_deref().unwrap_or("policy"),
                    decision.reason
                )),
                action_hint: Some("Write blocked by Portico security policy; do not retry.".into()),
            });
        }
        GateOutcome::HandedOver { record, .. } | GateOutcome::HandoverCompleted { record, .. } => {
            return Ok(AiFsPatchResponse {
                status: AiExecStatus::HandedOver,
                host: host.name,
                path: target_path,
                backup_path: None,
                old_hash: None,
                new_hash: None,
                replacements: 0,
                diff_preview: Vec::new(),
                approval_id: Some(record.id),
                reason: Some("User took over this write in an interactive terminal.".into()),
                action_hint: Some("Wait for the user to finish in their terminal, then verify read-only.".into()),
            });
        }
        GateOutcome::Rejected { record, .. } => {
            return Ok(AiFsPatchResponse {
                status: AiExecStatus::Rejected,
                host: host.name,
                path: target_path,
                backup_path: None,
                old_hash: None,
                new_hash: None,
                replacements: 0,
                diff_preview: Vec::new(),
                approval_id: Some(record.id),
                reason: Some("Write was rejected by the user.".into()),
                action_hint: Some("Do not retry rejected writes.".into()),
            });
        }
        GateOutcome::PendingApproval { record, decision } => {
            let hint = if let Some(secs) = decision.countdown_secs {
                format!(
                    "L2 countdown auto-approve active ({secs}s). Reject/handover in Portico or wait/approve via `portico approval approve {}`.",
                    record.id
                )
            } else if decision.effect == PolicyEffect::HandoverOnly {
                format!(
                    "Operation requires interactive terminal handover: `portico approval handover {}`.",
                    record.id
                )
            } else {
                format!(
                    "Approve in Portico popup or run `portico approval approve {}`, then re-run fs_write with approval_id={}.",
                    record.id, record.id
                )
            };
            return Ok(AiFsPatchResponse {
                status: AiExecStatus::PendingApproval,
                host: host.name,
                path: target_path,
                backup_path: Some(backup_path),
                old_hash: None,
                new_hash: None,
                replacements: 0,
                diff_preview: Vec::new(),
                approval_id: Some(record.id),
                reason: Some(decision.reason),
                action_hint: Some(hint),
            });
        }
        GateOutcome::Expired { approval_id, .. } => {
            return Ok(AiFsPatchResponse {
                status: AiExecStatus::Error,
                host: host.name,
                path: target_path,
                backup_path: None,
                old_hash: None,
                new_hash: None,
                replacements: 0,
                diff_preview: Vec::new(),
                approval_id: Some(approval_id),
                reason: Some("Approval expired.".into()),
                action_hint: Some("Re-submit fs_write to request a fresh approval.".into()),
            });
        }
    };

    // 2. Deliver file content via SSH stdin (pure ASCII Base64) and write atomically.
    let is_win = is_host_windows(state, &host).await;
    let payload = if is_win {
        build_win_atomic_write_stdin_command(
            &target_path,
            req.content.as_bytes(),
            &backup_path,
            req.overwrite,
            req.create_parents,
            req.expected_hash.as_deref(),
        )
    } else {
        build_atomic_write_stdin_command(
            &target_path,
            req.content.as_bytes(),
            &backup_path,
            req.overwrite,
            req.create_parents,
            req.expected_hash.as_deref(),
        )
    };
    let (w_out, w_err, w_exit) = run_raw_ssh_with_stdin(
        state,
        &host,
        &payload.command,
        payload.stdin.as_deref(),
        Duration::from_secs(15),
    )
    .await?;

    let (old_hash, new_hash) = parse_write_hashes(&w_out);
    if w_exit.unwrap_or(0) != 0 {
        let err_msg = w_err.trim().to_string();
        let hint = match w_exit {
            Some(3) => "File already exists; set overwrite=true or use portico_fs_patch for targeted edits.",
            Some(4) => "Remote file changed since last read; re-read via portico_fs_read and update expected_hash.",
            Some(5) => "Parent directory does not exist; set create_parents=true or create it first.",
            _ => "Verify target path and permissions before retrying.",
        };
        return Ok(AiFsPatchResponse {
            status: AiExecStatus::Error,
            host: host.name,
            path: target_path,
            backup_path: old_hash.as_ref().map(|_| backup_path),
            old_hash,
            new_hash: None,
            replacements: 0,
            diff_preview: Vec::new(),
            approval_id: resolved_approval_id,
            reason: Some(if err_msg.is_empty() {
                format!("fs_write failed with exit code {:?}", w_exit)
            } else {
                err_msg
            }),
            action_hint: Some(hint.into()),
        });
    }

    let existed = old_hash.is_some();
    let line_count = req.content.lines().count();
    Ok(AiFsPatchResponse {
        status: AiExecStatus::Ok,
        host: host.name,
        path: target_path,
        backup_path: if existed { Some(backup_path) } else { None },
        old_hash,
        new_hash,
        replacements: 1,
        diff_preview: vec![format!(
            "wrote {} bytes ({} lines){}",
            req.content.len(),
            line_count,
            if existed { " [overwritten with backup]" } else { " [created]" }
        )],
        approval_id: resolved_approval_id,
        reason: None,
        action_hint: Some(if existed {
            "File overwritten atomically; call portico_fs_undo if rollback is needed.".into()
        } else {
            "New file created atomically.".into()
        }),
    })
}
