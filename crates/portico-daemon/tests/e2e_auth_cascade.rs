#![cfg(unix)]

use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use portico_core::AppPaths;
use portico_core::ssh::{
    AuthCandidatePlan, AuthCascadeOptions, CascadeOutcome, IsolatedAgentRegistry,
    MatchedCredential, connect_ssh_with_cascade, enroll_ed25519_key_on_handle,
    generate_ed25519_key,
};
use portico_daemon::DaemonServer;
use portico_protocol::{
    AuthRecommendedAction, AuthRef, AutoAuthInput, AutoAuthResult, ConnectWithPasswordInput,
    ConnectWithPasswordResult, CreateHostInput, Endpoint, EnrollKeyResult, Host, HostProfile,
    HostSnapshot, IpcRequest, IpcResponse, PasswordSaveMode, UpdateHostInput,
    UpgradeToDedicatedKeyInput,
};
use russh::server::{
    self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey,
};
use russh::{Channel, ChannelId, MethodKind, MethodSet};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, UnixStream};

/// Mock SSH server backed by a REAL temporary `HOME` directory and REAL `/bin/sh` execution
/// for `authorized_keys` deployment, so shell quoting, permissions, and idempotency bugs
/// are caught immediately instead of masked by string-matching fakes.
#[derive(Clone)]
struct RealShellMockSshServer {
    accepted_password: Option<String>,
    fake_home: PathBuf,
    auth_lock: Arc<Mutex<()>>,
}

impl RealShellMockSshServer {
    fn seed_authorized_keys(fake_home: &Path, keys: &[String]) {
        let ssh_dir = fake_home.join(".ssh");
        std::fs::create_dir_all(&ssh_dir).unwrap();
        let content = if keys.is_empty() {
            String::new()
        } else {
            format!("{}\n", keys.join("\n"))
        };
        std::fs::write(ssh_dir.join("authorized_keys"), content).unwrap();
    }

    fn read_authorized_keys(&self) -> Vec<String> {
        let _guard = self.auth_lock.lock().unwrap();
        let path = self.fake_home.join(".ssh").join("authorized_keys");
        std::fs::read_to_string(path)
            .unwrap_or_default()
            .lines()
            .map(str::trim)
            .filter(|l| !l.is_empty())
            .map(str::to_string)
            .collect()
    }
}

impl server::Server for RealShellMockSshServer {
    type Handler = RealShellMockSession;

    fn new_client(&mut self, _peer_addr: Option<SocketAddr>) -> Self::Handler {
        RealShellMockSession {
            server: self.clone(),
        }
    }
}

struct RealShellMockSession {
    server: RealShellMockSshServer,
}

impl RealShellMockSession {
    fn reject_with_methods(&self) -> Auth {
        let mut methods = vec![MethodKind::PublicKey];
        if self.server.accepted_password.is_some() {
            methods.push(MethodKind::Password);
        }
        Auth::Reject {
            proceed_with_methods: Some(MethodSet::from(methods.as_slice())),
            partial_success: false,
        }
    }

    fn key_is_authorized(&self, openssh: &str) -> bool {
        let offered_core = openssh
            .split_whitespace()
            .take(2)
            .collect::<Vec<_>>()
            .join(" ");
        self.server.read_authorized_keys().iter().any(|k| {
            let core = k.split_whitespace().take(2).collect::<Vec<_>>().join(" ");
            core == offered_core
        })
    }
}

impl server::Handler for RealShellMockSession {
    type Error = russh::Error;

    async fn auth_none(&mut self, _user: &str) -> Result<Auth, Self::Error> {
        Ok(self.reject_with_methods())
    }

    async fn auth_password(&mut self, _user: &str, password: &str) -> Result<Auth, Self::Error> {
        if self.server.accepted_password.as_deref() == Some(password) {
            Ok(Auth::Accept)
        } else {
            Ok(self.reject_with_methods())
        }
    }

    async fn auth_publickey_offered(
        &mut self,
        _user: &str,
        key: PublicKeyOffer<'_>,
    ) -> Result<Auth, Self::Error> {
        let offered = key.public_key.to_openssh().unwrap_or_default();
        if self.key_is_authorized(&offered) {
            Ok(Auth::Accept)
        } else {
            Ok(self.reject_with_methods())
        }
    }

    async fn auth_publickey(
        &mut self,
        _user: &str,
        key: VerifiedPublicKey<'_>,
    ) -> Result<Auth, Self::Error> {
        let offered = key.public_key.to_openssh().unwrap_or_default();
        if self.key_is_authorized(&offered) {
            Ok(Auth::Accept)
        } else {
            Ok(self.reject_with_methods())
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

        if cmd.contains("---PORTICO:CPU---") {
            let reply =
                "---PORTICO:CPU---\ncpu 100 0 50 850 0 0 0 0 0 0\ncpu 120 0 60 920 0 0 0 0 0 0\n";
            session.data(channel, reply.as_bytes().to_vec())?;
            session.exit_status_request(channel, 0)?;
        } else {
            // Execute real POSIX `/bin/sh` inside the isolated `fake_home`!
            let _guard = self.server.auth_lock.lock().unwrap();
            let output = Command::new("/bin/sh")
                .arg("-c")
                .arg(&cmd)
                .env("HOME", &self.server.fake_home)
                .output()
                .expect("execute real /bin/sh in mock ssh server");
            if !output.stdout.is_empty() {
                session.data(channel, output.stdout)?;
            }
            if !output.stderr.is_empty() {
                session.extended_data(channel, 1, output.stderr)?;
            }
            let code = output.status.code().unwrap_or(1) as u32;
            session.exit_status_request(channel, code)?;
        }

        session.eof(channel)?;
        session.close(channel)?;
        Ok(())
    }
}

async fn start_real_shell_ssh(
    accepted_password: Option<&str>,
    initial_pubkeys: Vec<String>,
    max_auth_attempts: usize,
) -> (u16, tempfile::TempDir, RealShellMockSshServer) {
    let fake_home = tempdir().unwrap();
    RealShellMockSshServer::seed_authorized_keys(fake_home.path(), &initial_pubkeys);

    let host_key = generate_ed25519_key("mock-cascade-server").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    cfg.max_auth_attempts = max_auth_attempts;
    let cfg = Arc::new(cfg);

    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let srv = RealShellMockSshServer {
        accepted_password: accepted_password.map(Into::into),
        fake_home: fake_home.path().to_path_buf(),
        auth_lock: Arc::new(Mutex::new(())),
    };
    let mut srv_bg = srv.clone();

    tokio::spawn(async move {
        let _ = srv_bg.run_on_socket(cfg, &listener).await;
    });

    (port, fake_home, srv)
}

async fn start_daemon(tmp: &Path) -> (PathBuf, tokio::task::JoinHandle<()>) {
    let sock = tmp.join("porticod.sock");
    let paths =
        AppPaths::from_data_dir(tmp).with_ipc_override(sock.to_string_lossy().to_string());
    let server = DaemonServer::new(paths).unwrap();
    let handle = tokio::spawn(async move {
        let _ = server.run().await;
    });
    for _ in 0..40 {
        if sock.exists() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    (sock, handle)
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

#[tokio::test]
async fn auto_cascade_matches_vault_key_auto_binds_and_upgrades_via_real_shell() {
    let wrong1 = generate_ed25519_key("github").unwrap();
    let right = generate_ed25519_key("gomami-jp").unwrap();
    let wrong2 = generate_ed25519_key("other").unwrap();

    let (ssh_port, _home_guard, srv) =
        start_real_shell_ssh(None, vec![right.public_key_openssh.clone()], 10).await;

    let tmp = tempdir().unwrap();
    let (sock, daemon_task) = start_daemon(tmp.path()).await;

    assert!(
        rpc(&sock, 1, "vault.init", json!({"passphrase": "pass"}))
            .await
            .error
            .is_none()
    );
    for (idx, (name, kp)) in [
        ("GitHub", &wrong1),
        ("GoMami-JP", &right),
        ("OtherServer", &wrong2),
    ]
    .iter()
    .enumerate()
    {
        let r = rpc(
            &sock,
            10 + idx as u64,
            "vault.put_secret",
            json!({
                "name": name,
                "payload": {
                    "kind": "ssh_private_key",
                    "private_key_pem": kp.private_key_pem,
                    "public_key": kp.public_key_openssh
                }
            }),
        )
        .await;
        assert!(r.error.is_none(), "put_secret failed: {:?}", r.error);
    }

    let create = CreateHostInput {
        name: "gomami-jp".into(),
        alias: None,
        group: Some("服务器".into()),
        tags: vec!["日本".into(), "生产".into()],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("公网", "127.0.0.1", ssh_port, 0)],
        username: "root".into(),
        auth: AuthRef::AgentOrDefault,
        proxy_jump: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
    };
    assert!(
        rpc(&sock, 20, "host.add", serde_json::to_value(create).unwrap())
            .await
            .error
            .is_none()
    );

    // 1. Probe auto-matches `GoMami-JP` and auto-binds it
    let r = rpc(&sock, 21, "host.snapshot", json!({"host": "gomami-jp"})).await;
    assert!(r.error.is_none(), "probe rpc error: {:?}", r.error);
    let snap: HostSnapshot = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(snap.reachable && snap.error.is_none());
    assert_eq!(snap.auto_bound_label.as_deref(), Some("GoMami-JP"));

    let r = rpc(&sock, 22, "host.list", json!({})).await;
    let hosts: Vec<Host> = serde_json::from_value(r.result.unwrap()).unwrap();
    let old_secret_id = match hosts[0].auth {
        AuthRef::VaultSecret { secret_id } => secret_id,
        ref other => panic!("expected VaultSecret, got {other:?}"),
    };

    // 2. One-click upgrade executes REAL `/bin/sh` deploy command and preserves original key!
    let upgrade_in = UpgradeToDedicatedKeyInput {
        host: "gomami-jp".into(),
        key_name: None,
        allow_interactive_agent: false,
        trust_new_fingerprint: true,
    };
    let r = rpc(
        &sock,
        23,
        "host.upgrade_to_dedicated_key",
        serde_json::to_value(upgrade_in).unwrap(),
    )
    .await;
    assert!(r.error.is_none(), "upgrade failed: {:?}", r.error);
    let upgraded: EnrollKeyResult = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(upgraded.verified);
    assert_eq!(upgraded.secret_name, "portico-gomami-jp");
    assert!(upgraded.public_key.contains(" portico:portico-gomami-jp"));
    assert_ne!(upgraded.secret_id, old_secret_id);

    // Verify real `~/.ssh/authorized_keys` contains BOTH the original key AND the new Portico key!
    let disk_keys = srv.read_authorized_keys();
    assert_eq!(disk_keys.len(), 2, "expected original + new key on disk: {disk_keys:?}");
    assert!(disk_keys.iter().any(|k| k == &right.public_key_openssh));
    assert!(disk_keys.iter().any(|k| k == &upgraded.public_key));

    // 3. Subsequent probe works with the newly dedicated key
    let r = rpc(&sock, 24, "host.snapshot", json!({"host": "gomami-jp"})).await;
    let snap2: HostSnapshot = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(snap2.reachable && snap2.error.is_none());

    // 4. Verify `host.update` updates & deduplicates custom tags cleanly
    let update = UpdateHostInput {
        host: "gomami-jp".into(),
        group: Some("东京机房".into()),
        tags: Some(vec!["日本".into(), " 日本 ".into(), "VPS".into()]),
        ..Default::default()
    };
    let r = rpc(&sock, 25, "host.update", serde_json::to_value(update).unwrap()).await;
    assert!(r.error.is_none());
    let updated_host: Host = serde_json::from_value(r.result.unwrap()).unwrap();
    assert_eq!(updated_host.group.as_deref(), Some("东京机房"));
    assert_eq!(updated_host.tags, vec!["日本", "VPS"]);

    let _ = rpc(&sock, 99, "daemon.shutdown", json!({})).await;
    let _ = tokio::time::timeout(Duration::from_secs(2), daemon_task).await;
}

#[tokio::test]
async fn cascade_rotates_handshake_past_strict_max_auth_tries() {
    let k1 = generate_ed25519_key("k1").unwrap();
    let k2 = generate_ed25519_key("k2").unwrap();
    let k3 = generate_ed25519_key("k3").unwrap();
    let k4 = generate_ed25519_key("k4").unwrap();
    let target = generate_ed25519_key("zzz-matching-key").unwrap();

    // Strict server that disconnects after just 2 auth attempts!
    let (ssh_port, _home_guard, _srv) =
        start_real_shell_ssh(None, vec![target.public_key_openssh.clone()], 2).await;

    let tmp = tempdir().unwrap();
    let (sock, daemon_task) = start_daemon(tmp.path()).await;

    assert!(
        rpc(&sock, 1, "vault.init", json!({"passphrase": "pass"}))
            .await
            .error
            .is_none()
    );
    for (idx, (name, kp)) in [
        ("alpha", &k1),
        ("beta", &k2),
        ("gamma", &k3),
        ("delta", &k4),
        ("epsilon", &target),
    ]
    .iter()
    .enumerate()
    {
        assert!(
            rpc(
                &sock,
                10 + idx as u64,
                "vault.put_secret",
                json!({
                    "name": name,
                    "payload": {
                        "kind": "ssh_private_key",
                        "private_key_pem": kp.private_key_pem,
                        "public_key": kp.public_key_openssh
                    }
                })
            )
            .await
            .error
            .is_none()
        );
    }

    let create = CreateHostInput {
        name: "strict-sshd".into(),
        alias: None,
        group: None,
        tags: vec![],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("LAN", "127.0.0.1", ssh_port, 0)],
        username: "root".into(),
        auth: AuthRef::AgentOrDefault,
        proxy_jump: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
    };
    assert!(
        rpc(&sock, 20, "host.add", serde_json::to_value(create).unwrap())
            .await
            .error
            .is_none()
    );

    let r = rpc(&sock, 21, "host.snapshot", json!({"host": "strict-sshd"})).await;
    let snap: HostSnapshot = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(
        snap.reachable && snap.error.is_none(),
        "cascade should rotate handshakes past MaxAuthTries=2: {:?}",
        snap.error
    );
    assert_eq!(snap.auto_bound_label.as_deref(), Some("epsilon"));

    let _ = rpc(&sock, 99, "daemon.shutdown", json!({})).await;
    let _ = tokio::time::timeout(Duration::from_secs(2), daemon_task).await;
}

#[tokio::test]
async fn locked_vault_returns_unlock_guidance_and_recovers_after_unlock() {
    let key = generate_ed25519_key("locked-host").unwrap();
    let (ssh_port, _home_guard, _srv) =
        start_real_shell_ssh(None, vec![key.public_key_openssh.clone()], 10).await;

    let tmp = tempdir().unwrap();
    let (sock, daemon_task) = start_daemon(tmp.path()).await;

    assert!(
        rpc(&sock, 1, "vault.init", json!({"passphrase": "pass"}))
            .await
            .error
            .is_none()
    );
    assert!(
        rpc(
            &sock,
            2,
            "vault.put_secret",
            json!({
                "name": "locked-host",
                "payload": {
                    "kind": "ssh_private_key",
                    "private_key_pem": key.private_key_pem,
                    "public_key": key.public_key_openssh
                }
            })
        )
        .await
        .error
        .is_none()
    );

    let create = CreateHostInput {
        name: "locked-host".into(),
        alias: None,
        group: None,
        tags: vec![],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("LAN", "127.0.0.1", ssh_port, 0)],
        username: "root".into(),
        auth: AuthRef::AgentOrDefault,
        proxy_jump: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
    };
    assert!(
        rpc(&sock, 3, "host.add", serde_json::to_value(create).unwrap())
            .await
            .error
            .is_none()
    );

    // Lock vault before probing
    assert!(rpc(&sock, 4, "vault.lock", json!({})).await.error.is_none());

    let r = rpc(&sock, 5, "host.snapshot", json!({"host": "locked-host"})).await;
    let snap: HostSnapshot = serde_json::from_value(r.result.unwrap()).unwrap();
    let guidance = snap.auth_guidance.expect("guidance expected when vault locked");
    assert!(guidance.vault_locked);
    assert_eq!(guidance.recommended_action, AuthRecommendedAction::UnlockVault);

    // Unlock vault and re-probe -> must auto-match & connect immediately!
    assert!(
        rpc(&sock, 6, "vault.unlock", json!({"passphrase": "pass"}))
            .await
            .error
            .is_none()
    );
    let r = rpc(&sock, 7, "host.snapshot", json!({"host": "locked-host"})).await;
    let snap2: HostSnapshot = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(snap2.reachable && snap2.error.is_none());
    assert_eq!(snap2.auto_bound_label.as_deref(), Some("locked-host"));

    let _ = rpc(&sock, 99, "daemon.shutdown", json!({})).await;
    let _ = tokio::time::timeout(Duration::from_secs(2), daemon_task).await;
}

#[tokio::test]
async fn real_uds_agent_silent_probe_then_interactive_auth_and_dedicated_enroll() {
    let agent_key = generate_ed25519_key("1password-vps").unwrap();
    let (ssh_port, _home_guard, srv) =
        start_real_shell_ssh(None, vec![agent_key.public_key_openssh.clone()], 10).await;

    // Spin up a real RFC ssh-agent Unix socket holding `agent_key`
    let registry = IsolatedAgentRegistry::new();
    let agent_sock = registry
        .ensure_key_agent("mock-1password", &agent_key.private_key)
        .await
        .unwrap();

    let now = chrono::Utc::now();
    let host = Host {
        id: uuid::Uuid::new_v4(),
        name: "op-host".into(),
        alias: None,
        group: None,
        tags: vec![],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("公网", "127.0.0.1", ssh_port, 0)],
        username: "root".into(),
        auth: AuthRef::AgentOrDefault,
        proxy_jump: None,
        fingerprint: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
        created_at: now,
        updated_at: now,
    };

    let plan = AuthCandidatePlan {
        host_is_auto: true,
        vault_locked: false,
        explicit_auth: None,
        explicit_label: None,
        vault_keys: vec![],
        local_keys: vec![],
        system_agent_socket: None,
        one_password_agent_socket: Some(agent_sock),
    };

    // Pass A: Silent background probe MUST NOT sign, MUST detect `one_password_key_matched == true`!
    let silent = connect_ssh_with_cascade(
        &host,
        "127.0.0.1",
        ssh_port,
        &plan,
        AuthCascadeOptions {
            allow_interactive_agent: false,
            probe_one_password_silently: true,
            ..Default::default()
        },
        20,
        3,
        300,
    )
    .await;
    match silent {
        CascadeOutcome::Failed(failure) => {
            assert!(failure.guidance.one_password_agent_available);
            assert!(
                failure.guidance.one_password_key_matched,
                "silent ProbeOnlySigner must confirm 1Password holds an accepted key"
            );
            assert_eq!(
                failure.guidance.recommended_action,
                AuthRecommendedAction::AuthorizeOnePassword
            );
        }
        CascadeOutcome::Authenticated(_) => {
            panic!("silent probe must not trigger interactive 1Password signing");
        }
    }

    // Pass B: Interactive authorization MUST authenticate via UDS agent and deploy dedicated key via real /bin/sh!
    let interactive = connect_ssh_with_cascade(
        &host,
        "127.0.0.1",
        ssh_port,
        &plan,
        AuthCascadeOptions {
            allow_interactive_agent: true,
            probe_one_password_silently: true,
            ..Default::default()
        },
        20,
        3,
        300,
    )
    .await;
    let authed = match interactive {
        CascadeOutcome::Authenticated(a) => a,
        CascadeOutcome::Failed(f) => panic!("interactive UDS agent auth failed: {}", f.error),
    };
    assert!(matches!(authed.matched, MatchedCredential::OnePasswordAgent { .. }));

    let (generated, _fp) = enroll_ed25519_key_on_handle(
        &authed.handle,
        &host.name,
        "127.0.0.1",
        ssh_port,
        &host.username,
        authed.fingerprint,
        "portico:portico-op-host",
    )
    .await
    .expect("deploy dedicated key over live agent session");

    let disk_keys = srv.read_authorized_keys();
    assert_eq!(disk_keys.len(), 2);
    assert!(disk_keys.iter().any(|k| k == &generated.public_key_openssh));
    registry.clear_all().await;
}

#[tokio::test]
async fn password_guidance_save_password_then_upgrade_to_dedicated_key() {
    let unused_key = generate_ed25519_key("unrelated").unwrap();
    let (ssh_port, _home_guard, srv) =
        start_real_shell_ssh(Some("correct-pw-99"), vec![], 10).await;

    let tmp = tempdir().unwrap();
    let (sock, daemon_task) = start_daemon(tmp.path()).await;

    assert!(
        rpc(&sock, 1, "vault.init", json!({"passphrase": "pass"}))
            .await
            .error
            .is_none()
    );
    assert!(
        rpc(
            &sock,
            2,
            "vault.put_secret",
            json!({
                "name": "UnrelatedKey",
                "payload": {
                    "kind": "ssh_private_key",
                    "private_key_pem": unused_key.private_key_pem,
                    "public_key": unused_key.public_key_openssh
                }
            })
        )
        .await
        .error
        .is_none()
    );

    let create = CreateHostInput {
        name: "fresh-vps".into(),
        alias: None,
        group: None,
        tags: vec![],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("公网", "127.0.0.1", ssh_port, 0)],
        username: "root".into(),
        auth: AuthRef::AgentOrDefault,
        proxy_jump: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
    };
    assert!(
        rpc(&sock, 3, "host.add", serde_json::to_value(create).unwrap())
            .await
            .error
            .is_none()
    );

    // 1. Silent auto-auth returns structured EnterPassword guidance
    let auto_in = AutoAuthInput {
        host: "fresh-vps".into(),
        allow_interactive_agent: false,
        auto_bind: true,
        enroll_dedicated_key: false,
        key_name: None,
        trust_new_fingerprint: true,
    };
    let r = rpc(&sock, 4, "host.auto_auth", serde_json::to_value(auto_in).unwrap()).await;
    let auto_res: AutoAuthResult = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(!auto_res.authenticated);
    let guidance = auto_res.guidance.expect("structured guidance expected");
    assert!(guidance.remote_allows_password);
    assert_eq!(guidance.recommended_action, AuthRecommendedAction::EnterPassword);

    // 2. Wrong password rejected without mutating host
    let bad_pw = ConnectWithPasswordInput {
        host: "fresh-vps".into(),
        password: "wrong-password".into(),
        save_mode: PasswordSaveMode::SavePassword,
        key_name: None,
        trust_new_fingerprint: true,
    };
    assert!(
        rpc(
            &sock,
            5,
            "host.connect_with_password",
            serde_json::to_value(bad_pw).unwrap()
        )
        .await
        .error
        .is_some()
    );

    // 3. Correct password with SavePassword binds encrypted password
    let save_pw = ConnectWithPasswordInput {
        host: "fresh-vps".into(),
        password: "correct-pw-99".into(),
        save_mode: PasswordSaveMode::SavePassword,
        key_name: None,
        trust_new_fingerprint: true,
    };
    let r = rpc(
        &sock,
        6,
        "host.connect_with_password",
        serde_json::to_value(save_pw).unwrap(),
    )
    .await;
    assert!(r.error.is_none(), "save_password failed: {:?}", r.error);
    let pw_res: ConnectWithPasswordResult = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(pw_res.verified);
    assert_eq!(pw_res.save_mode, PasswordSaveMode::SavePassword);
    assert!(srv.read_authorized_keys().is_empty());

    // 4. Later user clicks "一键生成专属密钥" -> upgrades saved-password host via real /bin/sh without re-entering password!
    let upgrade_in = UpgradeToDedicatedKeyInput {
        host: "fresh-vps".into(),
        key_name: None,
        allow_interactive_agent: false,
        trust_new_fingerprint: true,
    };
    let r = rpc(
        &sock,
        7,
        "host.upgrade_to_dedicated_key",
        serde_json::to_value(upgrade_in).unwrap(),
    )
    .await;
    assert!(r.error.is_none(), "password->key upgrade failed: {:?}", r.error);
    let upgraded: EnrollKeyResult = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(upgraded.verified);
    assert_eq!(srv.read_authorized_keys().len(), 1);

    let r = rpc(&sock, 8, "host.snapshot", json!({"host": "fresh-vps"})).await;
    let snap: HostSnapshot = serde_json::from_value(r.result.unwrap()).unwrap();
    assert!(snap.reachable && snap.error.is_none());

    let _ = rpc(&sock, 99, "daemon.shutdown", json!({})).await;
    let _ = tokio::time::timeout(Duration::from_secs(2), daemon_task).await;
}

#[tokio::test]
async fn explicit_bound_key_failure_falls_back_deterministically_to_next_vault_key() {
    let stale_key = generate_ed25519_key("portico:stale-key").unwrap();
    let backup_key = generate_ed25519_key("portico:backup-key").unwrap();
    // Server ONLY accepts `backup_key` (simulating a stale bound key on the host).
    let (port, _fake_home, _srv) =
        start_real_shell_ssh(None, vec![backup_key.public_key_openssh.clone()], 6).await;

    let tmp = tempdir().unwrap();
    let paths = AppPaths::from_data_dir(tmp.path().to_path_buf());
    let mut vault = portico_core::VaultManager::new(paths.vault_file());
    vault.init("test-pass").unwrap();
    let stale_meta = vault
        .put_secret(
            "stale-key",
            portico_core::SecretPayload::SshPrivateKey {
                private_key_pem: stale_key.private_key_pem.clone(),
                passphrase: None,
                public_key: Some(stale_key.public_key_openssh.clone()),
            },
            None,
        )
        .unwrap();
    let backup_meta = vault
        .put_secret(
            "backup-key",
            portico_core::SecretPayload::SshPrivateKey {
                private_key_pem: backup_key.private_key_pem.clone(),
                passphrase: None,
                public_key: Some(backup_key.public_key_openssh.clone()),
            },
            None,
        )
        .unwrap();

    let now = chrono::Utc::now();
    let host = Host {
        id: uuid::Uuid::new_v4(),
        name: "fallback-node".into(),
        alias: None,
        group: None,
        tags: Vec::new(),
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("LAN", "127.0.0.1", port, 0)],
        username: "root".into(),
        auth: AuthRef::VaultSecret {
            secret_id: stale_meta.id,
        },
        proxy_jump: None,
        fingerprint: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
        created_at: now,
        updated_at: now,
    };

    let plan = portico_core::ssh::build_auth_candidate_plan(&host, &vault);
    assert!(!plan.host_is_auto);
    assert!(plan.explicit_auth.is_some());
    assert!(
        plan.vault_keys.iter().any(|k| k.secret_id == backup_meta.id),
        "fallback vault keys must retain other deduplicated Vault keys"
    );
    assert!(
        !plan.vault_keys.iter().any(|k| k.secret_id == stale_meta.id),
        "stale bound key must be deduplicated from fallback vault keys"
    );

    let outcome = connect_ssh_with_cascade(
        &host,
        "127.0.0.1",
        port,
        &plan,
        AuthCascadeOptions {
            allow_interactive_agent: false,
            probe_one_password_silently: false,
            max_handshakes: 3,
            timeout: Duration::from_secs(5),
            trust_new_fingerprint: true,
        },
        0,
        3,
        60,
    )
    .await;

    match outcome {
        CascadeOutcome::Authenticated(authed) => {
            assert!(
                matches!(authed.matched, MatchedCredential::VaultSecret { secret_id, .. } if secret_id == backup_meta.id),
                "expected deterministic fallback to backup Vault key, got {:?}",
                authed.matched
            );
            assert_eq!(
                authed.should_auto_bind,
                Some(AuthRef::VaultSecret {
                    secret_id: backup_meta.id
                })
            );
        }
        CascadeOutcome::Failed(f) => panic!("expected fallback auth to succeed, got: {}", f.error),
    }
}
