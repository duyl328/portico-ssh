use std::collections::HashMap;

use chrono::{DateTime, Duration, Utc};
use portico_protocol::{
    Host, HostTier, JitGrant, PolicyEffect, PolicyRule, PolicyScope, RiskLevel,
};
use uuid::Uuid;

use crate::ai::sudo_exec::command_requires_sudo;

/// Default L2 countdown auto-approval duration in seconds when an approval watcher is connected.
pub const DEFAULT_COUNTDOWN_SECS: u64 = 5;

/// Protected system path prefixes that AI writes must never modify regardless of host tier or JIT.
const PROTECTED_SYSTEM_PREFIXES: &[&str] = &[
    "/etc",
    "/boot",
    "/sys",
    "/proc",
    "/dev",
    "/sbin",
    "/bin",
    "/usr/bin",
    "/usr/sbin",
    "/lib",
    "/lib64",
    "/System",
];

/// High-level operation category evaluated by the 3D policy engine (Host × Command × Path).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PolicyActionKind {
    Exec,
    ExecStart,
    FsPatch,
    FsUndo,
    Sync,
    SftpWrite,
    SftpDelete,
    Tunnel,
}

impl PolicyActionKind {
    pub const fn is_write_action(self) -> bool {
        matches!(
            self,
            Self::FsPatch | Self::FsUndo | Self::Sync | Self::SftpWrite | Self::SftpDelete
        )
    }
}

/// Input context for evaluating a single operation against the 3D policy matrix.
#[derive(Debug, Clone)]
pub struct PolicyContext<'a> {
    pub host: &'a Host,
    pub action: PolicyActionKind,
    pub command: &'a str,
    pub risk: RiskLevel,
    pub target_paths: &'a [String],
    pub custom_rules: &'a [PolicyRule],
    pub active_grants: &'a [JitGrant],
    pub source: Option<&'a str>,
    /// Number of actively connected approval UI / CLI watchers.
    /// Safety floor: when `0`, `PolicyEffect::CountdownAuto` MUST degrade to `PolicyEffect::Ask`.
    pub active_watchers: usize,
    pub now: DateTime<Utc>,
}

/// Deterministic decision produced by `evaluate_policy`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PolicyDecision {
    pub effect: PolicyEffect,
    pub effective_risk: RiskLevel,
    pub host_tier: HostTier,
    pub countdown_secs: Option<u64>,
    pub matched_rule: Option<String>,
    pub requires_touch_id: bool,
    pub reason: String,
    pub jit_grant_id: Option<Uuid>,
}

/// Default HostTier × RiskLevel matrix before custom rules, path checks, JIT, or watcher floors.
pub const fn default_tier_effect(tier: HostTier, risk: RiskLevel) -> PolicyEffect {
    match (tier, risk) {
        (_, RiskLevel::ReadOnly) => PolicyEffect::Allow,
        (HostTier::Dev, RiskLevel::Controlled) => PolicyEffect::Allow,
        (HostTier::Staging, RiskLevel::Controlled) => PolicyEffect::CountdownAuto,
        (HostTier::Prod, RiskLevel::Controlled) => PolicyEffect::Ask,
        (HostTier::Hardware, RiskLevel::Controlled) => PolicyEffect::Ask,
        (HostTier::ReadOnly, RiskLevel::Controlled) => PolicyEffect::Deny,
        (HostTier::ReadOnly, RiskLevel::HighRisk) => PolicyEffect::Deny,
        (HostTier::Hardware, RiskLevel::HighRisk) => PolicyEffect::HandoverOnly,
        (HostTier::Dev | HostTier::Staging | HostTier::Prod, RiskLevel::HighRisk) => {
            PolicyEffect::Ask
        }
    }
}

/// Normalizes a POSIX-like remote path by collapsing `.` and `..` segments and redundant slashes.
pub fn normalize_posix_path(raw: &str) -> String {
    let trimmed = raw.trim().trim_matches(['\'', '"']);
    if trimmed.is_empty() {
        return String::new();
    }
    let normalized_sep = trimmed.replace('\\', "/");
    let is_abs = normalized_sep.starts_with('/');
    let starts_tilde = normalized_sep == "~" || normalized_sep.starts_with("~/");

    let mut stack: Vec<&str> = Vec::new();
    let rest = if starts_tilde {
        normalized_sep.strip_prefix("~/").unwrap_or("")
    } else {
        normalized_sep.as_str()
    };

    for seg in rest.split('/') {
        match seg {
            "" | "." => {}
            ".." => {
                if !stack.is_empty() && stack.last() != Some(&"..") {
                    stack.pop();
                } else if !is_abs {
                    stack.push("..");
                }
            }
            other => stack.push(other),
        }
    }

    if is_abs {
        if stack.is_empty() {
            "/".into()
        } else {
            format!("/{}", stack.join("/"))
        }
    } else if starts_tilde {
        if stack.is_empty() {
            "~".into()
        } else {
            format!("~/{}", stack.join("/"))
        }
    } else if stack.is_empty() {
        ".".into()
    } else {
        stack.join("/")
    }
}

/// Returns true if `raw_path` refers to a protected system directory or SSH credential directory.
pub fn is_protected_system_path(raw_path: &str) -> bool {
    let norm = normalize_posix_path(raw_path);
    if norm.is_empty() || norm == "/dev/null" {
        return false;
    }
    // Block any path touching `.ssh` (e.g. `~/.ssh/authorized_keys`, `/root/.ssh/id_ed25519`, `.ssh/config`).
    if norm.split('/').any(|seg| seg == ".ssh") {
        return true;
    }
    PROTECTED_SYSTEM_PREFIXES
        .iter()
        .any(|prefix| path_matches_prefix(&norm, prefix))
}

/// Validates whether a write to `raw_path` is permitted by built-in system guards and host path policy.
pub fn check_write_path(host: &Host, raw_path: &str) -> Result<(), String> {
    let norm = normalize_posix_path(raw_path);
    if norm.is_empty() {
        return Ok(());
    }
    if is_protected_system_path(&norm) {
        return Err(format!(
            "blocked write to protected system path '{norm}'"
        ));
    }
    for denied in &host.security_policy.deny_paths {
        let denied_norm = normalize_posix_path(denied);
        if !denied_norm.is_empty() && path_matches_prefix(&norm, &denied_norm) {
            return Err(format!(
                "blocked write to denied path '{norm}' (matched deny_paths '{denied_norm}')"
            ));
        }
    }
    if !host.security_policy.allowed_write_paths.is_empty() {
        let permitted = host.security_policy.allowed_write_paths.iter().any(|allowed| {
            let allowed_norm = normalize_posix_path(allowed);
            !allowed_norm.is_empty() && path_matches_prefix(&norm, &allowed_norm)
        });
        if !permitted {
            return Err(format!(
                "blocked write outside allowed_write_paths: '{norm}'"
            ));
        }
    }
    Ok(())
}

/// Extracts probable write-destination paths from a shell command (redirections and mutating file ops).
pub fn extract_write_paths_from_command(command: &str) -> Vec<String> {
    let mut paths = Vec::new();

    // 1. Scan shell redirections (`>`, `>>`) outside single quotes.
    let chars: Vec<char> = command.chars().collect();
    let mut in_single = false;
    let mut in_double = false;
    let mut escaped = false;
    let mut i = 0;
    while i < chars.len() {
        let ch = chars[i];
        if escaped {
            escaped = false;
            i += 1;
            continue;
        }
        if ch == '\\' && !in_single {
            escaped = true;
            i += 1;
            continue;
        }
        if ch == '\'' && !in_double {
            in_single = !in_single;
            i += 1;
            continue;
        }
        if ch == '"' && !in_single {
            in_double = !in_double;
            i += 1;
            continue;
        }
        if !in_single && !in_double && ch == '>' {
            let mut j = i + 1;
            if chars.get(j) == Some(&'>') {
                j += 1;
            }
            while j < chars.len() && chars[j].is_ascii_whitespace() {
                j += 1;
            }
            let start = j;
            while j < chars.len()
                && !chars[j].is_ascii_whitespace()
                && !matches!(chars[j], ';' | '|' | '&' | '\n')
            {
                j += 1;
            }
            if j > start {
                let target: String = chars[start..j].iter().collect();
                let cleaned = target.trim_matches(['\'', '"']);
                if !cleaned.is_empty()
                    && cleaned != "/dev/null"
                    && !cleaned.starts_with('&')
                {
                    paths.push(cleaned.to_string());
                }
            }
            i = j;
            continue;
        }
        i += 1;
    }

    // 2. Scan mutating file commands per segment (`tee`, `cp`, `mv`, `rm`, `sed -i`, `touch`, `dd of=`).
    for seg in split_command_segments_simple(command) {
        let tokens = tokenize_command_simple(&seg);
        let mut idx = 0;
        while idx < tokens.len() && is_env_tok(&tokens[idx]) {
            idx += 1;
        }
        if idx >= tokens.len() {
            continue;
        }
        // Unwrap leading sudo so `sudo tee /etc/foo` still extracts `/etc/foo`.
        let mut cmd = base_name(&tokens[idx]);
        if matches!(cmd, "sudo" | "doas") {
            idx += 1;
            while idx < tokens.len() && tokens[idx].starts_with('-') {
                idx += 1;
            }
            if idx >= tokens.len() {
                continue;
            }
            cmd = base_name(&tokens[idx]);
        }
        let args = &tokens[idx + 1..];
        match cmd {
            "tee" | "rm" | "rmdir" | "unlink" | "shred" | "touch" | "mkdir" | "truncate" => {
                for arg in args {
                    if !arg.starts_with('-') {
                        paths.push(arg.clone());
                    }
                }
            }
            "cp" | "mv" | "ln" | "install" => {
                if let Some(dest) = args.iter().rev().find(|a| !a.starts_with('-')) {
                    paths.push(dest.clone());
                }
            }
            "chmod" | "chown" | "chgrp" => {
                let positional: Vec<&String> =
                    args.iter().filter(|a| !a.starts_with('-')).collect();
                if positional.len() >= 2 {
                    for p in &positional[1..] {
                        paths.push((*p).clone());
                    }
                }
            }
            "sed" if args.iter().any(|a| a == "-i" || a.starts_with("-i")) => {
                if let Some(dest) = args.iter().rev().find(|a| !a.starts_with('-')) {
                    paths.push(dest.clone());
                }
            }
            "dd" => {
                for arg in args {
                    if let Some(of) = arg.strip_prefix("of=") {
                        if !of.is_empty() {
                            paths.push(of.to_string());
                        }
                    }
                }
            }
            _ => {}
        }
    }

    paths
}

/// Checks whether a `PolicyScope` matches the given `Host`.
pub fn scope_matches_host(scope: &PolicyScope, host: &Host) -> bool {
    match scope {
        PolicyScope::Global => true,
        PolicyScope::Tier { tier } => host.tier == *tier,
        PolicyScope::Group { group } => host
            .group
            .as_deref()
            .is_some_and(|g| g.eq_ignore_ascii_case(group.trim())),
        PolicyScope::Tag { tag } => host
            .tags
            .iter()
            .any(|t| t.eq_ignore_ascii_case(tag.trim())),
        PolicyScope::Host { host: target } => {
            let needle = target.trim();
            host.id.to_string().eq_ignore_ascii_case(needle)
                || host.name.eq_ignore_ascii_case(needle)
                || host
                    .alias
                    .as_deref()
                    .is_some_and(|a| a.eq_ignore_ascii_case(needle))
        }
    }
}

/// Evaluates the 3D policy matrix (Host × Command × Path) + custom rules + JIT + safety invariants.
pub fn evaluate_policy(ctx: &PolicyContext<'_>) -> PolicyDecision {
    let needs_sudo = command_requires_sudo(ctx.command);
    let mut effective_risk = ctx.risk;
    if ctx.action.is_write_action() && effective_risk < RiskLevel::Controlled {
        effective_risk = RiskLevel::Controlled;
    }
    if needs_sudo {
        effective_risk = RiskLevel::HighRisk;
    }

    // 1. ReadOnly host tier blocks every mutating action unconditionally.
    if ctx.host.tier == HostTier::ReadOnly && effective_risk != RiskLevel::ReadOnly {
        return PolicyDecision {
            effect: PolicyEffect::Deny,
            effective_risk,
            host_tier: ctx.host.tier,
            countdown_secs: None,
            matched_rule: Some("tier:read_only".into()),
            requires_touch_id: false,
            reason: format!(
                "host '{}' is configured as read_only; mutating operations are denied",
                ctx.host.name
            ),
            jit_grant_id: None,
        };
    }

    // 2. Path-boundary dimension across explicit target_paths and shell write targets.
    let mut paths_to_check: Vec<String> = ctx.target_paths.to_vec();
    if matches!(ctx.action, PolicyActionKind::Exec | PolicyActionKind::ExecStart) {
        paths_to_check.extend(extract_write_paths_from_command(ctx.command));
    }
    if effective_risk != RiskLevel::ReadOnly || !paths_to_check.is_empty() {
        for raw_path in &paths_to_check {
            if let Err(err) = check_write_path(ctx.host, raw_path) {
                return PolicyDecision {
                    effect: PolicyEffect::Deny,
                    effective_risk: effective_risk.max(RiskLevel::HighRisk),
                    host_tier: ctx.host.tier,
                    countdown_secs: None,
                    matched_rule: Some("path_boundary".into()),
                    requires_touch_id: false,
                    reason: err,
                    jit_grant_id: None,
                };
            }
        }
    }

    // 3. Base effect from HostTier × effective_risk matrix.
    let mut effect = default_tier_effect(ctx.host.tier, effective_risk);
    let mut matched_rule = Some(format!("tier:{}", ctx.host.tier.as_str()));
    let mut reason = format!(
        "tier '{}' with {:?} risk resolved to '{}'",
        ctx.host.tier.as_str(),
        effective_risk,
        effect.as_str()
    );

    // 4. Custom scoped PolicyRules (highest scope specificity wins; stricter effect wins ties).
    let lower_cmd = ctx.command.to_ascii_lowercase();
    let mut best_rule: Option<(u8, PolicyEffect, &PolicyRule)> = None;
    for rule in ctx.custom_rules {
        let pat = rule.pattern.trim().to_ascii_lowercase();
        if pat.is_empty() || !lower_cmd.contains(&pat) || !scope_matches_host(&rule.scope, ctx.host)
        {
            continue;
        }
        if rule.risk_level > effective_risk {
            effective_risk = rule.risk_level;
            effect = effect.max(default_tier_effect(ctx.host.tier, effective_risk));
        }
        if let Some(rule_effect) = rule.effect {
            let spec = rule.scope.specificity();
            let replace = match best_rule {
                None => true,
                Some((best_spec, best_eff, _)) => {
                    spec > best_spec || (spec == best_spec && rule_effect > best_eff)
                }
            };
            if replace {
                best_rule = Some((spec, rule_effect, rule));
            }
        }
    }
    if let Some((_, rule_effect, rule)) = best_rule {
        effect = rule_effect;
        matched_rule = Some(format!("rule:{}", rule.pattern));
        reason = rule
            .reason
            .clone()
            .unwrap_or_else(|| format!("matched scoped policy rule '{}'", rule.pattern));
    }

    // 5. Layer 3: Active JIT grant (ONLY for L2 Controlled, never L3/sudo/Deny/HandoverOnly).
    let mut jit_grant_id = None;
    if effective_risk == RiskLevel::Controlled
        && !needs_sudo
        && matches!(effect, PolicyEffect::Ask | PolicyEffect::CountdownAuto)
    {
        if let Some(grant) = ctx.active_grants.iter().find(|g| {
            g.is_active_at(ctx.now)
                && g.allows_risk(effective_risk)
                && scope_matches_host(&g.scope, ctx.host)
                && g.source
                    .as_deref()
                    .is_none_or(|src| ctx.source.is_some_and(|c| c.eq_ignore_ascii_case(src)))
                && grant_allows_paths(g, &paths_to_check)
        }) {
            effect = PolicyEffect::Allow;
            jit_grant_id = Some(grant.id);
            matched_rule = Some(format!("jit:{}", grant.id));
            reason = format!("auto-approved by active JIT grant {}", grant.id);
        }
    }

    // 6. Hard safety invariant: L3 HighRisk and sudo NEVER silently or countdown auto-approve.
    if effective_risk == RiskLevel::HighRisk || needs_sudo {
        if effect.is_auto_allow() {
            effect = PolicyEffect::Ask;
            reason = if needs_sudo {
                "sudo/privilege escalation requires explicit human approval".into()
            } else {
                "high-risk (L3) operation requires explicit human approval".into()
            };
        }
    }

    let requires_touch_id =
        needs_sudo && ctx.host.security_policy.touch_id_sudo_enabled && effect == PolicyEffect::Ask;

    // 7. No-watcher safety floor: CountdownAuto MUST degrade to Ask when no watcher is attached.
    let countdown_secs = if effect == PolicyEffect::CountdownAuto {
        if ctx.active_watchers == 0 {
            effect = PolicyEffect::Ask;
            reason.push_str(" (no active approval watcher; degraded from countdown_auto to ask)");
            None
        } else {
            Some(
                ctx.host
                    .security_policy
                    .countdown_secs
                    .unwrap_or(DEFAULT_COUNTDOWN_SECS)
                    .clamp(1, 60),
            )
        }
    } else {
        None
    };

    PolicyDecision {
        effect,
        effective_risk,
        host_tier: ctx.host.tier,
        countdown_secs,
        matched_rule,
        requires_touch_id,
        reason,
        jit_grant_id,
    }
}

/// In-memory registry managing active JIT grants, emergency revocation, and write-rate circuit breakers.
#[derive(Debug, Default)]
pub struct JitGrantRegistry {
    grants: HashMap<Uuid, JitGrant>,
    write_history: HashMap<Uuid, Vec<DateTime<Utc>>>,
}

impl JitGrantRegistry {
    pub fn new() -> Self {
        Self::default()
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
        let ttl = ttl_secs
            .unwrap_or(JitGrant::DEFAULT_TTL_SECS)
            .clamp(30, 3600);
        let grant = JitGrant {
            id: Uuid::new_v4(),
            scope,
            // Hard invariant: JIT grants never exceed Controlled (L2).
            max_risk: RiskLevel::Controlled,
            allowed_paths,
            source,
            reason,
            created_at: now,
            expires_at: now + Duration::seconds(ttl),
            revoked_at: None,
            max_writes_per_min: max_writes_per_min
                .unwrap_or(JitGrant::DEFAULT_MAX_WRITES_PER_MIN)
                .clamp(1, 120),
        };
        self.grants.insert(grant.id, grant.clone());
        grant
    }

    pub fn active_grants(&self, now: DateTime<Utc>) -> Vec<JitGrant> {
        self.grants
            .values()
            .filter(|g| g.is_active_at(now))
            .cloned()
            .collect()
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

    /// Records a JIT-approved write and trips the write-rate circuit breaker if the sliding 60s
    /// window exceeds `grant.max_writes_per_min`, auto-revoking the grant.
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

        let cutoff = now - Duration::seconds(60);
        let history = self.write_history.entry(grant_id).or_default();
        history.retain(|ts| *ts >= cutoff);
        history.push(now);

        if history.len() > limit {
            if let Some(grant) = self.grants.get_mut(&grant_id) {
                grant.revoked_at = Some(now);
            }
            return true;
        }
        false
    }
}

fn grant_allows_paths(grant: &JitGrant, target_paths: &[String]) -> bool {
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

fn path_matches_prefix(normalized_path: &str, normalized_prefix: &str) -> bool {
    if normalized_prefix == "/" {
        return normalized_path.starts_with('/');
    }
    let clean_prefix = normalized_prefix.trim_end_matches('/');
    normalized_path == clean_prefix
        || normalized_path
            .strip_prefix(clean_prefix)
            .is_some_and(|rest| rest.starts_with('/'))
}

fn base_name(token: &str) -> &str {
    token.rsplit('/').next().unwrap_or(token)
}

fn is_env_tok(token: &str) -> bool {
    if let Some((k, _)) = token.split_once('=') {
        !k.is_empty() && k.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_')
    } else {
        false
    }
}

fn split_command_segments_simple(cmd: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut in_single = false;
    let mut in_double = false;
    let mut escaped = false;
    for ch in cmd.chars() {
        if escaped {
            cur.push(ch);
            escaped = false;
            continue;
        }
        if ch == '\\' && !in_single {
            cur.push(ch);
            escaped = true;
            continue;
        }
        if ch == '\'' && !in_double {
            in_single = !in_single;
            cur.push(ch);
            continue;
        }
        if ch == '"' && !in_single {
            in_double = !in_double;
            cur.push(ch);
            continue;
        }
        if !in_single && !in_double && matches!(ch, ';' | '|' | '&' | '\n') {
            if !cur.trim().is_empty() {
                out.push(std::mem::take(&mut cur));
            } else {
                cur.clear();
            }
            continue;
        }
        cur.push(ch);
    }
    if !cur.trim().is_empty() {
        out.push(cur);
    }
    out
}

fn tokenize_command_simple(seg: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut in_single = false;
    let mut in_double = false;
    for ch in seg.chars() {
        match ch {
            '\'' if !in_double => in_single = !in_single,
            '"' if !in_single => in_double = !in_double,
            c if c.is_ascii_whitespace() && !in_single && !in_double => {
                if !cur.is_empty() {
                    out.push(std::mem::take(&mut cur));
                }
            }
            _ => cur.push(ch),
        }
    }
    if !cur.is_empty() {
        out.push(cur);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalizes_paths_and_detects_protected_boundaries() {
        assert_eq!(normalize_posix_path("/srv/app/../../etc/passwd"), "/etc/passwd");
        assert_eq!(normalize_posix_path("~/.ssh/authorized_keys"), "~/.ssh/authorized_keys");
        assert!(is_protected_system_path("/etc/hosts"));
        assert!(is_protected_system_path("/srv/app/../../etc/nginx/nginx.conf"));
        assert!(is_protected_system_path("~/.ssh/authorized_keys"));
        assert!(is_protected_system_path("/home/ops/.ssh/id_ed25519"));
        assert!(!is_protected_system_path("/etcetera/app.conf"));
        assert!(!is_protected_system_path("/srv/app/config.toml"));
        assert!(!is_protected_system_path("/dev/null"));
    }

    #[test]
    fn extracts_redirection_and_file_mutation_targets() {
        let p1 = extract_write_paths_from_command("echo x > /etc/hosts");
        assert_eq!(p1, vec!["/etc/hosts"]);
        let p2 = extract_write_paths_from_command("cat key.pub | tee -a ~/.ssh/authorized_keys");
        assert_eq!(p2, vec!["~/.ssh/authorized_keys"]);
        let p3 = extract_write_paths_from_command("cp /tmp/a /etc/nginx/nginx.conf");
        assert_eq!(p3, vec!["/etc/nginx/nginx.conf"]);
    }
}
