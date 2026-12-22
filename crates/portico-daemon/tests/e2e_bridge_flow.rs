#![cfg(unix)]

use std::net::SocketAddr;
use std::process::Command;
use std::sync::Arc;

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AiExecResponse, AiExecStatus, AiFsPatchResponse, AiFsSearchResponse, AiRepoStatusResponse,
    AiTunnelInfo, ApprovalRecord, CreateHostInput, Endpoint, EnrollKeyInput, Host, IpcRequest,
    IpcResponse,
};
use russh::server::{
    self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey,
};
use russh::{Channel, ChannelId};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader, copy_bidirectional};
use tokio::net::{TcpListener, TcpStream, UnixStream};

#[derive(Clone)]
struct BridgeMockServer;

impl server::Server for BridgeMockServer {
    type Handler = BridgeMockHandler;
    fn new_client(&mut self, _peer: Option<SocketAddr>) -> Self::Handler {
        BridgeMockHandler
    }
}

struct BridgeMockHandler;

impl server::Handler for BridgeMockHandler {
    type Error = russh::Error;

    async fn auth_password(&mut self, _u: &str, pw: &str) -> Result<Auth, Self::Error> {
        Ok(if pw == "bridge-pass" {
            Auth::Accept
        } else {
            Auth::reject()
        })
    }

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
        session.channel_success(channel)?;

        if cmd.contains("PORTICO_KEY_DEPLOYED") {
            session.data(channel, b"PORTICO_KEY_DEPLOYED\n".to_vec())?;
            session.exit_status_request(channel, 0)?;
            session.eof(channel)?;
            session.close(channel)?;
            return Ok(());
        }
        if cmd.contains("PORTICO_KEY_VERIFIED") {
            session.data(channel, b"PORTICO_KEY_VERIFIED\n".to_vec())?;
            session.exit_status_request(channel, 0)?;
            session.eof(channel)?;
            session.close(channel)?;
            return Ok(());
        }

        // Execute the real POSIX command locally against the test's temp workspace directory!
        let output = Command::new("/bin/sh").arg("-c").arg(&cmd).output();
        match output {
            Ok(out) => {
                if !out.stdout.is_empty() {
                    session.data(channel, out.stdout)?;
                }
                if !out.stderr.is_empty() {
                    session.extended_data(channel, 1, out.stderr)?;
                }
                let code = out.status.code().unwrap_or(1) as u32;
                session.exit_status_request(channel, code)?;
            }
            Err(e) => {
                session.extended_data(channel, 1, format!("sh error: {e}\n").into_bytes())?;
                session.exit_status_request(channel, 1)?;
            }
        }
        session.eof(channel)?;
        session.close(channel)?;
        Ok(())
    }
}

async fn start_mock_ssh() -> u16 {
    let host_key = generate_ed25519_key("bridge-mock").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let mut srv = BridgeMockServer;
    tokio::spawn(async move {
        let _ = srv.run_on_socket(Arc::new(cfg), &listener).await;
    });
    port
}

async fn start_echo_server() -> u16 {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    tokio::spawn(async move {
        while let Ok((mut stream, _)) = listener.accept().await {
            tokio::spawn(async move {
                let mut buf = [0u8; 256];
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

#[tokio::test]
async fn full_remote_dev_bridge_workspace_search_patch_undo_and_tunnel_flow() {
    let ssh_port = start_mock_ssh().await;
    let echo_port = start_echo_server().await;

    // Create a real temp project directory representing a remote repository
    let repo_dir = tempdir().unwrap();
    let src_dir = repo_dir.path().join("src");
    std::fs::create_dir_all(&src_dir).unwrap();
    let app_file = src_dir.join("app.rs");
    let orig_code = "fn main() {\n    let port = 8080;\n    println!(\"listen:{port}\");\n}\n";
    std::fs::write(&app_file, orig_code).unwrap();

    let daemon_dir = tempdir().unwrap();
    let sock = daemon_dir.path().join("bridge.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(daemon_dir.path()).with_ipc_override(sock.clone());
    let daemon = DaemonServer::new(paths).unwrap();
    let task = tokio::spawn(async move { daemon.run().await.unwrap() });

    for _ in 0..30 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    // 1. Setup vault + host + enrolled key + named workspace
    rpc(&sock, 1, "vault.init", json!({ "passphrase": "pass" })).await;
    let host_in = CreateHostInput {
        name: "Jetson-Lab".into(),
        alias: Some("jetson".into()),
        group: Some("robotics".into()),
        tags: vec!["jetson".into()],
        profile: Default::default(),
        endpoints: vec![Endpoint::new("LAN", "127.0.0.1", ssh_port, 0)],
        username: "dev".into(),
        auth: Default::default(),
        proxy_jump: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
    };
    assert!(rpc(&sock, 2, "host.add", serde_json::to_value(host_in).unwrap()).await.error.is_none());
    let enroll = EnrollKeyInput {
        host: "jetson".into(),
        password: "bridge-pass".into(),
        key_name: None,
        trust_new_fingerprint: true,
    };
    assert!(rpc(&sock, 3, "host.enroll_key", serde_json::to_value(enroll).unwrap()).await.error.is_none());

    let ws_resp = rpc(
        &sock,
        4,
        "host.workspace_set",
        json!({
            "host": "jetson",
            "name": "nav2",
            "root": repo_dir.path().to_string_lossy(),
            "env_bootstrap": "PORTICO_ENV_TEST=ready; export PORTICO_ENV_TEST"
        }),
    )
    .await;
    assert!(ws_resp.error.is_none(), "ws_set err: {:?}", ws_resp.error);
    let updated_host: Host = serde_json::from_value(ws_resp.result.unwrap()).unwrap();
    assert_eq!(updated_host.profile.workspaces.len(), 1);

    // 2. Exec inside workspace verifies cwd + env_bootstrap automatically injected
    let env_resp = rpc(
        &sock,
        5,
        "ai.exec",
        json!({ "host": "jetson", "workspace": "nav2", "command": "pwd && echo $PORTICO_ENV_TEST" }),
    )
    .await;
    let env_out: AiExecResponse = serde_json::from_value(env_resp.result.unwrap()).unwrap();
    assert_eq!(env_out.status, AiExecStatus::Ok);
    assert!(env_out.lines.iter().any(|l| l == "ready"));

    // 3. ai.repo_status returns compact tree
    let rs_resp = rpc(&sock, 6, "ai.repo_status", json!({ "host": "jetson", "workspace": "nav2" })).await;
    let rs: AiRepoStatusResponse = serde_json::from_value(rs_resp.result.unwrap()).unwrap();
    assert!(rs.tree.iter().any(|p| p.contains("src/app.rs")));

    // 4. ai.fs_search finds `port = 8080`
    let sr_resp = rpc(
        &sock,
        7,
        "ai.fs_search",
        json!({ "host": "jetson", "workspace": "nav2", "pattern": "port = 8080" }),
    )
    .await;
    let sr: AiFsSearchResponse = serde_json::from_value(sr_resp.result.unwrap()).unwrap();
    assert_eq!(sr.total_hits, 1);
    assert_eq!(sr.hits[0].line, 2);

    // 5. ai.fs_read returns content + optimistic lock content_hash
    let rd_resp = rpc(
        &sock,
        8,
        "ai.fs_read",
        json!({ "host": "jetson", "workspace": "nav2", "path": "src/app.rs" }),
    )
    .await;
    let rd: AiExecResponse = serde_json::from_value(rd_resp.result.unwrap()).unwrap();
    assert_eq!(rd.status, AiExecStatus::Ok);
    let file_hash = rd.content_hash.expect("fs_read must return content_hash");

    // 6a. ai.fs_patch rejects wrong expected_hash (optimistic lock protection)
    let bad_patch = rpc(
        &sock,
        9,
        "ai.fs_patch",
        json!({
            "host": "jetson",
            "workspace": "nav2",
            "path": "src/app.rs",
            "old_text": "let port = 8080;",
            "new_text": "let port = 9090;",
            "expected_hash": "deadbeef0000"
        }),
    )
    .await;
    let bad_p: AiFsPatchResponse = serde_json::from_value(bad_patch.result.unwrap()).unwrap();
    assert_eq!(bad_p.status, AiExecStatus::Error);
    assert!(bad_p.reason.unwrap().contains("optimistic lock"));

    // Switch to Strict mode to exercise the full L2 patch & undo approval gate; then also verify GuardHighRisk delegation.
    assert!(
        rpc(&sock, 99, "config.ai_approval.set", json!({ "mode": "strict" }))
            .await
            .error
            .is_none()
    );

    // 6b. ai.fs_patch with matching hash returns PendingApproval + Unified Diff preview
    let pend_resp = rpc(
        &sock,
        10,
        "ai.fs_patch",
        json!({
            "host": "jetson",
            "workspace": "nav2",
            "path": "src/app.rs",
            "old_text": "let port = 8080;",
            "new_text": "let port = 9090;",
            "expected_hash": file_hash
        }),
    )
    .await;
    let pend: AiFsPatchResponse = serde_json::from_value(pend_resp.result.unwrap()).unwrap();
    assert_eq!(pend.status, AiExecStatus::PendingApproval);
    assert!(pend.diff_preview.iter().any(|l| l == "-    let port = 8080;"));
    assert!(pend.diff_preview.iter().any(|l| l == "+    let port = 9090;"));
    let approval_id = pend.approval_id.unwrap();

    // Approve & apply patch atomically with `.portico.bak`
    let dec = rpc(&sock, 11, "approval.decide", json!({ "id": approval_id, "approve": true })).await;
    let _: ApprovalRecord = serde_json::from_value(dec.result.unwrap()).unwrap();

    let ok_resp = rpc(
        &sock,
        12,
        "ai.fs_patch",
        json!({
            "host": "jetson",
            "workspace": "nav2",
            "path": "src/app.rs",
            "old_text": "let port = 8080;",
            "new_text": "let port = 9090;",
            "expected_hash": file_hash,
            "approval_id": approval_id
        }),
    )
    .await;
    let applied: AiFsPatchResponse = serde_json::from_value(ok_resp.result.unwrap()).unwrap();
    assert_eq!(applied.status, AiExecStatus::Ok);
    assert_ne!(applied.new_hash.as_deref(), Some(file_hash.as_str()));
    assert!(std::fs::read_to_string(&app_file).unwrap().contains("let port = 9090;"));
    // Backup must live out-of-tree under ~/.portico/backups/ so Git working tree stays clean!
    assert!(!repo_dir.path().join("src/app.rs.portico.bak").exists());
    assert!(
        applied
            .backup_path
            .as_deref()
            .unwrap_or("")
            .contains(".portico/backups/")
    );

    // 7. ai.fs_undo restores exact original content after L2 approval
    let undo_pend = rpc(
        &sock,
        13,
        "ai.fs_undo",
        json!({ "host": "jetson", "workspace": "nav2", "path": "src/app.rs" }),
    )
    .await;
    let up: AiFsPatchResponse = serde_json::from_value(undo_pend.result.unwrap()).unwrap();
    assert_eq!(up.status, AiExecStatus::PendingApproval);
    let undo_id = up.approval_id.unwrap();
    rpc(&sock, 14, "approval.decide", json!({ "id": undo_id, "approve": true })).await;
    let undo_ok = rpc(
        &sock,
        15,
        "ai.fs_undo",
        json!({ "host": "jetson", "workspace": "nav2", "path": "src/app.rs", "approval_id": undo_id }),
    )
    .await;
    let uo: AiFsPatchResponse = serde_json::from_value(undo_ok.result.unwrap()).unwrap();
    assert_eq!(uo.status, AiExecStatus::Ok);
    assert_eq!(std::fs::read_to_string(&app_file).unwrap(), orig_code);

    // 8. Real SSH direct-tcpip local port forward roundtrip!
    let tun_resp = rpc(
        &sock,
        16,
        "ai.tunnel_open",
        json!({
            "host": "jetson",
            "remote_host": "127.0.0.1",
            "remote_port": echo_port,
            "ttl_secs": 300,
            "label": "echo-preview"
        }),
    )
    .await;
    assert!(tun_resp.error.is_none(), "tunnel_open err: {:?}", tun_resp.error);
    let tun: AiTunnelInfo = serde_json::from_value(tun_resp.result.unwrap()).unwrap();
    assert!(tun.local_addr.starts_with("127.0.0.1:"));

    // Connect through the local forwarded port and verify bytes traverse SSH direct-tcpip -> echo server
    let mut client = TcpStream::connect(&tun.local_addr).await.unwrap();
    client.write_all(b"hello-portico-tunnel").await.unwrap();
    let mut echo_buf = [0u8; 32];
    let n = client.read(&mut echo_buf).await.unwrap();
    assert_eq!(&echo_buf[..n], b"hello-portico-tunnel");

    let list_resp = rpc(&sock, 17, "ai.tunnel_list", json!({})).await;
    let list: Vec<AiTunnelInfo> = serde_json::from_value(list_resp.result.unwrap()).unwrap();
    assert_eq!(list.len(), 1);
    assert_eq!(list[0].id, tun.id);

    let close_resp = rpc(&sock, 18, "ai.tunnel_close", json!({ "id": tun.id })).await;
    assert!(close_resp.error.is_none());
    let list_after: Vec<AiTunnelInfo> =
        serde_json::from_value(rpc(&sock, 19, "ai.tunnel_list", json!({})).await.result.unwrap())
            .unwrap();
    assert!(list_after.is_empty());

    // 9. Async long-running exec_start + cursor-based incremental exec_poll roundtrip
    let start_resp = rpc(
        &sock,
        20,
        "ai.exec_start",
        json!({
            "host": "jetson",
            "workspace": "nav2",
            "command": "echo step-1 && echo step-2 && echo step-3"
        }),
    )
    .await;
    assert!(start_resp.error.is_none(), "exec_start err: {:?}", start_resp.error);
    let started_job: portico_protocol::AiAsyncJobStatus =
        serde_json::from_value(start_resp.result.unwrap()).unwrap();
    assert!(!started_job.job_id.is_empty());

    let mut cursor = 0usize;
    let mut collected = Vec::new();
    for attempt in 0..30 {
        let poll_resp = rpc(
            &sock,
            21 + attempt,
            "ai.exec_poll",
            json!({ "job_id": started_job.job_id, "cursor": cursor, "max_lines": 50 }),
        )
        .await;
        let st: portico_protocol::AiAsyncJobStatus =
            serde_json::from_value(poll_resp.result.unwrap()).unwrap();
        collected.extend(st.lines);
        cursor = st.next_cursor;
        if !st.running {
            assert_eq!(st.exit_code, Some(0));
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(40)).await;
    }
    assert!(collected.iter().any(|l| l.contains("step-1")), "collected: {collected:?}");
    assert!(collected.iter().any(|l| l.contains("step-3")), "collected: {collected:?}");

    let _ = rpc(&sock, 99, "daemon.stop", json!({})).await;
    task.await.unwrap();
}
