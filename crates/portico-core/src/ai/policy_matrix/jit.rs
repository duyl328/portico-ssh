use std::collections::HashMap;

use chrono::{DateTime, Duration, Utc};
use portico_protocol::{Host, JitGrant, PolicyEffect, PolicyScope, RiskLevel};
use uuid::Uuid;

use super::path_guard::{normalize_posix_path, path_matches_prefix};
use super::shell_scan::split_command_segments_simple;
use super::{PolicyContext, PolicyDecision, evaluate_policy, scope_matches_host};

/// Default sliding-window size (seconds) for the write-rate circuit breaker.
pub const DEFAULT_WRITE_RATE_WINDOW_SECS: i64 = 60;
/// Default maximum writes permitted within the sliding window before tripping.
pub const DEFAULT_WRITE_RATE_MAX_WRITES: u32 = JitGrant::DEFAULT_MAX_WRITES_PER_MIN;
/// Default cooldown duration (seconds) after the host write-rate breaker trips.
pub const DEFAULT_WRITE_RATE_COOLDOWN_SECS: i64 = 300;
/// Maximum safety ceiling for session-scoped JIT grants (24 hours).
const SESSION_GRANT_MAX_TTL_SECS: i64 = 86_400;

/// Status returned after recording a write against a sliding-window `WriteRateBreaker`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WriteRateStatus {
    Allowed {
        recent_writes: usize,
        limit: usize,
    },
    Tripped {
        recent_writes: usize,
        limit: usize,
        tripped_until: DateTime<Utc>,
    },
}

impl WriteRateStatus {
    pub const fn is_tripped(self) -> bool {
        matches!(self, Self::Tripped { .. })
    }
}

/// Sliding-window write-rate circuit breaker keyed by host or grant UUID.
/// Once tripped, auto-approved writes are forced back to explicit human `PolicyEffect::Ask`.
#[derive(Debug, Clone)]
pub struct WriteRateBreaker {
    window_secs: i64,
    max_writes: usize,
    cooldown_secs: i64,
    history: HashMap<Uuid, Vec<DateTime<Utc>>>,
    tripped_until: HashMap<Uuid, DateTime<Utc>>,
}

impl Default for WriteRateBreaker {
    fn default() -> Self {
        Self::new(
            DEFAULT_WRITE_RATE_WINDOW_SECS,
            DEFAULT_WRITE_RATE_MAX_WRITES,
            DEFAULT_WRITE_RATE_COOLDOWN_SECS,
        )
    }
}

impl WriteRateBreaker {
    pub fn new(window_secs: i64, max_writes: u32, cooldown_secs: i64) -> Self {
        Self {
            window_secs: window_secs.max(1),
            max_writes: max_writes.max(1) as usize,
            cooldown_secs: cooldown_secs.max(1),
            history: HashMap::new(),
            tripped_until: HashMap::new(),
        }
    }

    pub const fn window_secs(&self) -> i64 {
        self.window_secs
    }

    pub const fn max_writes(&self) -> usize {
        self.max_writes
    }

    pub const fn cooldown_secs(&self) -> i64 {
        self.cooldown_secs
    }

    /// Records a write event at `now` and checks whether the sliding window limit is exceeded.
    pub fn record_write(&mut self, key: Uuid, now: DateTime<Utc>) -> WriteRateStatus {
        let cutoff = now - Duration::seconds(self.window_secs);
        let history = self.history.entry(key).or_default();
        history.retain(|ts| *ts > cutoff);
        history.push(now);
        let recent_writes = history.len();

        if let Some(&until) = self.tripped_until.get(&key) {
            if now < until {
                return WriteRateStatus::Tripped {
                    recent_writes,
                    limit: self.max_writes,
                    tripped_until: until,
                };
            }
            self.tripped_until.remove(&key);
        }

        if recent_writes > self.max_writes {
            let until = now + Duration::seconds(self.cooldown_secs);
            self.tripped_until.insert(key, until);
            return WriteRateStatus::Tripped {
                recent_writes,
                limit: self.max_writes,
                tripped_until: until,
            };
        }

        WriteRateStatus::Allowed {
            recent_writes,
            limit: self.max_writes,
        }
    }

    pub fn is_tripped(&self, key: Uuid, now: DateTime<Utc>) -> bool {
        self.tripped_until
            .get(&key)
            .is_some_and(|&until| now < until)
    }

    pub fn tripped_until(&self, key: Uuid, now: DateTime<Utc>) -> Option<DateTime<Utc>> {
        self.tripped_until
            .get(&key)
            .copied()
            .filter(|&until| now < until)
    }

    pub fn recent_writes(&self, key: Uuid, now: DateTime<Utc>) -> usize {
        let cutoff = now - Duration::seconds(self.window_secs);
        self.history
            .get(&key)
            .map(|h| h.iter().filter(|&&ts| ts > cutoff).count())
            .unwrap_or(0)
    }

    pub fn reset(&mut self, key: Uuid) {
        self.history.remove(&key);
        self.tripped_until.remove(&key);
    }

    pub fn reset_all(&mut self) {
        self.history.clear();
        self.tripped_until.clear();
    }

    pub fn prune(&mut self, now: DateTime<Utc>) {
        let cutoff = now - Duration::seconds(self.window_secs);
        self.history.retain(|_, entries| {
            entries.retain(|ts| *ts > cutoff);
            !entries.is_empty()
        });
        self.tripped_until.retain(|_, &mut until| now < until);
    }
}

/// Lifetime mode for a JIT grant: fixed TTL (default 15m) or bound to an active session.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum JitGrantDuration {
    /// Time-bounded grant in seconds (clamped to `30..=3600`, default 900s = 15 minutes).
    TimedSecs(i64),
    /// Session-scoped grant active until explicitly revoked via `revoke_session` / `revoke` / `revoke_all`
    /// (capped at 24 hours as a safety ceiling).
    Session { session_id: String },
}

impl Default for JitGrantDuration {
    fn default() -> Self {
        Self::TimedSecs(JitGrant::DEFAULT_TTL_SECS)
    }
}

/// Rich creation options for `JitGrantManager::grant_with_options`.
#[derive(Debug, Clone, Default)]
pub struct JitGrantOptions {
    pub scope: PolicyScope,
    /// Requested max risk level (hard-clamped to `RiskLevel::Controlled`; `HighRisk` is never allowed).
    pub max_risk: Option<RiskLevel>,
    pub duration: JitGrantDuration,
    /// Optional command prefixes permitted under this grant (e.g. `["systemctl reload", "docker restart"]`).
    /// Empty means any controlled command within the grant's scope and path boundaries is permitted.
    pub command_prefixes: Vec<String>,
    pub allowed_paths: Vec<String>,
    pub source: Option<String>,
    pub reason: Option<String>,
    pub max_writes_per_min: Option<u32>,
}

#[derive(Debug, Clone, Default)]
struct JitGrantMeta {
    command_prefixes: Vec<String>,
    session_id: Option<String>,
}

/// In-memory manager for active JIT grants, session/command-prefix constraints,
/// single/host/session/panic-all revocation, and sliding-window write-rate circuit breakers.
#[derive(Debug, Default)]
pub struct JitGrantRegistry {
    grants: HashMap<Uuid, JitGrant>,
    meta: HashMap<Uuid, JitGrantMeta>,
    write_history: HashMap<Uuid, Vec<DateTime<Utc>>>,
    host_breaker: WriteRateBreaker,
}

/// Canonical alias matching domain terminology for the in-memory JIT + breaker manager.
pub type JitGrantManager = JitGrantRegistry;

impl JitGrantRegistry {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn with_host_breaker(host_breaker: WriteRateBreaker) -> Self {
        Self {
            host_breaker,
            ..Self::default()
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn grant(
        &mut self,
        scope: PolicyScope,
        ttl_secs: Option<i64>,
        allowed_paths: Vec<String>,
        source: Option<String>,
        reason: Option<String>,
        max_writes_per_min: Option<u32>,
        now: DateTime<Utc>,
    ) -> JitGrant {
        self.grant_with_options(
            JitGrantOptions {
                scope,
                max_risk: Some(RiskLevel::Controlled),
                duration: JitGrantDuration::TimedSecs(
                    ttl_secs.unwrap_or(JitGrant::DEFAULT_TTL_SECS),
                ),
                command_prefixes: Vec::new(),
                allowed_paths,
                source,
                reason,
                max_writes_per_min,
            },
            now,
        )
    }

    /// Creates a JIT grant with optional risk ceiling (hard-clamped to `<= Controlled`),
    /// command-prefix restriction, path restriction, and either 15m TTL or session lifetime.
    pub fn grant_with_options(
        &mut self,
        options: JitGrantOptions,
        now: DateTime<Utc>,
    ) -> JitGrant {
        // Hard invariant: JIT grants NEVER exceed Controlled (L2).
        let clamped_risk = options
            .max_risk
            .unwrap_or(RiskLevel::Controlled)
            .min(RiskLevel::Controlled);

        let (ttl, session_id) = match options.duration {
            JitGrantDuration::TimedSecs(secs) => (secs.clamp(30, 3600), None),
            JitGrantDuration::Session { session_id } => {
                let cleaned = session_id.trim().to_string();
                let sid = if cleaned.is_empty() {
                    None
                } else {
                    Some(cleaned)
                };
                (SESSION_GRANT_MAX_TTL_SECS, sid)
            }
        };

        let command_prefixes: Vec<String> = options
            .command_prefixes
            .into_iter()
            .map(|p| p.trim().to_string())
            .filter(|p| !p.is_empty())
            .collect();

        let grant = JitGrant {
            id: Uuid::new_v4(),
            scope: options.scope,
            max_risk: clamped_risk,
            allowed_paths: options.allowed_paths,
            source: options.source,
            reason: options.reason,
            created_at: now,
            expires_at: now + Duration::seconds(ttl),
            revoked_at: None,
            max_writes_per_min: options
                .max_writes_per_min
                .unwrap_or(JitGrant::DEFAULT_MAX_WRITES_PER_MIN)
                .clamp(1, 120),
        };

        self.meta.insert(
            grant.id,
            JitGrantMeta {
                command_prefixes,
                session_id,
            },
        );
        self.grants.insert(grant.id, grant.clone());
        grant
    }

    /// Convenience helper for granting host-scoped JIT access with optional command prefixes
    /// and timed (15m) or session-level duration.
    pub fn grant_for_host(
        &mut self,
        host_name_or_id: impl Into<String>,
        max_risk: RiskLevel,
        command_prefixes: Vec<String>,
        duration: JitGrantDuration,
        now: DateTime<Utc>,
    ) -> JitGrant {
        self.grant_with_options(
            JitGrantOptions {
                scope: PolicyScope::Host {
                    host: host_name_or_id.into(),
                },
                max_risk: Some(max_risk),
                duration,
                command_prefixes,
                ..JitGrantOptions::default()
            },
            now,
        )
    }

    pub fn get(&self, id: Uuid) -> Option<&JitGrant> {
        self.grants.get(&id)
    }

    pub fn command_prefixes(&self, id: Uuid) -> &[String] {
        self.meta
            .get(&id)
            .map(|m| m.command_prefixes.as_slice())
            .unwrap_or(&[])
    }

    pub fn session_id(&self, id: Uuid) -> Option<&str> {
        self.meta.get(&id).and_then(|m| m.session_id.as_deref())
    }

    pub fn active_grants(&self, now: DateTime<Utc>) -> Vec<JitGrant> {
        self.grants
            .values()
            .filter(|g| g.is_active_at(now))
            .cloned()
            .collect()
    }

    pub fn active_grants_for_host(&self, host: &Host, now: DateTime<Utc>) -> Vec<JitGrant> {
        self.grants
            .values()
            .filter(|g| g.is_active_at(now) && scope_matches_host(&g.scope, host))
            .cloned()
            .collect()
    }

    pub fn active_grants_for_session(&self, session_id: &str, now: DateTime<Utc>) -> Vec<JitGrant> {
        let needle = session_id.trim();
        self.grants
            .values()
            .filter(|g| {
                g.is_active_at(now)
                    && self
                        .session_id(g.id)
                        .is_some_and(|sid| sid.eq_ignore_ascii_case(needle))
            })
            .cloned()
            .collect()
    }

    /// Checks whether a grant's optional `command_prefixes` constraint permits `command`.
    /// Every command segment separated by `;`, `&&`, `||`, `|`, `\n` must match an allowed prefix
    /// so chained commands cannot piggyback on a whitelisted prefix.
    pub fn grant_matches_command(&self, grant_id: Uuid, command: &str) -> bool {
        let prefixes = self.command_prefixes(grant_id);
        if prefixes.is_empty() {
            return true;
        }
        let segments = split_command_segments_simple(command);
        if segments.is_empty() {
            return false;
        }
        segments.iter().all(|seg| {
            let trimmed = seg.trim();
            prefixes
                .iter()
                .any(|prefix| command_segment_matches_prefix(trimmed, prefix))
        })
    }

    pub fn revoke(&mut self, id: Uuid, now: DateTime<Utc>) -> bool {
        if let Some(grant) = self.grants.get_mut(&id) {
            if grant.revoked_at.is_none() {
                grant.revoked_at = Some(now);
                return true;
            }
        }
        false
    }

    /// Revokes every active grant whose scope matches `host`.
    pub fn revoke_for_host(&mut self, host: &Host, now: DateTime<Utc>) -> usize {
        let mut count = 0usize;
        for grant in self.grants.values_mut() {
            if grant.is_active_at(now) && scope_matches_host(&grant.scope, host) {
                grant.revoked_at = Some(now);
                count += 1;
            }
        }
        count
    }

    /// Revokes every active grant tied to `session_id` (e.g. when a session disconnects).
    pub fn revoke_session(&mut self, session_id: &str, now: DateTime<Utc>) -> usize {
        let needle = session_id.trim();
        let target_ids: Vec<Uuid> = self
            .grants
            .values()
            .filter(|g| {
                g.is_active_at(now)
                    && self
                        .session_id(g.id)
                        .is_some_and(|sid| sid.eq_ignore_ascii_case(needle))
            })
            .map(|g| g.id)
            .collect();

        for id in &target_ids {
            if let Some(grant) = self.grants.get_mut(id) {
                grant.revoked_at = Some(now);
            }
        }
        target_ids.len()
    }

    /// Emergency panic stop: immediately revokes every active JIT grant.
    pub fn revoke_all(&mut self, now: DateTime<Utc>) -> usize {
        let mut count = 0usize;
        for grant in self.grants.values_mut() {
            if grant.is_active_at(now) {
                grant.revoked_at = Some(now);
                count += 1;
            }
        }
        count
    }

    /// Records a JIT-approved write and trips the per-grant write-rate circuit breaker if the
    /// sliding 60s window exceeds `grant.max_writes_per_min`, auto-revoking the grant.
    /// Returns `true` when the circuit breaker tripped.
    pub fn record_write_and_check_breaker(&mut self, grant_id: Uuid, now: DateTime<Utc>) -> bool {
        let Some(limit) = self
            .grants
            .get(&grant_id)
            .filter(|g| g.is_active_at(now))
            .map(|g| g.max_writes_per_min as usize)
        else {
            return false;
        };

        let cutoff = now - Duration::seconds(DEFAULT_WRITE_RATE_WINDOW_SECS);
        let history = self.write_history.entry(grant_id).or_default();
        history.retain(|ts| *ts > cutoff);
        history.push(now);

        if history.len() > limit {
            if let Some(grant) = self.grants.get_mut(&grant_id) {
                grant.revoked_at = Some(now);
            }
            return true;
        }
        false
    }

    /// Records a write against the host-level sliding-window circuit breaker (covers Dev/Staging
    /// auto-allows and CountdownAuto writes even when no JIT grant is active).
    pub fn record_host_write(&mut self, host_id: Uuid, now: DateTime<Utc>) -> WriteRateStatus {
        self.host_breaker.record_write(host_id, now)
    }

    pub fn is_host_breaker_tripped(&self, host_id: Uuid, now: DateTime<Utc>) -> bool {
        self.host_breaker.is_tripped(host_id, now)
    }

    pub fn reset_host_breaker(&mut self, host_id: Uuid) {
        self.host_breaker.reset(host_id);
    }

    /// Removes expired/revoked grant records and stale sliding-window timestamps.
    pub fn prune_inactive(&mut self, now: DateTime<Utc>) -> usize {
        let before = self.grants.len();
        self.grants.retain(|id, g| {
            let keep = g.is_active_at(now);
            if !keep {
                self.meta.remove(id);
                self.write_history.remove(id);
            }
            keep
        });
        self.host_breaker.prune(now);
        before.saturating_sub(self.grants.len())
    }

    /// Evaluates the full 4D policy matrix using this manager's active JIT grants (including
    /// command-prefix constraints) AND the host-level write-rate circuit breaker.
    /// When the host write-rate breaker is tripped, any auto-allowed mutating operation
    /// (`Allow` or `CountdownAuto`) is forcefully upgraded to `PolicyEffect::Ask`.
    pub fn evaluate_policy(&self, ctx: &PolicyContext<'_>) -> PolicyDecision {
        let mut eligible_grants: Vec<JitGrant> = self
            .grants
            .values()
            .filter(|g| g.is_active_at(ctx.now) && self.grant_matches_command(g.id, ctx.command))
            .cloned()
            .collect();

        // Include any caller-supplied grants not managed by this registry.
        for g in ctx.active_grants {
            if !self.grants.contains_key(&g.id) && g.is_active_at(ctx.now) {
                eligible_grants.push(g.clone());
            }
        }

        let effective_ctx = PolicyContext {
            host: ctx.host,
            action: ctx.action,
            command: ctx.command,
            risk: ctx.risk,
            target_paths: ctx.target_paths,
            custom_rules: ctx.custom_rules,
            active_grants: &eligible_grants,
            source: ctx.source,
            active_watchers: ctx.active_watchers,
            now: ctx.now,
        };

        let mut decision = evaluate_policy(&effective_ctx);

        if decision.effective_risk >= RiskLevel::Controlled
            && decision.effect.is_auto_allow()
            && self.is_host_breaker_tripped(ctx.host.id, ctx.now)
        {
            decision.effect = PolicyEffect::Ask;
            decision.countdown_secs = None;
            decision.jit_grant_id = None;
            decision.matched_rule = Some("circuit_breaker:write_rate".into());
            decision.reason = format!(
                "write-rate circuit breaker tripped for host '{}'; explicit human approval required",
                ctx.host.name
            );
        }

        decision
    }
}

pub(super) fn grant_allows_paths(grant: &JitGrant, target_paths: &[String]) -> bool {
    if grant.allowed_paths.is_empty() {
        return true;
    }
    if target_paths.is_empty() {
        return true;
    }
    target_paths.iter().all(|raw| {
        let norm = normalize_posix_path(raw);
        grant.allowed_paths.iter().any(|allowed| {
            let allowed_norm = normalize_posix_path(allowed);
            !allowed_norm.is_empty() && path_matches_prefix(&norm, &allowed_norm)
        })
    })
}

fn command_segment_matches_prefix(segment: &str, prefix: &str) -> bool {
    let seg_lower = segment.trim().to_ascii_lowercase();
    let pref_lower = prefix.trim().to_ascii_lowercase();
    if pref_lower.is_empty() {
        return true;
    }
    if !seg_lower.starts_with(&pref_lower) {
        return false;
    }
    let rest = &seg_lower[pref_lower.len()..];
    rest.is_empty() || rest.starts_with(char::is_whitespace)
}
