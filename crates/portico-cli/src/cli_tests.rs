use std::sync::{Arc, Mutex};

use clap::Parser;
use portico_core::{AppPaths, CommandStore, HostStore};
use portico_protocol::{
    ApprovalRecord, AuthRef, CreateHostInput, Endpoint, HostProfile, HostSecurityPolicy, HostTier,
    IpcRequest, IpcResponse, JitGrant, KbiChallenge, PolicyEffect, PolicyScope, ProbePolicy,
    RiskLevel,
};
use serde_json::{Value, json};
use tempfile::tempdir;
use uuid::Uuid;

use crate::client::IpcClient;
use crate::commands::cmd::{ApprovalAction, CmdAction};
use crate::commands::host::{HostAction, apply_host_paths_update, run as run_host};
use crate::commands::policy::{
    JitAction, JitArgs, PolicyAction, PolicyArgs, PolicyEffectChoice, run_jit, run_policy,
};
use crate::commands::watch::{
    WatchInputAction, execute_watch_action, poll_watch_state, render_dashboard,
    send_watcher_heartbeat, send_watcher_unregister,
};
use crate::{Cli, Command};

#[test]
fn cli_parses_approval_watch_host_security_policy_and_jit_commands() {
    // 1. portico approval watch
    let cli = Cli::try_parse_from([
        "portico",
        "approval",
        "watch",
        "--interval-ms",
        "500",
        "--heartbeat-secs",
        "2",
        "--inline",
        "--no-color",
    ])
    .expect("approval watch must parse");
    match cli.command {
        Command::Approval(args) => match args.action {
            ApprovalAction::Watch {
                tty,
                native_dialog,
                inline,
                interval_ms,
                heartbeat_secs,
                no_color,
            } => {
                assert!(!tty);
                assert!(!native_dialog);
                assert!(inline);
                assert_eq!(interval_ms, 500);
                assert_eq!(heartbeat_secs, 2);
                assert!(no_color);
            }
            other => panic!("unexpected approval action: {other:?}"),
        },
        other => panic!("unexpected command: {other:?}"),
    }

    // 2. portico host tier <host> <tier>
    let cli = Cli::try_parse_from([
        "portico",
        "host",
        "tier",
        "prod-api-01",
        "read-only",
        "--countdown-secs",
        "8",
    ])
    .expect("host tier must parse");
    match cli.command {
        Command::Host(args) => match args.action {
            HostAction::Tier {
                host,
                tier,
                countdown_secs,
            } => {
                assert_eq!(host, "prod-api-01");
                assert_eq!(tier, HostTier::ReadOnly);
                assert_eq!(countdown_secs, Some(8));
            }
            other => panic!("unexpected host action: {other:?}"),
        },
        other => panic!("unexpected command: {other:?}"),
    }

    // 3. portico host paths <host> --allow/--deny
    let cli = Cli::try_parse_from([
        "portico",
        "host",
        "paths",
        "prod-api-01",
        "--allow",
        "/srv/app",
        "--allow",
        "/var/log/app",
        "--deny",
        "/srv/app/secrets",
    ])
    .expect("host paths must parse");
    match cli.command {
        Command::Host(args) => match args.action {
            HostAction::Paths {
                host, allow, deny, ..
            } => {
                assert_eq!(host, "prod-api-01");
                assert_eq!(allow, vec!["/srv/app", "/var/log/app"]);
                assert_eq!(deny, vec!["/srv/app/secrets"]);
            }
            other => panic!("unexpected host action: {other:?}"),
        },
        other => panic!("unexpected command: {other:?}"),
    }

    // 4. portico host sudo-touchid <host> --enable / --disable (mutually exclusive)
    let cli = Cli::try_parse_from(["portico", "host", "sudo-touchid", "mac-dev", "--enable"])
        .expect("host sudo-touchid --enable must parse");
    match cli.command {
        Command::Host(args) => match args.action {
            HostAction::SudoTouchid {
                host,
                enable,
                disable,
            } => {
                assert_eq!(host, "mac-dev");
                assert!(enable);
                assert!(!disable);
            }
            other => panic!("unexpected host action: {other:?}"),
        },
        other => panic!("unexpected command: {other:?}"),
    }
    assert!(
        Cli::try_parse_from([
            "portico",
            "host",
            "sudo-touchid",
            "mac-dev",
            "--enable",
            "--disable",
        ])
        .is_err(),
        "--enable and --disable must conflict"
    );

    // 5. portico policy add/list/remove with --scope and --effect
    let cli = Cli::try_parse_from([
        "portico",
        "policy",
        "add",
        "--pattern",
        "docker system prune",
        "--scope",
        "tier:prod",
        "--effect",
        "deny",
        "--reason",
        "protect prod images",
    ])
    .expect("policy add must parse");
    match cli.command {
        Command::Policy(args) => match args.action {
            PolicyAction::Add {
                pattern_opt,
                scope,
                effect,
                reason,
                ..
            } => {
                assert_eq!(pattern_opt.as_deref(), Some("docker system prune"));
                assert_eq!(scope, "tier:prod");
                assert_eq!(effect, Some(PolicyEffectChoice::Deny));
                assert_eq!(reason.as_deref(), Some("protect prod images"));
            }
            other => panic!("unexpected policy action: {other:?}"),
        },
        other => panic!("unexpected command: {other:?}"),
    }

    // Positional pattern form on `portico policy add`
    let cli_pos = Cli::try_parse_from([
        "portico",
        "policy",
        "add",
        "systemctl reload",
        "--scope",
        "host:web-01",
        "--effect",
        "countdown-auto",
    ])
    .expect("positional policy add must parse");
    assert!(matches!(
        cli_pos.command,
        Command::Policy(PolicyArgs {
            action: PolicyAction::Add {
                pattern_pos: Some(_),
                effect: Some(PolicyEffectChoice::CountdownAuto),
                ..
            }
        })
    ));

    // Legacy `portico cmd policy-add` also supports --scope & --effect
    let cli_legacy = Cli::try_parse_from([
        "portico",
        "cmd",
        "policy-add",
        "--pattern",
        "ros2 topic pub",
        "--scope",
        "tier:hardware",
        "--effect",
        "handover-only",
    ])
    .expect("cmd policy-add must support --scope and --effect");
    assert!(matches!(
        cli_legacy.command,
        Command::Cmd(crate::commands::cmd::CmdArgs {
            action: CmdAction::PolicyAdd {
                effect: Some(PolicyEffectChoice::HandoverOnly),
                ..
            }
        })
    ));

    let rule_id = Uuid::new_v4();
    let cli_rm = Cli::try_parse_from(["portico", "policy", "remove", &rule_id.to_string()])
        .expect("policy remove must parse");
    assert!(matches!(
        cli_rm.command,
        Command::Policy(PolicyArgs {
            action: PolicyAction::Remove { id }
        }) if id == rule_id
    ));

    // 6. portico jit list & portico jit revoke-all
    let cli_jit_list = Cli::try_parse_from(["portico", "jit", "list", "--all"])
        .expect("jit list must parse");
    assert!(matches!(
        cli_jit_list.command,
        Command::Jit(JitArgs {
            action: JitAction::List { all: true }
        })
    ));

    let cli_jit_stop = Cli::try_parse_from(["portico", "jit", "revoke-all"])
        .expect("jit revoke-all must parse");
    assert!(matches!(
        cli_jit_stop.command,
        Command::Jit(JitArgs {
            action: JitAction::RevokeAll
        })
    ));
}

#[test]
fn host_paths_helper_normalizes_dedups_and_warns_on_protected_paths() {
    let mut policy = HostSecurityPolicy::default();
    let warnings = apply_host_paths_update(
        &mut policy,
        &[
            "/srv/app/".into(),
            "/srv/app".into(),
            "/etc/nginx".into(),
            "~/.ssh/authorized_keys".into(),
        ],
        &["/srv/app/secrets/".into()],
        &[],
        &[],
        false,
        false,
        false,
    );
    assert_eq!(warnings.len(), 2);
    assert_eq!(
        policy.allowed_write_paths,
        vec!["/srv/app", "/etc/nginx", "~/.ssh/authorized_keys"]
    );
    assert_eq!(policy.deny_paths, vec!["/srv/app/secrets"]);

    let _ = apply_host_paths_update(
        &mut policy,
        &[],
        &[],
        &["/etc/nginx".into(), "~/.ssh/authorized_keys".into()],
        &[],
        false,
        false,
        false,
    );
    assert_eq!(policy.allowed_write_paths, vec!["/srv/app"]);
}

#[tokio::test]
async fn host_tier_paths_and_sudo_touchid_persist_end_to_end_via_host_store() {
    let dir = tempdir().unwrap();
    let sock = dir.path().join("missing.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock);
    paths.ensure_dirs().unwrap();

    let mut store = HostStore::load(paths.hosts_file()).unwrap();
    store
        .add(CreateHostInput {
            name: "prod-web-01".into(),
            alias: Some("pw01".into()),
            group: Some("prod".into()),
            tags: vec!["linux".into()],
            profile: HostProfile::default(),
            endpoints: vec![Endpoint::new("LAN", "10.0.1.10", 22, 0)],
            username: "ops".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            probe_policy: ProbePolicy::default(),
            tier: HostTier::Dev,
            transport_mode: Default::default(),
            security_policy: HostSecurityPolicy::default(),
        })
        .unwrap();

    // Execute real CLI handlers for tier, paths, sudo-touchid
    run_host(
        crate::commands::host::HostArgs {
            action: HostAction::Tier {
                host: "pw01".into(),
                tier: HostTier::Prod,
                countdown_secs: Some(7),
            },
        },
        &paths,
        true,
    )
    .await
    .unwrap();

    run_host(
        crate::commands::host::HostArgs {
            action: HostAction::Paths {
                host: "pw01".into(),
                allow: vec!["/srv/web".into(), "/var/log/web".into()],
                deny: vec!["/srv/web/.env".into()],
                remove_allow: Vec::new(),
                remove_deny: Vec::new(),
                clear_allow: false,
                clear_deny: false,
                replace: false,
            },
        },
        &paths,
        true,
    )
    .await
    .unwrap();

    run_host(
        crate::commands::host::HostArgs {
            action: HostAction::SudoTouchid {
                host: "pw01".into(),
                enable: true,
                disable: false,
            },
        },
        &paths,
        true,
    )
    .await
    .unwrap();

    let reloaded = HostStore::load(paths.hosts_file()).unwrap();
    let host = reloaded.find("prod-web-01").unwrap();
    assert_eq!(host.tier, HostTier::Prod);
    assert_eq!(host.security_policy.countdown_secs, Some(7));
    assert_eq!(
        host.security_policy.allowed_write_paths,
        vec!["/srv/web", "/var/log/web"]
    );
    assert_eq!(host.security_policy.deny_paths, vec!["/srv/web/.env"]);
    assert!(host.security_policy.touch_id_sudo_enabled);

    // Also test offline `policy add` + `policy list` + `policy remove` end-to-end
    run_policy(
        PolicyArgs {
            action: PolicyAction::Add {
                pattern_pos: None,
                pattern_opt: Some("systemctl restart nginx".into()),
                risk: None,
                scope: "tier:prod".into(),
                effect: Some(PolicyEffectChoice::Ask),
                reason: Some("require explicit signoff".into()),
            },
        },
        &paths,
        true,
    )
    .await
    .unwrap();

    let cmd_store = CommandStore::load(paths.commands_file()).unwrap();
    assert_eq!(cmd_store.list_policy_rules().len(), 1);
    let rule = &cmd_store.list_policy_rules()[0];
    assert_eq!(
        rule.scope,
        PolicyScope::Tier {
            tier: HostTier::Prod
        }
    );
    assert_eq!(rule.effect, Some(PolicyEffect::Ask));
    let rule_id = rule.id;

    run_policy(
        PolicyArgs {
            action: PolicyAction::Remove { id: rule_id },
        },
        &paths,
        true,
    )
    .await
    .unwrap();
    assert!(
        CommandStore::load(paths.commands_file())
            .unwrap()
            .list_policy_rules()
            .is_empty()
    );
}

#[cfg(unix)]
#[tokio::test]
async fn watch_heartbeat_actions_kbi_reply_and_jit_cli_roundtrip_over_ipc() {
    use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
    use tokio::net::UnixListener;

    let dir = tempdir().unwrap();
    let sock = dir.path().join("mock-watch.sock");
    let sock_str = sock.to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock_str.clone());

    let l2_id = Uuid::new_v4();
    let l3_id = Uuid::new_v4();
    let kbi_id = Uuid::new_v4();
    let jit_id = Uuid::new_v4();

    let recorded_calls: Arc<Mutex<Vec<(String, Value)>>> = Arc::new(Mutex::new(Vec::new()));
    let calls_srv = Arc::clone(&recorded_calls);

    let listener = UnixListener::bind(&sock).unwrap();
    let server_task = tokio::spawn(async move {
        loop {
            let Ok((stream, _)) = listener.accept().await else {
                break;
            };
            let calls = Arc::clone(&calls_srv);
            tokio::spawn(async move {
                let (r, mut w) = tokio::io::split(stream);
                let mut reader = BufReader::new(r);
                let mut line = String::new();
                if reader.read_line(&mut line).await.unwrap_or(0) == 0 {
                    return;
                }
                let req: IpcRequest = serde_json::from_str(&line).unwrap();
                calls
                    .lock()
                    .unwrap()
                    .push((req.method.clone(), req.params.clone()));

                let resp = match req.method.as_str() {
                    "approval.watcher_heartbeat" => {
                        IpcResponse::ok(req.id, json!({ "active_watchers": 1 }))
                    }
                    "approval.watcher_unregister" => {
                        IpcResponse::ok(req.id, json!({ "active_watchers": 0 }))
                    }
                    "approval.list" => IpcResponse::ok(
                        req.id,
                        json!([
                            {
                                "id": l2_id,
                                "host_name": "staging-api",
                                "command": "systemctl restart api",
                                "risk": "controlled",
                                "reason": "staging L2 countdown",
                                "host_cautions": ["Peak traffic window 18:00-22:00"],
                                "source": "mcp",
                                "state": "pending",
                                "created_at": "2026-12-22T06:00:00Z",
                                "host_tier": "staging",
                                "effect": "countdown_auto",
                                "countdown_secs": 5,
                                "matched_rule": "tier:staging",
                                "requires_touch_id": false
                            },
                            {
                                "id": l3_id,
                                "host_name": "prod-db",
                                "command": "sudo systemctl stop postgres",
                                "risk": "high_risk",
                                "reason": "sudo requires explicit approval",
                                "host_cautions": ["Primary production DB"],
                                "source": "mcp",
                                "state": "pending",
                                "created_at": "2026-12-22T06:00:00Z",
                                "host_tier": "prod",
                                "effect": "ask",
                                "countdown_secs": null,
                                "matched_rule": "sudo",
                                "requires_touch_id": true
                            }
                        ]),
                    ),
                    "approval.decide" => {
                        let id = req.params["id"].as_str().unwrap().to_string();
                        let approve = req.params["approve"].as_bool().unwrap();
                        IpcResponse::ok(
                            req.id,
                            json!({
                                "id": id,
                                "host_name": "staging-api",
                                "command": "systemctl restart api",
                                "risk": "controlled",
                                "reason": "decided",
                                "state": if approve { "approved" } else { "rejected" },
                                "created_at": "2026-12-22T06:00:00Z",
                                "host_tier": "staging",
                                "effect": "countdown_auto"
                            }),
                        )
                    }
                    "auth.kbi_list" => IpcResponse::ok(
                        req.id,
                        json!([
                            {
                                "challenge_id": kbi_id,
                                "host_name": "bastion-01",
                                "username": "ops",
                                "name": "2FA",
                                "instructions": "Enter OTP",
                                "prompts": [{ "prompt": "OTP:", "echo": false }],
                                "created_at": "2026-12-22T06:00:00Z",
                                "expires_at": "2026-12-22T06:05:00Z"
                            }
                        ]),
                    ),
                    "auth.kbi_reply" => IpcResponse::ok(req.id, json!({ "accepted": true })),
                    "jit.list" => IpcResponse::ok(
                        req.id,
                        json!([
                            {
                                "id": jit_id,
                                "scope": { "type": "host", "host": "staging-api" },
                                "max_risk": "controlled",
                                "allowed_paths": ["/srv/api"],
                                "source": "mcp",
                                "reason": "15m JIT",
                                "created_at": "2026-12-22T06:00:00Z",
                                "expires_at": "2026-12-22T06:15:00Z",
                                "max_writes_per_min": 12
                            }
                        ]),
                    ),
                    "jit.grant" => IpcResponse::ok(
                        req.id,
                        json!({
                            "id": jit_id,
                            "scope": req.params["scope"],
                            "max_risk": "controlled",
                            "allowed_paths": [],
                            "source": "mcp",
                            "reason": "15m JIT granted via portico approval watch",
                            "created_at": "2026-12-22T06:00:00Z",
                            "expires_at": "2026-12-22T06:15:00Z",
                            "max_writes_per_min": 12
                        }),
                    ),
                    "jit.revoke_all" => IpcResponse::ok(req.id, json!({ "revoked_count": 2 })),
                    other => IpcResponse::err(req.id, "invalid_input", format!("unknown method '{other}'")),
                };
                let mut out = serde_json::to_vec(&resp).unwrap();
                out.push(b'\n');
                let _ = w.write_all(&out).await;
                let _ = w.flush().await;
            });
        }
    });

    let client = IpcClient::new(sock_str);
    assert!(send_watcher_heartbeat(&client, "cli-watch-test", 15).await);

    let snap = poll_watch_state(&client, "cli-watch-test", true).await;
    assert!(snap.connected);
    assert!(snap.heartbeat_active);
    assert_eq!(snap.approvals.len(), 2);
    assert_eq!(snap.kbi_challenges.len(), 1);
    assert_eq!(snap.active_jit_count, 1);

    let frame = render_dashboard(&snap, snap.approvals[0].created_at.timestamp() + 1, false);
    assert!(frame.contains("L2 COUNTDOWN AUTO-APPROVE: 4s remaining"));
    assert!(frame.contains("TOUCH ID REQUIRED"));
    assert!(frame.contains("[2FA/OTP #1]"));

    // 15m JIT on L3/sudo MUST be blocked locally without calling jit.grant!
    let blocked_msg = execute_watch_action(
        &client,
        &paths,
        &snap,
        WatchInputAction::ApproveJit15m { index: 2 },
        true,
    )
    .await;
    assert!(blocked_msg.contains("Blocked"));
    assert!(
        !recorded_calls
            .lock()
            .unwrap()
            .iter()
            .any(|(m, _)| m == "jit.grant")
    );

    // 15m JIT on L2 MUST send jit.grant (ttl=900) + approval.decide (approve=true)
    let jit_msg = execute_watch_action(
        &client,
        &paths,
        &snap,
        WatchInputAction::ApproveJit15m { index: 1 },
        true,
    )
    .await;
    assert!(jit_msg.contains("granted 15m L2 JIT"));

    // 2FA OTP reply must submit exact code and never echo it into status message
    let otp_msg = execute_watch_action(
        &client,
        &paths,
        &snap,
        WatchInputAction::AnswerOtp {
            index: 1,
            inline_code: Some("987654".into()),
        },
        true,
    )
    .await;
    assert!(otp_msg.contains("Submitted 2FA/OTP"));
    assert!(!otp_msg.contains("987654"));

    // CLI `portico jit list` and `portico jit revoke-all`
    run_jit(
        JitArgs {
            action: JitAction::List { all: false },
        },
        &paths,
        true,
    )
    .await
    .unwrap();
    run_jit(
        JitArgs {
            action: JitAction::RevokeAll,
        },
        &paths,
        true,
    )
    .await
    .unwrap();

    send_watcher_unregister(&client, "cli-watch-test").await;

    let methods: Vec<String> = recorded_calls
        .lock()
        .unwrap()
        .iter()
        .map(|(m, _)| m.clone())
        .collect();
    assert!(methods.contains(&"approval.watcher_heartbeat".to_string()));
    assert!(methods.contains(&"approval.watcher_unregister".to_string()));
    assert!(methods.contains(&"jit.grant".to_string()));
    assert!(methods.contains(&"auth.kbi_reply".to_string()));
    assert!(methods.contains(&"jit.list".to_string()));
    assert!(methods.contains(&"jit.revoke_all".to_string()));

    // Verify types used in mock match protocol deserialization cleanly
    let _: ApprovalRecord = snap.approvals[0].clone();
    let _: KbiChallenge = snap.kbi_challenges[0].clone();
    let _ = RiskLevel::Controlled;
    let _ = JitGrant::DEFAULT_TTL_SECS;

    server_task.abort();
}

#[cfg(unix)]
#[tokio::test]
async fn host_security_cli_persists_through_live_porticod_daemon_ipc() {
    use portico_daemon::DaemonServer;

    let dir = tempdir().unwrap();
    let sock = dir.path().join("daemon.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let daemon = DaemonServer::new(paths.clone()).unwrap();
    let task = tokio::spawn(async move { daemon.run().await.unwrap() });

    for _ in 0..40 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    run_host(
        crate::commands::host::HostArgs {
            action: HostAction::Add {
                name: "edge-robot-01".into(),
                alias: Some("r01".into()),
                group: Some("lab".into()),
                user: "unitree".into(),
                endpoints: vec!["LAN=10.0.0.55:22".into()],
                tags: vec!["ros2".into()],
                identity_file: None,
                proxy_jump: None,
                purpose: Some("quadruped".into()),
                hardware: Some("Jetson Orin".into()),
                tier: HostTier::Hardware,
            },
        },
        &paths,
        true,
    )
    .await
    .unwrap();

    run_host(
        crate::commands::host::HostArgs {
            action: HostAction::Tier {
                host: "r01".into(),
                tier: HostTier::Staging,
                countdown_secs: Some(6),
            },
        },
        &paths,
        true,
    )
    .await
    .unwrap();

    run_host(
        crate::commands::host::HostArgs {
            action: HostAction::Paths {
                host: "r01".into(),
                allow: vec!["/home/unitree/ws".into()],
                deny: vec!["/home/unitree/ws/calibration".into()],
                remove_allow: Vec::new(),
                remove_deny: Vec::new(),
                clear_allow: false,
                clear_deny: false,
                replace: false,
            },
        },
        &paths,
        true,
    )
    .await
    .unwrap();

    run_host(
        crate::commands::host::HostArgs {
            action: HostAction::SudoTouchid {
                host: "r01".into(),
                enable: true,
                disable: false,
            },
        },
        &paths,
        true,
    )
    .await
    .unwrap();

    let client = IpcClient::new(sock);
    let host: portico_protocol::Host = client
        .call("host.get", json!({ "query": "edge-robot-01" }))
        .await
        .unwrap();
    assert_eq!(host.tier, HostTier::Staging);
    assert_eq!(host.security_policy.countdown_secs, Some(6));
    assert_eq!(
        host.security_policy.allowed_write_paths,
        vec!["/home/unitree/ws"]
    );
    assert_eq!(
        host.security_policy.deny_paths,
        vec!["/home/unitree/ws/calibration"]
    );
    assert!(host.security_policy.touch_id_sudo_enabled);

    let _ = client.call::<Value>("daemon.stop", json!({})).await;
    task.await.unwrap();
}
