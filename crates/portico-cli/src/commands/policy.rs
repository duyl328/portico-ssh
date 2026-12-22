use std::path::Path;
use std::str::FromStr;
use std::time::{SystemTime, UNIX_EPOCH};

use clap::{Args, Subcommand, ValueEnum};
use portico_core::paths::atomic_write_file;
use portico_core::{AppPaths, CommandStore};
use portico_protocol::{HostTier, JitGrant, PolicyEffect, PolicyRule, PolicyScope, RiskLevel};
use serde_json::{Value, json};
use uuid::Uuid;

use crate::client::{CliError, CliResult, IpcClient};
use crate::commands::cmd::RiskChoice;
use crate::output::print_json;

#[derive(Debug, Clone, Copy, PartialEq, Eq, ValueEnum)]
pub enum PolicyEffectChoice {
    Allow,
    #[value(alias = "countdown_auto", alias = "countdown")]
    CountdownAuto,
    Ask,
    #[value(alias = "handover_only", alias = "handover")]
    HandoverOnly,
    Deny,
}

impl From<PolicyEffectChoice> for PolicyEffect {
    fn from(v: PolicyEffectChoice) -> Self {
        match v {
            PolicyEffectChoice::Allow => PolicyEffect::Allow,
            PolicyEffectChoice::CountdownAuto => PolicyEffect::CountdownAuto,
            PolicyEffectChoice::Ask => PolicyEffect::Ask,
            PolicyEffectChoice::HandoverOnly => PolicyEffect::HandoverOnly,
            PolicyEffectChoice::Deny => PolicyEffect::Deny,
        }
    }
}

/// Parses a `HostTier` string, accepting hyphenated `read-only` in addition to `HostTier::from_str`.
pub fn parse_host_tier(raw: &str) -> Result<HostTier, String> {
    let normalized = raw.trim().replace('-', "_");
    HostTier::from_str(&normalized)
}

/// Parses a CLI `--scope` selector into a typed `PolicyScope`.
///
/// Supported forms:
/// - `global` (or `*`)
/// - `tier:<dev|staging|prod|hardware|read_only>`
/// - `group:<group_name>`
/// - `tag:<tag_name>`
/// - `host:<host_name_or_id>`
/// Both `:` and `=` are accepted as delimiters.
pub fn parse_policy_scope(raw: &str) -> Result<PolicyScope, String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed.eq_ignore_ascii_case("global") || trimmed == "*" {
        return Ok(PolicyScope::Global);
    }
    let sep = trimmed
        .find(':')
        .or_else(|| trimmed.find('='))
        .ok_or_else(|| {
            format!(
                "invalid scope '{raw}' (expected global | tier:<tier> | group:<name> | tag:<name> | host:<host>)"
            )
        })?;
    let (kind, rest) = trimmed.split_at(sep);
    let value = rest[1..].trim();
    if value.is_empty() {
        return Err(format!("scope '{raw}' is missing a target value"));
    }
    match kind.trim().to_ascii_lowercase().as_str() {
        "tier" => Ok(PolicyScope::Tier {
            tier: parse_host_tier(value)?,
        }),
        "group" => Ok(PolicyScope::Group {
            group: value.to_string(),
        }),
        "tag" => Ok(PolicyScope::Tag {
            tag: value.to_string(),
        }),
        "host" => Ok(PolicyScope::Host {
            host: value.to_string(),
        }),
        other => Err(format!(
            "unknown scope kind '{other}' in '{raw}' (expected global|tier|group|tag|host)"
        )),
    }
}

/// Formats a `PolicyScope` in canonical CLI syntax (`global`, `tier:prod`, `host:web-01`, ...).
pub fn format_policy_scope(scope: &PolicyScope) -> String {
    match scope {
        PolicyScope::Global => "global".to_string(),
        PolicyScope::Tier { tier } => format!("tier:{}", tier.as_str()),
        PolicyScope::Group { group } => format!("group:{group}"),
        PolicyScope::Tag { tag } => format!("tag:{tag}"),
        PolicyScope::Host { host } => format!("host:{host}"),
    }
}

#[derive(Debug, Args)]
pub struct PolicyArgs {
    #[command(subcommand)]
    pub action: PolicyAction,
}

#[derive(Debug, Subcommand)]
pub enum PolicyAction {
    /// List custom command safety policy rules (optionally filtered by scope)
    List {
        /// Filter rules by scope (`global`, `tier:prod`, `group:infra`, `tag:gpu`, `host:web-01`)
        #[arg(long)]
        scope: Option<String>,
    },
    /// Add a scoped command safety policy rule (`--scope` + `--effect`)
    Add {
        /// Command substring pattern to match (may also be supplied via `--pattern`)
        #[arg(
            value_name = "PATTERN",
            required_unless_present = "pattern_opt",
            conflicts_with = "pattern_opt"
        )]
        pattern_pos: Option<String>,
        /// Command substring pattern to match
        #[arg(
            long = "pattern",
            value_name = "PATTERN",
            required_unless_present = "pattern_pos"
        )]
        pattern_opt: Option<String>,
        /// Risk classification override (`read-only`, `controlled`, `high-risk`)
        #[arg(long, value_enum)]
        risk: Option<RiskChoice>,
        /// Scope selector (`global`, `tier:<tier>`, `group:<name>`, `tag:<name>`, `host:<host>`)
        #[arg(long, default_value = "global")]
        scope: String,
        /// Enforcement effect override (`allow`, `countdown-auto`, `ask`, `handover-only`, `deny`)
        #[arg(long, value_enum)]
        effect: Option<PolicyEffectChoice>,
        /// Human-readable reason shown in approval cards and audit logs
        #[arg(long)]
        reason: Option<String>,
    },
    /// Remove a custom command safety policy rule by UUID
    Remove { id: Uuid },
}

#[derive(Debug, Args)]
pub struct JitArgs {
    #[command(subcommand)]
    pub action: JitAction,
}

#[derive(Debug, Subcommand)]
pub enum JitAction {
    /// List active (or all) Just-In-Time L2 approval grants
    List {
        /// Include expired and revoked grants when supported by porticod
        #[arg(long)]
        all: bool,
    },
    /// Emergency panic stop: immediately revoke EVERY active JIT grant
    RevokeAll,
    /// Revoke a specific JIT grant by UUID
    Revoke { id: Uuid },
    /// Create a time-bounded L2 JIT grant (never applies to L3 HighRisk or sudo)
    Grant {
        /// Target scope (`global`, `tier:<tier>`, `group:<name>`, `tag:<name>`, `host:<host>`)
        #[arg(long, default_value = "global")]
        scope: String,
        /// Grant duration in seconds (default 900 = 15m, clamped 30..3600)
        #[arg(long)]
        ttl_secs: Option<i64>,
        /// Restrict JIT writes to specific path prefixes (repeatable)
        #[arg(long = "path")]
        paths: Vec<String>,
        /// Restrict JIT to a specific caller source (e.g. `mcp`, `codex`)
        #[arg(long)]
        source: Option<String>,
        /// Optional audit reason
        #[arg(long)]
        reason: Option<String>,
        /// Sliding-window write-rate circuit breaker per minute (default 12)
        #[arg(long)]
        max_writes_per_min: Option<u32>,
    },
}

pub async fn run_policy(args: PolicyArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    match args.action {
        PolicyAction::List { scope } => list_policy_rules(paths, scope.as_deref(), json_out).await,
        PolicyAction::Add {
            pattern_pos,
            pattern_opt,
            risk,
            scope,
            effect,
            reason,
        } => {
            let pattern = pattern_opt
                .or(pattern_pos)
                .ok_or_else(|| CliError::Message("policy pattern is required".into()))?;
            add_policy_rule(paths, pattern, risk, Some(scope), effect, reason, json_out).await
        }
        PolicyAction::Remove { id } => remove_policy_rule(paths, id, json_out).await,
    }
}

pub async fn list_policy_rules(
    paths: &AppPaths,
    scope_filter: Option<&str>,
    json_out: bool,
) -> CliResult<()> {
    let parsed_filter = match scope_filter {
        Some(raw) => Some(parse_policy_scope(raw).map_err(CliError::Message)?),
        None => None,
    };

    let client = IpcClient::new(paths.ipc_endpoint());
    let mut rules: Vec<PolicyRule> = if client.is_reachable().await {
        client.call("cmd.policy_list", json!({})).await?
    } else {
        CommandStore::load(paths.commands_file())?
            .list_policy_rules()
            .to_vec()
    };

    if let Some(ref target_scope) = parsed_filter {
        rules.retain(|r| &r.scope == target_scope);
    }

    if json_out {
        print_json(&rules)?;
    } else {
        print!("{}", format_policy_rules_table(&rules));
    }
    Ok(())
}

pub async fn add_policy_rule(
    paths: &AppPaths,
    pattern: String,
    risk: Option<RiskChoice>,
    scope_raw: Option<String>,
    effect_choice: Option<PolicyEffectChoice>,
    reason: Option<String>,
    json_out: bool,
) -> CliResult<()> {
    let scope = match scope_raw.as_deref() {
        Some(raw) => parse_policy_scope(raw).map_err(CliError::Message)?,
        None => PolicyScope::Global,
    };
    let effect: Option<PolicyEffect> = effect_choice.map(Into::into);
    let risk_level = resolve_default_policy_risk(risk, effect);

    let client = IpcClient::new(paths.ipc_endpoint());
    let rule: PolicyRule = if client.is_reachable().await {
        client
            .call(
                "cmd.policy_add",
                json!({
                    "pattern": pattern,
                    "risk_level": risk_level,
                    "reason": reason,
                    "scope": scope,
                    "effect": effect,
                }),
            )
            .await?
    } else {
        persist_policy_rule_offline(paths, pattern, risk_level, scope, effect, reason)?
    };

    if json_out {
        print_json(&rule)?;
    } else {
        println!(
            "Added policy rule '{}' (scope={}, risk={:?}, effect={}) [{}].",
            rule.pattern,
            format_policy_scope(&rule.scope),
            rule.risk_level,
            rule.effect.map(PolicyEffect::as_str).unwrap_or("default"),
            rule.id
        );
    }
    Ok(())
}

pub async fn remove_policy_rule(paths: &AppPaths, id: Uuid, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    let removed: PolicyRule = if client.is_reachable().await {
        client.call("cmd.policy_remove", json!({ "id": id })).await?
    } else {
        let mut store = CommandStore::load(paths.commands_file())?;
        store.remove_policy_rule(id)?
    };
    if json_out {
        print_json(&removed)?;
    } else {
        println!(
            "Removed policy rule '{}' (scope={}) [{}].",
            removed.pattern,
            format_policy_scope(&removed.scope),
            removed.id
        );
    }
    Ok(())
}

pub fn resolve_default_policy_risk(
    explicit_risk: Option<RiskChoice>,
    effect: Option<PolicyEffect>,
) -> RiskLevel {
    if let Some(choice) = explicit_risk {
        return choice.into();
    }
    match effect {
        Some(PolicyEffect::Allow | PolicyEffect::CountdownAuto) => RiskLevel::Controlled,
        _ => RiskLevel::HighRisk,
    }
}

pub fn persist_policy_rule_offline(
    paths: &AppPaths,
    pattern: String,
    risk_level: RiskLevel,
    scope: PolicyScope,
    effect: Option<PolicyEffect>,
    reason: Option<String>,
) -> CliResult<PolicyRule> {
    paths.ensure_dirs()?;
    let mut store = CommandStore::load(paths.commands_file())?;
    let mut rule = store.add_policy_rule(pattern, risk_level, reason)?;
    if scope != PolicyScope::Global || effect.is_some() {
        patch_offline_policy_rule_metadata(&paths.commands_file(), rule.id, &scope, effect)?;
        rule.scope = scope;
        rule.effect = effect;
    }
    Ok(rule)
}

fn patch_offline_policy_rule_metadata(
    commands_path: &Path,
    rule_id: Uuid,
    scope: &PolicyScope,
    effect: Option<PolicyEffect>,
) -> CliResult<()> {
    let raw = std::fs::read_to_string(commands_path)?;
    let mut doc: Value = serde_json::from_str(&raw)?;
    let target_id = rule_id.to_string();
    let scope_val = serde_json::to_value(scope)?;
    let effect_val = match effect {
        Some(e) => Some(serde_json::to_value(e)?),
        None => None,
    };

    if let Some(rules) = doc.get_mut("policy_rules").and_then(Value::as_array_mut) {
        for entry in rules {
            if entry.get("id").and_then(Value::as_str) == Some(target_id.as_str()) {
                if let Some(obj) = entry.as_object_mut() {
                    obj.insert("scope".into(), scope_val.clone());
                    if let Some(ref ev) = effect_val {
                        obj.insert("effect".into(), ev.clone());
                    } else {
                        obj.remove("effect");
                    }
                }
                break;
            }
        }
    }

    let bytes = serde_json::to_vec_pretty(&doc)?;
    atomic_write_file(commands_path, &bytes, true)?;
    Ok(())
}

pub async fn run_jit(args: JitArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    match args.action {
        JitAction::List { all } => {
            let grants: Vec<JitGrant> = client
                .call("jit.list", json!({ "include_inactive": all }))
                .await?;
            if json_out {
                print_json(&grants)?;
            } else {
                let now = current_unix_secs();
                print!("{}", format_jit_grants_table(&grants, now));
            }
            Ok(())
        }
        JitAction::RevokeAll => {
            let resp: Value = client.call("jit.revoke_all", json!({})).await?;
            let count = extract_revoked_count(&resp);
            if json_out {
                print_json(&json!({ "revoked_count": count, "raw": resp }))?;
            } else if count == 0 {
                println!("Emergency JIT stop executed: 0 active JIT grants were present.");
            } else {
                println!("Emergency JIT stop executed: revoked {count} active JIT grant(s).");
            }
            Ok(())
        }
        JitAction::Revoke { id } => {
            let resp: Value = client.call("jit.revoke", json!({ "id": id })).await?;
            if json_out {
                print_json(&resp)?;
            } else {
                let revoked = resp
                    .get("revoked")
                    .and_then(Value::as_bool)
                    .or_else(|| resp.as_bool())
                    .unwrap_or(true);
                if revoked {
                    println!("Revoked JIT grant {id}.");
                } else {
                    println!("JIT grant {id} was not active or already revoked.");
                }
            }
            Ok(())
        }
        JitAction::Grant {
            scope,
            ttl_secs,
            paths: allowed_paths,
            source,
            reason,
            max_writes_per_min,
        } => {
            let parsed_scope = parse_policy_scope(&scope).map_err(CliError::Message)?;
            let grant: JitGrant = client
                .call(
                    "jit.grant",
                    json!({
                        "scope": parsed_scope,
                        "ttl_secs": ttl_secs,
                        "allowed_paths": allowed_paths,
                        "source": source,
                        "reason": reason,
                        "max_writes_per_min": max_writes_per_min,
                    }),
                )
                .await?;
            if json_out {
                print_json(&grant)?;
            } else {
                let rem = (grant.expires_at.timestamp() - current_unix_secs()).max(0);
                println!(
                    "Granted L2 JIT {} for scope={} (ttl={}s, max_writes/min={}). L3/sudo remain protected.",
                    grant.id,
                    format_policy_scope(&grant.scope),
                    rem,
                    grant.max_writes_per_min
                );
            }
            Ok(())
        }
    }
}

pub fn format_policy_rules_table(rules: &[PolicyRule]) -> String {
    if rules.is_empty() {
        return "No custom policy rules configured (built-in L1/L2/L3 + host-tier matrix active).\n"
            .to_string();
    }
    let mut out = String::new();
    out.push_str(&format!(
        "{:<36}  {:<16}  {:<10}  {:<14}  {:<22}  {}\n",
        "ID", "SCOPE", "RISK", "EFFECT", "PATTERN", "REASON"
    ));
    out.push_str(&format!("{}\n", "-".repeat(118)));
    for r in rules {
        let scope_str = format_policy_scope(&r.scope);
        let risk_str = match r.risk_level {
            RiskLevel::ReadOnly => "L1/ro",
            RiskLevel::Controlled => "L2/ctrl",
            RiskLevel::HighRisk => "L3/high",
        };
        let effect_str = r.effect.map(PolicyEffect::as_str).unwrap_or("default");
        out.push_str(&format!(
            "{:<36}  {:<16}  {:<10}  {:<14}  {:<22}  {}\n",
            r.id,
            scope_str,
            risk_str,
            effect_str,
            r.pattern,
            r.reason.as_deref().unwrap_or("-")
        ));
    }
    out
}

pub fn format_jit_grants_table(grants: &[JitGrant], now_unix_secs: i64) -> String {
    if grants.is_empty() {
        return "No active JIT grants.\n".to_string();
    }
    let mut out = String::new();
    out.push_str(&format!(
        "{:<36}  {:<18}  {:<10}  {:<10}  {:<12}  {}\n",
        "ID", "SCOPE", "STATE", "REMAINING", "RATE LIMIT", "PATHS / REASON"
    ));
    out.push_str(&format!("{}\n", "-".repeat(112)));
    for g in grants {
        let scope_str = format_policy_scope(&g.scope);
        let rem_secs = g.expires_at.timestamp() - now_unix_secs;
        let (state, remaining) = if g.revoked_at.is_some() {
            ("REVOKED", "-".to_string())
        } else if rem_secs <= 0 {
            ("EXPIRED", "0s".to_string())
        } else {
            ("ACTIVE", format_duration_compact(rem_secs as u64))
        };
        let mut detail_parts = Vec::new();
        if !g.allowed_paths.is_empty() {
            detail_parts.push(format!("paths=[{}]", g.allowed_paths.join(",")));
        }
        if let Some(ref src) = g.source {
            detail_parts.push(format!("src={src}"));
        }
        if let Some(ref reason) = g.reason {
            detail_parts.push(reason.clone());
        }
        let detail = if detail_parts.is_empty() {
            "-".to_string()
        } else {
            detail_parts.join(" | ")
        };
        out.push_str(&format!(
            "{:<36}  {:<18}  {:<10}  {:<10}  {:<12}  {}\n",
            g.id,
            scope_str,
            state,
            remaining,
            format!("{}/min", g.max_writes_per_min),
            detail
        ));
    }
    out
}

pub fn extract_revoked_count(val: &Value) -> usize {
    val.get("revoked_count")
        .or_else(|| val.get("revoked"))
        .or_else(|| val.get("count"))
        .and_then(Value::as_u64)
        .or_else(|| val.as_u64())
        .unwrap_or(0) as usize
}

pub fn format_duration_compact(secs: u64) -> String {
    let mins = secs / 60;
    let rem = secs % 60;
    if mins > 0 {
        format!("{mins}m{rem:02}s")
    } else {
        format!("{rem}s")
    }
}

pub fn current_unix_secs() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs() as i64
}

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::tempdir;

    #[test]
    fn parses_and_formats_all_policy_scopes_and_tiers() {
        assert_eq!(parse_policy_scope("global").unwrap(), PolicyScope::Global);
        assert_eq!(parse_policy_scope("*").unwrap(), PolicyScope::Global);
        assert_eq!(
            parse_policy_scope("tier:prod").unwrap(),
            PolicyScope::Tier {
                tier: HostTier::Prod
            }
        );
        assert_eq!(
            parse_policy_scope("tier=read-only").unwrap(),
            PolicyScope::Tier {
                tier: HostTier::ReadOnly
            }
        );
        assert_eq!(
            parse_policy_scope("group:robotics").unwrap(),
            PolicyScope::Group {
                group: "robotics".into()
            }
        );
        assert_eq!(
            parse_policy_scope("tag:gpu").unwrap(),
            PolicyScope::Tag { tag: "gpu".into() }
        );
        assert_eq!(
            parse_policy_scope("host:prod-api-01").unwrap(),
            PolicyScope::Host {
                host: "prod-api-01".into()
            }
        );
        assert!(parse_policy_scope("unknown:foo").is_err());
        assert!(parse_policy_scope("host:").is_err());

        for scope in [
            PolicyScope::Global,
            PolicyScope::Tier {
                tier: HostTier::Staging,
            },
            PolicyScope::Group {
                group: "infra".into(),
            },
            PolicyScope::Tag {
                tag: "jetson".into(),
            },
            PolicyScope::Host {
                host: "go2-01".into(),
            },
        ] {
            let formatted = format_policy_scope(&scope);
            assert_eq!(parse_policy_scope(&formatted).unwrap(), scope);
        }
    }

    #[test]
    fn offline_policy_add_persists_scope_and_effect_for_command_store_reload() {
        let dir = tempdir().unwrap();
        let paths = AppPaths::from_data_dir(dir.path());
        let saved = persist_policy_rule_offline(
            &paths,
            "systemctl restart".into(),
            RiskLevel::Controlled,
            PolicyScope::Tier {
                tier: HostTier::Prod,
            },
            Some(PolicyEffect::Deny),
            Some("freeze prod restarts".into()),
        )
        .unwrap();

        let reloaded = CommandStore::load(paths.commands_file()).unwrap();
        assert_eq!(reloaded.list_policy_rules().len(), 1);
        let loaded_rule = &reloaded.list_policy_rules()[0];
        assert_eq!(loaded_rule.id, saved.id);
        assert_eq!(
            loaded_rule.scope,
            PolicyScope::Tier {
                tier: HostTier::Prod
            }
        );
        assert_eq!(loaded_rule.effect, Some(PolicyEffect::Deny));
        assert_eq!(loaded_rule.risk_level, RiskLevel::Controlled);

        let table = format_policy_rules_table(reloaded.list_policy_rules());
        assert!(table.contains("tier:prod"));
        assert!(table.contains("deny"));
        assert!(table.contains("systemctl restart"));
    }

    #[test]
    fn formats_jit_grants_table_and_extracts_revoked_counts() {
        let grant: JitGrant = serde_json::from_value(json!({
            "id": Uuid::new_v4(),
            "scope": { "type": "host", "host": "prod-api" },
            "max_risk": "controlled",
            "allowed_paths": ["/srv/api"],
            "source": "mcp",
            "reason": "deploy window",
            "created_at": "2026-12-22T06:00:00Z",
            "expires_at": "2026-12-22T06:15:00Z",
            "max_writes_per_min": 12
        }))
        .unwrap();
        let now = grant.created_at.timestamp() + 300;
        let table = format_jit_grants_table(&[grant], now);
        assert!(table.contains("host:prod-api"));
        assert!(table.contains("ACTIVE"));
        assert!(table.contains("10m00s"));
        assert!(table.contains("12/min"));
        assert!(table.contains("/srv/api"));

        assert_eq!(extract_revoked_count(&json!({ "revoked_count": 4 })), 4);
        assert_eq!(extract_revoked_count(&json!({ "revoked": 2 })), 2);
        assert_eq!(extract_revoked_count(&json!(3)), 3);
    }
}
