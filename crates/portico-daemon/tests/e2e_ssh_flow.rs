#![cfg(unix)]

use std::collections::HashSet;
use std::net::SocketAddr;
use std::sync::{Arc, Mutex};

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_daemon::DaemonServer;
use portico_protocol::{
    ConnectPlan, CreateHostInput, Endpoint, EndpointSelection, EnrollKeyInput, EnrollKeyResult,
    HostProfile, HostSnapshot, IpcRequest, IpcResponse,
};
use russh::keys::PublicKey;
use russh::server::{
    self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey,
};
use russh::{Channel, ChannelId};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, UnixStream};

#[derive(Clone)]
struct MockSshServer {
    accepted_password: String,
    authorized_keys: Arc<Mutex<HashSet<String>>>,
}

impl server::Server for MockSshServer {
    type Handler = MockSessionHandler;

    fn new_client(&mut self, _peer_addr: Option<SocketAddr>) -> Self::Handler {
        MockSessionHandler {
            accepted_password: self.accepted_password.clone(),
            authorized_keys: Arc::clone(&self.authorized_keys),
        }
    }
}

struct MockSessionHandler {
    accepted_password: String,
    authorized_keys: Arc<Mutex<HashSet<String>>>,
}

impl server::Handler for MockSessionHandler {
    type Error = russh::Error;

    async fn auth_password(&mut self, _user: &str, password: &str) -> Result<Auth, Self::Error> {
        if password == self.accepted_password {
            Ok(Auth::Accept)
        } else {
            Ok(Auth::reject())
        }
    }

    async fn auth_publickey_offered(
        &mut self,
        _user: &str,
        _key: PublicKeyOffer<'_>,
    ) -> Result<Auth, Self::Error> {
        Ok(Auth::Accept)
    }

    async fn auth_publickey(
        &mut self,
        _user: &str,
        key: VerifiedPublicKey<'_>,
    ) -> Result<Auth, Self::Error> {
        let offered = key.public_key.to_openssh().unwrap_or_default();
        let offered_core = offered
            .split_whitespace()
            .take(2)
            .collect::<Vec<_>>()
            .join(" ");
        let guard = self.authorized_keys.lock().unwrap();
        let matched = guard.iter().any(|k| {
            let core = k.split_whitespace().take(2).collect::<Vec<_>>().join(" ");
            core == offered_core
        });
        if matched {
            Ok(Auth::Accept)
        } else {
            Ok(Auth::reject())
        }
    }

    async fn channel_open_session(
        &mut self,
        _channel: Channel<Msg>,
        reply: ChannelOpenHandle,
        _session: &mut Session,
    ) -> Result<(), Self::Error> {
        reply.accept().await;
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

        let reply = if cmd.contains("PORTICO_KEY_DEPLOYED") {
            // Extract `ssh-ed25519 ...` from the enrollment script and register it in memory.
            if let Some(start) = cmd.find("ssh-ed25519 ") {
                let tail = &cmd[start..];
                let key_line = tail.split('\'').next().unwrap_or("").trim().to_string();
                self.authorized_keys.lock().unwrap().insert(key_line);
            }
            "PORTICO_KEY_DEPLOYED\n".to_string()
        } else if cmd.contains("PORTICO_KEY_VERIFIED") {
            "PORTICO_KEY_VERIFIED\n".to_string()
        } else if cmd.contains("---PORTICO:CPU---") {
            "\
---PORTICO:CPU---
cpu  1000 0 500 8500 0 0 0 0 0 0
cpu  1300 0 600 9100 0 0 0 0 0 0
---PORTICO:MEM---
MemTotal:        4096000 kB
MemAvailable:    1024000 kB
---PORTICO:DISK---
Filesystem     1B-blocks        Used   Available Use% Mounted on
/dev/mmcblk0p1 128000000000 96000000000 32000000000  75% /
---PORTICO:NVIDIA---
---PORTICO:JETSON---
NVIDIA Jetson Nano|720|58200
---PORTICO:DOCKER_PS---
c0ffee123456\tnav2\tros:humble\trunning\tUp 2 hours
deadbeef9999\tvision\tunitree/vision:latest\trunning\tUp 2 hours
---PORTICO:DOCKER_STATS---
c0ffee123456\t18.5%\t256MiB / 3.9GiB
deadbeef9999\t41.2%\t512MiB / 3.9GiB
"
            .to_string()
        } else {
            format!("echo:{cmd}\n")
        };

        session.data(channel, reply.into_bytes())?;
        session.exit_status_request(channel, 0)?;
        session.eof(channel)?;
        session.close(channel)?;
        Ok(())
    }
}

async fn start_mock_ssh(password: &str) -> (u16, Arc<Mutex<HashSet<String>>>) {
    let host_key = generate_ed25519_key("mock-server").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    let cfg = Arc::new(cfg);

    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let keys = Arc::new(Mutex::new(HashSet::new()));
    let mut srv = MockSshServer {
        accepted_password: password.into(),
        authorized_keys: Arc::clone(&keys),
    };

    tokio::spawn(async move {
        let _ = srv.run_on_socket(cfg, &listener).await;
    });

    (port, keys)
}

async fn rpc(sock: &str, id: u64, method: &str, params: Value) -> IpcResponse {
    let stream = UnixStream::connect(sock).await.unwrap();
    let (r, mut w) = tokio::io::split(stream);
    let mut req = serde_json::to_vec(&IpcRequest {
        id,
        method: method.into(),
        params,
    })
    .unwrap();
    req.push(b'\n');
    w.write_all(&req).await.unwrap();
    w.flush().await.unwrap();

    let mut reader = BufReader::new(r);
    let mut line = String::new();
    reader.read_line(&mut line).await.unwrap();
    serde_json::from_str(&line).unwrap()
}

#[tokio::test]
async fn full_m2_m3_ssh_lifecycle_with_mock_server() {
    let (ssh_port, authorized_keys) = start_mock_ssh("robot-init-pass").await;

    // Pick a guaranteed closed port for dead primary endpoint test
    let dead_listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let dead_port = dead_listener.local_addr().unwrap().port();
    drop(dead_listener);

    let dir = tempdir().unwrap();
    let sock = dir.path().join("porticod.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let daemon = DaemonServer::new(paths).unwrap();
    let daemon_task = tokio::spawn(async move { daemon.run().await.unwrap() });

    for _ in 0..30 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    // 1. Initialize encrypted vault
    let r = rpc(
        &sock,
        1,
        "vault.init",
        json!({ "passphrase": "master-test-passphrase" }),
    )
    .await;
    assert!(r.error.is_none(), "vault.init failed: {:?}", r.error);

    // 2. Add a multi-endpoint robot host (dead LAN + live local mock)
    let create = CreateHostInput {
        name: "Go2-03".into(),
        alias: Some("go2-03".into()),
        group: Some("lab".into()),
        tags: vec!["jetson".into(), "docker".into()],
        profile: HostProfile {
            purpose: Some("Autonomous nav robot dog".into()),
            hardware: Some("Jetson Nano 4GB".into()),
            work_dir: Some("/opt/dog_ws".into()),
            cautions: vec!["Verify safety stand".into()],
            ..Default::default()
        },
        endpoints: vec![
            Endpoint::new("DeadLAN", "127.0.0.1", dead_port, 0),
            Endpoint::new("LiveWiFi", "127.0.0.1", ssh_port, 1),
        ],
        username: "unitree".into(),
        auth: Default::default(),
        proxy_jump: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
    };
    let r = rpc(&sock, 2, "host.add", serde_json::to_value(create).unwrap()).await;
    assert!(r.error.is_none(), "host.add failed: {:?}", r.error);

    // 3. Probe endpoints -> must automatically skip dead LAN and pick LiveWiFi with SSH banner
    let r = rpc(&sock, 3, "host.probe_endpoints", json!({ "host": "go2-03" })).await;
    let sel: EndpointSelection = serde_json::from_value(r.result.unwrap()).unwrap();
    let picked = sel.selected.expect("should pick reachable endpoint");
    assert_eq!(picked.label, "LiveWiFi");
    assert_eq!(picked.port, ssh_port);
    assert!(picked.ssh_banner.as_deref().unwrap_or("").starts_with("SSH-2.0-"));

    // 4. First-time password login -> auto-generate Ed25519, deploy, verify passwordless login, store in Vault
    let enroll_in = EnrollKeyInput {
        host: "go2-03".into(),
        password: "robot-init-pass".into(),
        key_name: Some("go2-03-key".into()),
        trust_new_fingerprint: true,
    };
    let r = rpc(
        &sock,
        4,
        "host.enroll_key",
        serde_json::to_value(enroll_in).unwrap(),
    )
    .await;
    assert!(r.error.is_none(), "host.enroll_key failed: {:?}", r.error);
    let enrolled: EnrollKeyResult = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(enrolled.verified);
    assert!(enrolled.public_key.starts_with("ssh-ed25519 "));
    assert!(enrolled.host_fingerprint.starts_with("SHA256:"));
    assert_eq!(authorized_keys.lock().unwrap().len(), 1);

    // 5. Run live read-only probe using newly enrolled key (reusable SSH session pool)
    let r = rpc(&sock, 5, "host.snapshot", json!({ "host": "go2-03" })).await;
    assert!(r.error.is_none(), "host.snapshot failed: {:?}", r.error);
    let snap: HostSnapshot = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(snap.reachable);
    assert!(snap.error.is_none(), "snapshot error: {:?}", snap.error);
    assert!((snap.cpu_percent.unwrap() - 40.0).abs() < 0.5);
    assert_eq!(snap.disks.len(), 1);
    assert_eq!(snap.gpus.len(), 1);
    assert_eq!(snap.gpus[0].name, "NVIDIA Jetson Nano");
    assert!((snap.gpus[0].utilization_percent.unwrap() - 72.0).abs() < 0.2);
    assert!((snap.gpus[0].temperature_celsius.unwrap() - 58.2).abs() < 0.2);
    assert_eq!(snap.containers.len(), 2);
    assert_eq!(snap.containers[0].name, "nav2");

    // 6. Request ConnectPlan -> verify zero-disk isolated per-host SSH Agent socket serves ONLY this key & signs
    let r = rpc(&sock, 6, "host.connect_plan", json!({ "host": "go2-03" })).await;
    assert!(r.error.is_none(), "host.connect_plan failed: {:?}", r.error);
    let plan: ConnectPlan = serde_json::from_value(r.result.unwrap()).unwrap();
    let agent_sock = plan
        .agent_socket
        .expect("should issue isolated per-host SSH agent socket");
    assert!(std::path::Path::new(&agent_sock).exists());

    // Verify ssh_args deterministically lock OpenSSH to Portico's isolated agent socket and beat
    // any global `~/.ssh/config` `Host * IdentityAgent 1password` rule (no `Too many authentication failures`).
    let expected_identity_agent = format!(
        "IdentityAgent={}",
        portico_core::ssh::format_ssh_option_path(&agent_sock)
    );
    assert!(
        plan.ssh_args.iter().any(|a| a == &expected_identity_agent),
        "ssh_args must explicitly override IdentityAgent to Portico socket; got: {:?}",
        plan.ssh_args
    );
    assert!(plan.ssh_args.iter().any(|a| a == "IdentityFile=none"));
    assert!(plan.ssh_args.iter().any(|a| a == "IdentitiesOnly=no"));
    assert!(plan.ssh_args.iter().any(|a| a == "PreferredAuthentications=publickey"));

    // Real OpenSSH `-G` black-box check: even against a config forcing a fake 1Password IdentityAgent,
    // `plan.ssh_args` must win and resolve strictly to Portico's isolated single-key socket.
    let cfg_dir = tempdir().unwrap();
    let fake_ssh_cfg = cfg_dir.path().join("fake_1password_ssh_config");
    std::fs::write(
        &fake_ssh_cfg,
        "Host *\n  IdentityAgent /tmp/fake-1password-agent.sock\n  IdentitiesOnly no\n",
    )
    .unwrap();
    if let Ok(out) = std::process::Command::new("ssh")
        .arg("-F")
        .arg(&fake_ssh_cfg)
        .arg("-G")
        .args(&plan.ssh_args)
        .output()
    {
        assert!(
            out.status.success(),
            "ssh -G failed: {}",
            String::from_utf8_lossy(&out.stderr)
        );
        let resolved = String::from_utf8_lossy(&out.stdout);
        assert!(
            resolved.contains(&format!("identityagent {agent_sock}")),
            "OpenSSH must resolve identityagent to Portico socket, got:\n{resolved}"
        );
        assert!(
            !resolved.contains("fake-1password-agent.sock"),
            "OpenSSH must NOT fall back to Host * 1Password IdentityAgent"
        );
        assert!(
            resolved.contains("identityfile none"),
            "OpenSSH must disable default ~/.ssh/id_* files when using Portico agent"
        );
    }

    let stream = UnixStream::connect(&agent_sock).await.unwrap();
    let mut agent_client = russh::keys::agent::client::AgentClient::connect(stream);
    let identities: Vec<PublicKey> = agent_client
        .request_identities()
        .await
        .unwrap()
        .into_iter()
        .map(|i| i.public_key().into_owned())
        .collect();
    assert_eq!(identities.len(), 1);

    // Signing succeeds via isolated agent
    let sig = agent_client
        .sign_request(&identities[0].clone().into(), None, b"portico-challenge".to_vec())
        .await;
    assert!(sig.is_ok(), "isolated agent signing failed: {:?}", sig.err());

    // Locking vault must immediately tear down the isolated agent socket
    let r = rpc(&sock, 7, "vault.lock", json!({})).await;
    assert!(r.error.is_none());
    assert!(!std::path::Path::new(&agent_sock).exists());

    let _ = rpc(&sock, 8, "daemon.stop", json!({})).await;
    daemon_task.await.unwrap();
}
