use chrono::{Duration, Utc};
use portico_core::ai::{
    DEFAULT_COUNTDOWN_SECS, JitGrantRegistry, PolicyActionKind, PolicyContext, evaluate_policy,
};
use portico_protocol::{
    ApprovalRecord, ApprovalState, AuthRef, BastionStep, CreateHostInput, Endpoint, Host,
    HostProfile, HostSecurityPolicy, HostTier, JitGrant, KbiChallenge, KbiPrompt, PolicyEffect,
    PolicyRule, PolicyScope, ProbePolicy, RiskLevel, TransportMode,
};
use serde_json::json;
use uuid::Uuid;

fn make_host(name: &str, tier: HostTier, policy: HostSecurityPolicy) -> Host {
    let now = Utc::now();
    Host {
        id: Uuid::new_v4(),
        name: name.into(),
        alias: Some(name.to_ascii_lowercase()),
        group: Some("infra".into()),
        tags: vec!["linux".into(), tier.as_str().into()],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("LAN", "10.0.0.10", 22, 0)],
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
fn protocol_backward_compat_deserialization_and_roundtrip() {
    let now = Utc::now().to_rfc3339();
    let legacy_host: Host = serde_json::from_value(json!({
        "id": Uuid::new_v4(),
        "name": "legacy-node",
        "endpoints": [{ "id": Uuid::new_v4(), "label": "LAN", "address": "10.0.0.2", "port": 22 }],
        "username": "ops",
        "created_at": now,
        "updated_at": now
    }))
    .expect("legacy Host JSON must deserialize cleanly");
    assert_eq!(legacy_host.tier, HostTier::Dev);
    assert_eq!(legacy_host.transport_mode, TransportMode::Exec);
    assert_eq!(legacy_host.security_policy, HostSecurityPolicy::default());

    let legacy_approval: ApprovalRecord = serde_json::from_value(json!({
        "id": Uuid::new_v4(),
        "host_name": "prod-web",
        "command": "systemctl restart nginx",
        "risk": "controlled",
        "reason": "service restart",
        "state": "pending",
        "created_at": now
    }))
    .expect("legacy ApprovalRecord JSON must deserialize cleanly");
    assert_eq!(legacy_approval.state, ApprovalState::Pending);
    assert_eq!(legacy_approval.host_tier, HostTier::Dev);
    assert_eq!(legacy_approval.effect, PolicyEffect::Ask);
    assert_eq!(legacy_approval.countdown_secs, None);
    assert_eq!(legacy_approval.matched_rule, None);
    assert!(!legacy_approval.requires_touch_id);

    let full_bastion = TransportMode::BastionShell {
        steps: vec![BastionStep {
            expect: "Select server:".into(),
            send: "prod-api-01".into(),
            send_newline: true,
            timeout_ms: 10_000,
        }],
        ready_prompt: Some("$ ".into()),
    };
    let rt_bastion: TransportMode =
        serde_json::from_value(serde_json::to_value(&full_bastion).unwrap()).unwrap();
    assert_eq!(rt_bastion, full_bastion);

    let kbi = KbiChallenge {
        challenge_id: Uuid::new_v4(),
        host_name: "bastion-01".into(),
        username: "ops".into(),
        name: "MFA".into(),
        instructions: "Enter 6-digit OTP".into(),
        prompts: vec![KbiPrompt {
            prompt: "OTP: ".into(),
            echo: false,
        }],
        created_at: Utc::now(),
        expires_at: Utc::now() + Duration::seconds(120),
    };
    let rt_kbi: KbiChallenge =
        serde_json::from_value(serde_json::to_value(&kbi).unwrap()).unwrap();
    assert_eq!(rt_kbi, kbi);
}

#[test]
fn host_tier_default_policy_matrix() {
    let now = Utc::now();
    let cases: &[(HostTier, RiskLevel, PolicyEffect, Option<u64>)] = &[
        (HostTier::Dev, RiskLevel::ReadOnly, PolicyEffect::Allow, None),
        (HostTier::Dev, RiskLevel::Controlled, PolicyEffect::Allow, None),
        (HostTier::Dev, RiskLevel::HighRisk, PolicyEffect::Ask, None),
        (HostTier::Staging, RiskLevel::ReadOnly, PolicyEffect::Allow, None),
        (
            HostTier::Staging,
            RiskLevel::Controlled,
            PolicyEffect::CountdownAuto,
            Some(DEFAULT_COUNTDOWN_SECS),
        ),
        (HostTier::Staging, RiskLevel::HighRisk, PolicyEffect::Ask, None),
        (HostTier::Prod, RiskLevel::ReadOnly, PolicyEffect::Allow, None),
        (HostTier::Prod, RiskLevel::Controlled, PolicyEffect::Ask, None),
        (HostTier::Prod, RiskLevel::HighRisk, PolicyEffect::Ask, None),
        (HostTier::Hardware, RiskLevel::ReadOnly, PolicyEffect::Allow, None),
        (HostTier::Hardware, RiskLevel::Controlled, PolicyEffect::Ask, None),
        (HostTier::Hardware, RiskLevel::HighRisk, PolicyEffect::HandoverOnly, None),
        (HostTier::ReadOnly, RiskLevel::ReadOnly, PolicyEffect::Allow, None),
        (HostTier::ReadOnly, RiskLevel::Controlled, PolicyEffect::Deny, None),
        (HostTier::ReadOnly, RiskLevel::HighRisk, PolicyEffect::Deny, None),
    ];

    for &(tier, risk, expected_effect, expected_countdown) in cases {
        let host = make_host("node", tier, HostSecurityPolicy::default());
        let cmd = match risk {
            RiskLevel::ReadOnly => "ls -la /srv/app",
            RiskLevel::Controlled => "systemctl restart app",
            RiskLevel::HighRisk => "rm -rf /srv/app/cache",
        };
        let decision = evaluate_policy(&PolicyContext {
            host: &host,
            action: PolicyActionKind::Exec,
            command: cmd,
            risk,
            target_paths: &[],
            custom_rules: &[],
            active_grants: &[],
            source: Some("mcp"),
            active_watchers: 1,
            now,
        });
        assert_eq!(
            decision.effect, expected_effect,
            "tier={tier:?} risk={risk:?} expected {expected_effect:?}, got {:?}",
            decision.effect
        );
        assert_eq!(decision.countdown_secs, expected_countdown);
        assert_eq!(decision.host_tier, tier);
    }
}

#[test]
fn path_boundary_enforcement_blocks_system_and_out_of_scope_writes() {
    let now = Utc::now();
    let dev_host = make_host(
        "dev-box",
        HostTier::Dev,
        HostSecurityPolicy {
            allowed_write_paths: vec!["/srv/app".into()],
            deny_paths: vec!["/srv/app/secrets".into()],
            touch_id_sudo_enabled: false,
            countdown_secs: None,
        },
    );

    // 1. Protected system paths & traversal MUST be denied across every write channel.
    for (action, path) in [
        (PolicyActionKind::FsPatch, "/etc/nginx/nginx.conf"),
        (PolicyActionKind::FsPatch, "~/.ssh/authorized_keys"),
        (PolicyActionKind::SftpWrite, "/root/.ssh/id_ed25519"),
        (PolicyActionKind::SftpDelete, "/etc/hosts"),
        (PolicyActionKind::Sync, "/srv/app/../../etc/passwd"),
        (PolicyActionKind::FsPatch, "/srv/app/secrets/prod.env"),
        (PolicyActionKind::FsPatch, "/var/tmp/outside.txt"),
    ] {
        let target_paths = vec![path.to_string()];
        let dec = evaluate_policy(&PolicyContext {
            host: &dev_host,
            action,
            command: "fs_write",
            risk: RiskLevel::Controlled,
            target_paths: &target_paths,
            custom_rules: &[],
            active_grants: &[],
            source: Some("mcp"),
            active_watchers: 1,
            now,
        });
        assert_eq!(
            dec.effect,
            PolicyEffect::Deny,
            "expected Deny for action={action:?} path={path}, got {:?}",
            dec
        );
    }

    // 2. Shell redirection / tee into /etc or ~/.ssh MUST be denied even on Dev without target_paths.
    for cmd in [
        "echo '127.0.0.1 evil' >> /etc/hosts",
        "cat pubkey | tee -a ~/.ssh/authorized_keys",
        "cp /srv/app/a /etc/systemd/system/a.service",
    ] {
        let dec = evaluate_policy(&PolicyContext {
            host: &dev_host,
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
        assert_eq!(dec.effect, PolicyEffect::Deny, "command must be denied: {cmd}");
    }

    // 3. In-scope write inside allowed_write_paths on Dev is allowed.
    let ok_paths = vec!["/srv/app/config.toml".to_string()];
    let ok_dec = evaluate_policy(&PolicyContext {
        host: &dev_host,
        action: PolicyActionKind::FsPatch,
        command: "fs_patch",
        risk: RiskLevel::Controlled,
        target_paths: &ok_paths,
        custom_rules: &[],
        active_grants: &[],
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(ok_dec.effect, PolicyEffect::Allow);
}

#[test]
fn l3_and_sudo_never_auto_approve_or_countdown() {
    let now = Utc::now();
    let dev_touch_id = make_host(
        "dev-mac",
        HostTier::Dev,
        HostSecurityPolicy {
            allowed_write_paths: Vec::new(),
            deny_paths: Vec::new(),
            touch_id_sudo_enabled: true,
            countdown_secs: Some(3),
        },
    );

    // Even with a permissive custom rule AND an active JIT grant, L3 and sudo NEVER auto-allow.
    let permissive_rules = vec![
        PolicyRule {
            id: Uuid::new_v4(),
            pattern: "sudo".into(),
            risk_level: RiskLevel::Controlled,
            reason: Some("attempted override".into()),
            scope: PolicyScope::Host {
                host: "dev-mac".into(),
            },
            effect: Some(PolicyEffect::Allow),
        },
        PolicyRule {
            id: Uuid::new_v4(),
            pattern: "rm -rf".into(),
            risk_level: RiskLevel::HighRisk,
            reason: Some("attempted countdown".into()),
            scope: PolicyScope::Global,
            effect: Some(PolicyEffect::CountdownAuto),
        },
    ];
    let forced_jit = vec![JitGrant {
        id: Uuid::new_v4(),
        scope: PolicyScope::Host {
            host: "dev-mac".into(),
        },
        max_risk: RiskLevel::HighRisk,
        allowed_paths: Vec::new(),
        source: None,
        reason: Some("attempted L3 jit".into()),
        created_at: now,
        expires_at: now + Duration::seconds(900),
        revoked_at: None,
        max_writes_per_min: 12,
    }];
    assert!(!forced_jit[0].allows_risk(RiskLevel::HighRisk));

    let sudo_dec = evaluate_policy(&PolicyContext {
        host: &dev_touch_id,
        action: PolicyActionKind::Exec,
        command: "sudo systemctl restart nginx",
        risk: RiskLevel::Controlled, // Even if caller passes Controlled, sudo escalates to HighRisk!
        target_paths: &[],
        custom_rules: &permissive_rules,
        active_grants: &forced_jit,
        source: Some("mcp"),
        active_watchers: 2,
        now,
    });
    assert_eq!(sudo_dec.effective_risk, RiskLevel::HighRisk);
    assert!(!sudo_dec.effect.is_auto_allow());
    assert_eq!(sudo_dec.effect, PolicyEffect::Ask);
    assert_eq!(sudo_dec.countdown_secs, None);
    assert!(sudo_dec.requires_touch_id);

    let l3_dec = evaluate_policy(&PolicyContext {
        host: &dev_touch_id,
        action: PolicyActionKind::ExecStart,
        command: "rm -rf /srv/app/build",
        risk: RiskLevel::HighRisk,
        target_paths: &[],
        custom_rules: &permissive_rules,
        active_grants: &forced_jit,
        source: Some("mcp"),
        active_watchers: 2,
        now,
    });
    assert!(!l3_dec.effect.is_auto_allow());
    assert_eq!(l3_dec.effect, PolicyEffect::Ask);
    assert_eq!(l3_dec.countdown_secs, None);
    assert!(!l3_dec.requires_touch_id);
}

#[test]
fn jit_grant_activation_rate_breaker_and_emergency_revoke() {
    let now = Utc::now();
    let prod_host = make_host("prod-api", HostTier::Prod, HostSecurityPolicy::default());
    let ro_host = make_host("audit-ro", HostTier::ReadOnly, HostSecurityPolicy::default());

    let mut registry = JitGrantRegistry::new();

    // Before JIT: Prod + L2 -> Ask.
    let before = evaluate_policy(&PolicyContext {
        host: &prod_host,
        action: PolicyActionKind::Exec,
        command: "systemctl reload nginx",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &registry.active_grants(now),
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(before.effect, PolicyEffect::Ask);

    // Grant 15m JIT on prod-api with max 3 writes/min.
    let grant = registry.grant(
        PolicyScope::Host {
            host: "prod-api".into(),
        },
        None, // default 15m (900s)
        vec!["/srv/api".into()],
        Some("mcp".into()),
        Some("release rollout".into()),
        Some(3),
        now,
    );
    assert_eq!((grant.expires_at - grant.created_at).num_seconds(), 900);

    // With active JIT: Prod + L2 in /srv/api -> Allow.
    let active = registry.active_grants(now);
    let in_scope = vec!["/srv/api/app.toml".to_string()];
    let with_jit = evaluate_policy(&PolicyContext {
        host: &prod_host,
        action: PolicyActionKind::FsPatch,
        command: "fs_patch",
        risk: RiskLevel::Controlled,
        target_paths: &in_scope,
        custom_rules: &[],
        active_grants: &active,
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(with_jit.effect, PolicyEffect::Allow);
    assert_eq!(with_jit.jit_grant_id, Some(grant.id));

    // ReadOnly host remains Deny even if a Global JIT exists.
    let global_grant = registry.grant(
        PolicyScope::Global,
        Some(900),
        Vec::new(),
        None,
        None,
        Some(12),
        now,
    );
    let ro_dec = evaluate_policy(&PolicyContext {
        host: &ro_host,
        action: PolicyActionKind::Exec,
        command: "systemctl reload nginx",
        risk: RiskLevel::Controlled,
        target_paths: &[],
        custom_rules: &[],
        active_grants: &registry.active_grants(now),
        source: Some("mcp"),
        active_watchers: 1,
        now,
    });
    assert_eq!(ro_dec.effect, PolicyEffect::Deny);

    // Write-rate circuit breaker trips on the 4th write within 60s (limit = 3).
    assert!(!registry.record_write_and_check_breaker(grant.id, now + Duration::seconds(1)));
    assert!(!registry.record_write_and_check_breaker(grant.id, now + Duration::seconds(2)));
    assert!(!registry.record_write_and_check_breaker(grant.id, now + Duration::seconds(3)));
    assert!(
        registry.record_write_and_check_breaker(grant.id, now + Duration::seconds(4)),
        "4th write in 60s must trip circuit breaker and revoke grant"
    );
    assert!(
        !registry
            .active_grants(now + Duration::seconds(5))
            .iter()
            .any(|g| g.id == grant.id)
    );

    // Emergency panic stop revokes all remaining active grants immediately.
    let revoked_count = registry.revoke_all(now + Duration::seconds(6));
    assert!(revoked_count >= 1);
    assert!(
        !registry
            .active_grants(now + Duration::seconds(7))
            .iter()
            .any(|g| g.id == global_grant.id)
    );
    let after_revoke = evaluate_policy(&PolicyContext {
        host: &prod_host,
        action: PolicyActionKind::FsPatch,
        command: "fs_patch",
        risk: RiskLevel::Controlled,
        target_paths: &in_scope,
        custom_rules: &[],
        active_grants: &registry.active_grants(now + Duration::seconds(7)),
        source: Some("mcp"),
        active_watchers: 1,
        now: now + Duration::seconds(7),
    });
    assert_eq!(after_revoke.effect, PolicyEffect::Ask);

    // Expiry check: fresh grant expires cleanly after 15m + 1s.
    let timed = registry.grant(
        PolicyScope::Host {
            host: "prod-api".into(),
        },
        Some(900),
        Vec::new(),
        None,
        None,
        None,
        now,
    );
    assert!(timed.is_active_at(now + Duration::seconds(899)));
    assert!(!timed.is_active_at(now + Duration::seconds(901)));
}

#[test]
fn headless_no_watcher_safety_floor_degrades_countdown_to_ask() {
    let now = Utc::now();
    let staging = make_host(
        "staging-web",
        HostTier::Staging,
        HostSecurityPolicy {
            allowed_write_paths: Vec::new(),
            deny_paths: Vec::new(),
            touch_id_sudo_enabled: false,
            countdown_secs: Some(7),
        },
    );

    // With an active watcher connected: Staging L2 uses CountdownAuto with configured 7s delay.
    let with_watcher = evaluate_policy(&PolicyContext {
        host: &staging,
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
    assert_eq!(with_watcher.effect, PolicyEffect::CountdownAuto);
    assert_eq!(with_watcher.countdown_secs, Some(7));

    // Without any active watcher (headless safety floor): MUST degrade to Ask with no countdown.
    let no_watcher = evaluate_policy(&PolicyContext {
        host: &staging,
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
    assert_eq!(no_watcher.effect, PolicyEffect::Ask);
    assert_eq!(no_watcher.countdown_secs, None);
}

#[cfg(unix)]
#[tokio::test]
async fn daemon_ipc_persists_host_tier_transport_and_security_policy() {
    use portico_core::AppPaths;
    use portico_daemon::DaemonServer;
    use portico_protocol::{IpcRequest, IpcResponse, UpdateHostInput};
    use tempfile::tempdir;
    use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
    use tokio::net::UnixStream;

    async fn rpc(sock: &str, id: u64, method: &str, params: serde_json::Value) -> IpcResponse {
        let stream = UnixStream::connect(sock).await.unwrap();
        let (r, mut w) = tokio::io::split(stream);
        let mut bytes = serde_json::to_vec(&IpcRequest {
            id,
            method: method.into(),
            params,
        })
        .unwrap();
        bytes.push(b'\n');
        w.write_all(&bytes).await.unwrap();
        w.flush().await.unwrap();
        let mut reader = BufReader::new(r);
        let mut line = String::new();
        reader.read_line(&mut line).await.unwrap();
        serde_json::from_str(&line).unwrap()
    }

    let dir = tempdir().unwrap();
    let sock = dir.path().join("policy.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let daemon = DaemonServer::new(paths).unwrap();
    let task = tokio::spawn(async move { daemon.run().await.unwrap() });

    for _ in 0..30 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    let input = CreateHostInput {
        name: "prod-bastion-01".into(),
        alias: Some("pb01".into()),
        group: Some("prod".into()),
        tags: vec!["prod".into()],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("Public", "10.10.0.5", 22, 0)],
        username: "ops".into(),
        auth: AuthRef::AgentOrDefault,
        proxy_jump: None,
        probe_policy: ProbePolicy::default(),
        tier: HostTier::Prod,
        transport_mode: TransportMode::BastionShell {
            steps: vec![BastionStep {
                expect: "Target:".into(),
                send: "1".into(),
                send_newline: true,
                timeout_ms: 8_000,
            }],
            ready_prompt: Some("$ ".into()),
        },
        security_policy: HostSecurityPolicy {
            allowed_write_paths: vec!["/srv/app".into()],
            deny_paths: vec!["/srv/app/secrets".into()],
            touch_id_sudo_enabled: true,
            countdown_secs: Some(6),
        },
    };
    let add = rpc(&sock, 1, "host.add", serde_json::to_value(&input).unwrap()).await;
    assert!(add.error.is_none(), "host.add failed: {:?}", add.error);
    let created: Host = serde_json::from_value(add.result.unwrap()).unwrap();
    assert_eq!(created.tier, HostTier::Prod);
    assert_eq!(created.transport_mode, input.transport_mode);
    assert_eq!(created.security_policy, input.security_policy);

    let upd = rpc(
        &sock,
        2,
        "host.update",
        serde_json::to_value(UpdateHostInput {
            host: "pb01".into(),
            tier: Some(HostTier::Staging),
            ..Default::default()
        })
        .unwrap(),
    )
    .await;
    assert!(upd.error.is_none(), "host.update failed: {:?}", upd.error);
    let updated: Host = serde_json::from_value(upd.result.unwrap()).unwrap();
    assert_eq!(updated.tier, HostTier::Staging);
    assert_eq!(updated.security_policy, input.security_policy);

    let _ = rpc(&sock, 3, "daemon.stop", json!({})).await;
    task.await.unwrap();
}
