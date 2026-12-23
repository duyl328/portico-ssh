use std::collections::HashMap;
use std::sync::Arc;
use std::time::Duration;

use chrono::{DateTime, Utc};
use portico_core::ai::policy_matrix::{
    JitGrantDuration, JitGrantManager, JitGrantOptions, WriteRateStatus,
};
use portico_core::ai::sudo_exec::command_requires_sudo;
use portico_core::ai::{PolicyActionKind, PolicyContext, PolicyDecision};
use portico_core::{CoreError, CoreResult};
use portico_protocol::{
    AiApprovalMode, ApprovalRecord, ApprovalState, Host, HostId, HostTier, JitGrant, PolicyEffect,
    PolicyScope, RiskLevel,
};
use serde::Serialize;
use serde_json::Value;
use tokio::sync::{Mutex, Notify, oneshot};
use uuid::Uuid;

use crate::state::DaemonState;

#[path = "policy_gate_sudo.rs"]
pub mod sudo_pipe;

const DEFAULT_WATCHER_TTL_SECS: u64 = 15;
const MIN_WATCHER_TTL_SECS: u64 = 3;
const MAX_WATCHER_TTL_SECS: u64 = 120;
const MAX_WAIT_APPROVAL_SECS: u64 = 900;
const HANDOVER_COMPLETION_EXTENSION_SECS: u64 = 600;

/// Live connected approval UI or CLI watcher tracked via `approval.watcher_heartbeat`.
#[derive(Debug, Clone, Serialize)]
pub struct WatcherInfo {
    pub watcher_id: String,
    pub kind: String,
    pub pid: Option<u32>,
    pub last_seen: DateTime<Utc>,
    pub expires_at: DateTime<Utc>,
}

/// Extra policy & runtime metadata associated with a pending/decided `ApprovalRecord`.
#[derive(Debug, Clone)]
pub struct ApprovalMetaSnapshot {
    pub host_id: HostId,
    pub host_tier: HostTier,
    pub effect: PolicyEffect,
    pub countdown_secs: Option<u64>,
    pub matched_rule: Option<String>,
    pub requires_touch_id: bool,
    pub touch_id_verified: bool,
    pub action: PolicyActionKind,
    pub target_paths: Vec<String>,
    pub cwd: Option<String>,
    pub task: Option<String>,
}

/// Lifecycle of an interactive terminal handover when `approval.handover` keeps the
/// waiting MCP/RPC call open until the user's terminal command finishes.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum HandoverCompletion {
    InProgress { terminal_used: Option<String> },
    Completed { exit_code: Option<i32> },
    Cancelled,
}

struct ApprovalMetaEntry {
    snapshot: ApprovalMetaSnapshot,
    countdown_cancel: Option<oneshot::Sender<()>>,
    ephemeral_sudo_password: Option<EphemeralSudoSecret>,
    handover_completion: Option<HandoverCompletion>,
}

/// One-shot in-memory sudo password supplied explicitly by the user inside an approval prompt.
/// Zeroized automatically on drop and redacted in all `Debug` output.
#[derive(Clone)]
pub struct EphemeralSudoSecret(zeroize::Zeroizing<String>);

impl EphemeralSudoSecret {
    pub fn new(password: String) -> Self {
        Self(zeroize::Zeroizing::new(password))
    }

    pub fn into_zeroizing(self) -> zeroize::Zeroizing<String> {
        self.0
    }
}

impl std::fmt::Debug for EphemeralSudoSecret {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("[REDACTED]")
    }
}

/// Optional gate/approval options extracted from RPC JSON parameters for channels whose protocol
/// structs do not yet carry explicit approval fields (`remote.sync`, `sftp.*`, `tunnel.*`).
#[derive(Debug, Clone, Default)]
pub struct GateCallOptions {
    pub approval_id: Option<Uuid>,
    pub source: Option<String>,
    pub task: Option<String>,
    pub wait_approval_secs: Option<u64>,
}

/// Input parameters for a unified policy gate evaluation across any daemon execution/write channel.
pub struct GateRequest<'a> {
    pub host: &'a Host,
    pub action: PolicyActionKind,
    /// Human-readable command or operation description evaluated against custom rules & sudo checks.
    pub command: &'a str,
    /// Exact approval queue key used for `verify_and_consume` matching (defaults to `command`).
    pub approval_key: Option<&'a str>,
    /// Base risk level (e.g. from `classify_command`, atomic command risk, or channel default).
    pub base_risk: RiskLevel,
    /// Explicit remote paths affected by write/delete operations (checked against path boundaries).
    pub target_paths: &'a [String],
    /// Optional remote working directory preserved for interactive terminal handover.
    pub cwd: Option<&'a str>,
    /// Optional human-readable reason override when creating an approval prompt.
    pub reason_override: Option<String>,
    pub approval_id: Option<Uuid>,
    pub source: Option<String>,
    pub task: Option<String>,
    pub wait_approval_secs: Option<u64>,
}

/// Result when `PolicyGate` permits execution to proceed.
#[derive(Debug, Clone)]
pub struct GateAllowed {
    pub decision: PolicyDecision,
    pub approval_id: Option<Uuid>,
    /// True ONLY when this operation was explicitly authorized via `approval.approve_sudo_touchid`
    /// with `touch_id_verified == true` and `host.security_policy.touch_id_sudo_enabled == true`.
    pub use_touch_id_sudo_pipe: bool,
    /// One-shot sudo password explicitly entered by the user in the approval HUD (`approval.approve_sudo_password`).
    pub sudo_password_override: Option<EphemeralSudoSecret>,
}

/// Deterministic outcome returned by [`PolicyGate::evaluate_and_gate`].
#[derive(Debug, Clone)]
pub enum GateOutcome {
    Allowed(GateAllowed),
    Denied { decision: PolicyDecision },
    PendingApproval { record: ApprovalRecord, decision: PolicyDecision },
    HandedOver { record: ApprovalRecord, decision: PolicyDecision },
    /// Tracked interactive terminal handover finished and reported its exit code back to the waiting RPC.
    HandoverCompleted {
        record: ApprovalRecord,
        decision: PolicyDecision,
        exit_code: Option<i32>,
    },
    Rejected { record: ApprovalRecord, decision: PolicyDecision },
    Expired { approval_id: Uuid, decision: PolicyDecision },
}

/// Unified daemon-side security gate managing:
/// - 4D policy evaluation (HostTier × PolicyRule × PathBoundary × JIT)
/// - Live watcher heartbeats & headless no-watcher safety floor
/// - Cancellable L2 `CountdownAuto` state machine
/// - Per-host & per-JIT sliding-window write-rate circuit breakers
/// - Touch ID sudo verification flags
pub struct PolicyGate {
    watchers: Mutex<HashMap<String, WatcherInfo>>,
    jit: Mutex<JitGrantManager>,
    jit_order: Mutex<Vec<Uuid>>,
    meta: Mutex<HashMap<Uuid, ApprovalMetaEntry>>,
    notify: Arc<Notify>,
}

impl Default for PolicyGate {
    fn default() -> Self {
        Self::new()
    }
}

impl PolicyGate {
    pub fn new() -> Self {
        Self {
            watchers: Mutex::new(HashMap::new()),
            jit: Mutex::new(JitGrantManager::new()),
            jit_order: Mutex::new(Vec::new()),
            meta: Mutex::new(HashMap::new()),
            notify: Arc::new(Notify::new()),
        }
    }

    /// Registers or refreshes a live approval watcher heartbeat.
    pub async fn watcher_heartbeat(
        &self,
        watcher_id: String,
        kind: Option<String>,
        pid: Option<u32>,
        ttl_secs: Option<u64>,
    ) -> CoreResult<(WatcherInfo, usize)> {
        let id = watcher_id.trim().to_string();
        if id.is_empty() {
            return Err(CoreError::InvalidInput(
                "watcher_id cannot be empty".into(),
            ));
        }
        let ttl = ttl_secs
            .unwrap_or(DEFAULT_WATCHER_TTL_SECS)
            .clamp(MIN_WATCHER_TTL_SECS, MAX_WATCHER_TTL_SECS) as i64;
        let now = Utc::now();
        let entry = WatcherInfo {
            watcher_id: id.clone(),
            kind: kind
                .map(|k| k.trim().to_string())
                .filter(|k| !k.is_empty())
                .unwrap_or_else(|| "unknown".into()),
            pid,
            last_seen: now,
            expires_at: now + chrono::Duration::seconds(ttl),
        };
        let mut map = self.watchers.lock().await;
        map.retain(|_, w| w.expires_at > now);
        map.insert(id, entry.clone());
        Ok((entry, map.len()))
    }

    /// Unregisters a live approval watcher when it exits cleanly.
    pub async fn watcher_unregister(&self, watcher_id: &str) -> (bool, usize) {
        let now = Utc::now();
        let mut map = self.watchers.lock().await;
        let removed = map.remove(watcher_id.trim()).is_some();
        map.retain(|_, w| w.expires_at > now);
        (removed, map.len())
    }

    /// Returns the number of currently alive approval watchers after pruning stale leases.
    pub async fn active_watcher_count(&self) -> usize {
        let now = Utc::now();
        let mut map = self.watchers.lock().await;
        map.retain(|_, w| w.expires_at > now);
        map.len()
    }

    /// Lists all currently alive approval watchers.
    pub async fn list_watchers(&self) -> Vec<WatcherInfo> {
        let now = Utc::now();
        let mut map = self.watchers.lock().await;
        map.retain(|_, w| w.expires_at > now);
        let mut list: Vec<WatcherInfo> = map.values().cloned().collect();
        list.sort_by(|a, b| a.watcher_id.cmp(&b.watcher_id));
        list
    }

    /// Creates a new time-bounded or session-bound L2 JIT grant (never covers L3 or sudo).
    #[allow(clippy::too_many_arguments)]
    pub async fn grant_jit(
        &self,
        scope: PolicyScope,
        ttl_secs: Option<i64>,
        allowed_paths: Vec<String>,
        command_prefixes: Vec<String>,
        source: Option<String>,
        reason: Option<String>,
        max_writes_per_min: Option<u32>,
        session_id: Option<String>,
    ) -> JitGrant {
        let now = Utc::now();
        let duration = match session_id.filter(|s| !s.trim().is_empty()) {
            Some(sid) => JitGrantDuration::Session { session_id: sid },
            None => JitGrantDuration::TimedSecs(ttl_secs.unwrap_or(JitGrant::DEFAULT_TTL_SECS)),
        };
        let grant = {
            let mut jit = self.jit.lock().await;
            jit.grant_with_options(
                JitGrantOptions {
                    scope,
                    max_risk: Some(RiskLevel::Controlled),
                    duration,
                    command_prefixes,
                    allowed_paths,
                    source,
                    reason,
                    max_writes_per_min,
                },
                now,
            )
        };
        self.jit_order.lock().await.push(grant.id);
        grant
    }

    /// Lists active JIT grants, or all recorded grants when `include_inactive` is true.
    pub async fn list_jit_grants(&self, include_inactive: bool) -> Vec<JitGrant> {
        let now = Utc::now();
        let jit = self.jit.lock().await;
        if !include_inactive {
            let mut active = jit.active_grants(now);
            active.sort_by_key(|g| g.created_at);
            return active;
        }
        let order = self.jit_order.lock().await;
        order
            .iter()
            .filter_map(|id| jit.get(*id).cloned())
            .collect()
    }

    /// Revokes a single JIT grant by UUID.
    pub async fn revoke_jit(&self, id: Uuid) -> bool {
        self.jit.lock().await.revoke(id, Utc::now())
    }

    /// Emergency panic stop: revokes every active JIT grant immediately.
    pub async fn revoke_all_jit(&self) -> usize {
        self.jit.lock().await.revoke_all(Utc::now())
    }

    /// Attaches stored policy metadata (`host_tier`, `effect`, `countdown_secs`, `matched_rule`,
    /// `requires_touch_id`) onto an `ApprovalRecord` returned by `ApprovalQueue`.
    pub async fn enrich_record(&self, mut rec: ApprovalRecord) -> ApprovalRecord {
        let guard = self.meta.lock().await;
        if let Some(entry) = guard.get(&rec.id) {
            apply_meta(&mut rec, &entry.snapshot);
        }
        rec
    }

    /// Enriches a batch of `ApprovalRecord`s.
    pub async fn enrich_records(&self, mut list: Vec<ApprovalRecord>) -> Vec<ApprovalRecord> {
        let guard = self.meta.lock().await;
        for rec in &mut list {
            if let Some(entry) = guard.get(&rec.id) {
                apply_meta(rec, &entry.snapshot);
            }
        }
        list
    }

    /// Returns a cloned snapshot of stored policy metadata for an approval ID, if present.
    pub async fn approval_meta(&self, id: Uuid) -> Option<ApprovalMetaSnapshot> {
        self.meta
            .lock()
            .await
            .get(&id)
            .map(|e| e.snapshot.clone())
    }

    /// Immediately cancels any running L2 countdown auto-approve timer for `id`.
    pub async fn cancel_countdown(&self, id: Uuid) {
        let mut guard = self.meta.lock().await;
        if let Some(entry) = guard.get_mut(&id) {
            if let Some(cancel) = entry.countdown_cancel.take() {
                let _ = cancel.send(());
            }
        }
    }

    /// Marks an approval as Touch ID-verified (only invoked by `approval.approve_sudo_touchid`).
    pub async fn mark_touch_id_verified(&self, id: Uuid) {
        let mut guard = self.meta.lock().await;
        if let Some(entry) = guard.get_mut(&id) {
            entry.snapshot.touch_id_verified = true;
            if let Some(cancel) = entry.countdown_cancel.take() {
                let _ = cancel.send(());
            }
        }
    }

    /// Attaches a one-shot in-memory sudo password supplied explicitly by the user for `id`.
    pub async fn attach_ephemeral_sudo_password(&self, id: Uuid, password: String) {
        let mut guard = self.meta.lock().await;
        if let Some(entry) = guard.get_mut(&id) {
            entry.ephemeral_sudo_password = Some(EphemeralSudoSecret::new(password));
            if let Some(cancel) = entry.countdown_cancel.take() {
                let _ = cancel.send(());
            }
        }
    }

    /// Wakes all RPCs currently waiting in `evaluate_and_gate` for a decision.
    pub fn notify_decision(&self) {
        self.notify.notify_waiters();
    }

    /// Marks a pending approval as undergoing tracked interactive terminal handover so the
    /// waiting RPC stays open until `complete_handover` reports the terminal exit code.
    pub async fn begin_handover_tracking(&self, id: Uuid, terminal_used: Option<String>) {
        let mut guard = self.meta.lock().await;
        if let Some(entry) = guard.get_mut(&id) {
            entry.handover_completion = Some(HandoverCompletion::InProgress { terminal_used });
            if let Some(cancel) = entry.countdown_cancel.take() {
                let _ = cancel.send(());
            }
        }
    }

    /// Clears tracked handover wait state if launching the external terminal failed.
    pub async fn clear_handover_tracking(&self, id: Uuid) {
        let mut guard = self.meta.lock().await;
        if let Some(entry) = guard.get_mut(&id) {
            entry.handover_completion = None;
        }
    }

    /// Records completion (or cancellation) of a tracked interactive terminal handover and wakes
    /// any waiting RPC immediately so the Agent can continue without interruption.
    pub async fn complete_handover(
        &self,
        id: Uuid,
        exit_code: Option<i32>,
        cancelled: bool,
    ) -> bool {
        let updated = {
            let mut guard = self.meta.lock().await;
            if let Some(entry) = guard.get_mut(&id) {
                entry.handover_completion = Some(if cancelled {
                    HandoverCompletion::Cancelled
                } else {
                    HandoverCompletion::Completed { exit_code }
                });
                true
            } else {
                false
            }
        };
        if updated {
            self.notify.notify_waiters();
        }
        updated
    }

    async fn handover_completion_state(&self, id: Uuid) -> Option<HandoverCompletion> {
        self.meta
            .lock()
            .await
            .get(&id)
            .and_then(|e| e.handover_completion.clone())
    }

    /// Fast pre-check that returns `Some(PolicyDecision)` if an operation is hard-denied by
    /// `ReadOnly` host tier, protected system paths, `deny_paths`, or `allowed_write_paths`.
    /// Callers like `ai.fs_patch` run this BEFORE performing any read-only SSH fetch.
    pub async fn precheck_hard_deny(
        &self,
        state: &Arc<DaemonState>,
        host: &Host,
        action: PolicyActionKind,
        command: &str,
        base_risk: RiskLevel,
        target_paths: &[String],
        source: Option<&str>,
    ) -> Option<PolicyDecision> {
        let custom_rules = state.commands.read().await.policy_rules_for_host(host);
        let active_watchers = self.active_watcher_count().await;
        let decision = {
            let jit = self.jit.lock().await;
            jit.evaluate_policy(&PolicyContext {
                host,
                action,
                command,
                risk: base_risk,
                target_paths,
                custom_rules: &custom_rules,
                active_grants: &[],
                source,
                active_watchers,
                now: Utc::now(),
            })
        };
        if decision.effect == PolicyEffect::Deny {
            Some(decision)
        } else {
            None
        }
    }

    /// Evaluates the full 4D policy matrix and enforces approval, countdown auto-approve, JIT
    /// write-rate circuit breakers, and Touch ID sudo verification.
    pub async fn evaluate_and_gate(
        &self,
        state: &Arc<DaemonState>,
        req: GateRequest<'_>,
    ) -> CoreResult<GateOutcome> {
        let now = Utc::now();
        let custom_rules = state.commands.read().await.policy_rules_for_host(req.host);
        let active_watchers = self.active_watcher_count().await;
        let approval_mode = *state.ai_approval_mode.read().await;
        let approval_key = req.approval_key.unwrap_or(req.command);

        let mut decision = {
            let mut jit = self.jit.lock().await;
            let mut dec = jit.evaluate_policy(&PolicyContext {
                host: req.host,
                action: req.action,
                command: req.command,
                risk: req.base_risk,
                target_paths: req.target_paths,
                custom_rules: &custom_rules,
                active_grants: &[],
                source: req.source.as_deref(),
                active_watchers,
                now,
            });

            // Legacy Strict mode overlay: require explicit confirmation for routine L2 mutations
            // on Dev hosts unless covered by an active JIT grant or explicit scoped Allow rule.
            if approval_mode == AiApprovalMode::Strict
                && dec.effect == PolicyEffect::Allow
                && dec.effective_risk == RiskLevel::Controlled
                && dec.jit_grant_id.is_none()
                && dec.matched_rule.as_deref() == Some("tier:dev")
                && matches!(
                    req.action,
                    PolicyActionKind::Exec
                        | PolicyActionKind::ExecStart
                        | PolicyActionKind::FsPatch
                        | PolicyActionKind::FsUndo
                )
            {
                dec.effect = PolicyEffect::Ask;
                dec.matched_rule = Some("mode:strict".into());
                dec.reason = "strict approval mode requires confirmation for L2 operations".into();
            }

            // Enforce per-JIT and per-host write-rate circuit breakers on auto-allowed mutations.
            if dec.effect == PolicyEffect::Allow
                && dec.effective_risk >= RiskLevel::Controlled
                && req.action != PolicyActionKind::Tunnel
            {
                if let Some(grant_id) = dec.jit_grant_id {
                    if jit.record_write_and_check_breaker(grant_id, now) {
                        dec.effect = PolicyEffect::Ask;
                        dec.countdown_secs = None;
                        dec.jit_grant_id = None;
                        dec.matched_rule = Some("circuit_breaker:jit_write_rate".into());
                        dec.reason = format!(
                            "JIT write-rate circuit breaker tripped on host '{}'; grant revoked and explicit approval required",
                            req.host.name
                        );
                    }
                }
                if dec.effect == PolicyEffect::Allow {
                    if let WriteRateStatus::Tripped { limit, .. } =
                        jit.record_host_write(req.host.id, now)
                    {
                        dec.effect = PolicyEffect::Ask;
                        dec.countdown_secs = None;
                        dec.jit_grant_id = None;
                        dec.matched_rule = Some("circuit_breaker:write_rate".into());
                        dec.reason = format!(
                            "host write-rate circuit breaker tripped (>{limit} writes/min on '{}'); explicit approval required",
                            req.host.name
                        );
                    }
                }
            }
            dec
        };

        // Defense-in-depth: L3 / sudo can NEVER auto-allow or countdown.
        let needs_sudo = command_requires_sudo(req.command);
        if (decision.effective_risk >= RiskLevel::HighRisk || needs_sudo)
            && decision.effect.is_auto_allow()
        {
            decision.effect = if req.host.tier == HostTier::Hardware && !needs_sudo {
                PolicyEffect::HandoverOnly
            } else {
                PolicyEffect::Ask
            };
            decision.countdown_secs = None;
            decision.jit_grant_id = None;
        }

        // 1. Hard Policy Deny -> immediate block without creating an approval record.
        if decision.effect == PolicyEffect::Deny {
            tracing::warn!(
                host = %req.host.name,
                source = req.source.as_deref().unwrap_or("-"),
                risk = ?decision.effective_risk,
                reason = %decision.reason,
                "policy_gate denied request"
            );
            state.telemetry.record_approval_outcome("rejected");
            return Ok(GateOutcome::Denied { decision });
        }

        // 2. Policy Allow -> proceed immediately without approval queue.
        if decision.effect == PolicyEffect::Allow {
            return Ok(GateOutcome::Allowed(GateAllowed {
                decision,
                approval_id: req.approval_id,
                use_touch_id_sudo_pipe: false,
                sudo_password_override: None,
            }));
        }

        // 3. Existing `approval_id` supplied by caller -> verify and consume if approved.
        if let Some(approval_id) = req.approval_id {
            let meta_snap = self.approval_meta(approval_id).await;
            let state_res = state
                .approvals
                .verify_and_consume(approval_id, &req.host.name, approval_key)
                .await?;
            return match state_res {
                ApprovalState::Approved => {
                    self.cancel_countdown(approval_id).await;
                    let removed = self.meta.lock().await.remove(&approval_id);
                    let sudo_password_override = if needs_sudo {
                        removed.and_then(|e| e.ephemeral_sudo_password)
                    } else {
                        None
                    };
                    let use_touch_id_sudo_pipe = needs_sudo
                        && req.host.security_policy.touch_id_sudo_enabled
                        && meta_snap.as_ref().is_some_and(|m| m.touch_id_verified);
                    Ok(GateOutcome::Allowed(GateAllowed {
                        decision,
                        approval_id: Some(approval_id),
                        use_touch_id_sudo_pipe,
                        sudo_password_override,
                    }))
                }
                ApprovalState::HandedOver => {
                    let rec = self.fetch_or_synth_record(state, approval_id, &req, &decision, ApprovalState::HandedOver).await;
                    Ok(GateOutcome::HandedOver { record: rec, decision })
                }
                ApprovalState::Rejected => {
                    let rec = self.fetch_or_synth_record(state, approval_id, &req, &decision, ApprovalState::Rejected).await;
                    Ok(GateOutcome::Rejected { record: rec, decision })
                }
                ApprovalState::Pending => {
                    let rec = self.fetch_or_synth_record(state, approval_id, &req, &decision, ApprovalState::Pending).await;
                    Ok(GateOutcome::PendingApproval { record: rec, decision })
                }
                ApprovalState::Expired => Ok(GateOutcome::Expired { approval_id, decision }),
            };
        }

        // 4. Create a new pending approval record & attach policy metadata.
        let prompt_reason = req
            .reason_override
            .clone()
            .unwrap_or_else(|| decision.reason.clone());
        let raw_rec = state
            .approvals
            .create_pending(
                req.host.name.clone(),
                approval_key.to_string(),
                decision.effective_risk,
                prompt_reason,
                req.host.profile.cautions.clone(),
                req.source.clone(),
            )
            .await;
        state.telemetry.record_approval_outcome("pending");
        tracing::info!(
            approval_id = %raw_rec.id,
            host = %req.host.name,
            source = req.source.as_deref().unwrap_or("-"),
            risk = ?decision.effective_risk,
            effect = ?decision.effect,
            needs_sudo,
            "policy_gate created pending approval"
        );

        // Headless no-watcher safety floor (re-verified right before spawning any countdown).
        let live_watchers = self.active_watcher_count().await;
        let can_countdown = decision.effect == PolicyEffect::CountdownAuto
            && decision.effective_risk == RiskLevel::Controlled
            && !needs_sudo
            && live_watchers > 0
            && decision.countdown_secs.is_some();

        if decision.effect == PolicyEffect::CountdownAuto && !can_countdown {
            decision.effect = PolicyEffect::Ask;
            decision.countdown_secs = None;
            if live_watchers == 0 && !decision.reason.contains("no active approval watcher") {
                decision
                    .reason
                    .push_str(" (no active approval watcher; degraded from countdown_auto to ask)");
            }
        }

        let countdown_cancel = if can_countdown {
            let secs = decision.countdown_secs.unwrap_or(5).clamp(1, 60);
            let (tx, rx) = oneshot::channel::<()>();
            spawn_countdown_auto_approve(Arc::clone(state), raw_rec.id, Duration::from_secs(secs), rx);
            Some(tx)
        } else {
            None
        };

        let snapshot = ApprovalMetaSnapshot {
            host_id: req.host.id,
            host_tier: decision.host_tier,
            effect: decision.effect,
            countdown_secs: decision.countdown_secs,
            matched_rule: decision.matched_rule.clone(),
            requires_touch_id: decision.requires_touch_id,
            touch_id_verified: false,
            action: req.action,
            target_paths: req.target_paths.to_vec(),
            cwd: req
                .cwd
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_string),
            task: req
                .task
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_string),
        };
        {
            let mut guard = self.meta.lock().await;
            guard.insert(
                raw_rec.id,
                ApprovalMetaEntry {
                    snapshot: snapshot.clone(),
                    countdown_cancel,
                    ephemeral_sudo_password: None,
                    handover_completion: None,
                },
            );
        }

        let wait_secs = req.wait_approval_secs.unwrap_or(0).min(MAX_WAIT_APPROVAL_SECS);
        if wait_secs == 0 {
            let mut enriched = raw_rec;
            apply_meta(&mut enriched, &snapshot);
            return Ok(GateOutcome::PendingApproval {
                record: enriched,
                decision,
            });
        }

        // 5. Hold RPC open up to `wait_secs` waiting for human decision, L2 countdown,
        //    or tracked interactive terminal handover completion.
        let mut deadline = tokio::time::Instant::now() + Duration::from_secs(wait_secs);
        let mut handover_deadline_extended = false;
        loop {
            let notified = self.notify.notified();
            if let Some(curr) = state.approvals.get(raw_rec.id).await {
                match curr.state {
                    ApprovalState::Approved => {
                        let meta_snap = self.approval_meta(raw_rec.id).await;
                        let _ = state
                            .approvals
                            .verify_and_consume(raw_rec.id, &req.host.name, approval_key)
                            .await;
                        self.cancel_countdown(raw_rec.id).await;
                        let removed = self.meta.lock().await.remove(&raw_rec.id);
                        let sudo_password_override = if needs_sudo {
                            removed.and_then(|e| e.ephemeral_sudo_password)
                        } else {
                            None
                        };
                        let use_touch_id_sudo_pipe = needs_sudo
                            && req.host.security_policy.touch_id_sudo_enabled
                            && meta_snap.as_ref().is_some_and(|m| m.touch_id_verified);
                        return Ok(GateOutcome::Allowed(GateAllowed {
                            decision,
                            approval_id: Some(raw_rec.id),
                            use_touch_id_sudo_pipe,
                            sudo_password_override,
                        }));
                    }
                    ApprovalState::HandedOver => {
                        match self.handover_completion_state(raw_rec.id).await {
                            Some(HandoverCompletion::InProgress { .. }) => {
                                if !handover_deadline_extended {
                                    handover_deadline_extended = true;
                                    let ext = tokio::time::Instant::now()
                                        + Duration::from_secs(HANDOVER_COMPLETION_EXTENSION_SECS);
                                    if ext > deadline {
                                        deadline = ext;
                                    }
                                }
                            }
                            Some(HandoverCompletion::Completed { exit_code }) => {
                                let enriched = self.enrich_record(curr).await;
                                self.meta.lock().await.remove(&raw_rec.id);
                                return Ok(GateOutcome::HandoverCompleted {
                                    record: enriched,
                                    decision,
                                    exit_code,
                                });
                            }
                            Some(HandoverCompletion::Cancelled) | None => {
                                let enriched = self.enrich_record(curr).await;
                                return Ok(GateOutcome::HandedOver {
                                    record: enriched,
                                    decision,
                                });
                            }
                        }
                    }
                    ApprovalState::Rejected => {
                        let enriched = self.enrich_record(curr).await;
                        return Ok(GateOutcome::Rejected {
                            record: enriched,
                            decision,
                        });
                    }
                    ApprovalState::Expired => {
                        return Ok(GateOutcome::Expired {
                            approval_id: raw_rec.id,
                            decision,
                        });
                    }
                    ApprovalState::Pending => {}
                }
            } else {
                return Ok(GateOutcome::Expired {
                    approval_id: raw_rec.id,
                    decision,
                });
            }

            if tokio::time::timeout_at(deadline, notified).await.is_err() {
                let latest = state.approvals.get(raw_rec.id).await.unwrap_or(raw_rec.clone());
                let enriched = self.enrich_record(latest).await;
                return match enriched.state {
                    ApprovalState::Approved => {
                        let meta_snap = self.approval_meta(enriched.id).await;
                        let _ = state
                            .approvals
                            .verify_and_consume(enriched.id, &req.host.name, approval_key)
                            .await;
                        self.cancel_countdown(enriched.id).await;
                        let removed = self.meta.lock().await.remove(&enriched.id);
                        let sudo_password_override = if needs_sudo {
                            removed.and_then(|e| e.ephemeral_sudo_password)
                        } else {
                            None
                        };
                        let use_touch_id_sudo_pipe = needs_sudo
                            && req.host.security_policy.touch_id_sudo_enabled
                            && meta_snap.as_ref().is_some_and(|m| m.touch_id_verified);
                        Ok(GateOutcome::Allowed(GateAllowed {
                            decision,
                            approval_id: Some(enriched.id),
                            use_touch_id_sudo_pipe,
                            sudo_password_override,
                        }))
                    }
                    ApprovalState::HandedOver => {
                        if let Some(HandoverCompletion::Completed { exit_code }) =
                            self.handover_completion_state(enriched.id).await
                        {
                            self.meta.lock().await.remove(&enriched.id);
                            Ok(GateOutcome::HandoverCompleted {
                                record: enriched,
                                decision,
                                exit_code,
                            })
                        } else {
                            Ok(GateOutcome::HandedOver {
                                record: enriched,
                                decision,
                            })
                        }
                    }
                    ApprovalState::Rejected => Ok(GateOutcome::Rejected {
                        record: enriched,
                        decision,
                    }),
                    _ => Ok(GateOutcome::PendingApproval {
                        record: enriched,
                        decision,
                    }),
                };
            }
        }
    }

    /// Convenience gate wrapper for channels without structured `AiExecStatus` payloads
    /// (`sftp.*`, `transfer.*`, `remote.sync`, `remote.cp`, `tunnel.*`).
    pub async fn enforce_or_err(
        &self,
        state: &Arc<DaemonState>,
        req: GateRequest<'_>,
    ) -> CoreResult<GateAllowed> {
        match self.evaluate_and_gate(state, req).await? {
            GateOutcome::Allowed(allowed) => Ok(allowed),
            GateOutcome::Denied { decision } => Err(CoreError::InvalidInput(format!(
                "policy_denied ({}): {}",
                decision.matched_rule.as_deref().unwrap_or("policy"),
                decision.reason
            ))),
            GateOutcome::PendingApproval { record, decision } => {
                let countdown_note = decision
                    .countdown_secs
                    .map(|s| format!("; auto-approving in {s}s unless rejected"))
                    .unwrap_or_default();
                Err(CoreError::InvalidInput(format!(
                    "approval_required (approval_id={}, effect={}{countdown_note}): {}. Approve in Portico or run `portico approval approve {}` and retry with approval_id={}",
                    record.id,
                    decision.effect.as_str(),
                    decision.reason,
                    record.id,
                    record.id
                )))
            }
            GateOutcome::HandedOver { record, .. } => Err(CoreError::InvalidInput(format!(
                "handed_over (approval_id={}): user took over this operation in an interactive terminal",
                record.id
            ))),
            GateOutcome::HandoverCompleted { record, exit_code, .. } => {
                Err(CoreError::InvalidInput(format!(
                    "handover_completed (approval_id={}, exit_code={:?}): user completed this operation in their interactive terminal",
                    record.id, exit_code
                )))
            }
            GateOutcome::Rejected { record, .. } => Err(CoreError::InvalidInput(format!(
                "approval_rejected (approval_id={}): operation was rejected by the user",
                record.id
            ))),
            GateOutcome::Expired { approval_id, .. } => Err(CoreError::InvalidInput(format!(
                "approval_expired (approval_id={approval_id}): approval timed out; re-submit to request a fresh approval"
            ))),
        }
    }

    async fn fetch_or_synth_record(
        &self,
        state: &Arc<DaemonState>,
        id: Uuid,
        req: &GateRequest<'_>,
        decision: &PolicyDecision,
        fallback_state: ApprovalState,
    ) -> ApprovalRecord {
        if let Some(rec) = state.approvals.get(id).await {
            return self.enrich_record(rec).await;
        }
        ApprovalRecord {
            id,
            host_name: req.host.name.clone(),
            command: req.approval_key.unwrap_or(req.command).to_string(),
            risk: decision.effective_risk,
            reason: decision.reason.clone(),
            host_cautions: req.host.profile.cautions.clone(),
            source: req.source.clone(),
            task: req.task.clone(),
            state: fallback_state,
            created_at: Utc::now(),
            host_tier: decision.host_tier,
            effect: decision.effect,
            countdown_secs: decision.countdown_secs,
            matched_rule: decision.matched_rule.clone(),
            requires_touch_id: decision.requires_touch_id,
        }
    }
}

/// Extracts optional `approval_id`, `source`/`_ai_source`, and `wait_approval_secs` fields
/// from raw JSON RPC params without altering shared protocol request structs.
pub fn extract_gate_options(params: &Value) -> GateCallOptions {
    let approval_id = params
        .get("approval_id")
        .and_then(Value::as_str)
        .and_then(|s| Uuid::parse_str(s).ok());
    let source = params
        .get("source")
        .or_else(|| params.get("_ai_source"))
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);
    let task = params
        .get("task")
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);
    let wait_approval_secs = params.get("wait_approval_secs").and_then(Value::as_u64);
    GateCallOptions {
        approval_id,
        source,
        task,
        wait_approval_secs,
    }
}

fn apply_meta(rec: &mut ApprovalRecord, snap: &ApprovalMetaSnapshot) {
    rec.host_tier = snap.host_tier;
    rec.effect = snap.effect;
    rec.countdown_secs = snap.countdown_secs;
    rec.matched_rule = snap.matched_rule.clone();
    rec.requires_touch_id = snap.requires_touch_id;
    if rec.task.is_none() {
        rec.task = snap.task.clone();
    }
}

fn spawn_countdown_auto_approve(
    state: Arc<DaemonState>,
    approval_id: Uuid,
    delay: Duration,
    cancel_rx: oneshot::Receiver<()>,
) {
    tokio::spawn(async move {
        tokio::select! {
            _ = cancel_rx => {
                // Human rejected, handed over, or manually approved before countdown finished.
                return;
            }
            _ = tokio::time::sleep(delay) => {}
        }

        // Safety invariant: re-check live watchers right before firing auto-approval!
        // If all watchers disconnected mid-countdown, degrade to manual Ask instead of auto-approving.
        let watchers = state.policy_gate.active_watcher_count().await;
        if watchers == 0 {
            let mut guard = state.policy_gate.meta.lock().await;
            if let Some(entry) = guard.get_mut(&approval_id) {
                entry.snapshot.effect = PolicyEffect::Ask;
                entry.snapshot.countdown_secs = None;
                entry.countdown_cancel = None;
            }
            return;
        }

        // Defense-in-depth: never auto-approve L3/sudo/HandoverOnly even if state drifted.
        if let Some(rec) = state.approvals.get(approval_id).await {
            if rec.state != ApprovalState::Pending
                || rec.risk >= RiskLevel::HighRisk
                || command_requires_sudo(&rec.command)
            {
                return;
            }
        } else {
            return;
        }

        if state.approvals.decide(approval_id, true).await.is_ok() {
            state.telemetry.record_approval_outcome("approved");
            state.policy_gate.notify_decision();
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use portico_core::AppPaths;
    use portico_protocol::{AuthRef, Endpoint, Host, ProbePolicy};
    use tempfile::tempdir;

    fn sample_prod_host() -> Host {
        let now = Utc::now();
        Host {
            id: Uuid::new_v4(),
            name: "prod-handover".into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: Default::default(),
            endpoints: vec![Endpoint::new("LAN", "127.0.0.1", 22, 0)],
            username: "root".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            fingerprint: None,
            probe_policy: ProbePolicy::default(),
            tier: HostTier::Prod,
            transport_mode: Default::default(),
            security_policy: Default::default(),
            created_at: now,
            updated_at: now,
        }
    }

    #[tokio::test]
    async fn tracked_handover_keeps_gate_open_and_returns_exit_code_on_completion() {
        let tmp = tempdir().unwrap();
        let paths = AppPaths::from_data_dir(tmp.path().to_path_buf());
        let (state, _shutdown_rx) = DaemonState::load(paths).unwrap();
        let host = sample_prod_host();

        let state_bg = Arc::clone(&state);
        let host_bg = host.clone();
        let waiter = tokio::spawn(async move {
            state_bg
                .policy_gate
                .evaluate_and_gate(
                    &state_bg,
                    GateRequest {
                        host: &host_bg,
                        action: PolicyActionKind::Exec,
                        command: "sudo systemctl restart nginx",
                        approval_key: None,
                        base_risk: RiskLevel::HighRisk,
                        target_paths: &[],
                        cwd: Some("/srv/app"),
                        reason_override: None,
                        approval_id: None,
                        source: Some("antigravity".into()),
                        task: Some("重启 nginx 服务".into()),
                        wait_approval_secs: Some(15),
                    },
                )
                .await
                .unwrap()
        });

        // Wait for the pending approval to appear
        let pending_id = loop {
            if let Some(rec) = state.approvals.latest_pending().await {
                break rec.id;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        };

        // Verify cwd was preserved in approval metadata
        let meta = state.policy_gate.approval_meta(pending_id).await.unwrap();
        assert_eq!(meta.cwd.as_deref(), Some("/srv/app"));

        // Start tracked handover -> gate MUST stay open!
        state
            .policy_gate
            .begin_handover_tracking(pending_id, Some("Terminal.app".into()))
            .await;
        state.approvals.handover(pending_id).await.unwrap();
        state.policy_gate.notify_decision();
        tokio::time::sleep(Duration::from_millis(40)).await;
        assert!(
            !waiter.is_finished(),
            "tracked handover must keep waiting RPC open until terminal reports completion"
        );

        // Complete handover with exit_code=0 -> gate wakes immediately with HandoverCompleted!
        let updated = state
            .policy_gate
            .complete_handover(pending_id, Some(0), false)
            .await;
        assert!(updated);

        match waiter.await.unwrap() {
            GateOutcome::HandoverCompleted {
                record, exit_code, ..
            } => {
                assert_eq!(record.id, pending_id);
                assert_eq!(exit_code, Some(0));
            }
            other => panic!("expected HandoverCompleted, got {other:?}"),
        }
    }

    #[tokio::test]
    async fn tracked_handover_cancellation_returns_handed_over_without_hanging() {
        let tmp = tempdir().unwrap();
        let paths = AppPaths::from_data_dir(tmp.path().to_path_buf());
        let (state, _shutdown_rx) = DaemonState::load(paths).unwrap();
        let host = sample_prod_host();

        let state_bg = Arc::clone(&state);
        let host_bg = host.clone();
        let waiter = tokio::spawn(async move {
            state_bg
                .policy_gate
                .evaluate_and_gate(
                    &state_bg,
                    GateRequest {
                        host: &host_bg,
                        action: PolicyActionKind::Exec,
                        command: "sudo apt upgrade",
                        approval_key: None,
                        base_risk: RiskLevel::HighRisk,
                        target_paths: &[],
                        cwd: None,
                        reason_override: None,
                        approval_id: None,
                        source: Some("antigravity".into()),
                        task: Some("重启 nginx 服务".into()),
                        wait_approval_secs: Some(15),
                    },
                )
                .await
                .unwrap()
        });

        let pending_id = loop {
            if let Some(rec) = state.approvals.latest_pending().await {
                break rec.id;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        };

        state
            .policy_gate
            .begin_handover_tracking(pending_id, Some("Ghostty".into()))
            .await;
        state.approvals.handover(pending_id).await.unwrap();
        state.policy_gate.notify_decision();

        // User closes terminal early -> trap reports cancelled=true
        assert!(state.policy_gate.complete_handover(pending_id, None, true).await);

        match waiter.await.unwrap() {
            GateOutcome::HandedOver { record, .. } => assert_eq!(record.id, pending_id),
            other => panic!("expected HandedOver on cancel, got {other:?}"),
        }
    }
}
