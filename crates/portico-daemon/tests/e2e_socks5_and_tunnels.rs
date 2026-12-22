#![cfg(unix)]

use std::net::SocketAddr;
use std::sync::Arc;

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AuthRef, CreateHostInput, Endpoint, IpcRequest, IpcResponse, PortForwardKind,
    PortForwardRuleStatus,
};
use russh::server::{
    self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey,
};
use russh::Channel;
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader, copy_bidirectional};
use tokio::net::{TcpListener, TcpStream, UnixStream};

#[derive(Clone)]
struct SocksMockServer;

impl server::Server for SocksMockServer {
    type Handler = SocksMockHandler;
    fn new_client(&mut self, _peer: Option<SocketAddr>) -> Self::Handler {
        SocksMockHandler
    }
}

struct SocksMockHandler;

impl server::Handler for SocksMockHandler {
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
}

async fn rpc_call(socket: &str, id: u64, method: &str, params: Value) -> IpcResponse {
    let stream = UnixStream::connect(socket).await.unwrap();
    let (r, mut w) = tokio::io::split(stream);
    let req = IpcRequest {
        id,
        method: method.into(),
        params,
    };
    let mut bytes = serde_json::to_vec(&req).unwrap();
    bytes.push(b'\n');
    w.write_all(&bytes).await.unwrap();
    w.flush().await.unwrap();

    let mut reader = BufReader::new(r);
    let mut line = String::new();
    reader.read_line(&mut line).await.unwrap();
    serde_json::from_str(&line).unwrap()
}

async fn free_port() -> u16 {
    let l = TcpListener::bind("127.0.0.1:0").await.unwrap();
    l.local_addr().unwrap().port()
}

async fn wait_socket(sock: &str) {
    for _ in 0..40 {
        if std::path::Path::new(sock).exists() {
            return;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }
    panic!("daemon socket did not appear at {sock}");
}

async fn socks5_fetch_ipv4(proxy_port: u16, target_port: u16) -> String {
    let mut stream = TcpStream::connect(("127.0.0.1", proxy_port)).await.unwrap();
    // Greeting: VER=5, NMETHODS=1, NOAUTH=0
    stream.write_all(&[0x05, 0x01, 0x00]).await.unwrap();
    let mut g_resp = [0u8; 2];
    stream.read_exact(&mut g_resp).await.unwrap();
    assert_eq!(g_resp, [0x05, 0x00]);

    // CONNECT 127.0.0.1:target_port
    let mut req = vec![0x05, 0x01, 0x00, 0x01, 127, 0, 0, 1];
    req.extend_from_slice(&target_port.to_be_bytes());
    stream.write_all(&req).await.unwrap();
    let mut c_resp = [0u8; 10];
    stream.read_exact(&mut c_resp).await.unwrap();
    assert_eq!(c_resp[0], 0x05);
    assert_eq!(c_resp[1], 0x00, "SOCKS5 CONNECT must succeed");

    let mut body = String::new();
    stream.read_to_string(&mut body).await.unwrap();
    body
}

#[tokio::test]
async fn e2e_socks5_dynamic_proxy_and_persistent_rules_across_restart() {
    // 1. Upstream target service behind SSH host
    let upstream_listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let upstream_port = upstream_listener.local_addr().unwrap().port();
    tokio::spawn(async move {
        loop {
            if let Ok((mut s, _)) = upstream_listener.accept().await {
                tokio::spawn(async move {
                    let _ = s.write_all(b"PORTICO_SOCKS5_OK").await;
                    let _ = s.shutdown().await;
                });
            }
        }
    });

    // 2. Mock SSH server
    let srv_key = generate_ed25519_key("socks-srv").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*srv_key.private_key).clone());
    let ssh_listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let ssh_port = ssh_listener.local_addr().unwrap().port();
    tokio::spawn(async move {
        let mut s = SocksMockServer;
        let _ = s.run_on_socket(Arc::new(cfg), &ssh_listener).await;
    });

    let dir = tempdir().unwrap();
    let sock = dir.path().join("tunnels.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let daemon1 = DaemonServer::new(paths.clone()).unwrap();
    let h1 = tokio::spawn(async move { daemon1.run().await.unwrap() });
    wait_socket(&sock).await;

    // Setup vault + host
    let init = rpc_call(&sock, 1, "vault.init", json!({ "passphrase": "pass" })).await;
    assert!(init.error.is_none());
    let key = generate_ed25519_key("client").unwrap();
    let put = rpc_call(
        &sock,
        2,
        "vault.put_secret",
        json!({
            "name": "k",
            "payload": {
                "kind": "ssh_private_key",
                "private_key_pem": key.private_key_pem,
                "public_key": key.public_key_openssh
            }
        }),
    )
    .await;
    let secret_id = uuid::Uuid::parse_str(put.result.unwrap()["id"].as_str().unwrap()).unwrap();

    let add_host = rpc_call(
        &sock,
        3,
        "host.add",
        serde_json::to_value(CreateHostInput {
            name: "proxy-host".into(),
            alias: None,
            group: None,
            tags: vec![],
            profile: Default::default(),
            endpoints: vec![Endpoint::new("LAN", "127.0.0.1", ssh_port, 0)],
            username: "ops".into(),
            auth: AuthRef::VaultSecret { secret_id },
            proxy_jump: None,
            probe_policy: Default::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
        })
        .unwrap(),
    )
    .await;
    assert!(add_host.error.is_none());

    // 3. Add and start a persisted SOCKS5 (-D) rule
    let socks_port = free_port().await;
    let add_rule = rpc_call(
        &sock,
        4,
        "tunnel.rule_add",
        json!({
            "host": "proxy-host",
            "kind": "dynamic_socks5",
            "label": "Lab SOCKS5",
            "bind_address": "127.0.0.1",
            "local_port": socks_port,
            "auto_start": true,
            "start_now": true
        }),
    )
    .await;
    assert!(add_rule.error.is_none(), "rule_add err: {:?}", add_rule.error);
    let st: PortForwardRuleStatus = serde_json::from_value(add_rule.result.unwrap()).unwrap();
    assert!(st.active);
    assert_eq!(st.rule.kind, PortForwardKind::DynamicSocks5);
    assert_eq!(st.access_url, format!("socks5h://127.0.0.1:{socks_port}"));

    // 4. Send real traffic through the SOCKS5 proxy!
    let body = socks5_fetch_ipv4(socks_port, upstream_port).await;
    assert_eq!(body, "PORTICO_SOCKS5_OK");

    // 5. Stop daemon #1 cleanly and restart daemon #2 against the SAME data_dir!
    let _ = rpc_call(&sock, 5, "daemon.stop", json!({})).await;
    let _ = h1.await;

    let daemon2 = DaemonServer::new(paths).unwrap();
    let h2 = tokio::spawn(async move { daemon2.run().await.unwrap() });
    wait_socket(&sock).await;

    // Unlock vault in daemon #2
    let unlock = rpc_call(&sock, 6, "vault.unlock", json!({ "passphrase": "pass" })).await;
    assert!(unlock.error.is_none());

    // Confirm persisted rule survived restart
    let list_resp = rpc_call(&sock, 7, "tunnel.rule_list", json!({})).await;
    let list: Vec<PortForwardRuleStatus> =
        serde_json::from_value(list_resp.result.unwrap()).unwrap();
    assert_eq!(list.len(), 1);
    assert_eq!(list[0].rule.id, st.rule.id);
    assert!(!list[0].active);

    // Reconnect all auto-start rules and verify SOCKS5 works again!
    let recon = rpc_call(&sock, 8, "tunnel.reconnect_all", json!({})).await;
    assert!(recon.error.is_none(), "reconnect err: {:?}", recon.error);
    assert_eq!(recon.result.unwrap()["reconnected"].as_u64(), Some(1));

    let body2 = socks5_fetch_ipv4(socks_port, upstream_port).await;
    assert_eq!(body2, "PORTICO_SOCKS5_OK");

    // Cleanly remove the rule
    let rm = rpc_call(&sock, 9, "tunnel.rule_remove", json!({ "id": st.rule.id })).await;
    assert!(rm.error.is_none());
    let list_after = rpc_call(&sock, 10, "tunnel.rule_list", json!({})).await;
    let remaining: Vec<PortForwardRuleStatus> =
        serde_json::from_value(list_after.result.unwrap()).unwrap();
    assert!(remaining.is_empty());

    let _ = rpc_call(&sock, 11, "daemon.stop", json!({})).await;
    let _ = h2.await;
}
