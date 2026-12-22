use portico_core::ai::command_requires_sudo;
use portico_protocol::{ApprovalRecord, HostTier, KbiChallenge, PolicyEffect, RiskLevel};

use crate::commands::policy::format_duration_compact;
use crate::commands::watch::WatchSnapshot;

/// Computes remaining L2 countdown seconds for an `ApprovalRecord`.
///
/// Safety invariant: L3 `HighRisk` and `sudo` commands NEVER display or use countdown auto-approval.
pub fn remaining_countdown_secs(rec: &ApprovalRecord, now_unix_secs: i64) -> Option<u64> {
    if rec.effect != PolicyEffect::CountdownAuto
        || rec.risk == RiskLevel::HighRisk
        || command_requires_sudo(&rec.command)
    {
        return None;
    }
    let total = rec.countdown_secs?;
    let elapsed = (now_unix_secs - rec.created_at.timestamp()).max(0) as u64;
    Some(total.saturating_sub(elapsed))
}

/// Hard safety check guarding 15-minute JIT grant issuance from the watch dashboard.
pub fn can_grant_jit(rec: &ApprovalRecord) -> Result<(), &'static str> {
    if rec.host_tier == HostTier::ReadOnly {
        return Err("JIT is disabled on read_only hosts");
    }
    if rec.risk == RiskLevel::HighRisk {
        return Err("JIT is forbidden for L3 HighRisk operations");
    }
    if command_requires_sudo(&rec.command) {
        return Err("JIT is forbidden for sudo/privilege escalation commands");
    }
    if rec.effect == PolicyEffect::HandoverOnly {
        return Err("JIT is disabled for handover_only operations");
    }
    Ok(())
}

pub fn tier_badge(tier: HostTier) -> &'static str {
    match tier {
        HostTier::Dev => "[DEV]",
        HostTier::Staging => "[STAGING]",
        HostTier::Prod => "[PROD]",
        HostTier::Hardware => "[HARDWARE]",
        HostTier::ReadOnly => "[READ-ONLY]",
    }
}

pub fn risk_badge(risk: RiskLevel) -> &'static str {
    match risk {
        RiskLevel::ReadOnly => "L1/ReadOnly",
        RiskLevel::Controlled => "L2/Controlled",
        RiskLevel::HighRisk => "L3/HighRisk",
    }
}

fn colorize(text: &str, ansi_code: &str, use_color: bool) -> String {
    if use_color {
        format!("\x1b[{ansi_code}m{text}\x1b[0m")
    } else {
        text.to_string()
    }
}

fn tier_ansi(tier: HostTier) -> &'static str {
    match tier {
        HostTier::Dev => "32",
        HostTier::Staging => "33",
        HostTier::Prod => "31;1",
        HostTier::Hardware => "35;1",
        HostTier::ReadOnly => "36",
    }
}

/// Renders a single pending or L2-countdown approval record with full metadata.
pub fn render_approval_item(
    index: usize,
    rec: &ApprovalRecord,
    now_unix_secs: i64,
    use_color: bool,
) -> String {
    let mut lines = Vec::new();
    let short_id = &rec.id.to_string()[..8];
    let tier_tag = colorize(tier_badge(rec.host_tier), tier_ansi(rec.host_tier), use_color);
    let risk_tag = match rec.risk {
        RiskLevel::HighRisk => colorize(risk_badge(rec.risk), "31;1", use_color),
        RiskLevel::Controlled => colorize(risk_badge(rec.risk), "33", use_color),
        RiskLevel::ReadOnly => colorize(risk_badge(rec.risk), "32", use_color),
    };
    let source = rec.source.as_deref().unwrap_or("ai");

    lines.push(format!(
        "  #{index} [{short_id}] host={} {} | {} | effect={} | src={source}",
        rec.host_name,
        tier_tag,
        risk_tag,
        rec.effect.as_str()
    ));

    if let Some(rem) = remaining_countdown_secs(rec, now_unix_secs) {
        let banner = format!("L2 COUNTDOWN AUTO-APPROVE: {rem}s remaining (type `r {index}` to abort)");
        lines.push(format!("     {}", colorize(&banner, "33;1", use_color)));
    } else if rec.requires_touch_id {
        lines.push(format!(
            "     {}",
            colorize(
                "SUDO / TOUCH ID REQUIRED (never auto-approved; use Desktop Touch ID or `h` handover)",
                "31;1",
                use_color
            )
        ));
    } else if command_requires_sudo(&rec.command) {
        lines.push(format!(
            "     {}",
            colorize(
                "SUDO DETECTED (never auto-approved; `h` terminal handover recommended)",
                "31;1",
                use_color
            )
        ));
    }

    let rule_str = rec.matched_rule.as_deref().unwrap_or("-");
    lines.push(format!("     Rule:     {rule_str} ({})", rec.reason));

    if !rec.host_cautions.is_empty() {
        let cautions_line = format!("Cautions: {}", rec.host_cautions.join(" | "));
        lines.push(format!("     {}", colorize(&cautions_line, "35;1", use_color)));
    }

    lines.push(format!("     Command:  {}", rec.command));

    let actions = if rec.effect == PolicyEffect::HandoverOnly {
        format!("[h {index}] Handover  [r {index}] Reject")
    } else if can_grant_jit(rec).is_ok() {
        format!("[a {index}] Approve  [j {index}] 15m JIT  [h {index}] Handover  [r {index}] Reject")
    } else {
        format!(
            "[a {index}] Approve  [h {index}] Handover  [r {index}] Reject  (JIT disabled for L3/sudo)"
        )
    };
    lines.push(format!("     Actions:  {actions}"));
    lines.join("\n")
}

/// Renders a pending SSH RFC 4256 keyboard-interactive (2FA/OTP) challenge card.
pub fn render_kbi_item(
    index: usize,
    ch: &KbiChallenge,
    now_unix_secs: i64,
    use_color: bool,
) -> String {
    let mut lines = Vec::new();
    let short_id = &ch.challenge_id.to_string()[..8];
    let ttl = (ch.expires_at.timestamp() - now_unix_secs).max(0) as u64;
    let badge = colorize(&format!("[2FA/OTP #{index}]"), "36;1", use_color);
    lines.push(format!(
        "  {badge} [{short_id}] host={} user={} | ttl={}",
        ch.host_name,
        ch.username,
        format_duration_compact(ttl)
    ));
    if !ch.name.trim().is_empty() {
        lines.push(format!("     Title:    {}", ch.name.trim()));
    }
    if !ch.instructions.trim().is_empty() {
        lines.push(format!("     Info:     {}", ch.instructions.trim()));
    }
    for (p_idx, prompt) in ch.prompts.iter().enumerate() {
        let mode = if prompt.echo { "visible" } else { "masked" };
        lines.push(format!(
            "     Prompt {}: {} ({mode})",
            p_idx + 1,
            prompt.prompt.trim()
        ));
    }
    lines.push(format!(
        "     Actions:  [o {index}] Answer 2FA/OTP  [c {index}] Cancel"
    ));
    lines.join("\n")
}

/// Renders the complete headless approval dashboard frame as a pure string.
pub fn render_dashboard(
    snapshot: &WatchSnapshot,
    now_unix_secs: i64,
    use_color: bool,
) -> String {
    let mut out = String::new();
    let conn_status = if snapshot.connected {
        colorize("ONLINE", "32;1", use_color)
    } else {
        colorize("DISCONNECTED", "31;1", use_color)
    };
    let hb_status = if snapshot.heartbeat_active {
        colorize("ACTIVE", "32", use_color)
    } else {
        colorize("STANDBY", "33", use_color)
    };
    let watcher_tag = if snapshot.watcher_id.is_empty() {
        "cli-watch"
    } else {
        snapshot.watcher_id.as_str()
    };

    out.push_str(&format!("{}\n", "=".repeat(84)));
    out.push_str(&format!(
        "Portico Headless Approval Watch ({watcher_tag}) | daemon={conn_status} | heartbeat={hb_status} | pending={} | 2FA={} | JIT={}\n",
        snapshot.approvals.len(),
        snapshot.kbi_challenges.len(),
        snapshot.active_jit_count
    ));
    out.push_str(&format!("{}\n", "=".repeat(84)));

    if !snapshot.kbi_challenges.is_empty() {
        out.push_str(&format!(
            "\n{}\n",
            colorize("Pending 2FA / OTP Challenges:", "36;1", use_color)
        ));
        for (idx, ch) in snapshot.kbi_challenges.iter().enumerate() {
            out.push_str(&render_kbi_item(idx + 1, ch, now_unix_secs, use_color));
            out.push('\n');
        }
    }

    out.push_str("\nPending Approvals & L2 Countdown Queue:\n");
    if snapshot.approvals.is_empty() {
        out.push_str("  (empty — waiting for AI approval requests)\n");
    } else {
        for (idx, rec) in snapshot.approvals.iter().enumerate() {
            out.push_str(&render_approval_item(idx + 1, rec, now_unix_secs, use_color));
            out.push('\n');
        }
    }

    if let Some(ref msg) = snapshot.status_message {
        out.push_str(&format!("\nStatus: {msg}\n"));
    }

    out.push_str(&format!("{}\n", "-".repeat(84)));
    out.push_str(
        "Keys: [a [n]] Approve | [j [n]] 15m JIT (L2) | [h [n]] Handover | [r [n]] Reject | [o [n]] 2FA OTP | [c [n]] Cancel 2FA | [k] Revoke ALL JIT | [q] Quit\n",
    );
    out
}

#[cfg(test)]
mod tests {
    use serde_json::json;
    use uuid::Uuid;

    use super::*;

    fn sample_approval(
        host_name: &str,
        tier: HostTier,
        risk: RiskLevel,
        effect: PolicyEffect,
        countdown_secs: Option<u64>,
        command: &str,
    ) -> ApprovalRecord {
        serde_json::from_value(json!({
            "id": Uuid::new_v4(),
            "host_name": host_name,
            "command": command,
            "risk": risk,
            "reason": "policy evaluation",
            "host_cautions": ["No motor power during maintenance", "Dual-PSU cabinet"],
            "source": "mcp",
            "state": "pending",
            "created_at": "2026-12-22T06:00:00Z",
            "host_tier": tier,
            "effect": effect,
            "countdown_secs": countdown_secs,
            "matched_rule": "tier:staging",
            "requires_touch_id": false
        }))
        .unwrap()
    }

    #[test]
    fn renders_dashboard_with_l2_countdown_cautions_full_command_and_kbi_challenge() {
        let l2 = sample_approval(
            "staging-api-01",
            HostTier::Staging,
            RiskLevel::Controlled,
            PolicyEffect::CountdownAuto,
            Some(5),
            "systemctl restart api-gateway && journalctl -u api-gateway -n 20",
        );
        let l3_sudo = sample_approval(
            "prod-db-01",
            HostTier::Prod,
            RiskLevel::HighRisk,
            PolicyEffect::Ask,
            Some(5),
            "sudo systemctl stop postgresql",
        );
        let kbi: KbiChallenge = serde_json::from_value(json!({
            "challenge_id": Uuid::new_v4(),
            "host_name": "bastion-prod",
            "username": "ops",
            "name": "MFA Login",
            "instructions": "Enter 6-digit TOTP code",
            "prompts": [{ "prompt": "Verification code:", "echo": false }],
            "created_at": "2026-12-22T06:00:00Z",
            "expires_at": "2026-12-22T06:02:00Z"
        }))
        .unwrap();

        let now = l2.created_at.timestamp() + 2;
        assert_eq!(remaining_countdown_secs(&l2, now), Some(3));
        assert_eq!(remaining_countdown_secs(&l3_sudo, now), None);
        assert!(can_grant_jit(&l2).is_ok());
        assert!(can_grant_jit(&l3_sudo).is_err());

        let snap = WatchSnapshot {
            connected: true,
            heartbeat_active: true,
            watcher_id: "cli-watch-test".into(),
            approvals: vec![l2, l3_sudo],
            kbi_challenges: vec![kbi],
            active_jit_count: 1,
            status_message: None,
        };
        let rendered = render_dashboard(&snap, now, false);

        assert!(rendered.contains("cli-watch-test"));
        assert!(rendered.contains("staging-api-01"));
        assert!(rendered.contains("[STAGING]"));
        assert!(rendered.contains("L2 COUNTDOWN AUTO-APPROVE: 3s remaining"));
        assert!(rendered.contains("No motor power during maintenance"));
        assert!(rendered.contains("tier:staging"));
        assert!(rendered.contains("systemctl restart api-gateway && journalctl -u api-gateway -n 20"));
        assert!(rendered.contains("prod-db-01"));
        assert!(rendered.contains("[PROD]"));
        assert!(rendered.contains("SUDO DETECTED"));
        assert!(rendered.contains("JIT disabled for L3/sudo"));
        assert!(rendered.contains("[2FA/OTP #1]"));
        assert!(rendered.contains("bastion-prod"));
        assert!(rendered.contains("Verification code: (masked)"));
        assert!(rendered.contains("heartbeat=ACTIVE"));
    }
}
