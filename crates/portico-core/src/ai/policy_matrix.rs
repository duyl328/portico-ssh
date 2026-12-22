mod jit;
mod path_guard;
mod shell_scan;
#[cfg(test)]
mod tests;

use chrono::{DateTime, Utc};
use portico_protocol::{
    Host, HostTier, JitGrant, PolicyEffect, PolicyRule, PolicyScope, RiskLevel,
};
use uuid::Uuid;

use crate::ai::sudo_exec::command_requires_sudo;

pub use jit::{
    DEFAULT_WRITE_RATE_COOLDOWN_SECS, DEFAULT_WRITE_RATE_MAX_WRITES,
    DEFAULT_WRITE_RATE_WINDOW_SECS, JitGrantDuration, JitGrantManager, JitGrantOptions,
    JitGrantRegistry, WriteRateBreaker, WriteRateStatus,
};
pub use path_guard::{
    PathViolation, check_write_path, inspect_write_path, is_protected_system_path,
    normalize_posix_path,
};
pub use shell_scan::{extract_write_paths_from_command, is_destructive_operation};

/// Default L2 countdown auto-approval duration in seconds when an approval watcher is connected.
pub const DEFAULT_COUNTDOWN_SECS: u64 = 5;

/// High-level operation category evaluated by the 4D policy engine (Host × Command × Path × JIT).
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

/// Input context for evaluating a single operation against the 4D policy matrix.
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

/// Evaluates the 4D policy matrix:
/// 1. Host path sandbox (built-in protected system paths, `deny_paths`, `allowed_write_paths`)
/// 2. ReadOnly host mutation guard
/// 3. Scoped `PolicyRule` precedence (`Host > Tag > Group > Tier > Global`, stricter effect breaks ties)
/// 4. `HostTier` default matrix fallback + Layer-3 JIT exemption
/// 5. Unbreakable hard safety locks (L3 `HighRisk`, `sudo`, `Prod`/`Hardware` destructive ops)
///    and headless no-watcher countdown safety floor.
pub fn evaluate_policy(ctx: &PolicyContext<'_>) -> PolicyDecision {
    let needs_sudo = command_requires_sudo(ctx.command);
    let extracted_cmd_paths = if matches!(ctx.action, PolicyActionKind::Exec | PolicyActionKind::ExecStart) {
        extract_write_paths_from_command(ctx.command)
    } else {
        Vec::new()
    };
    let destructive_op = is_destructive_operation(ctx.action, ctx.command);
    let prod_or_hw_destructive =
        matches!(ctx.host.tier, HostTier::Prod | HostTier::Hardware) && destructive_op;

    let mut effective_risk = ctx.risk;
    if (ctx.action.is_write_action() || !extracted_cmd_paths.is_empty())
        && effective_risk < RiskLevel::Controlled
    {
        effective_risk = RiskLevel::Controlled;
    }
    if needs_sudo || prod_or_hw_destructive {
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

    // 2. Path-boundary sandbox across explicit target_paths and extracted shell write targets.
    let mut paths_to_check: Vec<String> = ctx.target_paths.to_vec();
    paths_to_check.extend(extracted_cmd_paths);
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

    // 3. Base effect from HostTier × effective_risk fallback matrix.
    let mut effect = default_tier_effect(ctx.host.tier, effective_risk);
    let mut matched_rule = Some(format!("tier:{}", ctx.host.tier.as_str()));
    let mut reason = format!(
        "tier '{}' with {:?} risk resolved to '{}'",
        ctx.host.tier.as_str(),
        effective_risk,
        effect.as_str()
    );

    // 4. Custom scoped PolicyRules (`Host > Tag > Group > Tier > Global`; stricter effect breaks ties).
    let lower_cmd = ctx.command.to_ascii_lowercase();
    let mut best_effect_rule: Option<(u8, PolicyEffect, &PolicyRule)> = None;
    let mut best_risk_rule: Option<(u8, RiskLevel, &PolicyRule)> = None;

    for rule in ctx.custom_rules {
        let pat = rule.pattern.trim().to_ascii_lowercase();
        if pat.is_empty() || !lower_cmd.contains(&pat) || !scope_matches_host(&rule.scope, ctx.host)
        {
            continue;
        }
        let spec = rule.scope.specificity();
        if rule.risk_level > effective_risk {
            effective_risk = rule.risk_level;
            effect = effect.max(default_tier_effect(ctx.host.tier, effective_risk));
            let replace_risk = match best_risk_rule {
                None => true,
                Some((best_spec, best_risk, _)) => {
                    rule.risk_level > best_risk
                        || (rule.risk_level == best_risk && spec > best_spec)
                }
            };
            if replace_risk {
                best_risk_rule = Some((spec, rule.risk_level, rule));
            }
        }
        if let Some(rule_effect) = rule.effect {
            let replace = match best_effect_rule {
                None => true,
                Some((best_spec, best_eff, _)) => {
                    spec > best_spec || (spec == best_spec && rule_effect > best_eff)
                }
            };
            if replace {
                best_effect_rule = Some((spec, rule_effect, rule));
            }
        }
    }

    if let Some((_, rule_effect, rule)) = best_effect_rule {
        effect = rule_effect;
        matched_rule = Some(format!("rule:{}", rule.pattern));
        reason = rule
            .reason
            .clone()
            .unwrap_or_else(|| format!("matched scoped policy rule '{}'", rule.pattern));
    } else if let Some((_, _, rule)) = best_risk_rule {
        matched_rule = Some(format!("rule:{}", rule.pattern));
        reason = rule
            .reason
            .clone()
            .unwrap_or_else(|| format!("risk escalated by policy rule '{}'", rule.pattern));
    }

    // 5. Layer 3: Active JIT grant (ONLY for L2 Controlled, never L3/sudo/Prod-Hardware destructive/Deny/HandoverOnly).
    let mut jit_grant_id = None;
    if effective_risk == RiskLevel::Controlled
        && !needs_sudo
        && !prod_or_hw_destructive
        && matches!(effect, PolicyEffect::Ask | PolicyEffect::CountdownAuto)
    {
        if let Some(grant) = ctx.active_grants.iter().find(|g| {
            g.is_active_at(ctx.now)
                && g.allows_risk(effective_risk)
                && scope_matches_host(&g.scope, ctx.host)
                && g.source
                    .as_deref()
                    .is_none_or(|src| ctx.source.is_some_and(|c| c.eq_ignore_ascii_case(src)))
                && jit::grant_allows_paths(g, &paths_to_check)
        }) {
            effect = PolicyEffect::Allow;
            jit_grant_id = Some(grant.id);
            matched_rule = Some(format!("jit:{}", grant.id));
            reason = format!("auto-approved by active JIT grant {}", grant.id);
        }
    }

    // 6. Hard safety lock: L3 HighRisk, sudo, and Prod/Hardware destructive operations
    // NEVER silently auto-approve or countdown auto-approve.
    if effective_risk == RiskLevel::HighRisk || needs_sudo || prod_or_hw_destructive {
        if effect.is_auto_allow() {
            jit_grant_id = None;
            if ctx.host.tier == HostTier::Hardware && !needs_sudo {
                effect = PolicyEffect::HandoverOnly;
                reason =
                    "hardware high-risk/destructive operation requires interactive terminal handover"
                        .into();
            } else {
                effect = PolicyEffect::Ask;
                reason = if needs_sudo {
                    "sudo/privilege escalation requires explicit human approval".into()
                } else if prod_or_hw_destructive {
                    "destructive operation on prod/hardware host requires explicit human approval"
                        .into()
                } else {
                    "high-risk (L3) operation requires explicit human approval".into()
                };
            }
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
