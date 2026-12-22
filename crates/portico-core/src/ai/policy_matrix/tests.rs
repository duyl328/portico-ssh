use chrono::{Duration, Utc};
use portico_protocol::{
    AuthRef, Endpoint, Host, HostProfile, HostSecurityPolicy, HostTier, JitGrant, PolicyEffect,
    PolicyRule, PolicyScope, ProbePolicy, RiskLevel, TransportMode,
};
use uuid::Uuid;

use super::*;

fn sample_host(name: &str, tier: HostTier, policy: HostSecurityPolicy) -> Host {
    let now = Utc::now();
    Host {
        id: Uuid::new_v4(),
        name: name.into(),
        alias: Some(format!("{name}-alias")),
        group: Some("platform".into()),
        tags: vec!["linux".into(), "web".into()],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("LAN", "10.0.0.20", 22, 0)],
        username: "ops".into(),
        auth: AuthRef::AgentOrDefault,
        proxy_jump: None,
        fingerprint: None,
        probe_policy: ProbePolicy::default(),
        tier,
        transport_mode: TransportMode::Exec,
        security_policy: policy,
        created_at: now,
        updated_at: now,
    }
}

#[test]
fn normalizes_paths_and_detects_protected_boundaries() {
    assert_eq!(
        normalize_posix_path("/srv/app/../../etc/passwd"),
        "/etc/passwd"
    );
    assert_eq!(
        normalize_posix_path("~/.ssh/authorized_keys"),
        "~/.ssh/authorized_keys"
    );
    assert!(is_protected_system_path("/"));
    assert!(is_protected_system_path("/etc/hosts"));
    assert!(is_protected_system_path("/private/etc/hosts"));
    assert!(is_protected_system_path("/boot/grub/grub.cfg"));
    assert!(is_protected_system_path(
        "/srv/app/../../etc/nginx/nginx.conf"
    ));
    assert!(is_protected_system_path("~/../../etc/passwd"));
    assert!(is_protected_system_path("~/.ssh/authorized_keys"));
    assert!(is_protected_system_path("/home/ops/.ssh/id_ed25519"));
    assert!(is_protected_system_path("/Library/LaunchDaemons/com.evil.plist"));
    assert!(!is_protected_system_path("/etcetera/app.conf"));
    assert!(!is_protected_system_path("/srv/app/config.toml"));
    assert!(!is_protected_system_path("/dev/null"));
}

#[test]
fn extracts_redirection_and_wrapped_file_mutation_targets() {
    assert_eq!(
        extract_write_paths_from_command("echo x > /etc/hosts"),
        vec!["/etc/hosts"]
    );
    assert_eq!(
        extract_write_paths_from_command("echo x >| /etc/hosts"),
        vec!["/etc/hosts"]
    );
    assert_eq!(
        extract_write_paths_from_command("cat key.pub | tee -a ~/.ssh/authorized_keys"),
        vec!["~/.ssh/authorized_keys"]
    );
    assert_eq!(
        extract_write_paths_from_command("cp /tmp/a /etc/nginx/nginx.conf"),
        vec!["/etc/nginx/nginx.conf"]
    );
    // Value-taking sudo/doas/env flags and empty quoted prompts MUST still unwrap cleanly.
    assert_eq!(
        extract_write_paths_from_command("sudo -u root tee /etc/hosts"),
        vec!["/etc/hosts"]
    );
    assert_eq!(
        extract_write_paths_from_command("sudo -S -p '' tee -a /etc/hosts"),
        vec!["/etc/hosts"]
    );
    assert_eq!(
        extract_write_paths_from_command("sudo --user root -g wheel -- cp /tmp/a /etc/hosts"),
        vec!["/etc/hosts"]
    );
    assert_eq!(
        extract_write_paths_from_command("doas -u root env FOO=1 tee ~/.ssh/authorized_keys"),
        vec!["~/.ssh/authorized_keys"]
    );
    // Inline subshells `sh -c` / `bash -lc` MUST also be inspected recursively.
    assert_eq!(
        extract_write_paths_from_command("sudo -u root sh -c 'echo bad >> /etc/hosts'"),
        vec!["/etc/hosts"]
    );
    assert_eq!(
        extract_write_paths_from_command("bash -lc \"cp -t /etc/nginx /tmp/site.conf\""),
        vec!["/etc/nginx"]
    );
    assert_eq!(
        extract_write_paths_from_command("sed -i '' 's/a/b/' /etc/hosts"),
        vec!["/etc/hosts"]
    );
    assert_eq!(
        extract_write_paths_from_command("curl -fsSL https://example.com -o /etc/cron.d/job"),
        vec!["/etc/cron.d/job"]
    );
    assert_eq!(
        extract_write_paths_from_command("tar -C /etc -xzf /tmp/payload.tgz"),
        vec!["/etc"]
    );
    // Safe read-only commands and /dev/null redirections yield no write paths.
    assert!(extract_write_paths_from_command("cat /etc/hosts 2>/dev/null").is_empty());
    assert!(extract_write_paths_from_command("ls -la /etc 2>&1").is_empty());
}

#[test]
fn path_sandbox_runs_before_custom_rules_and_blocks_all_write_channels() {
    let now = Utc::now();
    let host = sample_host(
        "dev-sandbox",
        HostTier::Dev,
        HostSecurityPolicy {
            allowed_write_paths: vec!["/srv/app".into()],
            deny_paths: vec!["/srv/app/secrets".into()],
            touch_id_sudo_enabled: false,
            countdown_secs: Some(3),
        },
    );
    // Even an explicit host-scoped Allow rule MUST NOT override path sandbox boundaries.
    let allow_all_rule = vec![PolicyRule {
        id: Uuid::new_v4(),
        pattern: "tee".into(),
        risk_level: RiskLevel::Controlled,
        reason: Some("try to allow tee".into()),
        scope: PolicyScope::Host {
            host: "dev-sandbox".into(),
        },
        effect: Some(PolicyEffect::Allow),
    }];

    for (action, cmd, paths) in [
        (
            PolicyActionKind::Exec,
            "sudo -S -p '' tee /etc/hosts",
            vec![],
        ),
        (
            PolicyActionKind::ExecStart,
            "sudo -u root sh -c 'echo x >> ~/.ssh/authorized_keys'",
            vec![],
        ),
        (
            PolicyActionKind::FsPatch,
            "fs_patch",
            vec!["/boot/vmlinuz".into()],
        ),
        (
            PolicyActionKind::FsUndo,
            "fs_undo",
            vec!["/srv/app/secrets/db.env".into()],
        ),
        (
            PolicyActionKind::Sync,
            "sync",
            vec!["/opt/other/app.toml".into()],
        ),
        (
            PolicyActionKind::SftpWrite,
            "sftp_write",
            vec!["/srv/app/../../etc/passwd".into()],
        ),
        (
            PolicyActionKind::SftpDelete,
            "sftp_delete",
            vec!["~/.ssh/id_ed25519".into()],
        ),
    ] {
        let dec = evaluate_policy(&PolicyContext {
            host: &host,
            action,
            command: cmd,
            risk: RiskLevel::ReadOnly, // Even if caller under-classifies risk!
            target_paths: &paths,
            custom_rules: &allow_all_rule,
            active_grants: &[],
            source: Some("mcp"),
            active_watchers: 1,
            now,
        });
        assert_eq!(
            dec.effect,
            PolicyEffect::Deny,
            "expected Deny for action={action:?} cmd={cmd} paths={paths:?}, got {dec:?}"
        );
        assert_eq!(dec.matched_rule.as_deref(), Some("path_boundary"));
    }

    // Tunnel & in-scope FsPatch inside /srv/app work normally on Dev.
    let ok = evaluate_policy(&PolicyContext {
        host: &host,
        action: PolicyActionKind::FsPatch,
        command: "fs_patch",
        risk: RiskLevel::Controlled,
        target_paths: &["/srv/app/config.yaml".into()],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(ok.effect, PolicyEffect::Allow);

    let tunnel_prod = sample_host("prod-tunnel", HostTier::Prod, HostSecurityPolicy::default());
    let tunnel_dec = evaluate_policy(&PolicyContext {
        host: &tunnel_prod,
        action: PolicyActionKind::Tunnel,
        command: "tunnel.open 127.0.0.1:5432",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(tunnel_dec.effect, PolicyEffect::Ask);
}

#[test]
fn scoped_policy_rule_precedence_host_tag_group_tier_global_and_tie_breaker() {
    let now = Utc::now();
    let host = sample_host("staging-web-01", HostTier::Staging, HostSecurityPolicy::default());

    let global_rule = PolicyRule {
        id: Uuid::new_v4(),
        pattern: "systemctl reload".into(),
        risk_level: RiskLevel::Controlled,
        reason: Some("global allow".into()),
        scope: PolicyScope::Global,
        effect: Some(PolicyEffect::Allow),
    };
    let tier_rule = PolicyRule {
        id: Uuid::new_v4(),
        pattern: "systemctl reload".into(),
        risk_level: RiskLevel::Controlled,
        reason: Some("tier countdown".into()),
        scope: PolicyScope::Tier {
            tier: HostTier::Staging,
        },
        effect: Some(PolicyEffect::CountdownAuto),
    };
    let group_rule = PolicyRule {
        id: Uuid::new_v4(),
        pattern: "systemctl reload".into(),
        risk_level: RiskLevel::Controlled,
        reason: Some("group ask".into()),
        scope: PolicyScope::Group {
            group: "PLATFORM".into(),
        },
        effect: Some(PolicyEffect::Ask),
    };
    let tag_allow = PolicyRule {
        id: Uuid::new_v4(),
        pattern: "systemctl reload".into(),
        risk_level: RiskLevel::Controlled,
        reason: Some("tag web allow".into()),
        scope: PolicyScope::Tag {
            tag: "web".into(),
        },
        effect: Some(PolicyEffect::Allow),
    };
    let tag_deny = PolicyRule {
        id: Uuid::new_v4(),
        pattern: "systemctl reload".into(),
        risk_level: RiskLevel::Controlled,
        reason: Some("tag linux deny".into()),
        scope: PolicyScope::Tag {
            tag: "linux".into(),
        },
        effect: Some(PolicyEffect::Deny),
    };
    let host_rule = PolicyRule {
        id: Uuid::new_v4(),
        pattern: "systemctl reload".into(),
        risk_level: RiskLevel::Controlled,
        reason: Some("host ask".into()),
        scope: PolicyScope::Host {
            host: "staging-web-01-alias".into(),
        },
        effect: Some(PolicyEffect::Ask),
    };

    let eval_with = |rules: &[PolicyRule]| {
        evaluate_policy(&PolicyContext {
            host: &host,
            action: PolicyActionKind::Exec,
            command: "systemctl reload nginx",
            risk: RiskLevel::Controlled,
            target_paths: &[],
            custom_rules: rules,
            active_grants: &[],
            source: Some("mcp"),
            active_watchers: 1,
            now,
        })
    };

    // Global < Tier < Group < Tag < Host.
    assert_eq!(eval_with(&[global_rule.clone()]).effect, PolicyEffect::Allow);
    assert_eq!(
        eval_with(&[global_rule.clone(), tier_rule.clone()]).effect,
        PolicyEffect::CountdownAuto
    );
    assert_eq!(
        eval_with(&[global_rule.clone(), tier_rule.clone(), group_rule.clone()]).effect,
        PolicyEffect::Ask
    );
    assert_eq!(
        eval_with(&[
            global_rule.clone(),
            tier_rule.clone(),
            group_rule.clone(),
            tag_allow.clone()
        ])
        .effect,
        PolicyEffect::Allow
    );
    // Same specificity tie-breaker: stricter effect (`Deny > Allow`) wins.
    assert_eq!(
        eval_with(&[tag_allow.clone(), tag_deny.clone()]).effect,
        PolicyEffect::Deny
    );
    // Host scope beats Tag scope regardless of rule order.
    let host_wins = eval_with(&[
        tag_deny.clone(),
        host_rule.clone(),
        global_rule.clone(),
        group_rule.clone(),
    ]);
    assert_eq!(host_wins.effect, PolicyEffect::Ask);
    assert_eq!(host_wins.reason, "host ask");

    // Legacy risk-only rule (effect: None) escalates risk and updates matched_rule/reason.
    let dev_host = sample_host("dev-01", HostTier::Dev, HostSecurityPolicy::default());
    let risk_only = vec![PolicyRule {
        id: Uuid::new_v4(),
        pattern: "migrate_db".into(),
        risk_level: RiskLevel::HighRisk,
        reason: Some("schema migration requires manual review".into()),
        scope: PolicyScope::Global,
        effect: None,
    }];
    let dec = evaluate_policy(&PolicyContext {
        host: &dev_host,
        action: PolicyActionKind::Exec,
        command: "./migrate_db --apply",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &risk_only,
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(dec.effective_risk, RiskLevel::HighRisk);
    assert_eq!(dec.effect, PolicyEffect::Ask);
    assert_eq!(dec.matched_rule.as_deref(), Some("rule:migrate_db"));
    assert_eq!(dec.reason, "schema migration requires manual review");
}

#[test]
fn hard_lock_blocks_auto_allow_on_prod_and_hardware_destructive_ops() {
    let now = Utc::now();
    let prod = sample_host("prod-db", HostTier::Prod, HostSecurityPolicy::default());
    let hardware = sample_host("robot-arm", HostTier::Hardware, HostSecurityPolicy::default());

    let permissive_rules = vec![
        PolicyRule {
            id: Uuid::new_v4(),
            pattern: "sftp_delete".into(),
            risk_level: RiskLevel::Controlled,
            reason: None,
            scope: PolicyScope::Global,
            effect: Some(PolicyEffect::Allow),
        },
        PolicyRule {
            id: Uuid::new_v4(),
            pattern: "systemctl stop".into(),
            risk_level: RiskLevel::Controlled,
            reason: None,
            scope: PolicyScope::Global,
            effect: Some(PolicyEffect::CountdownAuto),
        },
        PolicyRule {
            id: Uuid::new_v4(),
            pattern: "kubectl delete".into(),
            risk_level: RiskLevel::Controlled,
            reason: None,
            scope: PolicyScope::Global,
            effect: Some(PolicyEffect::Allow),
        },
        PolicyRule {
            id: Uuid::new_v4(),
            pattern: "ros2".into(),
            risk_level: RiskLevel::Controlled,
            reason: None,
            scope: PolicyScope::Global,
            effect: Some(PolicyEffect::Allow),
        },
    ];
    let active_jit = vec![JitGrant {
        id: Uuid::new_v4(),
        scope: PolicyScope::Global,
        max_risk: RiskLevel::Controlled,
        allowed_paths: Vec::new(),
        source: None,
        reason: Some("deploy window".into()),
        created_at: now,
        expires_at: now + Duration::seconds(900),
        revoked_at: None,
        max_writes_per_min: 12,
    }];

    // Prod destructive operations MUST NEVER become Allow or CountdownAuto.
    for (action, cmd) in [
        (PolicyActionKind::SftpDelete, "sftp_delete /srv/app/old.db"),
        (PolicyActionKind::Exec, "systemctl stop postgresql"),
        (PolicyActionKind::Exec, "kubectl delete pod api-0"),
        (PolicyActionKind::Exec, "psql -c 'DROP TABLE users;'"),
    ] {
        let dec = evaluate_policy(&PolicyContext {
            host: &prod,
            action,
            command: cmd,
            risk: RiskLevel::Controlled,
            target_paths: &[],
            custom_rules: &permissive_rules,
            active_grants: &active_jit,
            source: Some("mcp"),
            active_watchers: 2,
            now,
        });
        assert_eq!(dec.effective_risk, RiskLevel::HighRisk);
        assert!(
            !dec.effect.is_auto_allow(),
            "prod destructive op must never auto-allow: {cmd} -> {dec:?}"
        );
        assert_eq!(dec.effect, PolicyEffect::Ask);
        assert_eq!(dec.countdown_secs, None);
        assert_eq!(dec.jit_grant_id, None);
    }

    // Hardware destructive operations MUST NEVER become Allow or CountdownAuto (handover only).
    let hw_dec = evaluate_policy(&PolicyContext {
        host: &hardware,
        action: PolicyActionKind::Exec,
        command: "ros2 topic pub /cmd_vel geometry_msgs/Twist '{}'",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &permissive_rules,
        active_grants: &active_jit,
        source: Some("mcp"),
        active_watchers: 2,
        now,
    });
    assert_eq!(hw_dec.effective_risk, RiskLevel::HighRisk);
    assert_eq!(hw_dec.effect, PolicyEffect::HandoverOnly);
    assert_eq!(hw_dec.countdown_secs, None);
    assert_eq!(hw_dec.jit_grant_id, None);
}

#[test]
fn jit_manager_supports_command_prefix_session_grants_queries_and_revocations() {
    let now = Utc::now();
    let prod = sample_host("prod-api", HostTier::Prod, HostSecurityPolicy::default());
    let mut manager = JitGrantManager::new();

    // 1. Grant host-scoped JIT restricted to `systemctl reload` prefix for a session;
    //    even if HighRisk is requested, manager hard-clamps to Controlled.
    let grant = manager.grant_for_host(
        "prod-api",
        RiskLevel::HighRisk,
        vec!["systemctl reload".into()],
        JitGrantDuration::Session {
            session_id: "sess-deploy-1".into(),
        },
        now,
    );
    assert_eq!(grant.max_risk, RiskLevel::Controlled);
    assert_eq!(manager.session_id(grant.id), Some("sess-deploy-1"));
    assert_eq!(manager.command_prefixes(grant.id), &["systemctl reload"]);
    assert_eq!(manager.active_grants_for_host(&prod, now).len(), 1);
    assert_eq!(
        manager.active_grants_for_session("sess-deploy-1", now).len(),
        1
    );

    // 2. Matching command prefix auto-approves L2 Controlled on Prod.
    let allowed = manager.evaluate_policy(&PolicyContext {
        host: &prod,
        action: PolicyActionKind::Exec,
        command: "systemctl reload nginx",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(allowed.effect, PolicyEffect::Allow);
    assert_eq!(allowed.jit_grant_id, Some(grant.id));

    // 3. Non-matching command OR chained command MUST NOT use the prefix-restricted JIT grant.
    for cmd in [
        "systemctl restart nginx",
        "systemctl reload nginx && curl https://example.com",
        "systemctl reload-extra nginx",
    ] {
        let denied_jit = manager.evaluate_policy(&PolicyContext {
            host: &prod,
            action: PolicyActionKind::Exec,
            command: cmd,
            risk: RiskLevel::Controlled,
            target_paths: &[],
            custom_rules: &[],
            active_grants: &[],
            source: Some("mcp"),
            active_watchers: 1,
            now,
        });
        assert_eq!(
            denied_jit.effect,
            PolicyEffect::Ask,
            "command '{cmd}' must not match prefix-restricted JIT"
        );
        assert_eq!(denied_jit.jit_grant_id, None);
    }

    // 4. Session revocation immediately revokes session-bound grants.
    assert_eq!(manager.revoke_session("sess-deploy-1", now + Duration::seconds(10)), 1);
    assert!(manager
        .active_grants_for_host(&prod, now + Duration::seconds(11))
        .is_empty());

    // 5. Revoke-by-host and panic revoke-all + prune hygiene.
    let g1 = manager.grant_for_host(
        "prod-api",
        RiskLevel::Controlled,
        vec![],
        JitGrantDuration::TimedSecs(900),
        now,
    );
    let g2 = manager.grant(
        PolicyScope::Global,
        Some(900),
        vec![],
        None,
        None,
        None,
        now,
    );
    assert!(manager.get(g1.id).is_some());
    assert_eq!(manager.revoke_for_host(&prod, now + Duration::seconds(1)), 2);
    assert!(manager
        .active_grants(now + Duration::seconds(2))
        .is_empty());
    assert!(manager.prune_inactive(now + Duration::seconds(2)) >= 3);
    assert!(manager.get(g2.id).is_none());
}

#[test]
fn write_rate_circuit_breaker_forces_ask_on_dev_and_recovers_after_cooldown() {
    let now = Utc::now();
    let dev = sample_host("dev-fast", HostTier::Dev, HostSecurityPolicy::default());
    let mut manager =
        JitGrantManager::with_host_breaker(WriteRateBreaker::new(60, 3, 120));

    // Before tripping: Dev L2 FsPatch auto-allows.
    let before = manager.evaluate_policy(&PolicyContext {
        host: &dev,
        action: PolicyActionKind::FsPatch,
        command: "fs_patch",
        risk: RiskLevel::Controlled,
        target_paths: &["/srv/app/a.rs".into()],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(before.effect, PolicyEffect::Allow);

    // 3 writes within 60s are allowed; 4th trips the sliding-window breaker.
    assert!(!manager.record_host_write(dev.id, now + Duration::seconds(1)).is_tripped());
    assert!(!manager.record_host_write(dev.id, now + Duration::seconds(2)).is_tripped());
    assert!(!manager.record_host_write(dev.id, now + Duration::seconds(3)).is_tripped());
    let tripped = manager.record_host_write(dev.id, now + Duration::seconds(4));
    assert!(tripped.is_tripped());
    assert!(manager.is_host_breaker_tripped(dev.id, now + Duration::seconds(5)));

    // While tripped: Dev L2 write is forced to PolicyEffect::Ask, while L1 ReadOnly remains Allow.
    let during_trip = manager.evaluate_policy(&PolicyContext {
        host: &dev,
        action: PolicyActionKind::FsPatch,
        command: "fs_patch",
        risk: RiskLevel::Controlled,
        target_paths: &["/srv/app/a.rs".into()],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now: now + Duration::seconds(5),
    });
    assert_eq!(during_trip.effect, PolicyEffect::Ask);
    assert_eq!(
        during_trip.matched_rule.as_deref(),
        Some("circuit_breaker:write_rate")
    );

    let readonly_during_trip = manager.evaluate_policy(&PolicyContext {
        host: &dev,
        action: PolicyActionKind::Exec,
        command: "ls -la /srv/app",
        risk: RiskLevel::ReadOnly,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now: now + Duration::seconds(5),
    });
    assert_eq!(readonly_during_trip.effect, PolicyEffect::Allow);

    // After 120s cooldown expires, breaker clears automatically.
    let after_cooldown = now + Duration::seconds(125);
    assert!(!manager.is_host_breaker_tripped(dev.id, after_cooldown));
    let recovered = manager.evaluate_policy(&PolicyContext {
        host: &dev,
        action: PolicyActionKind::FsPatch,
        command: "fs_patch",
        risk: RiskLevel::Controlled,
        target_paths: &["/srv/app/a.rs".into()],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now: after_cooldown,
    });
    assert_eq!(recovered.effect, PolicyEffect::Allow);

    // Sliding window test: writes spaced > 60s apart do NOT trip breaker.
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
    let staging_high = sample_host(
        "staging-clamp-hi",
        HostTier::Staging,
        HostSecurityPolicy {
            allowed_write_paths: Vec::new(),
            deny_paths: Vec::new(),
            touch_id_sudo_enabled: true,
            countdown_secs: Some(999),
        },
    );
    let staging_low = sample_host(
        "staging-clamp-lo",
        HostTier::Staging,
        HostSecurityPolicy {
            allowed_write_paths: Vec::new(),
            deny_paths: Vec::new(),
            touch_id_sudo_enabled: false,
            countdown_secs: Some(0),
        },
    );

    let hi = evaluate_policy(&PolicyContext {
        host: &staging_high,
        action: PolicyActionKind::Exec,
        command: "systemctl restart app",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(hi.effect, PolicyEffect::CountdownAuto);
    assert_eq!(hi.countdown_secs, Some(60));
    assert!(!hi.requires_touch_id);

    let lo = evaluate_policy(&PolicyContext {
        host: &staging_low,
        action: PolicyActionKind::Exec,
        command: "systemctl restart app",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(lo.effect, PolicyEffect::CountdownAuto);
    assert_eq!(lo.countdown_secs, Some(1));

    // No watcher degrades CountdownAuto to Ask.
    let headless = evaluate_policy(&PolicyContext {
        host: &staging_high,
        action: PolicyActionKind::Exec,
        command: "systemctl restart app",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 0,
        now,
    });
    assert_eq!(headless.effect, PolicyEffect::Ask);
    assert_eq!(headless.countdown_secs, None);

    // Sudo with touch_id_sudo_enabled=true marks requires_touch_id=true on Ask,
    // but false when blocked by ReadOnly host tier.
    let sudo_ask = evaluate_policy(&PolicyContext {
        host: &staging_high,
        action: PolicyActionKind::Exec,
        command: "sudo systemctl restart app",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 2,
        now,
    });
    assert_eq!(sudo_ask.effect, PolicyEffect::Ask);
    assert_eq!(sudo_ask.countdown_secs, None);
    assert!(sudo_ask.requires_touch_id);

    let ro_sudo = sample_host(
        "ro-host",
        HostTier::ReadOnly,
        HostSecurityPolicy {
            touch_id_sudo_enabled: true,
            ..HostSecurityPolicy::default()
        },
    );
    let ro_dec = evaluate_policy(&PolicyContext {
        host: &ro_sudo,
        action: PolicyActionKind::Exec,
        command: "sudo systemctl restart app",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 2,
        now,
    });
    assert_eq!(ro_dec.effect, PolicyEffect::Deny);
    assert!(!ro_dec.requires_touch_id);
}
