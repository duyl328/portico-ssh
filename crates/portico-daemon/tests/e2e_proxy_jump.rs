#![cfg(unix)]

use std::net::SocketAddr;
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AiExecResponse, AiExecStatus, AuthRef, CreateHostInput, Endpoint, EndpointSelection, Host,
    HostSnapshot, IpcRequest, IpcResponse,
};
use russh::server::{
    self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey,
};
use russh::{Channel, ChannelId};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader, copy_bidirectional};
use tokio::net::{TcpListener, TcpStream, UnixStream};

#[derive(Clone)]
struct JumpMockServer {
    role: &'static str,
    expected_user: &'static str,
    allow_direct_tcpip: bool,
    direct_tcpip_hits: Arc<AtomicUsize>,
}

impl server::Server for JumpMockServer {
    type Handler = JumpMockHandler;
    fn new_client(&mut self, _peer: Option<SocketAddr>) -> Self::Handler {
        JumpMockHandler {
            role: self.role,
            expected_user: self.expected_user,
            allow_direct_tcpip: self.allow_direct_tcpip,
            direct_tcpip_hits: Arc::clone(&self.direct_tcpip_hits),
        }
    }
}

struct JumpMockHandler {
    role: &'static str,
    expected_user: &'static str,
    allow_direct_tcpip: bool,
    direct_tcpip_hits: Arc<AtomicUsize>,
}

impl server::Handler for JumpMockHandler {
    type Error = russh::Error;

    async fn auth_publickey_offered(
        &mut self,
        user: &str,
        _k: PublicKeyOffer<'_>,
    ) -> Result<Auth, Self::Error> {
        Ok(if user == self.expected_user {
            Auth::Accept
        } else {
            Auth::reject()
        })
    }

    async fn auth_publickey(
        &mut self,
        user: &str,
        _k: VerifiedPublicKey<'_>,
    ) -> Result<Auth, Self::Error> {
        Ok(if user == self.expected_user {
            Auth::Accept
        } else {
            Auth::reject()
        })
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
        if !self.allow_direct_tcpip {
            reply
                .reject(russh::ChannelOpenFailure::AdministrativelyProhibited)
                .await;
            return Ok(());
        }
        let target = format!("{host_to_connect}:{port_to_connect}");
        match TcpStream::connect(&target).await {
            Ok(mut upstream) => {
                self.direct_tcpip_hits.fetch_add(1, Ordering::Relaxed);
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

        let out = if cmd.contains("---PORTICO:SYS---") {
            format!(
                "---PORTICO:SYS---\nPRETTY_NAME=\"Ubuntu 24.04 ({})\"\nPORTICO_UNAME=6.8.0 x86_64\nPORTICO_CORES=8\n---PORTICO:CPU---\ncpu  100 0 50 850 0 0 0 0\n---PORTICO:MEM---\nMemTotal:        8388608 kB\nMemAvailable:    4194304 kB\n---PORTICO:DISK---\n",
                self.role
            )
        } else {
            format!("ROLE={} CMD={}\n", self.role, cmd.trim())
        };

        session.data(channel, out.into_bytes())?;
        session.exit_status_request(channel, 0)?;
        session.eof(channel)?;
        session.close(channel)?;
        Ok(())
    }
}

async fn spawn_mock_ssh(
    role: &'static str,
    expected_user: &'static str,
    allow_direct_tcpip: bool,
) -> (u16, Arc<AtomicUsize>) {
    let key = generate_ed25519_key(role).unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*key.private_key).clone());
    let cfg = Arc::new(cfg);

    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let hits = Arc::new(AtomicUsize::new(0));
    let mut server = JumpMockServer {
        role,
        expected_user,
        allow_direct_tcpip,
        direct_tcpip_hits: Arc::clone(&hits),
    };

    tokio::spawn(async move {
        let _ = server.run_on_socket(cfg, &listener).await;
    });

    (port, hits)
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

#[tokio::test]
async fn e2e_proxy_jump_single_and_multi_hop_probe_and_exec() {
    let (hop1_port, hop1_hits) = spawn_mock_ssh("bastion-1", "jump1", true).await;
    let (hop2_port, hop2_hits) = spawn_mock_ssh("bastion-2", "jump2", true).await;
    let (target_port, _target_hits) = spawn_mock_ssh("private-target", "ops", false).await;

    let dir = tempdir().unwrap();
    let sock = dir.path().join("pj.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let server = DaemonServer::new(paths).unwrap();
    let daemon_handle = tokio::spawn(async move { server.run().await.unwrap() });

    for _ in 0..30 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    // Initialize vault & add a shared test key
    let init = rpc_call(&sock, 1, "vault.init", json!({ "passphrase": "secret" })).await;
    assert!(init.error.is_none(), "vault.init err: {:?}", init.error);

    let client_key = generate_ed25519_key("e2e-pj").unwrap();
    let put = rpc_call(
        &sock,
        2,
        "vault.put_secret",
        json!({
            "name": "e2e-pj-key",
            "payload": {
                "kind": "ssh_private_key",
                "private_key_pem": client_key.private_key_pem,
                "public_key": client_key.public_key_openssh
            }
        }),
    )
    .await;
    assert!(put.error.is_none(), "vault.put_secret err: {:?}", put.error);
    let secret_id = put.result.unwrap()["id"].as_str().unwrap().to_string();
    let auth = AuthRef::VaultSecret {
        secret_id: uuid::Uuid::parse_str(&secret_id).unwrap(),
    };

    // 1. Add bastion-1 (direct)
    let add_hop1 = rpc_call(
        &sock,
        3,
        "host.add",
        serde_json::to_value(CreateHostInput {
            name: "bastion-1".into(),
            alias: Some("b1".into()),
            group: Some("infra".into()),
            tags: vec![],
            profile: Default::default(),
            endpoints: vec![Endpoint::new("Public", "127.0.0.1", hop1_port, 0)],
            username: "jump1".into(),
            auth: auth.clone(),
            proxy_jump: None,
            probe_policy: Default::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
        })
        .unwrap(),
    )
    .await;
    assert!(add_hop1.error.is_none());

    // 2. Add bastion-2 behind bastion-1
    let add_hop2 = rpc_call(
        &sock,
        4,
        "host.add",
        serde_json::to_value(CreateHostInput {
            name: "bastion-2".into(),
            alias: Some("b2".into()),
            group: Some("infra".into()),
            tags: vec![],
            profile: Default::default(),
            endpoints: vec![Endpoint::new("Internal", "127.0.0.1", hop2_port, 0)],
            username: "jump2".into(),
            auth: auth.clone(),
            proxy_jump: Some("bastion-1".into()),
            probe_policy: Default::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
        })
        .unwrap(),
    )
    .await;
    assert!(add_hop2.error.is_none());

    // 3. Add target behind bastion-2 (so effective chain is local -> bastion-1 -> bastion-2 -> target!)
    let add_target = rpc_call(
        &sock,
        5,
        "host.add",
        serde_json::to_value(CreateHostInput {
            name: "private-target".into(),
            alias: Some("priv".into()),
            group: Some("lab".into()),
            tags: vec![],
            profile: Default::default(),
            endpoints: vec![Endpoint::new("LAN", "127.0.0.1", target_port, 0)],
            username: "ops".into(),
            auth,
            proxy_jump: Some("b2".into()),
            probe_policy: Default::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
        })
        .unwrap(),
    )
    .await;
    let target_host: Host = serde_json::from_value(add_target.result.unwrap()).unwrap();

    // 4. Probe endpoints through the 2-hop ProxyJump chain!
    let ep_resp = rpc_call(
        &sock,
        6,
        "host.probe_endpoints",
        json!({ "host": target_host.id }),
    )
    .await;
    assert!(ep_resp.error.is_none(), "probe_endpoints err: {:?}", ep_resp.error);
    let sel: EndpointSelection = serde_json::from_value(ep_resp.result.unwrap()).unwrap();
    assert!(sel.selected.is_some(), "expected reachable endpoint via 2-hop jump");
    assert!(
        sel.selected.as_ref().unwrap().ssh_banner.is_some(),
        "expected target SSH banner read over direct-tcpip"
    );

    // 5. Run `ai.exec` through the 2-hop ProxyJump chain and verify it hit private-target!
    let exec_resp = rpc_call(
        &sock,
        7,
        "ai.exec",
        json!({
            "host": "private-target",
            "command": "uname -a"
        }),
    )
    .await;
    assert!(exec_resp.error.is_none(), "ai.exec err: {:?}", exec_resp.error);
    let exec: AiExecResponse = serde_json::from_value(exec_resp.result.unwrap()).unwrap();
    assert_eq!(exec.status, AiExecStatus::Ok);
    assert!(
        exec.lines.iter().any(|l| l.contains("ROLE=private-target")),
        "expected command to execute on private-target, got: {:?}",
        exec.lines
    );

    // 6. Run full host snapshot probe through the 2-hop ProxyJump chain!
    let snap_resp = rpc_call(
        &sock,
        8,
        "host.snapshot",
        json!({ "host": "private-target" }),
    )
    .await;
    assert!(snap_resp.error.is_none(), "host.snapshot err: {:?}", snap_resp.error);
    let snap: HostSnapshot = serde_json::from_value(snap_resp.result.unwrap()).unwrap();
    assert!(snap.reachable, "snapshot should be reachable via ProxyJump: {:?}", snap.error);
    assert!(
        snap.active_endpoint.is_some(),
        "snapshot should record active endpoint hit via ProxyJump"
    );

    // Confirm traffic genuinely transited BOTH bastion-1 and bastion-2 via direct-tcpip!
    assert!(hop1_hits.load(Ordering::Relaxed) >= 2, "bastion-1 must have forwarded traffic");
    assert!(hop2_hits.load(Ordering::Relaxed) >= 2, "bastion-2 must have forwarded traffic");

    let _ = rpc_call(&sock, 9, "daemon.stop", json!({})).await;
    let _ = daemon_handle.await;
}
