#![cfg(unix)]

use std::path::{Path, PathBuf};
use std::time::Duration;

use chrono::Utc;
use portico_core::AppPaths;
use portico_core::CoreError;
use portico_core::ssh::MAX_BASTION_STEPS;
use portico_core::store::HostStore;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AuthRef, BastionStep, CreateHostInput, Endpoint, Host, HostProfile, HostSecurityPolicy,
    HostTier, IpcRequest, IpcResponse, ProbePolicy, TransportMode, UpdateHostInput,
};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::UnixStream;
use uuid::Uuid;

async fn start_daemon(tmp: &Path) -> (PathBuf, PathBuf, tokio::task::JoinHandle<()>) {
    let sock = tmp.join("porticod.sock");
    let paths =
        AppPaths::from_data_dir(tmp).with_ipc_override(sock.to_string_lossy().to_string());
    let hosts_path = paths.hosts_file();
    let server = DaemonServer::new(paths).expect("create daemon server");
    let handle = tokio::spawn(async move {
        let _ = server.run().await;
    });
    for _ in 0..40 {
        if sock.exists() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    (sock, hosts_path, handle)
}

async fn rpc(sock: &Path, id: u64, method: &str, params: Value) -> IpcResponse {
    let stream = UnixStream::connect(sock).await.expect("connect daemon");
    let (read_half, mut write_half) = stream.into_split();
    let req = IpcRequest {
        id,
        method: method.into(),
        params,
    };
    let line = format!("{}\n", serde_json::to_string(&req).unwrap());
    write_half.write_all(line.as_bytes()).await.unwrap();
    write_half.flush().await.unwrap();

    let mut reader = BufReader::new(read_half);
    let mut resp_line = String::new();
    reader.read_line(&mut resp_line).await.unwrap();
    serde_json::from_str(&resp_line).unwrap()
}

fn step(expect: &str, send: &str) -> BastionStep {
    BastionStep {
        expect: expect.into(),
        send: send.into(),
        send_newline: true,
        timeout_ms: 5_000,
    }
}

fn host_input(name: &str, transport_mode: TransportMode) -> CreateHostInput {
    CreateHostInput {
        name: name.into(),
        alias: None,
        group: Some("bastion".into()),
        tags: vec!["bastion".into()],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("LAN", "10.0.0.10", 22, 0)],
        username: "ops".into(),
        auth: AuthRef::AgentOrDefault,
        proxy_jump: None,
        probe_policy: ProbePolicy::default(),
        tier: HostTier::Dev,
        transport_mode,
        security_policy: HostSecurityPolicy::default(),
    }
}

#[tokio::test]
async fn daemon_host_add_and_update_validate_bastion_transport_before_persisting() {
    let tmp = tempdir().unwrap();
    let (sock, hosts_path, daemon_task) = start_daemon(tmp.path()).await;

    // 1. Invalid bastion configs must fail host.add with invalid_input, leak no secrets, and not create hosts.json.
    let invalid_cases = [
        (
            "bad-pw-send",
            vec![step("Select target:", "password=hunter2-secret-value")],
            Some("hunter2-secret-value"),
            "must never be stored",
        ),
        (
            "bad-otp-send",
            vec![step("Select target:", "otp:482910")],
            Some("482910"),
            "must never be stored",
        ),
        (
            "bad-2fa-expect",
            vec![step("Enter 2FA code:", "998877")],
            Some("998877"),
            "must never be stored",
        ),
        (
            "bad-pw-expect",
            vec![step("Password:", "top-secret-pw")],
            Some("top-secret-pw"),
            "must never be stored",
        ),
        (
            "too-many-steps",
            (0..=MAX_BASTION_STEPS)
                .map(|i| step("Menu:", &i.to_string()))
                .collect(),
            None,
            "maximum of 20 steps",
        ),
    ];

    for (idx, (name, steps, secret_needle, expected_msg)) in invalid_cases.iter().enumerate() {
        let input = host_input(
            name,
            TransportMode::BastionShell {
                steps: steps.clone(),
                ready_prompt: Some("$ ".into()),
            },
        );
        let resp = rpc(
            &sock,
            10 + idx as u64,
            "host.add",
            serde_json::to_value(input).unwrap(),
        )
        .await;
        let err = resp
            .error
            .unwrap_or_else(|| panic!("host.add should reject invalid case '{name}'"));
        assert_eq!(err.code, "invalid_input", "case '{name}'");
        assert!(
            err.message.contains(expected_msg),
            "case '{name}': unexpected message '{}'",
            err.message
        );
        if let Some(secret) = secret_needle {
            assert!(
                !err.message.contains(secret),
                "case '{name}': error leaked secret value: '{}'",
                err.message
            );
        }
        assert!(
            !hosts_path.exists(),
            "case '{name}': invalid host.add must not persist hosts.json"
        );
    }

    // 2. Valid menu config (1 step and exact 20-step boundary) persists cleanly via host.add.
    let valid_mode = TransportMode::BastionShell {
        steps: vec![step("Select target:", "prod-01")],
        ready_prompt: Some("$ ".into()),
    };
    let add_ok = rpc(
        &sock,
        30,
        "host.add",
        serde_json::to_value(host_input("bastion-ok", valid_mode.clone())).unwrap(),
    )
    .await;
    assert!(add_ok.error.is_none(), "valid host.add failed: {:?}", add_ok.error);
    let created: Host = serde_json::from_value(add_ok.result.unwrap()).unwrap();
    assert_eq!(created.transport_mode, valid_mode);

    let max_ok_steps: Vec<BastionStep> = (0..MAX_BASTION_STEPS)
        .map(|i| step("Menu:", &format!("node-{i}")))
        .collect();
    let max_ok_mode = TransportMode::BastionShell {
        steps: max_ok_steps,
        ready_prompt: Some("# ".into()),
    };
    let add_max_ok = rpc(
        &sock,
        31,
        "host.add",
        serde_json::to_value(host_input("bastion-20", max_ok_mode.clone())).unwrap(),
    )
    .await;
    assert!(
        add_max_ok.error.is_none(),
        "20-step host.add failed: {:?}",
        add_max_ok.error
    );

    let bytes_before_update = std::fs::read(&hosts_path).unwrap();

    // 3. Invalid bastion configs must fail host.update atomically without mutating tier or hosts.json.
    for (idx, (name, steps, secret_needle, expected_msg)) in invalid_cases.iter().enumerate() {
        let upd = UpdateHostInput {
            host: "bastion-ok".into(),
            tier: Some(HostTier::Prod),
            transport_mode: Some(TransportMode::BastionShell {
                steps: steps.clone(),
                ready_prompt: Some("$ ".into()),
            }),
            ..Default::default()
        };
        let resp = rpc(
            &sock,
            50 + idx as u64,
            "host.update",
            serde_json::to_value(upd).unwrap(),
        )
        .await;
        let err = resp
            .error
            .unwrap_or_else(|| panic!("host.update should reject invalid case '{name}'"));
        assert_eq!(err.code, "invalid_input", "update case '{name}'");
        assert!(
            err.message.contains(expected_msg),
            "update case '{name}': unexpected message '{}'",
            err.message
        );
        if let Some(secret) = secret_needle {
            assert!(
                !err.message.contains(secret),
                "update case '{name}': error leaked secret value: '{}'",
                err.message
            );
        }
        assert_eq!(
            std::fs::read(&hosts_path).unwrap(),
            bytes_before_update,
            "update case '{name}': hosts.json must remain unchanged"
        );
    }

    let get_after_reject = rpc(&sock, 70, "host.get", json!({ "query": "bastion-ok" })).await;
    let unchanged: Host = serde_json::from_value(get_after_reject.result.unwrap()).unwrap();
    assert_eq!(unchanged.tier, HostTier::Dev);
    assert_eq!(unchanged.transport_mode, valid_mode);

    // 4. Valid bastion update succeeds and persists across HostStore reload.
    let updated_mode = TransportMode::BastionShell {
        steps: vec![
            step("Region:", "cn-north"),
            step("Select target:", "app-02"),
        ],
        ready_prompt: Some("~$ ".into()),
    };
    let upd_ok = rpc(
        &sock,
        71,
        "host.update",
        serde_json::to_value(UpdateHostInput {
            host: "bastion-ok".into(),
            transport_mode: Some(updated_mode.clone()),
            ..Default::default()
        })
        .unwrap(),
    )
    .await;
    assert!(upd_ok.error.is_none(), "valid host.update failed: {:?}", upd_ok.error);

    let reloaded = HostStore::load(hosts_path).unwrap();
    assert_eq!(
        reloaded.find("bastion-ok").unwrap().transport_mode,
        updated_mode
    );
    assert_eq!(
        reloaded.find("bastion-20").unwrap().transport_mode,
        max_ok_mode
    );

    let _ = rpc(&sock, 999, "daemon.stop", json!({})).await;
    let _ = daemon_task.await;
}

#[test]
fn host_store_set_transport_mode_validates_and_preserves_legacy_json_compatibility() {
    let tmp = tempdir().unwrap();
    let hosts_path = tmp.path().join("hosts.json");

    // Legacy hosts.json lacking transport_mode must still load cleanly as TransportMode::Exec.
    let legacy_id = Uuid::new_v4();
    let now = Utc::now().to_rfc3339();
    let legacy_json = json!({
        "version": 1,
        "hosts": [{
            "id": legacy_id,
            "name": "legacy-jump",
            "endpoints": [{
                "id": Uuid::new_v4(),
                "label": "LAN",
                "address": "10.0.1.20",
                "port": 22
            }],
            "username": "ops",
            "created_at": now,
            "updated_at": now
        }]
    });
    std::fs::write(&hosts_path, serde_json::to_vec_pretty(&legacy_json).unwrap()).unwrap();
    let initial_bytes = std::fs::read(&hosts_path).unwrap();

    let mut store = HostStore::load(hosts_path.clone()).unwrap();
    assert_eq!(
        store.get_by_id(legacy_id).unwrap().transport_mode,
        TransportMode::Exec
    );

    let rejected_modes = [
        (
            TransportMode::BastionShell {
                steps: vec![step("Select:", "passwd=leaked-pw-99")],
                ready_prompt: None,
            },
            Some("leaked-pw-99"),
            "must never be stored",
        ),
        (
            TransportMode::BastionShell {
                steps: vec![step("Select:", "totp:731942")],
                ready_prompt: None,
            },
            Some("731942"),
            "must never be stored",
        ),
        (
            TransportMode::BastionShell {
                steps: vec![step("2FA token:", "112233")],
                ready_prompt: None,
            },
            Some("112233"),
            "must never be stored",
        ),
        (
            TransportMode::BastionShell {
                steps: (0..=MAX_BASTION_STEPS)
                    .map(|i| step("Menu:", &i.to_string()))
                    .collect(),
                ready_prompt: None,
            },
            None,
            "maximum of 20 steps",
        ),
    ];

    for (mode, secret_needle, expected_msg) in rejected_modes {
        let err = store
            .set_transport_mode("legacy-jump", mode)
            .expect_err("set_transport_mode must reject invalid bastion config");
        match err {
            CoreError::InvalidInput(msg) => {
                assert!(msg.contains(expected_msg), "unexpected error: {msg}");
                if let Some(secret) = secret_needle {
                    assert!(!msg.contains(secret), "error leaked secret: {msg}");
                }
            }
            other => panic!("expected CoreError::InvalidInput, got {other:?}"),
        }
        assert_eq!(
            store.get_by_id(legacy_id).unwrap().transport_mode,
            TransportMode::Exec
        );
        assert_eq!(std::fs::read(&hosts_path).unwrap(), initial_bytes);
    }

    let valid_mode = TransportMode::BastionShell {
        steps: vec![step("Select server:", "web-01")],
        ready_prompt: Some("$ ".into()),
    };
    store
        .set_transport_mode("legacy-jump", valid_mode.clone())
        .unwrap();

    let reloaded = HostStore::load(hosts_path).unwrap();
    assert_eq!(
        reloaded.get_by_id(legacy_id).unwrap().transport_mode,
        valid_mode
    );
}
