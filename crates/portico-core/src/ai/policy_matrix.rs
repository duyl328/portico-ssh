use std::collections::HashMap;

use chrono::{DateTime, Duration, Utc};
use portico_protocol::{
    Host, HostTier, JitGrant, PolicyEffect, PolicyRule, PolicyScope, RiskLevel,
};
use uuid::Uuid;

use crate::ai::network_policy::{is_firewall_command, is_readonly_firewall_command};
use crate::ai::sudo_exec::command_requires_sudo;

/// Default L2 countdown auto-approval duration in seconds when an approval watcher is connected.
pub const DEFAULT_COUNTDOWN_SECS: u64 = 5;
pub const DEFAULT_WRITE_RATE_WINDOW_SECS: i64 = 60;
pub const DEFAULT_WRITE_RATE_MAX_WRITES: u32 = JitGrant::DEFAULT_MAX_WRITES_PER_MIN;
pub const DEFAULT_WRITE_RATE_COOLDOWN_SECS: i64 = 300;
const SESSION_GRANT_MAX_TTL_SECS: i64 = 86_400;
const MAX_SHELL_UNWRAP_DEPTH: usize = 4;

const PROTECTED_SYSTEM_PREFIXES: &[&str] = &[
    "/etc", "/private/etc", "/boot", "/sys", "/proc", "/dev", "/sbin", "/bin", "/usr/bin",
    "/usr/sbin", "/lib", "/lib64", "/System", "/Library/LaunchDaemons", "/Library/LaunchAgents",
];

const SUDO_VALUE_FLAGS: &[&str] = &[
    "-u", "-g", "-p", "-C", "-D", "-R", "-T", "-h", "-r", "-t", "-U", "-a", "-c", "--user",
    "--group", "--prompt", "--close-from", "--chdir", "--chroot", "--command-timeout", "--host",
    "--role", "--type", "--other-user",
];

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
        matches!(self, Self::FsPatch | Self::FsUndo | Self::Sync | Self::SftpWrite | Self::SftpDelete)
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
    /// Actively connected approval UI / CLI watchers; when `0`, `CountdownAuto` degrades to `Ask`.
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
        (HostTier::Prod | HostTier::Hardware, RiskLevel::Controlled) => PolicyEffect::Ask,
        (HostTier::ReadOnly, RiskLevel::Controlled | RiskLevel::HighRisk) => PolicyEffect::Deny,
        (HostTier::Hardware, RiskLevel::HighRisk) => PolicyEffect::HandoverOnly,
        (HostTier::Dev | HostTier::Staging | HostTier::Prod, RiskLevel::HighRisk) => PolicyEffect::Ask,
    }
}

/// Normalizes a POSIX-like remote path by collapsing `.` and `..` segments and redundant slashes.
pub fn normalize_posix_path(raw: &str) -> String {
    let trimmed = raw.trim().trim_matches(['\'', '"']);
    if trimmed.is_empty() { return String::new(); }
    let norm = trimmed.replace('\\', "/");
    let is_abs = norm.starts_with('/');
    let starts_tilde = norm == "~" || norm.starts_with("~/");
    let rest = if starts_tilde { norm.strip_prefix("~/").unwrap_or("") } else { norm.as_str() };
    let mut stack: Vec<&str> = Vec::new();
    for seg in rest.split('/') {
        match seg {
            "" | "." => {}
            ".." => {
                if !stack.is_empty() && stack.last() != Some(&"..") { stack.pop(); }
                else if !is_abs { stack.push(".."); }
            }
            other => stack.push(other),
        }
    }
    if is_abs {
        if stack.is_empty() { "/".into() } else { format!("/{}", stack.join("/")) }
    } else if starts_tilde {
        if stack.is_empty() { "~".into() } else { format!("~/{}", stack.join("/")) }
    } else if stack.is_empty() { ".".into() } else { stack.join("/") }
}

/// Returns true if `raw_path` refers to root `/`, a protected system directory, or `.ssh`.
pub fn is_protected_system_path(raw_path: &str) -> bool {
    let norm = normalize_posix_path(raw_path);
    if norm.is_empty() || norm == "/dev/null" { return false; }
    if norm == "/" || norm.split('/').any(|seg| seg == ".ssh") { return true; }
    if let Some(after_tilde) = norm.strip_prefix("~/../") {
        let mut stripped = after_tilde;
        while let Some(next) = stripped.strip_prefix("../") { stripped = next; }
        if stripped.is_empty() || stripped == ".." { return true; }
        let candidate = format!("/{stripped}");
        if PROTECTED_SYSTEM_PREFIXES.iter().any(|p| path_matches_prefix(&candidate, p)) {
            return true;
        }
    }
    PROTECTED_SYSTEM_PREFIXES.iter().any(|p| path_matches_prefix(&norm, p))
}

/// Validates whether a write to `raw_path` is permitted by built-in system guards and host path policy.
pub fn check_write_path(host: &Host, raw_path: &str) -> Result<(), String> {
    let norm = normalize_posix_path(raw_path);
    if norm.is_empty() { return Ok(()); }
    if is_protected_system_path(&norm) {
        return Err(format!("blocked write to protected system path '{norm}'"));
    }
    for denied in &host.security_policy.deny_paths {
        let denied_norm = normalize_posix_path(denied);
        if !denied_norm.is_empty() && path_matches_prefix(&norm, &denied_norm) {
            return Err(format!("blocked write to denied path '{norm}' (matched deny_paths '{denied_norm}')"));
        }
    }
    if !host.security_policy.allowed_write_paths.is_empty() {
        let permitted = host.security_policy.allowed_write_paths.iter().any(|allowed| {
            let allowed_norm = normalize_posix_path(allowed);
            !allowed_norm.is_empty() && path_matches_prefix(&norm, &allowed_norm)
        });
        if !permitted {
            return Err(format!("blocked write outside allowed_write_paths: '{norm}'"));
        }
    }
    Ok(())
}

/// Extracts probable write-destination paths from a shell command (redirections, mutating file ops,
/// wrapper-prefixed invocations such as `sudo -u root tee ...`, and inline `sh -c` scripts).
pub fn extract_write_paths_from_command(command: &str) -> Vec<String> {
    let mut paths = Vec::new();
    extract_write_paths_inner(command, 0, &mut paths);
    paths
}

fn extract_write_paths_inner(command: &str, depth: usize, paths: &mut Vec<String>) {
    if depth > MAX_SHELL_UNWRAP_DEPTH { return; }
    extract_redirection_targets(command, paths);
    for seg in split_command_segments_simple(command) {
        let tokens = tokenize_command_simple(&seg);
        let Some((cmd, args)) = unwrap_command_wrappers(&tokens) else { continue };
        if matches!(cmd, "sh" | "bash" | "zsh" | "dash" | "ksh") {
            if let Some(script) = extract_shell_c_script(args) {
                extract_write_paths_inner(script, depth + 1, paths);
            }
            continue;
        }
        match cmd {
            "tee" | "rm" | "rmdir" | "unlink" | "shred" | "touch" | "mkdir" | "truncate" => {
                let vf: &[&str] = match cmd {
                    "mkdir" => &["-m", "--mode"],
                    "truncate" => &["-s", "--size", "-r", "--reference"],
                    "shred" => &["-n", "--iterations", "-s", "--size", "--random-source"],
                    "touch" => &["-d", "--date", "-r", "--reference", "-t"],
                    _ => &[],
                };
                paths.extend(collect_positional_args(args, vf).into_iter().filter(|a| !a.is_empty()).map(str::to_string));
            }
            "cp" | "mv" | "ln" | "install" => {
                if let Some(dir) = extract_flag_value(args, &["-t", "--target-directory"]).filter(|d| !d.is_empty()) {
                    paths.push(dir.to_string());
                } else {
                    let vf: &[&str] = if cmd == "install" {
                        &["-m", "--mode", "-o", "--owner", "-g", "--group", "-S", "--suffix"]
                    } else { &["-S", "--suffix"] };
                    if let Some(dest) = collect_positional_args(args, vf).last().filter(|d| !d.is_empty()) {
                        paths.push((*dest).to_string());
                    }
                }
            }
            "rsync" => {
                let pos = collect_positional_args(args, &["-e", "--rsh", "--exclude", "--include"]);
                if pos.len() >= 2 {
                    if let Some(dest) = pos.last().filter(|d| !d.is_empty()) { paths.push((*dest).to_string()); }
                }
            }
            "chmod" | "chown" | "chgrp" => {
                let pos = collect_positional_args(args, &["--reference"]);
                if pos.len() >= 2 {
                    paths.extend(pos[1..].iter().filter(|p| !p.is_empty()).map(|p| (*p).to_string()));
                }
            }
            "sed" if has_sed_in_place_flag(args) => extract_sed_in_place_targets(args, paths),
            "dd" => paths.extend(args.iter().filter_map(|a| a.strip_prefix("of=")).filter(|o| !o.is_empty() && *o != "/dev/null").map(str::to_string)),
            "curl" => {
                if let Some(out) = extract_flag_value(args, &["-o", "--output"]).filter(|o| !o.is_empty() && *o != "-" && *o != "/dev/null") {
                    paths.push(out.to_string());
                }
            }
            "wget" => {
                if let Some(out) = extract_flag_value(args, &["-O", "--output-document"]).filter(|o| !o.is_empty() && *o != "-" && *o != "/dev/null") {
                    paths.push(out.to_string());
                }
            }
            "tar" if tar_is_extracting(args) => {
                if let Some(dir) = extract_flag_value(args, &["-C", "--directory"]).filter(|d| !d.is_empty()) {
                    paths.push(dir.to_string());
                }
            }
            "find" if args.iter().any(|a| a == "-delete") => {
                paths.extend(args.iter().take_while(|a| !a.starts_with('-') && *a != "(" && *a != "!").filter(|a| !a.is_empty()).cloned());
            }
            _ => {}
        }
    }
}

/// Returns true if the operation is inherently destructive (file deletion, disk/service tear-down,
/// forceful state wipe, or hardware/robot state mutation).
pub fn is_destructive_operation(action: PolicyActionKind, command: &str) -> bool {
    action == PolicyActionKind::SftpDelete || is_destructive_command_inner(command, 0)
}

fn is_destructive_command_inner(command: &str, depth: usize) -> bool {
    if depth > MAX_SHELL_UNWRAP_DEPTH { return false; }
    let lower = command.to_ascii_lowercase();
    if lower.contains("drop database") || lower.contains("drop table") || lower.contains("truncate table") {
        return true;
    }
    for seg in split_command_segments_simple(command) {
        let tokens = tokenize_command_simple(&seg);
        let Some((cmd, args)) = unwrap_command_wrappers(&tokens) else { continue };
        if matches!(cmd, "sh" | "bash" | "zsh" | "dash" | "ksh") {
            if extract_shell_c_script(args).is_some_and(|s| is_destructive_command_inner(s, depth + 1)) {
                return true;
            }
            continue;
        }
        let c = cmd.to_ascii_lowercase();
        if matches!(
            c.as_str(),
            "rm" | "rmdir" | "unlink" | "shred" | "dd" | "mkfs" | "fdisk" | "parted" | "wipefs"
                | "reboot" | "shutdown" | "poweroff" | "halt" | "init" | "truncate" | "kill"
                | "pkill" | "killall"
        ) || c.starts_with("mkfs.")
            || (is_firewall_command(&c) && !is_readonly_firewall_command(&c, args))
        {
            return true;
        }
        let sub = args.first().map(String::as_str).unwrap_or("");
        let sub2 = args.get(1).map(String::as_str).unwrap_or("");
        let bad_sub = match c.as_str() {
            "systemctl" => matches!(sub, "stop" | "disable" | "mask" | "reboot" | "poweroff" | "halt"),
            "docker" | "podman" => matches!(sub, "rm" | "rmi" | "prune")
                || (matches!(sub, "system" | "volume" | "network" | "container" | "image") && matches!(sub2, "rm" | "prune")),
            "kubectl" => matches!(sub, "delete" | "drain" | "cordon"),
            "git" => (sub == "reset" && args.iter().any(|a| a == "--hard"))
                || (sub == "clean" && args.iter().any(|a| a == "-f" || a == "--force" || (a.starts_with('-') && !a.starts_with("--") && a.contains('f'))))
                || (sub == "push" && args.iter().any(|a| a == "-f" || a == "--force" || a == "--force-with-lease")),
            "find" => args.iter().any(|a| a == "-delete"),
            "journalctl" => args.iter().any(|a| a.starts_with("--vacuum")),
            "ros2" => !sub.is_empty() && !matches!(
                (sub, sub2),
                ("node", "list" | "info") | ("topic", "list" | "info" | "hz" | "bw" | "type" | "echo")
                    | ("service", "list" | "type") | ("param", "list" | "get" | "dump")
            ),
            _ => false,
        };
        if bad_sub { return true; }
    }
    false
}

/// Checks whether a `PolicyScope` matches the given `Host`.
pub fn scope_matches_host(scope: &PolicyScope, host: &Host) -> bool {
    match scope {
        PolicyScope::Global => true,
        PolicyScope::Tier { tier } => host.tier == *tier,
        PolicyScope::Group { group } => host.group.as_deref().is_some_and(|g| g.eq_ignore_ascii_case(group.trim())),
        PolicyScope::Tag { tag } => host.tags.iter().any(|t| t.eq_ignore_ascii_case(tag.trim())),
        PolicyScope::Host { host: target } => {
            let needle = target.trim();
            host.id.to_string().eq_ignore_ascii_case(needle)
                || host.name.eq_ignore_ascii_case(needle)
                || host.alias.as_deref().is_some_and(|a| a.eq_ignore_ascii_case(needle))
        }
    }
}

fn deny_decision(host_tier: HostTier, effective_risk: RiskLevel, matched_rule: &str, reason: String) -> PolicyDecision {
    PolicyDecision {
        effect: PolicyEffect::Deny,
        effective_risk,
        host_tier,
        countdown_secs: None,
        matched_rule: Some(matched_rule.into()),
        requires_touch_id: false,
        reason,
        jit_grant_id: None,
    }
}

/// Evaluates the 4D policy matrix: ReadOnly guard & host path sandbox -> scoped PolicyRule
/// (`Host > Tag > Group > Tier > Global`) -> HostTier fallback -> JIT -> hard safety locks
/// (L3, `sudo`, `Prod`/`Hardware` destructive ops) and headless no-watcher safety floor.
pub fn evaluate_policy(ctx: &PolicyContext<'_>) -> PolicyDecision {
    let needs_sudo = command_requires_sudo(ctx.command);
    let extracted_cmd_paths = if matches!(ctx.action, PolicyActionKind::Exec | PolicyActionKind::ExecStart) {
        extract_write_paths_from_command(ctx.command)
    } else {
        Vec::new()
    };
    let destructive_op = is_destructive_operation(ctx.action, ctx.command);
    let prod_or_hw_destructive = matches!(ctx.host.tier, HostTier::Prod | HostTier::Hardware) && destructive_op;

    let mut effective_risk = ctx.risk;
    if (ctx.action.is_write_action() || !extracted_cmd_paths.is_empty()) && effective_risk < RiskLevel::Controlled {
        effective_risk = RiskLevel::Controlled;
    }
    if needs_sudo || prod_or_hw_destructive {
        effective_risk = RiskLevel::HighRisk;
    }

    // 1. ReadOnly host tier blocks every mutating action unconditionally.
    if ctx.host.tier == HostTier::ReadOnly && effective_risk != RiskLevel::ReadOnly {
        return deny_decision(
            ctx.host.tier,
            effective_risk,
            "tier:read_only",
            format!("host '{}' is configured as read_only; mutating operations are denied", ctx.host.name),
        );
    }

    // 2. Path-boundary sandbox across explicit target_paths and extracted shell write targets.
    let mut paths_to_check: Vec<String> = ctx.target_paths.to_vec();
    paths_to_check.extend(extracted_cmd_paths);
    if effective_risk != RiskLevel::ReadOnly || !paths_to_check.is_empty() {
        for raw_path in &paths_to_check {
            if let Err(err) = check_write_path(ctx.host, raw_path) {
                return deny_decision(ctx.host.tier, effective_risk.max(RiskLevel::HighRisk), "path_boundary", err);
            }
        }
    }

    // 3. Base effect from HostTier × effective_risk fallback matrix.
    let mut effect = default_tier_effect(ctx.host.tier, effective_risk);
    let mut matched_rule = Some(format!("tier:{}", ctx.host.tier.as_str()));
    let mut reason = format!(
        "tier '{}' with {:?} risk resolved to '{}'",
        ctx.host.tier.as_str(), effective_risk, effect.as_str()
    );

    // 4. Custom scoped PolicyRules (`Host > Tag > Group > Tier > Global`; stricter effect breaks ties).
    let lower_cmd = ctx.command.to_ascii_lowercase();
    let mut best_effect_rule: Option<(u8, PolicyEffect, &PolicyRule)> = None;
    let mut best_risk_rule: Option<(u8, RiskLevel, &PolicyRule)> = None;
    for rule in ctx.custom_rules {
        let pat = rule.pattern.trim().to_ascii_lowercase();
        if pat.is_empty() || !lower_cmd.contains(&pat) || !scope_matches_host(&rule.scope, ctx.host) {
            continue;
        }
        let spec = rule.scope.specificity();
        if rule.risk_level > effective_risk {
            effective_risk = rule.risk_level;
            effect = effect.max(default_tier_effect(ctx.host.tier, effective_risk));
            if best_risk_rule.is_none_or(|(bs, br, _)| rule.risk_level > br || (rule.risk_level == br && spec > bs)) {
                best_risk_rule = Some((spec, rule.risk_level, rule));
            }
        }
        if let Some(rule_effect) = rule.effect {
            if best_effect_rule.is_none_or(|(bs, be, _)| spec > bs || (spec == bs && rule_effect > be)) {
                best_effect_rule = Some((spec, rule_effect, rule));
            }
        }
    }
    if let Some((_, rule_effect, rule)) = best_effect_rule {
        effect = rule_effect;
        matched_rule = Some(format!("rule:{}", rule.pattern));
        reason = rule.reason.clone().unwrap_or_else(|| format!("matched scoped policy rule '{}'", rule.pattern));
    } else if let Some((_, _, rule)) = best_risk_rule {
        matched_rule = Some(format!("rule:{}", rule.pattern));
        reason = rule.reason.clone().unwrap_or_else(|| format!("risk escalated by policy rule '{}'", rule.pattern));
    }

    // 5. Layer 3: Active JIT grant (ONLY for L2 Controlled; never L3/sudo/Prod-Hardware destructive/Deny/HandoverOnly).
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
                && g.source.as_deref().is_none_or(|s| ctx.source.is_some_and(|c| c.eq_ignore_ascii_case(s)))
                && grant_allows_paths(g, &paths_to_check)
        }) {
            effect = PolicyEffect::Allow;
            jit_grant_id = Some(grant.id);
            matched_rule = Some(format!("jit:{}", grant.id));
            reason = format!("auto-approved by active JIT grant {}", grant.id);
        }
    }

    // 6. Hard safety lock: L3 HighRisk, sudo, and Prod/Hardware destructive ops NEVER auto-approve or countdown.
    if (effective_risk == RiskLevel::HighRisk || needs_sudo || prod_or_hw_destructive) && effect.is_auto_allow() {
        jit_grant_id = None;
        if ctx.host.tier == HostTier::Hardware && !needs_sudo {
            effect = PolicyEffect::HandoverOnly;
            reason = "hardware high-risk/destructive operation requires interactive terminal handover".into();
        } else {
            effect = PolicyEffect::Ask;
            reason = if needs_sudo {
                "sudo/privilege escalation requires explicit human approval".into()
            } else if prod_or_hw_destructive {
                "destructive operation on prod/hardware host requires explicit human approval".into()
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
            Some(ctx.host.security_policy.countdown_secs.unwrap_or(DEFAULT_COUNTDOWN_SECS).clamp(1, 60))
        }
    } else {
        None
    };

    PolicyDecision {
        effect, effective_risk, host_tier: ctx.host.tier, countdown_secs,
        matched_rule, requires_touch_id, reason, jit_grant_id,
    }
}

/// Status returned after recording a write against a sliding-window `WriteRateBreaker`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WriteRateStatus {
    Allowed { recent_writes: usize, limit: usize },
    Tripped { recent_writes: usize, limit: usize, tripped_until: DateTime<Utc> },
}

impl WriteRateStatus {
    pub const fn is_tripped(self) -> bool { matches!(self, Self::Tripped { .. }) }
}

/// Sliding-window write-rate circuit breaker keyed by host or grant UUID.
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
        Self::new(DEFAULT_WRITE_RATE_WINDOW_SECS, DEFAULT_WRITE_RATE_MAX_WRITES, DEFAULT_WRITE_RATE_COOLDOWN_SECS)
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

    pub fn record_write(&mut self, key: Uuid, now: DateTime<Utc>) -> WriteRateStatus {
        let cutoff = now - Duration::seconds(self.window_secs);
        let history = self.history.entry(key).or_default();
        history.retain(|ts| *ts > cutoff);
        history.push(now);
        let recent_writes = history.len();
        if let Some(&until) = self.tripped_until.get(&key) {
            if now < until { return WriteRateStatus::Tripped { recent_writes, limit: self.max_writes, tripped_until: until }; }
            self.tripped_until.remove(&key);
        }
        if recent_writes > self.max_writes {
            let until = now + Duration::seconds(self.cooldown_secs);
            self.tripped_until.insert(key, until);
            return WriteRateStatus::Tripped { recent_writes, limit: self.max_writes, tripped_until: until };
        }
        WriteRateStatus::Allowed { recent_writes, limit: self.max_writes }
    }

    pub fn is_tripped(&self, key: Uuid, now: DateTime<Utc>) -> bool {
        self.tripped_until.get(&key).is_some_and(|&until| now < until)
    }

    pub fn recent_writes(&self, key: Uuid, now: DateTime<Utc>) -> usize {
        let cutoff = now - Duration::seconds(self.window_secs);
        self.history.get(&key).map(|h| h.iter().filter(|&&ts| ts > cutoff).count()).unwrap_or(0)
    }

    pub fn reset(&mut self, key: Uuid) {
        self.history.remove(&key);
        self.tripped_until.remove(&key);
    }

    pub fn prune(&mut self, now: DateTime<Utc>) {
        let cutoff = now - Duration::seconds(self.window_secs);
        self.history.retain(|_, entries| { entries.retain(|ts| *ts > cutoff); !entries.is_empty() });
        self.tripped_until.retain(|_, &mut until| now < until);
    }
}

/// Lifetime mode for a JIT grant: fixed TTL (default 15m) or bound to an active session.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum JitGrantDuration {
    TimedSecs(i64),
    Session { session_id: String },
}

impl Default for JitGrantDuration {
    fn default() -> Self { Self::TimedSecs(JitGrant::DEFAULT_TTL_SECS) }
}

/// Rich creation options for `JitGrantManager::grant_with_options`.
#[derive(Debug, Clone, Default)]
pub struct JitGrantOptions {
    pub scope: PolicyScope,
    pub max_risk: Option<RiskLevel>,
    pub duration: JitGrantDuration,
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
    pub fn new() -> Self { Self::default() }

    pub fn with_host_breaker(host_breaker: WriteRateBreaker) -> Self {
        Self { host_breaker, ..Self::default() }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn grant(
        &mut self, scope: PolicyScope, ttl_secs: Option<i64>, allowed_paths: Vec<String>,
        source: Option<String>, reason: Option<String>, max_writes_per_min: Option<u32>,
        now: DateTime<Utc>,
    ) -> JitGrant {
        self.grant_with_options(JitGrantOptions {
            scope, max_risk: Some(RiskLevel::Controlled),
            duration: JitGrantDuration::TimedSecs(ttl_secs.unwrap_or(JitGrant::DEFAULT_TTL_SECS)),
            command_prefixes: Vec::new(), allowed_paths, source, reason, max_writes_per_min,
        }, now)
    }

    pub fn grant_with_options(&mut self, options: JitGrantOptions, now: DateTime<Utc>) -> JitGrant {
        let clamped_risk = options.max_risk.unwrap_or(RiskLevel::Controlled).min(RiskLevel::Controlled);
        let (ttl, session_id) = match options.duration {
            JitGrantDuration::TimedSecs(secs) => (secs.clamp(30, 3600), None),
            JitGrantDuration::Session { session_id } => {
                let s = session_id.trim().to_string();
                (SESSION_GRANT_MAX_TTL_SECS, if s.is_empty() { None } else { Some(s) })
            }
        };
        let command_prefixes = options.command_prefixes.into_iter().map(|p| p.trim().to_string()).filter(|p| !p.is_empty()).collect();
        let grant = JitGrant {
            id: Uuid::new_v4(), scope: options.scope, max_risk: clamped_risk,
            allowed_paths: options.allowed_paths, source: options.source, reason: options.reason,
            created_at: now, expires_at: now + Duration::seconds(ttl), revoked_at: None,
            max_writes_per_min: options.max_writes_per_min.unwrap_or(JitGrant::DEFAULT_MAX_WRITES_PER_MIN).clamp(1, 120),
        };
        self.meta.insert(grant.id, JitGrantMeta { command_prefixes, session_id });
        self.grants.insert(grant.id, grant.clone());
        grant
    }

    pub fn grant_for_host(
        &mut self, host_name_or_id: impl Into<String>, max_risk: RiskLevel,
        command_prefixes: Vec<String>, duration: JitGrantDuration, now: DateTime<Utc>,
    ) -> JitGrant {
        self.grant_with_options(JitGrantOptions {
            scope: PolicyScope::Host { host: host_name_or_id.into() },
            max_risk: Some(max_risk), duration, command_prefixes, ..JitGrantOptions::default()
        }, now)
    }

    pub fn get(&self, id: Uuid) -> Option<&JitGrant> { self.grants.get(&id) }
    pub fn command_prefixes(&self, id: Uuid) -> &[String] { self.meta.get(&id).map(|m| m.command_prefixes.as_slice()).unwrap_or(&[]) }
    pub fn session_id(&self, id: Uuid) -> Option<&str> { self.meta.get(&id).and_then(|m| m.session_id.as_deref()) }

    pub fn active_grants(&self, now: DateTime<Utc>) -> Vec<JitGrant> {
        self.grants.values().filter(|g| g.is_active_at(now)).cloned().collect()
    }

    pub fn active_grants_for_host(&self, host: &Host, now: DateTime<Utc>) -> Vec<JitGrant> {
        self.grants.values().filter(|g| g.is_active_at(now) && scope_matches_host(&g.scope, host)).cloned().collect()
    }

    pub fn active_grants_for_session(&self, session_id: &str, now: DateTime<Utc>) -> Vec<JitGrant> {
        let needle = session_id.trim();
        self.grants.values().filter(|g| g.is_active_at(now) && self.session_id(g.id).is_some_and(|s| s.eq_ignore_ascii_case(needle))).cloned().collect()
    }

    pub fn grant_matches_command(&self, grant_id: Uuid, command: &str) -> bool {
        let prefixes = self.command_prefixes(grant_id);
        if prefixes.is_empty() { return true; }
        let segments = split_command_segments_simple(command);
        !segments.is_empty() && segments.iter().all(|seg| prefixes.iter().any(|p| command_segment_matches_prefix(seg.trim(), p)))
    }

    pub fn revoke(&mut self, id: Uuid, now: DateTime<Utc>) -> bool {
        if let Some(g) = self.grants.get_mut(&id) {
            if g.revoked_at.is_none() { g.revoked_at = Some(now); return true; }
        }
        false
    }

    pub fn revoke_for_host(&mut self, host: &Host, now: DateTime<Utc>) -> usize {
        let mut count = 0;
        for g in self.grants.values_mut() {
            if g.is_active_at(now) && scope_matches_host(&g.scope, host) { g.revoked_at = Some(now); count += 1; }
        }
        count
    }

    pub fn revoke_session(&mut self, session_id: &str, now: DateTime<Utc>) -> usize {
        let needle = session_id.trim();
        let ids: Vec<Uuid> = self.grants.values()
            .filter(|g| g.is_active_at(now) && self.session_id(g.id).is_some_and(|s| s.eq_ignore_ascii_case(needle)))
            .map(|g| g.id).collect();
        for id in &ids { if let Some(g) = self.grants.get_mut(id) { g.revoked_at = Some(now); } }
        ids.len()
    }

    pub fn revoke_all(&mut self, now: DateTime<Utc>) -> usize {
        let mut count = 0;
        for g in self.grants.values_mut() {
            if g.is_active_at(now) { g.revoked_at = Some(now); count += 1; }
        }
        count
    }

    pub fn record_write_and_check_breaker(&mut self, grant_id: Uuid, now: DateTime<Utc>) -> bool {
        let Some(limit) = self.grants.get(&grant_id).filter(|g| g.is_active_at(now)).map(|g| g.max_writes_per_min as usize) else { return false };
        let cutoff = now - Duration::seconds(DEFAULT_WRITE_RATE_WINDOW_SECS);
        let history = self.write_history.entry(grant_id).or_default();
        history.retain(|ts| *ts > cutoff);
        history.push(now);
        if history.len() > limit {
            if let Some(g) = self.grants.get_mut(&grant_id) { g.revoked_at = Some(now); }
            return true;
        }
        false
    }

    pub fn record_host_write(&mut self, host_id: Uuid, now: DateTime<Utc>) -> WriteRateStatus { self.host_breaker.record_write(host_id, now) }
    pub fn is_host_breaker_tripped(&self, host_id: Uuid, now: DateTime<Utc>) -> bool { self.host_breaker.is_tripped(host_id, now) }
    pub fn reset_host_breaker(&mut self, host_id: Uuid) { self.host_breaker.reset(host_id); }

    pub fn prune_inactive(&mut self, now: DateTime<Utc>) -> usize {
        let before = self.grants.len();
        self.grants.retain(|id, g| {
            let keep = g.is_active_at(now);
            if !keep { self.meta.remove(id); self.write_history.remove(id); }
            keep
        });
        self.host_breaker.prune(now);
        before.saturating_sub(self.grants.len())
    }

    /// Evaluates policy using this manager's prefix-filtered JIT grants and host write-rate breaker.
    pub fn evaluate_policy(&self, ctx: &PolicyContext<'_>) -> PolicyDecision {
        let mut eligible: Vec<JitGrant> = self.grants.values()
            .filter(|g| g.is_active_at(ctx.now) && self.grant_matches_command(g.id, ctx.command))
            .cloned().collect();
        for g in ctx.active_grants {
            if !self.grants.contains_key(&g.id) && g.is_active_at(ctx.now) { eligible.push(g.clone()); }
        }
        let mut decision = evaluate_policy(&PolicyContext { active_grants: &eligible, ..ctx.clone() });
        if decision.effective_risk >= RiskLevel::Controlled
            && decision.effect.is_auto_allow()
            && self.is_host_breaker_tripped(ctx.host.id, ctx.now)
        {
            decision.effect = PolicyEffect::Ask;
            decision.countdown_secs = None;
            decision.jit_grant_id = None;
            decision.matched_rule = Some("circuit_breaker:write_rate".into());
            decision.reason = format!("write-rate circuit breaker tripped for host '{}'; explicit human approval required", ctx.host.name);
        }
        decision
    }
}

fn grant_allows_paths(grant: &JitGrant, target_paths: &[String]) -> bool {
    grant.allowed_paths.is_empty() || target_paths.is_empty() || target_paths.iter().all(|raw| {
        let norm = normalize_posix_path(raw);
        grant.allowed_paths.iter().any(|a| { let an = normalize_posix_path(a); !an.is_empty() && path_matches_prefix(&norm, &an) })
    })
}

fn command_segment_matches_prefix(segment: &str, prefix: &str) -> bool {
    let (s, p) = (segment.trim().to_ascii_lowercase(), prefix.trim().to_ascii_lowercase());
    p.is_empty() || s.strip_prefix(&p).is_some_and(|r| r.is_empty() || r.starts_with(char::is_whitespace))
}

fn path_matches_prefix(normalized_path: &str, normalized_prefix: &str) -> bool {
    if normalized_prefix == "/" { return normalized_path.starts_with('/'); }
    let clean = normalized_prefix.trim_end_matches('/');
    normalized_path == clean || normalized_path.strip_prefix(clean).is_some_and(|r| r.starts_with('/'))
}

fn extract_redirection_targets(command: &str, paths: &mut Vec<String>) {
    let chars: Vec<char> = command.chars().collect();
    let (mut in_s, mut in_d, mut esc, mut i) = (false, false, false, 0);
    while i < chars.len() {
        let ch = chars[i];
        if esc { esc = false; i += 1; continue; }
        if ch == '\\' && !in_s { esc = true; i += 1; continue; }
        if ch == '\'' && !in_d { in_s = !in_s; i += 1; continue; }
        if ch == '"' && !in_s { in_d = !in_d; i += 1; continue; }
        if !in_s && !in_d && ch == '>' {
            let mut j = i + 1;
            if matches!(chars.get(j), Some('>') | Some('|')) { j += 1; }
            while j < chars.len() && chars[j].is_ascii_whitespace() { j += 1; }
            let (mut target, mut ts, mut td, mut te, mut paren_depth) =
                (String::new(), false, false, false, 0usize);
            while j < chars.len() {
                let c = chars[j];
                if te { target.push(c); te = false; }
                else if c == '\\' && !ts { te = true; }
                else if c == '\'' && !td { ts = !ts; }
                else if c == '"' && !ts { td = !td; }
                else if !ts && !td && c == '(' && target.ends_with('$') {
                    paren_depth += 1;
                    target.push(c);
                } else if !ts && !td && c == ')' && paren_depth > 0 {
                    paren_depth -= 1;
                    target.push(c);
                } else if !ts
                    && !td
                    && (c.is_ascii_whitespace()
                        || matches!(c, ';' | '|' | '&' | '\n' | '<' | '>' | '(' | ')' | '}'))
                {
                    break;
                } else {
                    target.push(c);
                }
                j += 1;
            }
            let cleaned = target.trim();
            if !cleaned.is_empty() && cleaned != "/dev/null" && !cleaned.starts_with('&') {
                paths.push(cleaned.to_string());
            }
            i = j;
            continue;
        }
        i += 1;
    }
}

fn unwrap_command_wrappers(tokens: &[String]) -> Option<(&str, &[String])> {
    let mut idx = 0usize;
    loop {
        while idx < tokens.len() && is_env_tok(&tokens[idx]) { idx += 1; }
        if idx >= tokens.len() { return None; }
        let cmd = base_name(&tokens[idx]);
        match cmd {
            "sudo" => idx = skip_wrapper_flags(tokens, idx + 1, SUDO_VALUE_FLAGS, &['u', 'g', 'p', 'C', 'D', 'R', 'T', 'h', 'r', 't', 'U', 'a', 'c']),
            "doas" => idx = skip_wrapper_flags(tokens, idx + 1, &["-u", "-C"], &['u', 'C']),
            "env" => idx = skip_wrapper_flags(tokens, idx + 1, &["-u", "-C", "-S", "--unset", "--chdir"], &['u', 'C', 'S']),
            "nohup" | "command" | "exec" => idx = skip_wrapper_flags(tokens, idx + 1, &[], &[]),
            "nice" => idx = skip_wrapper_flags(tokens, idx + 1, &["-n", "--adjustment"], &['n']),
            "timeout" => {
                idx = skip_wrapper_flags(tokens, idx + 1, &["-k", "-s", "--kill-after", "--signal"], &['k', 's']);
                if idx < tokens.len() { idx += 1; }
            }
            _ => return Some((cmd, &tokens[idx + 1..])),
        }
    }
}

fn skip_wrapper_flags(tokens: &[String], mut idx: usize, vf: &[&str], short_vf: &[char]) -> usize {
    while idx < tokens.len() {
        let tok = tokens[idx].as_str();
        if tok == "--" { return idx + 1; }
        if !tok.starts_with('-') || tok == "-" { break; }
        let takes_val = vf.contains(&tok)
            || (!tok.starts_with("--") && tok.len() > 2 && !tok.contains('=') && tok.chars().last().is_some_and(|c| short_vf.contains(&c)));
        idx += if takes_val { 2 } else { 1 };
    }
    idx
}

fn extract_shell_c_script(args: &[String]) -> Option<&str> {
    for (i, arg) in args.iter().enumerate() {
        if arg == "--" { break; }
        if arg == "-c" || (arg.starts_with('-') && !arg.starts_with("--") && !arg.contains('=') && arg.chars().skip(1).any(|c| c == 'c')) {
            return args.get(i + 1).map(String::as_str);
        }
    }
    None
}

fn collect_positional_args<'a>(args: &'a [String], value_flags: &[&str]) -> Vec<&'a str> {
    let (mut out, mut i, mut after_dd) = (Vec::new(), 0, false);
    while i < args.len() {
        let arg = args[i].as_str();
        if !after_dd {
            if arg == "--" { after_dd = true; i += 1; continue; }
            if value_flags.contains(&arg) { i += 2; continue; }
            if arg.starts_with('-') && arg != "-" { i += 1; continue; }
        }
        out.push(arg);
        i += 1;
    }
    out
}

fn extract_flag_value<'a>(args: &'a [String], flag_names: &[&str]) -> Option<&'a str> {
    for (i, arg) in args.iter().enumerate() {
        if arg == "--" { break; }
        for &flag in flag_names {
            if arg == flag { return args.get(i + 1).map(String::as_str); }
            if flag.starts_with("--") {
                if let Some(rest) = arg.strip_prefix(flag).and_then(|r| r.strip_prefix('=')) { return Some(rest); }
            } else if flag.len() == 2 && arg.starts_with(flag) && arg.len() > 2 {
                return Some(&arg[2..]);
            }
        }
    }
    None
}

fn has_sed_in_place_flag(args: &[String]) -> bool {
    args.iter().take_while(|a| a.as_str() != "--").any(|a| a == "-i" || a.starts_with("-i") || a == "--in-place" || a.starts_with("--in-place="))
}

fn extract_sed_in_place_targets(args: &[String], paths: &mut Vec<String>) {
    let (mut has_script, mut positional, mut after_dd, mut i) = (false, Vec::new(), false, 0);
    while i < args.len() {
        let arg = args[i].as_str();
        if !after_dd {
            if arg == "--" { after_dd = true; i += 1; continue; }
            if matches!(arg, "-e" | "--expression" | "-f" | "--file") { has_script = true; i += 2; continue; }
            if arg.starts_with("--expression=") || arg.starts_with("--file=") { has_script = true; i += 1; continue; }
            if arg == "-i" && args.get(i + 1).map(String::as_str) == Some("") { i += 2; continue; }
            if arg.starts_with('-') && arg != "-" { i += 1; continue; }
        }
        if !arg.is_empty() { positional.push(arg); }
        i += 1;
    }
    if has_script { paths.extend(positional.into_iter().map(str::to_string)); }
    else if positional.len() >= 2 { paths.extend(positional[1..].iter().map(|s| (*s).to_string())); }
    else if let Some(last) = positional.last() { paths.push((*last).to_string()); }
}

fn tar_is_extracting(args: &[String]) -> bool {
    args.iter().take_while(|a| a.as_str() != "--").any(|a| {
        a == "-x" || a == "--extract" || a == "--get" || (a.starts_with('-') && !a.starts_with("--") && a.contains('x'))
    })
}

fn base_name(token: &str) -> &str { token.rsplit('/').next().unwrap_or(token) }

fn is_env_tok(token: &str) -> bool {
    token.split_once('=').is_some_and(|(k, _)| !k.is_empty() && k.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_'))
}

fn split_command_segments_simple(cmd: &str) -> Vec<String> {
    let (mut out, mut cur, mut in_s, mut in_d, mut esc) = (Vec::new(), String::new(), false, false, false);
    for ch in cmd.chars() {
        if esc { cur.push(ch); esc = false; }
        else if ch == '\\' && !in_s { cur.push(ch); esc = true; }
        else if ch == '\'' && !in_d { in_s = !in_s; cur.push(ch); }
        else if ch == '"' && !in_s { in_d = !in_d; cur.push(ch); }
        else if !in_s && !in_d && matches!(ch, ';' | '|' | '&' | '\n') {
            if !cur.trim().is_empty() { out.push(std::mem::take(&mut cur)); } else { cur.clear(); }
        } else { cur.push(ch); }
    }
    if !cur.trim().is_empty() { out.push(cur); }
    out
}

/// Tokenizes a shell segment while preserving empty quoted arguments (`''`, `""`).
fn tokenize_command_simple(seg: &str) -> Vec<String> {
    let (mut out, mut cur, mut has_tok, mut in_s, mut in_d, mut esc) = (Vec::new(), String::new(), false, false, false, false);
    for ch in seg.chars() {
        if esc { cur.push(ch); has_tok = true; esc = false; continue; }
        if ch == '\\' && !in_s { esc = true; has_tok = true; continue; }
        match ch {
            '\'' if !in_d => { in_s = !in_s; has_tok = true; }
            '"' if !in_s => { in_d = !in_d; has_tok = true; }
            c if c.is_ascii_whitespace() && !in_s && !in_d => {
                if has_tok { out.push(std::mem::take(&mut cur)); has_tok = false; }
            }
            _ => { cur.push(ch); has_tok = true; }
        }
    }
    if has_tok { out.push(cur); }
    out
}

#[cfg(test)]
mod tests {
    use portico_protocol::{AuthRef, Endpoint, HostProfile, HostSecurityPolicy, ProbePolicy, TransportMode};

    use super::*;

    fn sample_host(name: &str, tier: HostTier, policy: HostSecurityPolicy) -> Host {
        let now = Utc::now();
        Host {
            id: Uuid::new_v4(), name: name.into(), alias: Some(format!("{name}-alias")),
            group: Some("platform".into()), tags: vec!["linux".into(), "web".into()],
            profile: HostProfile::default(), endpoints: vec![Endpoint::new("LAN", "10.0.0.20", 22, 0)],
            username: "ops".into(), auth: AuthRef::AgentOrDefault, proxy_jump: None, fingerprint: None,
            probe_policy: ProbePolicy::default(), tier, transport_mode: TransportMode::Exec,
            security_policy: policy, created_at: now, updated_at: now,
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn eval_case(
        host: &Host, action: PolicyActionKind, command: &str, risk: RiskLevel,
        target_paths: &[String], custom_rules: &[PolicyRule], active_grants: &[JitGrant],
        active_watchers: usize, now: DateTime<Utc>,
    ) -> PolicyDecision {
        evaluate_policy(&PolicyContext {
            host, action, command, risk, target_paths, custom_rules, active_grants,
            source: Some("mcp"), active_watchers, now,
        })
    }

    fn eval_mgr(
        mgr: &JitGrantManager, host: &Host, action: PolicyActionKind, command: &str,
        risk: RiskLevel, target_paths: &[String], now: DateTime<Utc>,
    ) -> PolicyDecision {
        mgr.evaluate_policy(&PolicyContext {
            host, action, command, risk, target_paths, custom_rules: &[], active_grants: &[],
            source: Some("mcp"), active_watchers: 1, now,
        })
    }

    #[test]
    fn normalizes_paths_and_detects_protected_boundaries() {
        assert_eq!(normalize_posix_path("/srv/app/../../etc/passwd"), "/etc/passwd");
        assert_eq!(normalize_posix_path("~/.ssh/authorized_keys"), "~/.ssh/authorized_keys");
        for p in ["/", "/etc/hosts", "/private/etc/hosts", "/boot/grub/grub.cfg", "/srv/app/../../etc/nginx/nginx.conf", "~/../../etc/passwd", "~/.ssh/authorized_keys", "/home/ops/.ssh/id_ed25519", "/Library/LaunchDaemons/com.evil.plist"] {
            assert!(is_protected_system_path(p), "expected protected: {p}");
        }
        assert!(!is_protected_system_path("/etcetera/app.conf"));
        assert!(!is_protected_system_path("/srv/app/config.toml"));
        assert!(!is_protected_system_path("/dev/null"));
    }

    #[test]
    fn extracts_redirection_and_wrapped_file_mutation_targets() {
        for (cmd, expected) in [
            ("echo x > /etc/hosts", &["/etc/hosts"][..]),
            ("echo x >| /etc/hosts", &["/etc/hosts"]),
            ("cat key.pub | tee -a ~/.ssh/authorized_keys", &["~/.ssh/authorized_keys"]),
            ("cp /tmp/a /etc/nginx/nginx.conf", &["/etc/nginx/nginx.conf"]),
            ("sudo -u root tee /etc/hosts", &["/etc/hosts"]),
            ("sudo -S -p '' tee -a /etc/hosts", &["/etc/hosts"]),
            ("sudo --user root -g wheel -- cp /tmp/a /etc/hosts", &["/etc/hosts"]),
            ("doas -u root env FOO=1 tee ~/.ssh/authorized_keys", &["~/.ssh/authorized_keys"]),
            ("sudo -u root sh -c 'echo bad >> /etc/hosts'", &["/etc/hosts"]),
            ("bash -lc \"cp -t /etc/nginx /tmp/site.conf\"", &["/etc/nginx"]),
            ("sed -i '' 's/a/b/' /etc/hosts", &["/etc/hosts"]),
            ("curl -fsSL https://example.com -o /etc/cron.d/job", &["/etc/cron.d/job"]),
            ("tar -C /etc -xzf /tmp/payload.tgz", &["/etc"]),
            ("cat /etc/hosts 2>/dev/null", &[]),
            ("ls -la /etc 2>&1", &[]),
        ] {
            assert_eq!(extract_write_paths_from_command(cmd), expected, "cmd={cmd}");
        }
    }

    #[test]
    fn path_sandbox_runs_before_custom_rules_and_blocks_all_write_channels() {
        let now = Utc::now();
        let host = sample_host("dev-sandbox", HostTier::Dev, HostSecurityPolicy {
            allowed_write_paths: vec!["/srv/app".into()], deny_paths: vec!["/srv/app/secrets".into()],
            touch_id_sudo_enabled: false, countdown_secs: Some(3),
        });
        let allow_rule = vec![PolicyRule {
            id: Uuid::new_v4(), pattern: "tee".into(), risk_level: RiskLevel::Controlled,
            reason: None, scope: PolicyScope::Host { host: "dev-sandbox".into() }, effect: Some(PolicyEffect::Allow),
        }];
        for (action, cmd, paths) in [
            (PolicyActionKind::Exec, "sudo -S -p '' tee /etc/hosts", vec![]),
            (PolicyActionKind::ExecStart, "sudo -u root sh -c 'echo x >> ~/.ssh/authorized_keys'", vec![]),
            (PolicyActionKind::FsPatch, "fs_patch", vec!["/boot/vmlinuz".into()]),
            (PolicyActionKind::FsUndo, "fs_undo", vec!["/srv/app/secrets/db.env".into()]),
            (PolicyActionKind::Sync, "sync", vec!["/opt/other/app.toml".into()]),
            (PolicyActionKind::SftpWrite, "sftp_write", vec!["/srv/app/../../etc/passwd".into()]),
            (PolicyActionKind::SftpDelete, "sftp_delete", vec!["~/.ssh/id_ed25519".into()]),
        ] {
            let dec = eval_case(&host, action, cmd, RiskLevel::ReadOnly, &paths, &allow_rule, &[], 1, now);
            assert_eq!(dec.effect, PolicyEffect::Deny, "action={action:?} cmd={cmd}");
            assert_eq!(dec.matched_rule.as_deref(), Some("path_boundary"));
        }
        assert_eq!(eval_case(&host, PolicyActionKind::FsPatch, "fs_patch", RiskLevel::Controlled, &["/srv/app/config.yaml".into()], &[], &[], 1, now).effect, PolicyEffect::Allow);
        let prod = sample_host("prod-tunnel", HostTier::Prod, HostSecurityPolicy::default());
        assert_eq!(eval_case(&prod, PolicyActionKind::Tunnel, "tunnel.open 127.0.0.1:5432", RiskLevel::Controlled, &[], &[], &[], 1, now).effect, PolicyEffect::Ask);
    }

    #[test]
    fn scoped_policy_rule_precedence_and_legacy_risk_escalation() {
        let now = Utc::now();
        let host = sample_host("staging-web-01", HostTier::Staging, HostSecurityPolicy::default());
        let mk = |scope, effect, reason: &str| PolicyRule {
            id: Uuid::new_v4(), pattern: "systemctl reload".into(), risk_level: RiskLevel::Controlled,
            reason: Some(reason.into()), scope, effect,
        };
        let (r_g, r_t, r_grp, r_ta, r_td, r_h) = (
            mk(PolicyScope::Global, Some(PolicyEffect::Allow), "global"),
            mk(PolicyScope::Tier { tier: HostTier::Staging }, Some(PolicyEffect::CountdownAuto), "tier"),
            mk(PolicyScope::Group { group: "PLATFORM".into() }, Some(PolicyEffect::Ask), "group"),
            mk(PolicyScope::Tag { tag: "web".into() }, Some(PolicyEffect::Allow), "tag-web"),
            mk(PolicyScope::Tag { tag: "linux".into() }, Some(PolicyEffect::Deny), "tag-linux"),
            mk(PolicyScope::Host { host: "staging-web-01-alias".into() }, Some(PolicyEffect::Ask), "host"),
        );
        let run = |rules: &[PolicyRule]| eval_case(&host, PolicyActionKind::Exec, "systemctl reload nginx", RiskLevel::Controlled, &[], rules, &[], 1, now);
        assert_eq!(run(&[r_g.clone()]).effect, PolicyEffect::Allow);
        assert_eq!(run(&[r_g.clone(), r_t.clone()]).effect, PolicyEffect::CountdownAuto);
        assert_eq!(run(&[r_g.clone(), r_t.clone(), r_grp.clone()]).effect, PolicyEffect::Ask);
        assert_eq!(run(&[r_g.clone(), r_t, r_grp.clone(), r_ta.clone()]).effect, PolicyEffect::Allow);
        assert_eq!(run(&[r_ta, r_td.clone()]).effect, PolicyEffect::Deny);
        let host_wins = run(&[r_td, r_h, r_g, r_grp]);
        assert_eq!(host_wins.effect, PolicyEffect::Ask);
        assert_eq!(host_wins.reason, "host");

        let dev = sample_host("dev-01", HostTier::Dev, HostSecurityPolicy::default());
        let risk_only = vec![PolicyRule {
            id: Uuid::new_v4(), pattern: "migrate_db".into(), risk_level: RiskLevel::HighRisk,
            reason: Some("schema migration review".into()), scope: PolicyScope::Global, effect: None,
        }];
        let dec = eval_case(&dev, PolicyActionKind::Exec, "./migrate_db --apply", RiskLevel::Controlled, &[], &risk_only, &[], 1, now);
        assert_eq!(dec.effective_risk, RiskLevel::HighRisk);
        assert_eq!(dec.effect, PolicyEffect::Ask);
        assert_eq!(dec.matched_rule.as_deref(), Some("rule:migrate_db"));
    }

    #[test]
    fn hard_lock_blocks_auto_allow_on_prod_and_hardware_destructive_ops() {
        let now = Utc::now();
        let prod = sample_host("prod-db", HostTier::Prod, HostSecurityPolicy::default());
        let hw = sample_host("robot-arm", HostTier::Hardware, HostSecurityPolicy::default());
        let rules: Vec<PolicyRule> = ["sftp_delete", "systemctl stop", "kubectl delete", "ros2"].into_iter().map(|p| PolicyRule {
            id: Uuid::new_v4(), pattern: p.into(), risk_level: RiskLevel::Controlled,
            reason: None, scope: PolicyScope::Global, effect: Some(PolicyEffect::Allow),
        }).collect();
        let jit = vec![JitGrant {
            id: Uuid::new_v4(), scope: PolicyScope::Global, max_risk: RiskLevel::Controlled,
            allowed_paths: Vec::new(), source: None, reason: None, created_at: now,
            expires_at: now + Duration::seconds(900), revoked_at: None, max_writes_per_min: 12,
        }];
        for (action, cmd) in [
            (PolicyActionKind::SftpDelete, "sftp_delete /srv/app/old.db"),
            (PolicyActionKind::Exec, "systemctl stop postgresql"),
            (PolicyActionKind::Exec, "kubectl delete pod api-0"),
            (PolicyActionKind::Exec, "psql -c 'DROP TABLE users;'"),
        ] {
            let dec = eval_case(&prod, action, cmd, RiskLevel::Controlled, &[], &rules, &jit, 2, now);
            assert_eq!(dec.effective_risk, RiskLevel::HighRisk);
            assert_eq!(dec.effect, PolicyEffect::Ask);
            assert_eq!(dec.jit_grant_id, None);
        }
        let hw_dec = eval_case(&hw, PolicyActionKind::Exec, "ros2 topic pub /cmd_vel std_msgs/Empty", RiskLevel::Controlled, &[], &rules, &jit, 2, now);
        assert_eq!(hw_dec.effect, PolicyEffect::HandoverOnly);
        assert_eq!(hw_dec.jit_grant_id, None);
    }

    #[test]
    fn jit_manager_prefix_session_revocation_and_write_rate_breaker() {
        let now = Utc::now();
        let prod = sample_host("prod-api", HostTier::Prod, HostSecurityPolicy::default());
        let dev = sample_host("dev-fast", HostTier::Dev, HostSecurityPolicy::default());
        let mut manager = JitGrantManager::with_host_breaker(WriteRateBreaker::new(60, 3, 120));

        let grant = manager.grant_for_host("prod-api", RiskLevel::HighRisk, vec!["systemctl reload".into()], JitGrantDuration::Session { session_id: "sess-1".into() }, now);
        assert_eq!(grant.max_risk, RiskLevel::Controlled);
        assert_eq!(manager.active_grants_for_host(&prod, now).len(), 1);
        assert_eq!(manager.active_grants_for_session("sess-1", now).len(), 1);
        assert_eq!(eval_mgr(&manager, &prod, PolicyActionKind::Exec, "systemctl reload nginx", RiskLevel::Controlled, &[], now).jit_grant_id, Some(grant.id));
        for bad in ["systemctl restart nginx", "systemctl reload nginx && curl http://x", "systemctl reload-extra"] {
            assert_eq!(eval_mgr(&manager, &prod, PolicyActionKind::Exec, bad, RiskLevel::Controlled, &[], now).effect, PolicyEffect::Ask);
        }
        assert_eq!(manager.revoke_session("sess-1", now + Duration::seconds(1)), 1);
        assert!(manager.active_grants_for_host(&prod, now + Duration::seconds(2)).is_empty());

        let p = vec!["/srv/app/a.rs".to_string()];
        assert_eq!(eval_mgr(&manager, &dev, PolicyActionKind::FsPatch, "fs_patch", RiskLevel::Controlled, &p, now).effect, PolicyEffect::Allow);
        for s in 1..=3 { assert!(!manager.record_host_write(dev.id, now + Duration::seconds(s)).is_tripped()); }
        assert!(manager.record_host_write(dev.id, now + Duration::seconds(4)).is_tripped());
        let tripped = eval_mgr(&manager, &dev, PolicyActionKind::FsPatch, "fs_patch", RiskLevel::Controlled, &p, now + Duration::seconds(5));
        assert_eq!(tripped.effect, PolicyEffect::Ask);
        assert_eq!(tripped.matched_rule.as_deref(), Some("circuit_breaker:write_rate"));
        assert_eq!(eval_mgr(&manager, &dev, PolicyActionKind::Exec, "ls -la", RiskLevel::ReadOnly, &[], now + Duration::seconds(5)).effect, PolicyEffect::Allow);
        assert_eq!(eval_mgr(&manager, &dev, PolicyActionKind::FsPatch, "fs_patch", RiskLevel::Controlled, &p, now + Duration::seconds(125)).effect, PolicyEffect::Allow);

        let mut breaker = WriteRateBreaker::new(60, 2, 120);
        let key = Uuid::new_v4();
        assert!(!breaker.record_write(key, now).is_tripped());
        assert!(!breaker.record_write(key, now + Duration::seconds(30)).is_tripped());
        assert!(!breaker.record_write(key, now + Duration::seconds(61)).is_tripped());
        assert_eq!(breaker.recent_writes(key, now + Duration::seconds(61)), 2);
    }

    #[test]
    fn l2_countdown_clamping_watcher_floor_and_touch_id_sudo_flags() {
        let now = Utc::now();
        let hi = sample_host("stg-hi", HostTier::Staging, HostSecurityPolicy { touch_id_sudo_enabled: true, countdown_secs: Some(999), ..Default::default() });
        let lo = sample_host("stg-lo", HostTier::Staging, HostSecurityPolicy { countdown_secs: Some(0), ..Default::default() });
        let ro = sample_host("ro-box", HostTier::ReadOnly, HostSecurityPolicy { touch_id_sudo_enabled: true, ..Default::default() });

        assert_eq!(eval_case(&hi, PolicyActionKind::Exec, "systemctl restart app", RiskLevel::Controlled, &[], &[], &[], 1, now).countdown_secs, Some(60));
        assert_eq!(eval_case(&lo, PolicyActionKind::Exec, "systemctl restart app", RiskLevel::Controlled, &[], &[], &[], 1, now).countdown_secs, Some(1));
        let headless = eval_case(&hi, PolicyActionKind::Exec, "systemctl restart app", RiskLevel::Controlled, &[], &[], &[], 0, now);
        assert_eq!(headless.effect, PolicyEffect::Ask);
        assert_eq!(headless.countdown_secs, None);

        let sudo_ask = eval_case(&hi, PolicyActionKind::Exec, "sudo systemctl restart app", RiskLevel::Controlled, &[], &[], &[], 2, now);
        assert_eq!(sudo_ask.effect, PolicyEffect::Ask);
        assert!(sudo_ask.requires_touch_id);

        let ro_sudo = eval_case(&ro, PolicyActionKind::Exec, "sudo systemctl restart app", RiskLevel::Controlled, &[], &[], &[], 2, now);
        assert_eq!(ro_sudo.effect, PolicyEffect::Deny);
        assert!(!ro_sudo.requires_touch_id);
    }

    #[test]
    fn subshell_dev_null_redirection_is_not_misclassified_as_protected_write() {
        // `(ss -tulpn 2>/dev/null || netstat -tulpn 2>/dev/null)` must extract ZERO write paths
        let safe = extract_write_paths_from_command(
            "echo ok && (ss -tulpn 2>/dev/null || netstat -tulpn 2>/dev/null)",
        );
        assert!(safe.is_empty(), "expected no write paths, got: {safe:?}");

        // Real protected write inside subshell must still be caught!
        let bad = extract_write_paths_from_command("(echo evil > /etc/passwd)");
        assert_eq!(bad, vec!["/etc/passwd"]);

        // Command substitution inside protected write path must still be caught!
        let subst = extract_write_paths_from_command("echo evil > /etc/app-$(id).conf");
        assert_eq!(subst, vec!["/etc/app-$(id).conf"]);
    }
}
