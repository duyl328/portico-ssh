use std::sync::Arc;

use chrono::{DateTime, Utc};
use portico_core::ai::{build_handover_remote_command, build_tracked_handover_remote_command};
use portico_core::ai::sudo_exec::{command_requires_sudo, prepare_sudo_command};
use portico_core::ssh::terminal::{launch_external_terminal, launch_external_terminal_for_handover};
use portico_core::vault::{HostSudoVault, is_sudo_secret_name};
use portico_core::{CoreError, SecretPayload};
use portico_protocol::{
    ApprovalHandoverResult, ApprovalRecord, ApprovalState, HostSecurityPolicy, HostTier, JitGrant,
    PolicyEffect, PolicyScope, RiskLevel, TerminalApp,
};
use serde::Deserialize;
use serde_json::{Value, json};
use uuid::Uuid;

use crate::ai_dispatch::resolve_host_fuzzy;
use crate::dispatch::build_connect_plan;
use crate::state::DaemonState;

/// Handles policy control plane RPCs:
/// - `approval.list`, `approval.get`, `approval.decide`, `approval.decide_batch`, `approval.handover`, `approval.handover_complete`
/// - `approval.decide_with_jit`, `approval.approve_sudo_touchid`, `approval.approve_sudo_password`
/// - `approval.watcher_heartbeat`, `approval.watcher_unregister`, `approval.watcher_status`
/// - `jit.list`, `jit.grant`, `jit.revoke`, `jit.revoke_all`
/// - `host.security_policy.set`
/// - `host.sudo_credential.set`, `host.sudo_credential.status`, `host.sudo_credential.delete`
pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        // --- Watcher Heartbeats (for L2 CountdownAuto safety floor) ---
        "approval.watcher_heartbeat" => {
            #[derive(Deserialize)]
            struct Params {
                watcher_id: String,
                #[serde(default)]
                kind: Option<String>,
                #[serde(default)]
                pid: Option<u32>,
                #[serde(default)]
                ttl_secs: Option<u64>,
            }
            let p: Params = parse_params(params)?;
            let (entry, active_watchers) = state
                .policy_gate
                .watcher_heartbeat(p.watcher_id, p.kind, p.pid, p.ttl_secs)
                .await?;
            Ok(json!({
                "ok": true,
                "watcher_id": entry.watcher_id,
                "active_watchers": active_watchers,
                "expires_at": entry.expires_at,
            }))
        }
        "approval.watcher_unregister" => {
            #[derive(Deserialize)]
            struct Params {
                watcher_id: String,
            }
            let p: Params = parse_params(params)?;
            let (removed, active_watchers) = state
                .policy_gate
                .watcher_unregister(&p.watcher_id)
                .await;
            Ok(json!({
                "ok": true,
                "removed": removed,
                "active_watchers": active_watchers,
            }))
        }
        "approval.watcher_status" => {
            let watchers = state.policy_gate.list_watchers().await;
            Ok(json!({
                "active_watchers": watchers.len(),
                "watchers": watchers,
            }))
        }

        // --- Approval Queue & Decisions ---
        "approval.list" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default = "default_true")]
                only_pending: bool,
            }
            let p: Params = parse_params_or_default(params)?;
            let raw = state.approvals.list(p.only_pending).await;
            let list = state.policy_gate.enrich_records(raw).await;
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
            let enriched = state.policy_gate.enrich_record(rec).await;
            Ok(serde_json::to_value(enriched)?)
        }
        "approval.decide" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
                approve: bool,
            }
            let p: Params = parse_params(params)?;
            if p.approve {
                if let Some(meta) = state.policy_gate.approval_meta(p.id).await {
                    if meta.effect == PolicyEffect::HandoverOnly {
                        return Err(CoreError::InvalidInput(
                            "approval is handover_only; use approval.handover or reject".into(),
                        ));
                    }
                }
            }
            state.policy_gate.cancel_countdown(p.id).await;
            let rec = state.approvals.decide(p.id, p.approve).await?;
            state.policy_gate.notify_decision();
            state
                .telemetry
                .record_approval_outcome(if p.approve { "approved" } else { "rejected" });
            let enriched = state.policy_gate.enrich_record(rec).await;
            Ok(serde_json::to_value(enriched)?)
        }
        "approval.decide_batch" => {
            #[derive(Deserialize)]
            struct Params {
                ids: Vec<Uuid>,
                approve: bool,
            }
            let p: Params = parse_params(params)?;
            let mut approved_ids: Vec<Uuid> = Vec::new();
            let mut rejected_ids: Vec<Uuid> = Vec::new();
            let mut skipped: Vec<Value> = Vec::new();

            for id in p.ids {
                let Some(pending) = state.approvals.get(id).await else {
                    skipped.push(json!({ "id": id, "reason": "not_found" }));
                    continue;
                };
                if pending.state != ApprovalState::Pending {
                    skipped.push(json!({ "id": id, "reason": "not_pending" }));
                    continue;
                }
                if p.approve {
                    let meta = state.policy_gate.approval_meta(id).await;
                    if let Some(reason) = batch_approve_ineligible_reason(&pending, meta.as_ref()) {
                        skipped.push(json!({ "id": id, "reason": reason }));
                        continue;
                    }
                }
                state.policy_gate.cancel_countdown(id).await;
                match state.approvals.decide(id, p.approve).await {
                    Ok(_) => {
                        if p.approve {
                            approved_ids.push(id);
                            state.telemetry.record_approval_outcome("approved");
                        } else {
                            rejected_ids.push(id);
                            state.telemetry.record_approval_outcome("rejected");
                        }
                    }
                    Err(err) => {
                        skipped.push(json!({ "id": id, "reason": err.to_string() }));
                    }
                }
            }

            if !approved_ids.is_empty() || !rejected_ids.is_empty() {
                state.policy_gate.notify_decision();
            }

            Ok(json!({
                "approved_ids": approved_ids,
                "rejected_ids": rejected_ids,
                "skipped": skipped,
            }))
        }
        "approval.decide_with_jit" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
                #[serde(default = "default_true")]
                approve: bool,
                #[serde(default)]
                ttl_secs: Option<i64>,
                #[serde(default)]
                scope: Option<PolicyScope>,
                #[serde(default)]
                allowed_paths: Vec<String>,
                #[serde(default)]
                command_prefixes: Vec<String>,
                #[serde(default)]
                max_writes_per_min: Option<u32>,
                #[serde(default)]
                reason: Option<String>,
            }
            let p: Params = parse_params(params)?;
            if !p.approve {
                state.policy_gate.cancel_countdown(p.id).await;
                let rec = state.approvals.decide(p.id, false).await?;
                state.policy_gate.notify_decision();
                state.telemetry.record_approval_outcome("rejected");
                let enriched = state.policy_gate.enrich_record(rec).await;
                return Ok(json!({ "approval": enriched, "jit_grant": Value::Null }));
            }

            let pending = state
                .approvals
                .get(p.id)
                .await
                .ok_or_else(|| CoreError::NotFound(format!("approval '{}'", p.id)))?;
            if pending.state != ApprovalState::Pending {
                return Err(CoreError::InvalidInput(format!(
                    "approval '{}' is already {:?}",
                    p.id, pending.state
                )));
            }
            if pending.risk >= RiskLevel::HighRisk || command_requires_sudo(&pending.command) {
                return Err(CoreError::InvalidInput(
                    "JIT exemption is forbidden for L3 HighRisk or sudo operations".into(),
                ));
            }
            if let Some(meta) = state.policy_gate.approval_meta(p.id).await {
                if matches!(meta.effect, PolicyEffect::HandoverOnly | PolicyEffect::Deny)
                    || meta.host_tier == HostTier::ReadOnly
                {
                    return Err(CoreError::InvalidInput(format!(
                        "JIT exemption is not permitted for effect '{}' on tier '{}'",
                        meta.effect.as_str(),
                        meta.host_tier.as_str()
                    )));
                }
            }

            state.policy_gate.cancel_countdown(p.id).await;
            let scope = p.scope.unwrap_or_else(|| PolicyScope::Host {
                host: pending.host_name.clone(),
            });
            let grant = state
                .policy_gate
                .grant_jit(
                    scope,
                    Some(p.ttl_secs.unwrap_or(JitGrant::DEFAULT_TTL_SECS)),
                    p.allowed_paths,
                    p.command_prefixes,
                    pending.source.clone(),
                    p.reason
                        .or_else(|| Some(format!("JIT granted with approval {}", p.id))),
                    p.max_writes_per_min,
                    None,
                )
                .await;
            let rec = state.approvals.decide(p.id, true).await?;
            state.telemetry.record_approval_outcome("approved");

            // Drain any other currently queued eligible L2 approvals on the same host so the
            // user never has to click through remaining 2/5..5/5 items after granting 15m JIT.
            let mut auto_approved_ids: Vec<Uuid> = Vec::new();
            let remaining_pending = state.approvals.list(true).await;
            for other in remaining_pending {
                if other.id == p.id {
                    continue;
                }
                if !other.host_name.eq_ignore_ascii_case(&pending.host_name) {
                    continue;
                }
                let other_meta = state.policy_gate.approval_meta(other.id).await;
                if batch_approve_ineligible_reason(&other, other_meta.as_ref()).is_some() {
                    continue;
                }
                state.policy_gate.cancel_countdown(other.id).await;
                if state.approvals.decide(other.id, true).await.is_ok() {
                    auto_approved_ids.push(other.id);
                    state.telemetry.record_approval_outcome("approved");
                }
            }

            state.policy_gate.notify_decision();
            let enriched = state.policy_gate.enrich_record(rec).await;
            Ok(json!({
                "approval": enriched,
                "jit_grant": grant,
                "auto_approved_ids": auto_approved_ids,
            }))
        }
        "approval.approve_sudo_touchid" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
                touch_id_verified: bool,
            }
            let p: Params = parse_params(params)?;
            if !p.touch_id_verified {
                return Err(CoreError::InvalidInput(
                    "touch_id_verified must be true to approve controlled sudo execution".into(),
                ));
            }
            let pending = state
                .approvals
                .get(p.id)
                .await
                .ok_or_else(|| CoreError::NotFound(format!("approval '{}'", p.id)))?;
            if pending.state != ApprovalState::Pending {
                return Err(CoreError::InvalidInput(format!(
                    "approval '{}' is already {:?}",
                    p.id, pending.state
                )));
            }
            if !command_requires_sudo(&pending.command) {
                return Err(CoreError::InvalidInput(
                    "approval command does not invoke sudo".into(),
                ));
            }
            prepare_sudo_command(&pending.command)?;

            let host = resolve_host_fuzzy(state, &pending.host_name).await?;
            if host.tier == HostTier::ReadOnly {
                return Err(CoreError::InvalidInput(format!(
                    "host '{}' is read_only; sudo execution is denied",
                    host.name
                )));
            }
            if !host.security_policy.touch_id_sudo_enabled {
                return Err(CoreError::InvalidInput(format!(
                    "touch_id_sudo_enabled is disabled for host '{}'",
                    host.name
                )));
            }
            {
                let vault = state.vault.read().await;
                if !HostSudoVault::has_for_host_id(&vault, host.id)? {
                    return Err(CoreError::NotFound(format!(
                        "no stored sudo password in vault for host '{}'",
                        host.name
                    )));
                }
            }

            state.policy_gate.mark_touch_id_verified(p.id).await;
            let rec = state.approvals.decide(p.id, true).await?;
            state.policy_gate.notify_decision();
            state.telemetry.record_approval_outcome("approved");
            let enriched = state.policy_gate.enrich_record(rec).await;
            Ok(json!({
                "approval": enriched,
                "touch_id_verified": true,
            }))
        }
        "approval.approve_sudo_password" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
                password: String,
                #[serde(default)]
                save_for_touch_id: bool,
            }
            let p: Params = parse_params(params)?;
            if p.password.is_empty() {
                return Err(CoreError::InvalidInput(
                    "sudo password must not be empty".into(),
                ));
            }
            let pending = state
                .approvals
                .get(p.id)
                .await
                .ok_or_else(|| CoreError::NotFound(format!("approval '{}'", p.id)))?;
            if pending.state != ApprovalState::Pending {
                return Err(CoreError::InvalidInput(format!(
                    "approval '{}' is already {:?}",
                    p.id, pending.state
                )));
            }
            if !command_requires_sudo(&pending.command) {
                return Err(CoreError::InvalidInput(
                    "approval command does not invoke sudo".into(),
                ));
            }
            prepare_sudo_command(&pending.command)?;

            let host = resolve_host_fuzzy(state, &pending.host_name).await?;
            if host.tier == HostTier::ReadOnly {
                return Err(CoreError::InvalidInput(format!(
                    "host '{}' is read_only; sudo execution is denied",
                    host.name
                )));
            }

            let mut saved_for_touch_id = false;
            let mut touch_id_enabled = host.security_policy.touch_id_sudo_enabled;
            if p.save_for_touch_id {
                let prev_policy = host.security_policy.clone();
                let mut next_policy = prev_policy.clone();
                next_policy.touch_id_sudo_enabled = true;
                let updated_host = {
                    let mut hosts = state.hosts.write().await;
                    hosts.set_security_policy(&host.id.to_string(), next_policy)?
                };
                let store_res = {
                    let mut vault = state.vault.write().await;
                    HostSudoVault::put_for_host(&mut vault, &updated_host, &p.password)
                };
                if let Err(err) = store_res {
                    let mut hosts = state.hosts.write().await;
                    let _ = hosts.set_security_policy(&host.id.to_string(), prev_policy);
                    return Err(err);
                }
                saved_for_touch_id = true;
                touch_id_enabled = true;
            }

            state
                .policy_gate
                .attach_ephemeral_sudo_password(p.id, p.password)
                .await;
            let rec = state.approvals.decide(p.id, true).await?;
            state.policy_gate.notify_decision();
            state.telemetry.record_approval_outcome("approved");
            let enriched = state.policy_gate.enrich_record(rec).await;
            Ok(json!({
                "approval": enriched,
                "saved_for_touch_id": saved_for_touch_id,
                "touch_id_sudo_enabled": touch_id_enabled,
            }))
        }
        "approval.handover" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default)]
                id: Option<Uuid>,
                #[serde(default)]
                terminal: TerminalApp,
                /// When true (default on Unix), holds the waiting MCP/RPC call open until the
                /// handed-over terminal reports completion via `approval.handover_complete`.
                #[serde(default)]
                wait_completion: Option<bool>,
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
            state.policy_gate.cancel_countdown(rec.id).await;
            let meta = state.policy_gate.approval_meta(rec.id).await;
            let cwd = meta.as_ref().and_then(|m| m.cwd.as_deref());
            let track_completion = p.wait_completion.unwrap_or(cfg!(unix));

            let remote_cmd = if track_completion {
                build_tracked_handover_remote_command(&rec.command, cwd)
            } else {
                build_handover_remote_command(&rec.command)
            };
            let plan = build_connect_plan(
                state,
                &rec.host_name,
                None,
                Some(&remote_cmd),
            )
            .await?;

            if track_completion {
                state
                    .policy_gate
                    .begin_handover_tracking(rec.id, None)
                    .await;
            }

            let launch_res = if track_completion {
                launch_external_terminal_for_handover(
                    &plan,
                    p.terminal,
                    &state.portico_bin,
                    &state.paths.data_dir().to_string_lossy(),
                    &state.paths.ipc_endpoint(),
                    &rec.id.to_string(),
                )
            } else {
                launch_external_terminal(
                    &plan,
                    p.terminal,
                    &state.portico_bin,
                    &state.paths.data_dir().to_string_lossy(),
                    &state.paths.ipc_endpoint(),
                )
            };
            let terminal_used = match launch_res {
                Ok(t) => t,
                Err(err) => {
                    if track_completion {
                        state.policy_gate.clear_handover_tracking(rec.id).await;
                    }
                    return Err(err);
                }
            };

            let final_rec = if rec.state == ApprovalState::Pending {
                let updated = state.approvals.handover(rec.id).await?;
                state.policy_gate.notify_decision();
                updated
            } else {
                rec
            };
            state.telemetry.record_approval_outcome("handover");
            let enriched = state.policy_gate.enrich_record(final_rec).await;

            let res = ApprovalHandoverResult {
                approval: enriched,
                launched: true,
                terminal_used,
                host_name: plan.host_name,
                endpoint_label: plan.endpoint.label,
                endpoint_address: plan.endpoint.address,
            };
            Ok(serde_json::to_value(res)?)
        }
        "approval.handover_complete" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
                #[serde(default)]
                exit_code: Option<i32>,
                #[serde(default)]
                cancelled: bool,
            }
            let p: Params = parse_params(params)?;
            let updated = state
                .policy_gate
                .complete_handover(p.id, p.exit_code, p.cancelled)
                .await;
            Ok(json!({
                "id": p.id,
                "updated": updated,
                "exit_code": p.exit_code,
                "cancelled": p.cancelled
            }))
        }

        // --- JIT Grant Management ---
        "jit.list" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default)]
                include_inactive: bool,
            }
            let p: Params = parse_params_or_default(params)?;
            let grants = state
                .policy_gate
                .list_jit_grants(p.include_inactive)
                .await;
            Ok(serde_json::to_value(grants)?)
        }
        "jit.grant" => {
            #[derive(Deserialize)]
            struct Params {
                #[serde(default)]
                scope: PolicyScope,
                #[serde(default)]
                ttl_secs: Option<i64>,
                #[serde(default)]
                allowed_paths: Vec<String>,
                #[serde(default)]
                command_prefixes: Vec<String>,
                #[serde(default)]
                source: Option<String>,
                #[serde(default)]
                reason: Option<String>,
                #[serde(default)]
                max_writes_per_min: Option<u32>,
                #[serde(default)]
                session_id: Option<String>,
            }
            let p: Params = parse_params(params)?;
            let grant = state
                .policy_gate
                .grant_jit(
                    p.scope,
                    p.ttl_secs,
                    p.allowed_paths,
                    p.command_prefixes,
                    p.source,
                    p.reason,
                    p.max_writes_per_min,
                    p.session_id,
                )
                .await;
            Ok(serde_json::to_value(grant)?)
        }
        "jit.revoke" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
            }
            let p: Params = parse_params(params)?;
            let revoked = state.policy_gate.revoke_jit(p.id).await;
            Ok(json!({ "id": p.id, "revoked": revoked }))
        }
        "jit.revoke_all" => {
            let revoked_count = state.policy_gate.revoke_all_jit().await;
            Ok(json!({ "revoked_count": revoked_count }))
        }

        // --- Host Security Policy & Per-Host Sudo Vault ---
        "host.security_policy.set" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(default)]
                tier: Option<HostTier>,
                #[serde(default)]
                security_policy: Option<HostSecurityPolicy>,
                #[serde(default)]
                allowed_write_paths: Option<Vec<String>>,
                #[serde(default)]
                deny_paths: Option<Vec<String>>,
                #[serde(default)]
                touch_id_sudo_enabled: Option<bool>,
                #[serde(default, deserialize_with = "deserialize_double_option")]
                countdown_secs: Option<Option<u64>>,
            }
            let p: Params = parse_params(params)?;
            let current = resolve_host_fuzzy(state, &p.host).await?;
            let mut next_policy = p
                .security_policy
                .unwrap_or_else(|| current.security_policy.clone());
            if let Some(paths) = p.allowed_write_paths {
                next_policy.allowed_write_paths = paths;
            }
            if let Some(paths) = p.deny_paths {
                next_policy.deny_paths = paths;
            }
            if let Some(enabled) = p.touch_id_sudo_enabled {
                next_policy.touch_id_sudo_enabled = enabled;
            }
            if let Some(cd) = p.countdown_secs {
                next_policy.countdown_secs = cd;
            }

            let mut hosts = state.hosts.write().await;
            if let Some(tier) = p.tier {
                hosts.set_tier(&current.id.to_string(), tier)?;
            }
            let updated = hosts.set_security_policy(&current.id.to_string(), next_policy)?;
            Ok(serde_json::to_value(updated)?)
        }
        "host.sudo_credential.set" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                password: String,
            }
            let p: Params = parse_params(params)?;
            let host = resolve_host_fuzzy(state, &p.host).await?;
            let mut vault = state.vault.write().await;
            let _meta = HostSudoVault::put_for_host(&mut vault, &host, &p.password)?;
            Ok(json!({
                "ok": true,
                "host_id": host.id,
                "host_name": host.name,
                "touch_id_sudo_enabled": host.security_policy.touch_id_sudo_enabled,
                "has_stored_password": true,
            }))
        }
        "host.sudo_credential.status" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
            }
            let p: Params = parse_params(params)?;
            let host = resolve_host_fuzzy(state, &p.host).await?;
            let vault = state.vault.read().await;
            let status = HostSudoVault::status_for_host(&vault, &host)?;
            Ok(json!({
                "host_id": status.host_id,
                "host_name": host.name,
                "touch_id_sudo_enabled": status.touch_id_sudo_enabled,
                "has_stored_password": status.has_stored_password,
            }))
        }
        "host.sudo_credential.delete" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
            }
            let p: Params = parse_params(params)?;
            let host = resolve_host_fuzzy(state, &p.host).await?;
            let mut vault = state.vault.write().await;
            let deleted = HostSudoVault::delete_for_host_id(&mut vault, host.id)?;
            Ok(json!({
                "ok": true,
                "host_id": host.id,
                "deleted": deleted,
            }))
        }

        _ => Err(CoreError::InvalidInput(format!("unknown policy method '{method}'"))),
    }
}

/// Guards generic `vault.list` / `vault.put_secret` / `vault.reveal_secret` / `vault.delete_secret`
/// so internal `__portico_sudo_host__:` credentials can NEVER be listed, overwritten, or revealed
/// via general vault RPCs or AI tool calls.
pub async fn dispatch_guarded_vault_secret(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        "vault.list" => {
            let vault = state.vault.read().await;
            let secrets: Vec<_> = vault
                .list_meta()?
                .into_iter()
                .filter(|m| !is_sudo_secret_name(&m.name))
                .collect();
            Ok(serde_json::to_value(secrets)?)
        }
        "vault.put_secret" => {
            #[derive(Deserialize)]
            struct Params {
                name: String,
                payload: SecretPayload,
                #[serde(default)]
                expires_at: Option<DateTime<Utc>>,
            }
            let p: Params = parse_params(params)?;
            if is_sudo_secret_name(&p.name) {
                return Err(CoreError::InvalidInput(
                    "reserved sudo credential namespace; use host.sudo_credential.set".into(),
                ));
            }
            let mut vault = state.vault.write().await;
            let meta = vault.put_secret(p.name, p.payload, p.expires_at)?;
            Ok(serde_json::to_value(meta)?)
        }
        "vault.reveal_secret" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
            }
            let p: Params = parse_params(params)?;
            if is_sudo_secret_name(p.query.trim()) {
                return Err(CoreError::InvalidInput(
                    "sudo credentials cannot be revealed via vault.reveal_secret".into(),
                ));
            }
            let vault = state.vault.read().await;
            let (meta, payload) = vault.get_secret(&p.query)?;
            if is_sudo_secret_name(&meta.name) {
                return Err(CoreError::InvalidInput(
                    "sudo credentials cannot be revealed via vault.reveal_secret".into(),
                ));
            }
            Ok(json!({ "meta": meta, "payload": payload }))
        }
        "vault.delete_secret" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
            }
            let p: Params = parse_params(params)?;
            if is_sudo_secret_name(p.query.trim()) {
                return Err(CoreError::InvalidInput(
                    "use host.sudo_credential.delete to remove managed sudo credentials".into(),
                ));
            }
            let mut vault = state.vault.write().await;
            if let Ok((meta, _)) = vault.get_secret(&p.query) {
                if is_sudo_secret_name(&meta.name) {
                    return Err(CoreError::InvalidInput(
                        "use host.sudo_credential.delete to remove managed sudo credentials".into(),
                    ));
                }
            }
            let removed = vault.delete_secret(&p.query)?;
            Ok(serde_json::to_value(removed)?)
        }
        _ => Err(CoreError::InvalidInput(format!("unknown vault method '{method}'"))),
    }
}

/// Best-effort purge of any managed sudo password when a host is deleted.
pub async fn cleanup_host_sudo_credential(state: &Arc<DaemonState>, host_id: portico_protocol::HostId) {
    let mut vault = state.vault.write().await;
    if vault.is_unlocked() {
        let _ = HostSudoVault::delete_for_host_id(&mut vault, host_id);
    }
}

#[allow(dead_code)]
fn _assert_approval_record_type(_: &ApprovalRecord) {}

/// Enforces hard safety redlines for batch/JIT auto-approval: only L2 Controlled non-sudo
/// operations on non-ReadOnly hosts without HandoverOnly/Deny overrides may be bulk-approved.
fn batch_approve_ineligible_reason(
    rec: &ApprovalRecord,
    meta: Option<&crate::state::policy_gate::ApprovalMetaSnapshot>,
) -> Option<&'static str> {
    if rec.risk >= RiskLevel::HighRisk {
        return Some("high_risk_requires_individual_confirmation");
    }
    if command_requires_sudo(&rec.command) {
        return Some("sudo_requires_individual_confirmation");
    }
    if let Some(m) = meta {
        if m.host_tier == HostTier::ReadOnly {
            return Some("readonly_host_forbidden");
        }
        if matches!(m.effect, PolicyEffect::HandoverOnly | PolicyEffect::Deny) {
            return Some("effect_forbids_batch_approve");
        }
    }
    None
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

const fn default_true() -> bool {
    true
}

fn deserialize_double_option<'de, T, D>(deserializer: D) -> Result<Option<Option<T>>, D::Error>
where
    T: Deserialize<'de>,
    D: serde::Deserializer<'de>,
{
    Option::<T>::deserialize(deserializer).map(Some)
}
