#![cfg(unix)]

use std::collections::HashMap;
use std::net::SocketAddr;
use std::sync::{Arc, Mutex};

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_core::vault::sudo_secret_name;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AiAsyncJobStatus, AiExecResponse, AiExecStatus, AiFsPatchResponse, AiTunnelInfo,
    ApprovalRecord, ApprovalState, AuthRef, CreateHostInput, Endpoint, Host, HostSecurityPolicy,
    HostTier, IpcRequest, IpcResponse, JitGrant, PolicyEffect, RiskLevel, VaultSecretMeta,
};
use russh::server::{
    self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey,
};
use russh::{Channel, ChannelId};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader, copy_bidirectional};
use tokio::net::{TcpListener, TcpStream, UnixStream};
use uuid::Uuid;

#[derive(Clone, Default)]
struct MockSshState {
    executed_commands: Arc<Mutex<Vec<String>>>,
}

#[derive(Clone)]
struct PolicyMockServer {
    state: MockSshState,
}

impl server::Server for PolicyMockServer {
    type Handler = PolicyMockHandler;
    fn new_client(&mut self, _peer: Option<SocketAddr>) -> Self::Handler {
        PolicyMockHandler {
            state: self.state.clone(),
            sudo_channels: HashMap::new(),
        }
    }
}

struct SudoChannelSession {
    nonce: String,
    stdin_buf: Vec<u8>,
    attempts: usize,
}

struct PolicyMockHandler {
    state: MockSshState,
    sudo_channels: HashMap<ChannelId, SudoChannelSession>,
}

fn extract_sudo_prompt_nonce(cmd: &str) -> Option<String> {
    let idx = cmd.find("-p '")?;
    let rest = &cmd[idx + 4..];
    let end = rest.find('\'')?;
    Some(rest[..end].to_string())
}

impl server::Handler for PolicyMockHandler {
    type Error = russh::Error;

    async fn auth_publickey_offered(
        &mut self,
        _u: &str,
        _k: PublicKeyOffer<'_>,
    ) -> Result<Auth, Self::Error> {
        Ok(Auth::Accept)
    }

    async fn auth_publickey(
        &mut self,
        _u: &str,
        _k: VerifiedPublicKey<'_>,
    ) -> Result<Auth, Self::Error> {
        Ok(Auth::Accept)
    }

    async fn channel_open_session(
        &mut self,
        _ch: Channel<Msg>,
        reply: ChannelOpenHandle,
        _session: &mut Session,
    ) -> Result<(), Self::Error> {
        reply.accept().await;
        Ok(())
    }

    async fn channel_open_direct_tcpip(
        &mut self,
        channel: Channel<Msg>,
        host_to_connect: &str,
        port_to_connect: u32,
        _originator_address: &str,
        _originator_port: u32,
        reply: ChannelOpenHandle,
        _session: &mut Session,
    ) -> Result<(), Self::Error> {
        let target = format!("{host_to_connect}:{port_to_connect}");
        match TcpStream::connect(&target).await {
            Ok(mut upstream) => {
                reply.accept().await;
                tokio::spawn(async move {
                    let mut ssh_stream = channel.into_stream();
                    let _ = copy_bidirectional(&mut ssh_stream, &mut upstream).await;
                });
            }
            Err(_) => {
                reply
                    .reject(russh::ChannelOpenFailure::ConnectFailed)
                    .await;
            }
        }
        Ok(())
    }

    async fn exec_request(
        &mut self,
        channel: ChannelId,
        data: &[u8],
        session: &mut Session,
    ) -> Result<(), Self::Error> {
        let cmd = String::from_utf8_lossy(data).to_string();
        self.state.executed_commands.lock().unwrap().push(cmd.clone());
        session.channel_success(channel)?;

        // Simulate `sudo -S -p '<nonce>'` interactive stdin auth when rewritten by Portico.
        if cmd.contains("sudo -S -p '") {
            if let Some(nonce) = extract_sudo_prompt_nonce(&cmd) {
                session.extended_data(channel, 1, format!("{nonce}\n").into_bytes())?;
                self.sudo_channels.insert(
                    channel,
                    SudoChannelSession {
                        nonce,
                        stdin_buf: Vec::new(),
                        attempts: 0,
                    },
                );
                return Ok(());
            }
        }

        // Handle real local POSIX fs_patch/fs_read shell scripts on temp paths safely.
        if cmd.contains("PORTICO_HASH=") || cmd.contains("base64") {
            let output = std::process::Command::new("/bin/sh").arg("-c").arg(&cmd).output();
            match output {
                Ok(out) => {
                    if !out.stdout.is_empty() {
                        session.data(channel, out.stdout)?;
                    }
                    if !out.stderr.is_empty() {
                        session.extended_data(channel, 1, out.stderr)?;
                    }
                    session.exit_status_request(channel, out.status.code().unwrap_or(1) as u32)?;
                }
                Err(e) => {
                    session.extended_data(channel, 1, format!("sh err: {e}\n").into_bytes())?;
                    session.exit_status_request(channel, 1)?;
                }
            }
        } else {
            session.data(channel, format!("EXECUTED:{cmd}\n").into_bytes())?;
            session.exit_status_request(channel, 0)?;
        }

        session.eof(channel)?;
        session.close(channel)?;
        Ok(())
    }

    async fn data(
        &mut self,
        channel: ChannelId,
        data: &[u8],
        session: &mut Session,
    ) -> Result<(), Self::Error> {
        let Some(entry) = self.sudo_channels.get_mut(&channel) else {
            return Ok(());
        };
        entry.stdin_buf.extend_from_slice(data);
        if let Some(nl_pos) = entry.stdin_buf.iter().position(|&b| b == b'\n') {
            let line = String::from_utf8_lossy(&entry.stdin_buf[..nl_pos]).to_string();
            entry.stdin_buf.drain(..=nl_pos);
            entry.attempts += 1;

            if line == "super-secret-sudo-42" {
                self.sudo_channels.remove(&channel);
                session.data(channel, b"SUDO_ELEVATED_OK\npost-line\n".to_vec())?;
                session.exit_status_request(channel, 0)?;
                session.eof(channel)?;
                session.close(channel)?;
            } else {
                // Wrong password: emit repeat prompt nonce to verify repeat-prompt abort!
                let prompt = format!("Sorry, try again.\n{}\n", entry.nonce);
                session.extended_data(channel, 1, prompt.into_bytes())?;
            }
        }
        Ok(())
    }
}

async fn start_mock_ssh() -> (u16, MockSshState) {
    let host_key = generate_ed25519_key("policy-mock").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let state = MockSshState::default();
    let mut srv = PolicyMockServer {
        state: state.clone(),
    };
    tokio::spawn(async move {
        let _ = srv.run_on_socket(Arc::new(cfg), &listener).await;
    });
    (port, state)
}

async fn start_echo_server() -> u16 {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    tokio::spawn(async move {
        while let Ok((mut stream, _)) = listener.accept().await {
            tokio::spawn(async move {
                let mut buf = [0u8; 64];
                if let Ok(n) = stream.read(&mut buf).await {
                    if n > 0 {
                        let _ = stream.write_all(&buf[..n]).await;
                    }
                }
            });
        }
    });
    port
}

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

async fn setup_daemon_with_key(
    ssh_port: u16,
) -> (
    tempfile::TempDir,
    String,
    tokio::task::JoinHandle<()>,
    Uuid,
) {
    let dir = tempdir().unwrap();
    let sock = dir.path().join("policy-gate.sock").to_string_lossy().to_string();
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
    assert!(put.error.is_none());
    let secret_id = Uuid::parse_str(put.result.unwrap()["id"].as_str().unwrap()).unwrap();
    let _ = ssh_port;
    (dir, sock, task, secret_id)
}

async fn add_host(
    sock: &str,
    id: u64,
    name: &str,
    ssh_port: u16,
    secret_id: Uuid,
    tier: HostTier,
    security_policy: HostSecurityPolicy,
) -> Host {
    let resp = rpc(
        sock,
        id,
        "host.add",
        serde_json::to_value(CreateHostInput {
            name: name.into(),
            alias: None,
            group: Some("infra".into()),
            tags: vec![tier.as_str().into()],
            profile: Default::default(),
            endpoints: vec![Endpoint::new("LAN", "127.0.0.1", ssh_port, 0)],
            username: "ops".into(),
            auth: AuthRef::VaultSecret { secret_id },
            proxy_jump: None,
            probe_policy: Default::default(),
            tier,
            transport_mode: Default::default(),
            security_policy,
        })
        .unwrap(),
    )
    .await;
    assert!(resp.error.is_none(), "host.add failed: {:?}", resp.error);
    serde_json::from_value(resp.result.unwrap()).unwrap()
}

#[tokio::test]
async fn full_chain_blocking_across_exec_async_fs_patch_sync_sftp_and_tunnel() {
    let (ssh_port, ssh_state) = start_mock_ssh().await;
    let echo_port = start_echo_server().await;
    let (_dir, sock, task, secret_id) = setup_daemon_with_key(ssh_port).await;

    let sandbox_dir = tempdir().unwrap();
    let allowed_root = sandbox_dir.path().to_string_lossy().to_string();
    let allowed_file = sandbox_dir.path().join("app.conf");
    std::fs::write(&allowed_file, "port = 8080\n").unwrap();
    let denied_dir = sandbox_dir.path().join("secrets");
    std::fs::create_dir_all(&denied_dir).unwrap();
    let denied_file = denied_dir.join("prod.env");
    std::fs::write(&denied_file, "API_KEY=123\n").unwrap();

    let local_sync_dir = tempdir().unwrap();
    std::fs::write(local_sync_dir.path().join("index.txt"), "hello").unwrap();

    add_host(
        &sock,
        10,
        "dev-box",
        ssh_port,
        secret_id,
        HostTier::Dev,
        HostSecurityPolicy {
            allowed_write_paths: vec![allowed_root.clone()],
            deny_paths: vec![denied_dir.to_string_lossy().to_string()],
            touch_id_sudo_enabled: false,
            countdown_secs: None,
        },
    )
    .await;
    add_host(
        &sock,
        11,
        "ro-box",
        ssh_port,
        secret_id,
        HostTier::ReadOnly,
        HostSecurityPolicy::default(),
    )
    .await;
    add_host(
        &sock,
        12,
        "prod-box",
        ssh_port,
        secret_id,
        HostTier::Prod,
        HostSecurityPolicy::default(),
    )
    .await;
    add_host(
        &sock,
        13,
        "hw-box",
        ssh_port,
        secret_id,
        HostTier::Hardware,
        HostSecurityPolicy::default(),
    )
    .await;

    // 1. ai.exec: protected paths (/etc, ~/.ssh) & ReadOnly mutations are HARD DENIED before SSH.
    for (host, cmd) in [
        ("dev-box", "echo evil >> /etc/hosts"),
        ("dev-box", "cat key | tee -a ~/.ssh/authorized_keys"),
        ("ro-box", "systemctl restart nginx"),
    ] {
        let resp = rpc(&sock, 20, "ai.exec", json!({ "host": host, "command": cmd })).await;
        let out: AiExecResponse = serde_json::from_value(resp.result.unwrap()).unwrap();
        assert_eq!(out.status, AiExecStatus::Rejected, "expected Rejected for {host}: {cmd}");
        assert!(out.approval_id.is_none());
    }

    // 2. ai.exec_start: protected path is HARD DENIED; Prod L2 returns PendingApproval with host_tier=Prod.
    let es_deny = rpc(
        &sock,
        21,
        "ai.exec_start",
        json!({ "host": "dev-box", "command": "cp /tmp/a /etc/hosts" }),
    )
    .await;
    let es_deny_out: AiAsyncJobStatus = serde_json::from_value(es_deny.result.unwrap()).unwrap();
    assert_eq!(es_deny_out.status, AiExecStatus::Rejected);
    assert!(es_deny_out.approval_id.is_none());

    let es_prod = rpc(
        &sock,
        22,
        "ai.exec_start",
        json!({ "host": "prod-box", "command": "systemctl reload nginx" }),
    )
    .await;
    let es_prod_out: AiAsyncJobStatus = serde_json::from_value(es_prod.result.unwrap()).unwrap();
    assert_eq!(es_prod_out.status, AiExecStatus::PendingApproval);
    let prod_es_id = es_prod_out.approval_id.unwrap();
    let rec: ApprovalRecord = serde_json::from_value(
        rpc(&sock, 23, "approval.get", json!({ "id": prod_es_id }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(rec.host_tier, HostTier::Prod);
    assert_eq!(rec.effect, PolicyEffect::Ask);

    // 3. Hardware L3 returns HandoverOnly, and direct approval.decide(approve=true) MUST fail!
    let hw_l3 = rpc(
        &sock,
        24,
        "ai.exec",
        json!({ "host": "hw-box", "command": "rm -rf /tmp/build" }),
    )
    .await;
    let hw_out: AiExecResponse = serde_json::from_value(hw_l3.result.unwrap()).unwrap();
    assert_eq!(hw_out.status, AiExecStatus::PendingApproval);
    let hw_id = hw_out.approval_id.unwrap();
    let hw_rec: ApprovalRecord = serde_json::from_value(
        rpc(&sock, 25, "approval.get", json!({ "id": hw_id }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(hw_rec.effect, PolicyEffect::HandoverOnly);
    let bad_approve = rpc(&sock, 26, "approval.decide", json!({ "id": hw_id, "approve": true })).await;
    assert!(bad_approve.error.is_some(), "handover_only approval must reject direct approve");

    // 4. ai.fs_patch: /etc, ~/.ssh, deny_paths, and outside allowed_write_paths are HARD DENIED;
    //    in-scope allowed_write_paths on Dev succeeds!
    for bad_path in [
        "/etc/hosts",
        "~/.ssh/authorized_keys",
        denied_file.to_string_lossy().as_ref(),
        "/var/tmp/outside.conf",
    ] {
        let resp = rpc(
            &sock,
            30,
            "ai.fs_patch",
            json!({
                "host": "dev-box",
                "path": bad_path,
                "old_text": "a",
                "new_text": "b"
            }),
        )
        .await;
        let out: AiFsPatchResponse = serde_json::from_value(resp.result.unwrap()).unwrap();
        assert_eq!(out.status, AiExecStatus::Rejected, "fs_patch must deny {bad_path}");
        assert!(out.approval_id.is_none());

        // ai.fs_write must enforce the exact same 4D path sandbox without touching SSH!
        let w_resp = rpc(
            &sock,
            305,
            "ai.fs_write",
            json!({
                "host": "dev-box",
                "path": bad_path,
                "content": "malicious"
            }),
        )
        .await;
        let w_out: AiFsPatchResponse = serde_json::from_value(w_resp.result.unwrap()).unwrap();
        assert_eq!(w_out.status, AiExecStatus::Rejected, "fs_write must deny {bad_path}");
        assert!(w_out.approval_id.is_none());
    }

    // Confirm ZERO SSH commands ran for any of the blocked attempts above!
    assert!(
        ssh_state.executed_commands.lock().unwrap().is_empty(),
        "blocked operations must never reach SSH"
    );

    let ok_patch = rpc(
        &sock,
        31,
        "ai.fs_patch",
        json!({
            "host": "dev-box",
            "path": allowed_file.to_string_lossy(),
            "old_text": "port = 8080",
            "new_text": "port = 9090"
        }),
    )
    .await;
    let ok_patch_out: AiFsPatchResponse = serde_json::from_value(ok_patch.result.unwrap()).unwrap();
    assert_eq!(ok_patch_out.status, AiExecStatus::Ok);
    assert!(std::fs::read_to_string(&allowed_file).unwrap().contains("port = 9090"));

    // 5. ai.remote_sync / remote.sync & remote.cp upload: protected paths, traversal & ReadOnly blocked.
    let sync_etc = rpc(
        &sock,
        40,
        "ai.remote_sync",
        json!({
            "host": "dev-box",
            "local_dir": local_sync_dir.path().to_string_lossy(),
            "remote_dir": "/etc/nginx"
        }),
    )
    .await;
    assert!(sync_etc.error.as_ref().unwrap().message.contains("policy_denied"));

    let sync_trav = rpc(
        &sock,
        41,
        "remote.sync",
        json!({
            "host": "dev-box",
            "local_dir": local_sync_dir.path().to_string_lossy(),
            "remote_dir": allowed_root,
            "paths": ["../../../../etc/passwd"]
        }),
    )
    .await;
    assert!(sync_trav.error.as_ref().unwrap().message.contains("policy_denied"));

    let sync_ro = rpc(
        &sock,
        42,
        "remote.sync",
        json!({
            "host": "ro-box",
            "local_dir": local_sync_dir.path().to_string_lossy(),
            "remote_dir": "/srv/app"
        }),
    )
    .await;
    assert!(sync_ro.error.as_ref().unwrap().message.contains("policy_denied"));

    let sync_prod = rpc(
        &sock,
        43,
        "remote.sync",
        json!({
            "host": "prod-box",
            "local_dir": local_sync_dir.path().to_string_lossy(),
            "remote_dir": "/srv/app"
        }),
    )
    .await;
    assert!(sync_prod.error.as_ref().unwrap().message.contains("approval_required"));

    // 6. SFTP write/delete (mkdir, create_file, rename, delete, chmod, upload): protected & ReadOnly denied; Prod asks.
    for (method, params) in [
        ("sftp.mkdir", json!({ "host": "dev-box", "path": "/etc/evil" })),
        ("sftp.create_file", json!({ "host": "dev-box", "path": "~/.ssh/authorized_keys" })),
        ("sftp.rename", json!({ "host": "dev-box", "old_path": format!("{allowed_root}/a"), "new_path": "/etc/hosts" })),
        ("sftp.delete", json!({ "host": "dev-box", "paths": ["/etc/hosts"] })),
        ("sftp.chmod", json!({ "host": "dev-box", "path": "/etc/shadow", "mode": "777" })),
        ("transfer.upload", json!({ "host": "dev-box", "local_path": "/tmp/a", "remote_dir": "/etc" })),
        ("sftp.mkdir", json!({ "host": "ro-box", "path": "/srv/app/new" })),
        ("sftp.delete", json!({ "host": "ro-box", "paths": ["/srv/app/old"] })),
    ] {
        let resp = rpc(&sock, 50, method, params).await;
        assert!(
            resp.error.as_ref().is_some_and(|e| e.message.contains("policy_denied")),
            "{method} expected policy_denied, got: {:?}",
            resp.error
        );
    }

    let sftp_prod = rpc(&sock, 51, "sftp.mkdir", json!({ "host": "prod-box", "path": "/srv/app/new" })).await;
    assert!(
        sftp_prod
            .error
            .as_ref()
            .is_some_and(|e| e.message.contains("approval_required"))
    );

    // 7. tunnel.open: ReadOnly denied, Prod requires approval and succeeds once approved!
    let tun_ro = rpc(
        &sock,
        60,
        "tunnel.open",
        json!({ "host": "ro-box", "remote_host": "127.0.0.1", "remote_port": echo_port }),
    )
    .await;
    assert!(tun_ro.error.as_ref().unwrap().message.contains("policy_denied"));

    let tun_prod = rpc(
        &sock,
        61,
        "tunnel.open",
        json!({ "host": "prod-box", "remote_host": "127.0.0.1", "remote_port": echo_port }),
    )
    .await;
    let err_msg = tun_prod.error.unwrap().message;
    assert!(err_msg.contains("approval_required"), "unexpected error: {err_msg}");
    let tun_pending: Vec<ApprovalRecord> = serde_json::from_value(
        rpc(&sock, 62, "approval.list", json!({ "only_pending": true }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    let tun_rec = tun_pending
        .iter()
        .find(|r| r.host_name == "prod-box" && r.command.starts_with("tunnel.open"))
        .expect("tunnel.open pending approval must exist");
    assert!(
        rpc(&sock, 63, "approval.decide", json!({ "id": tun_rec.id, "approve": true }))
            .await
            .error
            .is_none()
    );
    let tun_ok = rpc(
        &sock,
        64,
        "tunnel.open",
        json!({
            "host": "prod-box",
            "remote_host": "127.0.0.1",
            "remote_port": echo_port,
            "approval_id": tun_rec.id
        }),
    )
    .await;
    assert!(tun_ok.error.is_none(), "approved tunnel.open failed: {:?}", tun_ok.error);
    let tun_info: AiTunnelInfo = serde_json::from_value(tun_ok.result.unwrap()).unwrap();
    let _ = rpc(&sock, 65, "tunnel.close", json!({ "id": tun_info.id })).await;

    let _ = rpc(&sock, 99, "daemon.stop", json!({})).await;
    task.await.unwrap();
}

#[tokio::test]
async fn l2_countdown_auto_approve_watcher_floor_and_cancel_on_reject() {
    let (ssh_port, ssh_state) = start_mock_ssh().await;
    let (_dir, sock, task, secret_id) = setup_daemon_with_key(ssh_port).await;

    add_host(
        &sock,
        10,
        "staging-web",
        ssh_port,
        secret_id,
        HostTier::Staging,
        HostSecurityPolicy::default(),
    )
    .await;
    // Configure 1s countdown via `host.security_policy.set`
    let upd = rpc(
        &sock,
        11,
        "host.security_policy.set",
        json!({ "host": "staging-web", "countdown_secs": 1 }),
    )
    .await;
    assert!(upd.error.is_none(), "host.security_policy.set failed: {:?}", upd.error);
    let updated_host: Host = serde_json::from_value(upd.result.unwrap()).unwrap();
    assert_eq!(updated_host.security_policy.countdown_secs, Some(1));

    // 1. Headless safety floor (0 watchers): MUST degrade CountdownAuto to Ask and NEVER auto-approve.
    let no_watcher_resp = rpc(
        &sock,
        12,
        "ai.exec",
        json!({ "host": "staging-web", "command": "systemctl restart app" }),
    )
    .await;
    let nw: AiExecResponse = serde_json::from_value(no_watcher_resp.result.unwrap()).unwrap();
    assert_eq!(nw.status, AiExecStatus::PendingApproval);
    let nw_id = nw.approval_id.unwrap();
    let nw_rec: ApprovalRecord = serde_json::from_value(
        rpc(&sock, 13, "approval.get", json!({ "id": nw_id }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(nw_rec.effect, PolicyEffect::Ask);
    assert_eq!(nw_rec.countdown_secs, None);
    tokio::time::sleep(std::time::Duration::from_millis(1200)).await;
    let nw_after: ApprovalRecord = serde_json::from_value(
        rpc(&sock, 14, "approval.get", json!({ "id": nw_id }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(nw_after.state, ApprovalState::Pending, "must NEVER auto-approve without watcher");
    let _ = rpc(&sock, 15, "approval.decide", json!({ "id": nw_id, "approve": false })).await;

    // 2. Register active watcher via heartbeat -> L2 countdown auto-approves cleanly!
    let hb = rpc(
        &sock,
        20,
        "approval.watcher_heartbeat",
        json!({ "watcher_id": "test-watcher-1", "kind": "cli_watch", "ttl_secs": 30 }),
    )
    .await;
    assert_eq!(hb.result.unwrap()["active_watchers"].as_u64(), Some(1));

    let sock_cd = sock.clone();
    let cd_call = tokio::spawn(async move {
        rpc(
            &sock_cd,
            21,
            "ai.exec",
            json!({
                "host": "staging-web",
                "command": "systemctl restart api",
                "wait_approval_secs": 5
            }),
        )
        .await
    });

    // Observe the pending countdown_auto record while the 1s timer is ticking.
    let mut saw_countdown = false;
    for _ in 0..25 {
        let list: Vec<ApprovalRecord> = serde_json::from_value(
            rpc(&sock, 22, "approval.list", json!({ "only_pending": true }))
                .await
                .result
                .unwrap(),
        )
        .unwrap();
        if let Some(rec) = list.iter().find(|r| r.command == "systemctl restart api") {
            assert_eq!(rec.effect, PolicyEffect::CountdownAuto);
            assert_eq!(rec.countdown_secs, Some(1));
            assert_eq!(rec.host_tier, HostTier::Staging);
            saw_countdown = true;
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(25)).await;
    }
    assert!(saw_countdown, "watcher should see pending countdown_auto record");

    let cd_res: AiExecResponse =
        serde_json::from_value(cd_call.await.unwrap().result.unwrap()).unwrap();
    assert_eq!(cd_res.status, AiExecStatus::Ok, "countdown auto-approve must execute command");
    assert!(
        cd_res
            .lines
            .iter()
            .any(|l| l.starts_with("EXECUTED:") && l.contains("systemctl restart api")),
        "lines: {:?}",
        cd_res.lines
    );

    // 3. Human rejects during 4s countdown -> timer cancelled immediately & command NEVER runs!
    assert!(
        rpc(
            &sock,
            30,
            "host.security_policy.set",
            json!({ "host": "staging-web", "countdown_secs": 4 }),
        )
        .await
        .error
        .is_none()
    );
    let sock_rej = sock.clone();
    let rej_call = tokio::spawn(async move {
        rpc(
            &sock_rej,
            31,
            "ai.exec",
            json!({
                "host": "staging-web",
                "command": "systemctl restart cancelled-svc",
                "wait_approval_secs": 10
            }),
        )
        .await
    });
    let mut rej_id = None;
    for _ in 0..40 {
        let list: Vec<ApprovalRecord> = serde_json::from_value(
            rpc(&sock, 32, "approval.list", json!({ "only_pending": true }))
                .await
                .result
                .unwrap(),
        )
        .unwrap();
        if let Some(rec) = list.iter().find(|r| r.command == "systemctl restart cancelled-svc") {
            rej_id = Some(rec.id);
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(25)).await;
    }
    let rej_id = rej_id.expect("pending countdown record should exist");
    let started_cancel = std::time::Instant::now();
    assert!(
        rpc(&sock, 33, "approval.decide", json!({ "id": rej_id, "approve": false }))
            .await
            .error
            .is_none()
    );
    let rej_res: AiExecResponse =
        serde_json::from_value(rej_call.await.unwrap().result.unwrap()).unwrap();
    assert_eq!(rej_res.status, AiExecStatus::Rejected);
    assert!(
        started_cancel.elapsed() < std::time::Duration::from_secs(2),
        "reject must cancel countdown immediately"
    );
    assert!(
        !ssh_state
            .executed_commands
            .lock()
            .unwrap()
            .iter()
            .any(|c| c.contains("cancelled-svc"))
    );

    // 4. L3 & sudo NEVER countdown even with active watcher online!
    let sudo_resp = rpc(
        &sock,
        40,
        "ai.exec",
        json!({ "host": "staging-web", "command": "sudo systemctl restart api" }),
    )
    .await;
    let sudo_out: AiExecResponse = serde_json::from_value(sudo_resp.result.unwrap()).unwrap();
    assert_eq!(sudo_out.status, AiExecStatus::PendingApproval);
    let sudo_rec: ApprovalRecord = serde_json::from_value(
        rpc(&sock, 41, "approval.get", json!({ "id": sudo_out.approval_id.unwrap() }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(sudo_rec.effect, PolicyEffect::Ask);
    assert_eq!(sudo_rec.countdown_secs, None);

    // 5. Mid-countdown watcher disconnect MUST abort auto-approve and degrade to Ask!
    assert!(
        rpc(
            &sock,
            50,
            "host.security_policy.set",
            json!({ "host": "staging-web", "countdown_secs": 1 }),
        )
        .await
        .error
        .is_none()
    );
    let drop_resp = rpc(
        &sock,
        51,
        "ai.exec",
        json!({ "host": "staging-web", "command": "systemctl restart after-drop" }),
    )
    .await;
    let drop_out: AiExecResponse = serde_json::from_value(drop_resp.result.unwrap()).unwrap();
    let drop_id = drop_out.approval_id.unwrap();
    let unreg = rpc(
        &sock,
        52,
        "approval.watcher_unregister",
        json!({ "watcher_id": "test-watcher-1" }),
    )
    .await;
    assert_eq!(unreg.result.unwrap()["active_watchers"].as_u64(), Some(0));

    tokio::time::sleep(std::time::Duration::from_millis(1250)).await;
    let drop_after: ApprovalRecord = serde_json::from_value(
        rpc(&sock, 53, "approval.get", json!({ "id": drop_id }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(drop_after.state, ApprovalState::Pending);
    assert_eq!(drop_after.effect, PolicyEffect::Ask);
    assert_eq!(drop_after.countdown_secs, None);

    let _ = rpc(&sock, 99, "daemon.stop", json!({})).await;
    task.await.unwrap();
}

#[tokio::test]
async fn jit_decide_with_jit_rate_breaker_and_emergency_revoke_all() {
    let (ssh_port, _ssh_state) = start_mock_ssh().await;
    let (_dir, sock, task, secret_id) = setup_daemon_with_key(ssh_port).await;

    add_host(
        &sock,
        10,
        "prod-api",
        ssh_port,
        secret_id,
        HostTier::Prod,
        HostSecurityPolicy::default(),
    )
    .await;

    // 1. L3 sudo approval MUST reject `approval.decide_with_jit`!
    let l3_resp = rpc(
        &sock,
        11,
        "ai.exec",
        json!({ "host": "prod-api", "command": "sudo systemctl restart api" }),
    )
    .await;
    let l3_out: AiExecResponse = serde_json::from_value(l3_resp.result.unwrap()).unwrap();
    let l3_id = l3_out.approval_id.unwrap();
    let bad_jit = rpc(
        &sock,
        12,
        "approval.decide_with_jit",
        json!({ "id": l3_id, "approve": true, "ttl_secs": 900 }),
    )
    .await;
    assert!(bad_jit.error.is_some(), "L3/sudo must reject decide_with_jit");

    // 2. L2 approval on Prod -> approve with 15m JIT (rate limit 2 writes/min).
    let l2_resp = rpc(
        &sock,
        20,
        "ai.exec",
        json!({ "host": "prod-api", "command": "systemctl reload api" }),
    )
    .await;
    let l2_out: AiExecResponse = serde_json::from_value(l2_resp.result.unwrap()).unwrap();
    assert_eq!(l2_out.status, AiExecStatus::PendingApproval);
    let l2_id = l2_out.approval_id.unwrap();

    let dj = rpc(
        &sock,
        21,
        "approval.decide_with_jit",
        json!({ "id": l2_id, "approve": true, "ttl_secs": 900, "max_writes_per_min": 2 }),
    )
    .await;
    assert!(dj.error.is_none(), "decide_with_jit failed: {:?}", dj.error);
    let dj_val = dj.result.unwrap();
    let grant: JitGrant = serde_json::from_value(dj_val["jit_grant"].clone()).unwrap();
    assert_eq!(grant.max_writes_per_min, 2);

    let active_list: Vec<JitGrant> = serde_json::from_value(
        rpc(&sock, 22, "jit.list", json!({ "include_inactive": false }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(active_list.len(), 1);
    assert_eq!(active_list[0].id, grant.id);

    // 3. First 2 L2 calls auto-approve via JIT; 3rd trips write-rate circuit breaker & revokes grant!
    for idx in 1..=2 {
        let r = rpc(
            &sock,
            30 + idx,
            "ai.exec",
            json!({ "host": "prod-api", "command": format!("systemctl reload worker-{idx}") }),
        )
        .await;
        let out: AiExecResponse = serde_json::from_value(r.result.unwrap()).unwrap();
        assert_eq!(out.status, AiExecStatus::Ok, "write #{idx} should pass under JIT");
    }

    let tripped = rpc(
        &sock,
        35,
        "ai.exec",
        json!({ "host": "prod-api", "command": "systemctl reload worker-3" }),
    )
    .await;
    let tripped_out: AiExecResponse = serde_json::from_value(tripped.result.unwrap()).unwrap();
    assert_eq!(
        tripped_out.status,
        AiExecStatus::PendingApproval,
        "3rd write must trip JIT breaker and fall back to Ask"
    );
    let after_trip: Vec<JitGrant> = serde_json::from_value(
        rpc(&sock, 36, "jit.list", json!({ "include_inactive": false }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert!(after_trip.is_empty(), "tripped JIT grant must be auto-revoked");

    // 4. Grant fresh JIT via `jit.grant` and emergency revoke via `jit.revoke_all`.
    let g2 = rpc(
        &sock,
        40,
        "jit.grant",
        json!({
            "scope": { "type": "host", "host": "prod-api" },
            "ttl_secs": 900,
            "reason": "hotfix"
        }),
    )
    .await;
    assert!(g2.error.is_none());
    let rev = rpc(&sock, 41, "jit.revoke_all", json!({})).await;
    assert_eq!(rev.result.unwrap()["revoked_count"].as_u64(), Some(1));

    let after_panic = rpc(
        &sock,
        42,
        "ai.exec",
        json!({ "host": "prod-api", "command": "systemctl reload worker-4" }),
    )
    .await;
    let ap: AiExecResponse = serde_json::from_value(after_panic.result.unwrap()).unwrap();
    assert_eq!(ap.status, AiExecStatus::PendingApproval);

    let _ = rpc(&sock, 99, "daemon.stop", json!({})).await;
    task.await.unwrap();
}

#[tokio::test]
async fn controlled_sudo_touchid_pipe_and_vault_sudo_namespace_isolation() {
    let (ssh_port, ssh_state) = start_mock_ssh().await;
    let (_dir, sock, task, secret_id) = setup_daemon_with_key(ssh_port).await;

    let host = add_host(
        &sock,
        10,
        "prod-sudo",
        ssh_port,
        secret_id,
        HostTier::Prod,
        HostSecurityPolicy::default(),
    )
    .await;

    // 1. Storing sudo credential MUST fail while `touch_id_sudo_enabled` is false.
    let fail_store = rpc(&sock, 11, "host.sudo_credential.set", json!({ "host": "prod-sudo", "password": "super-secret-sudo-42" })).await;
    assert!(fail_store.error.is_some());

    // 2. Enable per-host `touch_id_sudo_enabled` and store sudo password safely.
    assert!(rpc(&sock, 12, "host.security_policy.set", json!({ "host": "prod-sudo", "touch_id_sudo_enabled": true })).await.error.is_none());
    let ok_store = rpc(&sock, 13, "host.sudo_credential.set", json!({ "host": "prod-sudo", "password": "super-secret-sudo-42" })).await;
    assert!(ok_store.error.is_none(), "sudo store failed: {:?}", ok_store.error);

    // 3. Vault isolation guard: generic vault RPCs MUST NEVER list, overwrite, or reveal sudo secrets!
    let list_resp = rpc(&sock, 14, "vault.list", json!({})).await;
    let metas: Vec<VaultSecretMeta> = serde_json::from_value(list_resp.result.unwrap()).unwrap();
    assert!(metas.iter().all(|m| !m.name.contains("__portico_sudo_host__")), "vault.list leaked sudo secret metadata: {metas:?}");
    let sudo_name = sudo_secret_name(host.id);
    assert!(rpc(&sock, 15, "vault.reveal_secret", json!({ "query": sudo_name })).await.error.is_some());
    assert!(rpc(&sock, 16, "vault.put_secret", json!({ "name": sudo_name, "payload": { "kind": "password", "password": "evil" } })).await.error.is_some());

    // 4. Submit sudo command -> PendingApproval with `requires_touch_id: true`.
    let sp: AiExecResponse = serde_json::from_value(rpc(&sock, 20, "ai.exec", json!({ "host": "prod-sudo", "command": "sudo systemctl restart nginx" })).await.result.unwrap()).unwrap();
    assert_eq!(sp.status, AiExecStatus::PendingApproval);
    assert_eq!(sp.risk, RiskLevel::HighRisk);
    let sudo_id = sp.approval_id.unwrap();
    let rec: ApprovalRecord = serde_json::from_value(rpc(&sock, 21, "approval.get", json!({ "id": sudo_id })).await.result.unwrap()).unwrap();
    assert!(rec.requires_touch_id);
    assert_eq!(rec.effect, PolicyEffect::Ask);
    assert_eq!(rec.countdown_secs, None);

    // 5. `approval.approve_sudo_touchid` MUST reject `touch_id_verified: false`!
    assert!(rpc(&sock, 22, "approval.approve_sudo_touchid", json!({ "id": sudo_id, "touch_id_verified": false })).await.error.is_some());

    // 6. Authorize with `touch_id_verified: true` -> re-submit `ai.exec` with `approval_id`!
    let verified = rpc(&sock, 23, "approval.approve_sudo_touchid", json!({ "id": sudo_id, "touch_id_verified": true })).await;
    assert!(verified.error.is_none(), "approve_sudo_touchid failed: {:?}", verified.error);

    let sr: AiExecResponse = serde_json::from_value(rpc(&sock, 24, "ai.exec", json!({ "host": "prod-sudo", "command": "sudo systemctl restart nginx", "approval_id": sudo_id })).await.result.unwrap()).unwrap();
    assert_eq!(sr.status, AiExecStatus::Ok, "controlled sudo failed: {:?}", sr);
    assert!(sr.lines.iter().any(|l| l.contains("SUDO_ELEVATED_OK")));
    assert!(sr.lines.iter().any(|l| l.contains("post-line")));
    let joined_output = sr.lines.join("\n");
    assert!(!joined_output.contains("super-secret-sudo-42"));
    assert!(!joined_output.contains("__PORTICO_SUDO_PROMPT_"));
    let executed = ssh_state.executed_commands.lock().unwrap().clone();
    assert!(executed.iter().any(|c| c.contains("sudo -S -p '__PORTICO_SUDO_PROMPT_")));
    assert!(executed.iter().all(|c| !c.contains("super-secret-sudo-42")));

    // 7. Wrong password triggers repeat prompt -> aborted cleanly without retry or secret leak!
    assert!(rpc(&sock, 30, "host.sudo_credential.set", json!({ "host": "prod-sudo", "password": "wrong-password-999" })).await.error.is_none());
    let p2_id = serde_json::from_value::<AiExecResponse>(rpc(&sock, 31, "ai.exec", json!({ "host": "prod-sudo", "command": "sudo systemctl reload nginx" })).await.result.unwrap()).unwrap().approval_id.unwrap();
    assert!(rpc(&sock, 32, "approval.approve_sudo_touchid", json!({ "id": p2_id, "touch_id_verified": true })).await.error.is_none());
    let fr: AiExecResponse = serde_json::from_value(rpc(&sock, 33, "ai.exec", json!({ "host": "prod-sudo", "command": "sudo systemctl reload nginx", "approval_id": p2_id })).await.result.unwrap()).unwrap();
    assert_eq!(fr.status, AiExecStatus::Error);
    let err_joined = format!("{:?} {:?}", fr.summary, fr.errors);
    assert!(err_joined.contains("aborted without retry"));
    assert!(!err_joined.contains("wrong-password-999"));
    assert!(!err_joined.contains("__PORTICO_SUDO_PROMPT_"));

    // 8. approval.handover_complete RPC is wired and returns structured JSON cleanly.
    let hc = rpc(
        &sock,
        34,
        "approval.handover_complete",
        json!({ "id": p2_id, "exit_code": 0, "cancelled": false }),
    )
    .await;
    assert!(hc.error.is_none(), "handover_complete RPC failed: {:?}", hc.error);
    assert_eq!(hc.result.unwrap()["exit_code"], json!(0));

    // 9. approval.decide_batch approves L2 items, preserves `task`, and skips L3/sudo items!
    let l2_a: AiExecResponse = serde_json::from_value(
        rpc(
            &sock,
            40,
            "ai.exec",
            json!({
                "host": "prod-sudo",
                "command": "systemctl reload nginx",
                "task": "重载 nginx 反向代理配置",
                "source": "antigravity"
            }),
        )
        .await
        .result
        .unwrap(),
    )
    .unwrap();
    let l2_b: AiExecResponse = serde_json::from_value(
        rpc(
            &sock,
            41,
            "ai.exec",
            json!({
                "host": "prod-sudo",
                "command": "docker compose restart api",
                "task": "重启 api 容器",
                "source": "antigravity"
            }),
        )
        .await
        .result
        .unwrap(),
    )
    .unwrap();
    let sudo_c: AiExecResponse = serde_json::from_value(
        rpc(
            &sock,
            42,
            "ai.exec",
            json!({
                "host": "prod-sudo",
                "command": "sudo apt-get install -y htop",
                "task": "安装系统监控工具",
                "source": "antigravity"
            }),
        )
        .await
        .result
        .unwrap(),
    )
    .unwrap();

    let id_a = l2_a.approval_id.unwrap();
    let id_b = l2_b.approval_id.unwrap();
    let id_c = sudo_c.approval_id.unwrap();

    let rec_a: ApprovalRecord = serde_json::from_value(
        rpc(&sock, 43, "approval.get", json!({ "id": id_a }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(rec_a.task.as_deref(), Some("重载 nginx 反向代理配置"));
    assert_eq!(rec_a.source.as_deref(), Some("antigravity"));

    let batch_res = rpc(
        &sock,
        44,
        "approval.decide_batch",
        json!({ "ids": [id_a, id_b, id_c], "approve": true }),
    )
    .await;
    assert!(batch_res.error.is_none(), "decide_batch failed: {:?}", batch_res.error);
    let batch_val = batch_res.result.unwrap();
    let approved_ids = batch_val["approved_ids"].as_array().unwrap();
    let skipped = batch_val["skipped"].as_array().unwrap();
    assert_eq!(approved_ids.len(), 2, "only the 2 L2 commands may be batch-approved");
    assert_eq!(skipped.len(), 1, "sudo command must be skipped in batch approve");
    assert_eq!(skipped[0]["id"], json!(id_c));

    // 10. approval.decide_with_jit drains other queued same-host L2 items while keeping sudo pending!
    let jit_a: AiExecResponse = serde_json::from_value(
        rpc(&sock, 45, "ai.exec", json!({ "host": "prod-sudo", "command": "systemctl reload worker-1" }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    let jit_b: AiExecResponse = serde_json::from_value(
        rpc(&sock, 46, "ai.exec", json!({ "host": "prod-sudo", "command": "systemctl reload worker-2" }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    let jit_res = rpc(
        &sock,
        47,
        "approval.decide_with_jit",
        json!({ "id": jit_a.approval_id.unwrap(), "approve": true }),
    )
    .await;
    assert!(jit_res.error.is_none());
    let jit_val = jit_res.result.unwrap();
    let drained = jit_val["auto_approved_ids"].as_array().unwrap();
    assert!(
        drained.contains(&json!(jit_b.approval_id.unwrap())),
        "JIT grant should drain other queued same-host L2 items: {jit_val}"
    );
    assert!(
        !drained.contains(&json!(id_c)),
        "JIT grant must NEVER drain queued sudo items"
    );

    let _ = rpc(&sock, 99, "daemon.stop", json!({})).await;
    task.await.unwrap();
}
