#![cfg(unix)]

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AuthRef, CreateHostInput, Endpoint, Host, HostSecurityPolicy, HostTier, IpcRequest,
    IpcResponse,
};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::UnixStream;
use uuid::Uuid;

async fn rpc(sock: &str, id: u64, method: &str, params: Value) -> IpcResponse {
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

async fn setup_daemon() -> (
    tempfile::TempDir,
    String,
    tokio::task::JoinHandle<()>,
    Uuid,
) {
    let dir = tempdir().unwrap();
    let sock = dir
        .path()
        .join("security-policy-countdown.sock")
        .to_string_lossy()
        .to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let daemon = DaemonServer::new(paths).unwrap();
    let task = tokio::spawn(async move { daemon.run().await.unwrap() });
    for _ in 0..40 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    assert!(
        rpc(&sock, 1, "vault.init", json!({ "passphrase": "pass" }))
            .await
            .error
            .is_none()
    );
    let key = generate_ed25519_key("client").unwrap();
    let put = rpc(
        &sock,
        2,
        "vault.put_secret",
        json!({
            "name": "client-key",
            "payload": {
                "kind": "ssh_private_key",
                "private_key_pem": key.private_key_pem,
                "public_key": key.public_key_openssh
            }
        }),
    )
    .await;
    assert!(put.error.is_none(), "vault.put_secret failed: {:?}", put.error);
    let secret_id = Uuid::parse_str(put.result.unwrap()["id"].as_str().unwrap()).unwrap();
    (dir, sock, task, secret_id)
}

#[tokio::test]
async fn host_security_policy_set_distinguishes_missing_and_null_countdown_secs() {
    let (_dir, sock, task, secret_id) = setup_daemon().await;

    let add_resp = rpc(
        &sock,
        3,
        "host.add",
        serde_json::to_value(CreateHostInput {
            name: "staging-api".into(),
            alias: None,
            group: Some("infra".into()),
            tags: vec!["staging".into()],
            profile: Default::default(),
            endpoints: vec![Endpoint::new("LAN", "127.0.0.1", 22, 0)],
            username: "ops".into(),
            auth: AuthRef::VaultSecret { secret_id },
            proxy_jump: None,
            probe_policy: Default::default(),
            tier: HostTier::Staging,
            transport_mode: Default::default(),
            security_policy: HostSecurityPolicy::default(),
        })
        .unwrap(),
    )
    .await;
    assert!(add_resp.error.is_none(), "host.add failed: {:?}", add_resp.error);

    // 1. Explicitly set countdown_secs to 10.
    let set_resp = rpc(
        &sock,
        4,
        "host.security_policy.set",
        json!({
            "host": "staging-api",
            "countdown_secs": 10
        }),
    )
    .await;
    assert!(set_resp.error.is_none(), "set countdown_secs failed: {:?}", set_resp.error);
    let after_set: Host = serde_json::from_value(set_resp.result.unwrap()).unwrap();
    assert_eq!(after_set.security_policy.countdown_secs, Some(10));

    // 2. Update other fields while omitting countdown_secs -> must preserve 10.
    let partial_resp = rpc(
        &sock,
        5,
        "host.security_policy.set",
        json!({
            "host": "staging-api",
            "touch_id_sudo_enabled": true,
            "deny_paths": ["/var/secret"]
        }),
    )
    .await;
    assert!(
        partial_resp.error.is_none(),
        "partial update failed: {:?}",
        partial_resp.error
    );
    let after_partial: Host = serde_json::from_value(partial_resp.result.unwrap()).unwrap();
    assert_eq!(after_partial.security_policy.countdown_secs, Some(10));
    assert!(after_partial.security_policy.touch_id_sudo_enabled);
    assert_eq!(after_partial.security_policy.deny_paths, vec!["/var/secret"]);

    // 3. Explicitly pass countdown_secs: null (matches NSNull in macOS client) -> must clear to None.
    let clear_resp = rpc(
        &sock,
        6,
        "host.security_policy.set",
        json!({
            "host": "staging-api",
            "countdown_secs": null
        }),
    )
    .await;
    assert!(clear_resp.error.is_none(), "clear countdown_secs failed: {:?}", clear_resp.error);
    let after_clear: Host = serde_json::from_value(clear_resp.result.unwrap()).unwrap();
    assert_eq!(after_clear.security_policy.countdown_secs, None);
    assert!(after_clear.security_policy.touch_id_sudo_enabled);
    assert_eq!(after_clear.security_policy.deny_paths, vec!["/var/secret"]);

    // Verify persisted state via host.list reflects the cleared countdown_secs.
    let list_resp = rpc(&sock, 7, "host.list", json!({})).await;
    assert!(list_resp.error.is_none(), "host.list failed: {:?}", list_resp.error);
    let hosts: Vec<Host> = serde_json::from_value(list_resp.result.unwrap()).unwrap();
    let stored = hosts.iter().find(|h| h.name == "staging-api").unwrap();
    assert_eq!(stored.security_policy.countdown_secs, None);
    assert!(stored.security_policy.touch_id_sudo_enabled);
    assert_eq!(stored.security_policy.deny_paths, vec!["/var/secret"]);

    // Explicit null top-level countdown_secs also overrides a full security_policy payload.
    let override_resp = rpc(
        &sock,
        8,
        "host.security_policy.set",
        json!({
            "host": "staging-api",
            "security_policy": {
                "allowed_write_paths": [],
                "deny_paths": ["/var/secret"],
                "touch_id_sudo_enabled": true,
                "countdown_secs": 20
            },
            "countdown_secs": null
        }),
    )
    .await;
    assert!(
        override_resp.error.is_none(),
        "override clear failed: {:?}",
        override_resp.error
    );
    let after_override: Host = serde_json::from_value(override_resp.result.unwrap()).unwrap();
    assert_eq!(after_override.security_policy.countdown_secs, None);

    // Non-numeric countdown_secs is rejected cleanly.
    let invalid_resp = rpc(
        &sock,
        9,
        "host.security_policy.set",
        json!({
            "host": "staging-api",
            "countdown_secs": "10"
        }),
    )
    .await;
    assert!(invalid_resp.error.is_some());

    let _ = rpc(&sock, 99, "daemon.stop", json!({})).await;
    task.await.unwrap();
}
