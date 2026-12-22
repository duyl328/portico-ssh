#![cfg(unix)]

use portico_core::AppPaths;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AuthRef, CreateHostInput, Endpoint, HostTier, IpcRequest, IpcResponse,
};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::UnixStream;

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

async fn setup_daemon() -> (tempfile::TempDir, String, tokio::task::JoinHandle<()>) {
    let dir = tempdir().unwrap();
    let sock = dir
        .path()
        .join("inline-sudo-password.sock")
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
    (dir, sock, task)
}

#[tokio::test]
async fn approve_sudo_password_supports_one_shot_and_save_for_touch_id() {
    let (_dir, sock, task) = setup_daemon().await;

    let add_res = rpc(
        &sock,
        2,
        "host.add",
        serde_json::to_value(CreateHostInput {
            name: "gpu-5090".into(),
            alias: None,
            group: None,
            tags: vec![],
            profile: Default::default(),
            endpoints: vec![Endpoint::new("LAN", "127.0.0.1", 22, 0)],
            username: "yuanll".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            probe_policy: Default::default(),
            tier: HostTier::Dev,
            security_policy: Default::default(),
            transport_mode: Default::default(),
        })
        .unwrap(),
    )
    .await;
    assert!(add_res.error.is_none(), "{:?}", add_res.error);

    // 1. Trigger a pending sudo approval (wait_approval_secs = 0 returns immediately with approval_id).
    let exec_1 = rpc(
        &sock,
        3,
        "ai.exec",
        json!({
            "host": "gpu-5090",
            "command": "sudo useradd -m shengcq",
            "wait_approval_secs": 0
        }),
    )
    .await;
    assert!(exec_1.error.is_none(), "{:?}", exec_1.error);
    let exec_1_val = exec_1.result.unwrap();
    assert_eq!(exec_1_val["status"], "pending_approval");
    let approval_id_1 = exec_1_val["approval_id"].as_str().unwrap().to_string();

    // Empty password must be rejected cleanly.
    let empty_err = rpc(
        &sock,
        4,
        "approval.approve_sudo_password",
        json!({ "id": approval_id_1, "password": "", "save_for_touch_id": false }),
    )
    .await;
    assert!(empty_err.error.is_some());

    // One-shot password approval (save_for_touch_id = false) approves without persisting secret or enabling Touch ID.
    let ok_one_shot = rpc(
        &sock,
        5,
        "approval.approve_sudo_password",
        json!({
            "id": approval_id_1,
            "password": "one-shot-secret",
            "save_for_touch_id": false
        }),
    )
    .await;
    assert!(ok_one_shot.error.is_none(), "{:?}", ok_one_shot.error);
    let val_1 = ok_one_shot.result.unwrap();
    assert_eq!(val_1["saved_for_touch_id"], false);
    assert_eq!(val_1["touch_id_sudo_enabled"], false);
    assert_eq!(val_1["approval"]["state"], "approved");

    let cred_status_1 = rpc(
        &sock,
        6,
        "host.sudo_credential.status",
        json!({ "host": "gpu-5090" }),
    )
    .await
    .result
    .unwrap();
    assert_eq!(cred_status_1["has_stored_password"], false);
    assert_eq!(cred_status_1["touch_id_sudo_enabled"], false);

    // 2. Second sudo approval with save_for_touch_id = true persists password in Vault AND enables Touch ID sudo.
    let exec_2 = rpc(
        &sock,
        7,
        "ai.exec",
        json!({
            "host": "gpu-5090",
            "command": "sudo systemctl status ssh",
            "wait_approval_secs": 0
        }),
    )
    .await;
    let approval_id_2 = exec_2.result.unwrap()["approval_id"]
        .as_str()
        .unwrap()
        .to_string();

    let ok_saved = rpc(
        &sock,
        8,
        "approval.approve_sudo_password",
        json!({
            "id": approval_id_2,
            "password": "saved-sudo-secret",
            "save_for_touch_id": true
        }),
    )
    .await;
    assert!(ok_saved.error.is_none(), "{:?}", ok_saved.error);
    let val_2 = ok_saved.result.unwrap();
    assert_eq!(val_2["saved_for_touch_id"], true);
    assert_eq!(val_2["touch_id_sudo_enabled"], true);

    let cred_status_2 = rpc(
        &sock,
        9,
        "host.sudo_credential.status",
        json!({ "host": "gpu-5090" }),
    )
    .await
    .result
    .unwrap();
    assert_eq!(cred_status_2["has_stored_password"], true);
    assert_eq!(cred_status_2["touch_id_sudo_enabled"], true);

    task.abort();
}
