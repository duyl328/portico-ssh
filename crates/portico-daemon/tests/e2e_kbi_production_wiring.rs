#![cfg(unix)]

use std::borrow::Cow;
use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AiExecResponse, AiExecStatus, AuthRef, AutoAuthResult, BastionStep, ConnectWithPasswordResult,
    CreateHostInput, Endpoint, HostProfile, HostSecurityPolicy, HostTier, IpcRequest, IpcResponse,
    KbiChallenge, PasswordSaveMode, ProbePolicy, TransportMode,
};
use russh::server::{
    self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey,
};
use russh::{Channel, ChannelId, MethodKind, MethodSet, Pty};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, UnixStream};
use uuid::Uuid;

#[derive(Clone)]
enum FirstFactor {
    /// Rejects `password` method and drives RFC 4256 KBI: Password -> OTP.
    PasswordThenOtp { expected_password: String },
    /// Accepts an Ed25519 key with `partial_success: true`, then drives RFC 4256 KBI: OTP.
    PublicKeyThenOtp { authorized_openssh: String },
}

#[derive(Clone)]
struct MockKbiSshServer {
    first_factor: FirstFactor,
    expected_otp: String,
    bastion_menu: bool,
    shell_opens: Arc<AtomicUsize>,
    exec_rejections: Arc<AtomicUsize>,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum AuthStage {
    Initial,
    AwaitingPassword,
    AwaitingOtp,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum MenuStage {
    SelectTarget,
    TargetShell,
}

struct MockKbiSession {
    server: MockKbiSshServer,
    auth_stage: AuthStage,
    menu_stage: MenuStage,
    line_buf: Vec<u8>,
}

impl server::Server for MockKbiSshServer {
    type Handler = MockKbiSession;

    fn new_client(&mut self, _peer_addr: Option<SocketAddr>) -> Self::Handler {
        MockKbiSession {
            server: self.clone(),
            auth_stage: AuthStage::Initial,
            menu_stage: MenuStage::SelectTarget,
            line_buf: Vec::new(),
        }
    }
}

impl MockKbiSession {
    fn reject_kbi_only() -> Auth {
        Auth::Reject {
            proceed_with_methods: Some(MethodSet::from(&[MethodKind::KeyboardInteractive][..])),
            partial_success: false,
        }
    }

    fn key_matches(&self, offered: &str) -> bool {
        let FirstFactor::PublicKeyThenOtp {
            ref authorized_openssh,
        } = self.server.first_factor
        else {
            return false;
        };
        let a: Vec<&str> = offered.split_whitespace().take(2).collect();
        let b: Vec<&str> = authorized_openssh.split_whitespace().take(2).collect();
        !a.is_empty() && a == b
    }
}

impl server::Handler for MockKbiSession {
    type Error = russh::Error;

    async fn auth_none(&mut self, _user: &str) -> Result<Auth, Self::Error> {
        match self.server.first_factor {
            FirstFactor::PublicKeyThenOtp { .. } => Ok(Auth::Reject {
                proceed_with_methods: Some(MethodSet::from(&[MethodKind::PublicKey][..])),
                partial_success: false,
            }),
            FirstFactor::PasswordThenOtp { .. } => Ok(Auth::Reject {
                proceed_with_methods: Some(MethodSet::from(
                    &[MethodKind::Password, MethodKind::KeyboardInteractive][..],
                )),
                partial_success: false,
            }),
        }
    }

    async fn auth_password(&mut self, _user: &str, _password: &str) -> Result<Auth, Self::Error> {
        Ok(Self::reject_kbi_only())
    }

    async fn auth_publickey_offered(
        &mut self,
        _user: &str,
        key: PublicKeyOffer<'_>,
    ) -> Result<Auth, Self::Error> {
        let offered = key.public_key.to_openssh().unwrap_or_default();
        Ok(if self.key_matches(&offered) {
            Auth::Accept
        } else {
            Auth::reject()
        })
    }

    async fn auth_publickey(
        &mut self,
        _user: &str,
        key: VerifiedPublicKey<'_>,
    ) -> Result<Auth, Self::Error> {
        let offered = key.public_key.to_openssh().unwrap_or_default();
        if self.key_matches(&offered) {
            self.auth_stage = AuthStage::AwaitingOtp;
            Ok(Auth::Reject {
                proceed_with_methods: Some(MethodSet::from(&[MethodKind::KeyboardInteractive][..])),
                partial_success: true,
            })
        } else {
            Ok(Auth::reject())
        }
    }

    async fn auth_keyboard_interactive<'a>(
        &'a mut self,
        _user: &str,
        _submethods: &str,
        response: Option<server::Response<'a>>,
    ) -> Result<Auth, Self::Error> {
        let answers: Vec<String> = response
            .map(|r| r.map(|b| String::from_utf8_lossy(&b).to_string()).collect())
            .unwrap_or_default();

        match (self.auth_stage, &self.server.first_factor) {
            (AuthStage::Initial, FirstFactor::PasswordThenOtp { .. }) => {
                self.auth_stage = AuthStage::AwaitingPassword;
                Ok(Auth::Partial {
                    name: Cow::Borrowed("PAM Auth"),
                    instructions: Cow::Borrowed("Enter account password"),
                    prompts: Cow::Owned(vec![(Cow::Borrowed("Password: "), false)]),
                })
            }
            (AuthStage::AwaitingPassword, FirstFactor::PasswordThenOtp { expected_password }) => {
                if answers.len() == 1 && answers[0] == *expected_password {
                    self.auth_stage = AuthStage::AwaitingOtp;
                    Ok(Auth::Partial {
                        name: Cow::Borrowed("Two-Factor Authentication"),
                        instructions: Cow::Borrowed("Enter your 6-digit verification code"),
                        prompts: Cow::Owned(vec![(
                            Cow::Borrowed("Verification code (OTP): "),
                            false,
                        )]),
                    })
                } else {
                    Ok(Self::reject_kbi_only())
                }
            }
            (AuthStage::AwaitingOtp, first_factor) => {
                if answers.is_empty() && matches!(first_factor, FirstFactor::PublicKeyThenOtp { .. })
                {
                    return Ok(Auth::Partial {
                        name: Cow::Borrowed("2FA"),
                        instructions: Cow::Borrowed("Key accepted; enter 2FA token"),
                        prompts: Cow::Owned(vec![(Cow::Borrowed("Enter 2FA token: "), false)]),
                    });
                }
                if answers.len() == 1 && answers[0] == self.server.expected_otp {
                    Ok(Auth::Accept)
                } else {
                    Ok(Self::reject_kbi_only())
                }
            }
            _ => Ok(Auth::reject()),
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

    async fn pty_request(
        &mut self,
        channel: ChannelId,
        _: &str,
        _: u32,
        _: u32,
        _: u32,
        _: u32,
        _: &[(Pty, u32)],
        session: &mut Session,
    ) -> Result<(), Self::Error> {
        session.channel_success(channel)?;
        Ok(())
    }

    async fn shell_request(
        &mut self,
        channel: ChannelId,
        session: &mut Session,
    ) -> Result<(), Self::Error> {
        self.server.shell_opens.fetch_add(1, Ordering::Relaxed);
        session.channel_success(channel)?;
        let banner = "\x1b[36m=== 2FA Bastion ===\x1b[0m\r\n1) prod-api\r\nSelect target: ";
        session.data(channel, banner.as_bytes().to_vec())?;
        Ok(())
    }

    async fn exec_request(
        &mut self,
        channel: ChannelId,
        data: &[u8],
        session: &mut Session,
    ) -> Result<(), Self::Error> {
        if self.server.bastion_menu {
            self.server.exec_rejections.fetch_add(1, Ordering::Relaxed);
            session.channel_failure(channel)?;
            session.close(channel)?;
            return Ok(());
        }
        let cmd = String::from_utf8_lossy(data);
        session.channel_success(channel)?;
        let out = format!("EXEC_OK:{cmd}\n");
        session.data(channel, out.into_bytes())?;
        session.exit_status_request(channel, 0)?;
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
        if !self.server.bastion_menu {
            return Ok(());
        }
        for &b in data {
            if b == b'\n' || b == b'\r' {
                let line = String::from_utf8_lossy(&self.line_buf).to_string();
                self.line_buf.clear();
                session.data(channel, format!("{line}\r\n").into_bytes())?;
                match self.menu_stage {
                    MenuStage::SelectTarget => {
                        if line.trim() == "1" {
                            self.menu_stage = MenuStage::TargetShell;
                            session.data(
                                channel,
                                b"Connected!\r\nops@prod-api:~$ ".to_vec(),
                            )?;
                        } else {
                            session.data(channel, b"Select target: ".to_vec())?;
                        }
                    }
                    MenuStage::TargetShell => {
                        if !line.trim().is_empty() {
                            let output = tokio::process::Command::new("/bin/sh")
                                .arg("-c")
                                .arg(&line)
                                .output()
                                .await
                                .expect("mock bastion /bin/sh failed");
                            let mut combined = output.stdout;
                            combined.extend_from_slice(&output.stderr);
                            let pty_out = String::from_utf8_lossy(&combined).replace('\n', "\r\n");
                            session.data(channel, pty_out.into_bytes())?;
                        }
                        session.data(channel, b"ops@prod-api:~$ ".to_vec())?;
                    }
                }
            } else {
                self.line_buf.push(b);
            }
        }
        Ok(())
    }
}

async fn start_mock_ssh(
    first_factor: FirstFactor,
    expected_otp: &str,
    bastion_menu: bool,
) -> (u16, Arc<AtomicUsize>, Arc<AtomicUsize>) {
    let host_key = generate_ed25519_key("mock-kbi-wiring-server").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    cfg.auth_rejection_time = Duration::from_millis(10);
    cfg.auth_rejection_time_initial = Some(Duration::from_millis(10));
    cfg.max_auth_attempts = 10;
    let cfg = Arc::new(cfg);

    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let shell_opens = Arc::new(AtomicUsize::new(0));
    let exec_rejections = Arc::new(AtomicUsize::new(0));
    let mut srv = MockKbiSshServer {
        first_factor,
        expected_otp: expected_otp.to_string(),
        bastion_menu,
        shell_opens: Arc::clone(&shell_opens),
        exec_rejections: Arc::clone(&exec_rejections),
    };
    tokio::spawn(async move {
        let _ = srv.run_on_socket(cfg, &listener).await;
    });
    (port, shell_opens, exec_rejections)
}

async fn start_daemon_ipc_only(tmp: &Path) -> (PathBuf, tokio::task::JoinHandle<()>) {
    let sock = tmp.join("porticod.sock");
    let paths =
        AppPaths::from_data_dir(tmp).with_ipc_override(sock.to_string_lossy().to_string());
    let server = DaemonServer::new(paths).unwrap();
    let handle = tokio::spawn(async move {
        let _ = server.run().await;
    });
    for _ in 0..80 {
        if UnixStream::connect(&sock).await.is_ok() {
            return (sock, handle);
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("daemon IPC socket did not become ready");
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

async fn rpc_ok(sock: &Path, id: u64, method: &str, params: Value) -> Value {
    let resp = rpc(sock, id, method, params).await;
    assert!(
        resp.error.is_none(),
        "{method} failed: {:?}",
        resp.error
    );
    resp.result.unwrap_or(Value::Null)
}

async fn wait_for_kbi_challenge(sock: &Path, host_name: &str) -> KbiChallenge {
    for _ in 0..120 {
        let val = rpc_ok(sock, 900, "kbi.list", json!({})).await;
        let list: Vec<KbiChallenge> = serde_json::from_value(val).unwrap();
        if let Some(ch) = list.into_iter().find(|c| c.host_name == host_name) {
            return ch;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("timed out waiting for KbiChallenge for host '{host_name}'");
}

async fn list_kbi_challenges(sock: &Path) -> Vec<KbiChallenge> {
    let val = rpc_ok(sock, 901, "kbi.list", json!({})).await;
    serde_json::from_value(val).unwrap()
}

async fn respond_kbi_otp(sock: &Path, id: u64, challenge_id: Uuid, otp: &str) {
    let res = rpc_ok(
        sock,
        id,
        "kbi.respond",
        json!({ "challenge_id": challenge_id, "responses": [otp] }),
    )
    .await;
    assert_eq!(res["accepted"], json!(true));
}

async fn init_vault_and_put_password(sock: &Path, name: &str, password: &str) -> Uuid {
    rpc_ok(sock, 10, "vault.init", json!({ "passphrase": "test-vault-passphrase-123" })).await;
    let meta = rpc_ok(
        sock,
        11,
        "vault.put_secret",
        json!({
            "name": name,
            "payload": { "kind": "password", "password": password },
        }),
    )
    .await;
    Uuid::parse_str(meta["id"].as_str().unwrap()).unwrap()
}

async fn add_host(
    sock: &Path,
    id: u64,
    name: &str,
    port: u16,
    auth: AuthRef,
    transport_mode: TransportMode,
) {
    let input = CreateHostInput {
        name: name.into(),
        alias: None,
        group: Some("kbi-e2e".into()),
        tags: vec!["2fa".into()],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("lo", "127.0.0.1", port, 0)],
        username: "ops".into(),
        auth,
        proxy_jump: None,
        probe_policy: ProbePolicy::default(),
        tier: HostTier::Dev,
        transport_mode,
        security_policy: HostSecurityPolicy::default(),
    };
    rpc_ok(sock, id, "host.add", serde_json::to_value(input).unwrap()).await;
}

#[tokio::test]
async fn auto_auth_password_and_pubkey_2fa_via_daemon_ipc() {
    let pw = "vault-pw-auto-auth-01";
    let otp = "314159";
    let kp = generate_ed25519_key("auto-auth-pk-2fa").unwrap();

    let (pw_port, _, _) = start_mock_ssh(
        FirstFactor::PasswordThenOtp {
            expected_password: pw.into(),
        },
        otp,
        false,
    )
    .await;
    let (pk_port, _, _) = start_mock_ssh(
        FirstFactor::PublicKeyThenOtp {
            authorized_openssh: kp.public_key_openssh.clone(),
        },
        otp,
        false,
    )
    .await;

    let tmp = tempdir().unwrap();
    let (sock, daemon_task) = start_daemon_ipc_only(tmp.path()).await;

    let pw_secret_id = init_vault_and_put_password(&sock, "auto-auth-pw", pw).await;
    let pk_meta = rpc_ok(
        &sock,
        12,
        "vault.put_secret",
        json!({
            "name": "auto-auth-key",
            "payload": {
                "kind": "ssh_private_key",
                "private_key_pem": kp.private_key_pem,
                "public_key": kp.public_key_openssh,
            },
        }),
    )
    .await;
    let pk_secret_id = Uuid::parse_str(pk_meta["id"].as_str().unwrap()).unwrap();

    add_host(
        &sock,
        20,
        "auto-auth-pw-2fa",
        pw_port,
        AuthRef::VaultSecret {
            secret_id: pw_secret_id,
        },
        TransportMode::Exec,
    )
    .await;
    add_host(
        &sock,
        21,
        "auto-auth-pk-2fa",
        pk_port,
        AuthRef::VaultSecret {
            secret_id: pk_secret_id,
        },
        TransportMode::Exec,
    )
    .await;

    // 1. `host.auto_auth` with Vault password + 2FA OTP.
    let sock_pw = sock.clone();
    let pw_task = tokio::spawn(async move {
        rpc_ok(
            &sock_pw,
            30,
            "host.auto_auth",
            json!({ "host": "auto-auth-pw-2fa", "trust_new_fingerprint": true }),
        )
        .await
    });
    let ch_pw = wait_for_kbi_challenge(&sock, "auto-auth-pw-2fa").await;
    assert_eq!(ch_pw.prompts.len(), 1);
    assert_eq!(ch_pw.prompts[0].prompt, "Verification code (OTP): ");
    assert!(!serde_json::to_string(&ch_pw).unwrap().contains(pw));
    respond_kbi_otp(&sock, 31, ch_pw.challenge_id, otp).await;

    let res_pw: AutoAuthResult = serde_json::from_value(pw_task.await.unwrap()).unwrap();
    assert!(res_pw.authenticated, "auto_auth pw+2fa failed: {:?}", res_pw.error);
    assert!(list_kbi_challenges(&sock).await.is_empty());

    // 2. `host.auto_auth` with Vault SSH key + `partial_success` 2FA OTP.
    let sock_pk = sock.clone();
    let pk_task = tokio::spawn(async move {
        rpc_ok(
            &sock_pk,
            40,
            "host.auto_auth",
            json!({ "host": "auto-auth-pk-2fa", "trust_new_fingerprint": true }),
        )
        .await
    });
    let ch_pk = wait_for_kbi_challenge(&sock, "auto-auth-pk-2fa").await;
    assert_eq!(ch_pk.prompts.len(), 1);
    assert_eq!(ch_pk.prompts[0].prompt, "Enter 2FA token: ");
    respond_kbi_otp(&sock, 41, ch_pk.challenge_id, otp).await;

    let res_pk: AutoAuthResult = serde_json::from_value(pk_task.await.unwrap()).unwrap();
    assert!(res_pk.authenticated, "auto_auth pk+2fa failed: {:?}", res_pk.error);
    assert!(list_kbi_challenges(&sock).await.is_empty());

    let _ = rpc(&sock, 999, "daemon.stop", json!({})).await;
    let _ = daemon_task.await;
}

#[tokio::test]
async fn connect_with_password_2fa_via_daemon_ipc() {
    let pw = "interactive-pw-secret-02";
    let otp = "271828";
    let (port, _, _) = start_mock_ssh(
        FirstFactor::PasswordThenOtp {
            expected_password: pw.into(),
        },
        otp,
        false,
    )
    .await;

    let tmp = tempdir().unwrap();
    let (sock, daemon_task) = start_daemon_ipc_only(tmp.path()).await;

    rpc_ok(
        &sock,
        10,
        "vault.init",
        json!({ "passphrase": "test-vault-passphrase-123" }),
    )
    .await;
    add_host(
        &sock,
        20,
        "connect-pw-2fa",
        port,
        AuthRef::AgentOrDefault,
        TransportMode::Exec,
    )
    .await;

    let sock_req = sock.clone();
    let task = tokio::spawn(async move {
        rpc_ok(
            &sock_req,
            30,
            "host.connect_with_password",
            json!({
                "host": "connect-pw-2fa",
                "password": pw,
                "save_mode": "save_password",
                "trust_new_fingerprint": true,
            }),
        )
        .await
    });

    let ch = wait_for_kbi_challenge(&sock, "connect-pw-2fa").await;
    assert_eq!(ch.prompts.len(), 1);
    assert_eq!(ch.prompts[0].prompt, "Verification code (OTP): ");
    assert!(!serde_json::to_string(&ch).unwrap().contains(pw));
    respond_kbi_otp(&sock, 31, ch.challenge_id, otp).await;

    let res: ConnectWithPasswordResult = serde_json::from_value(task.await.unwrap()).unwrap();
    assert!(res.verified);
    assert_eq!(res.save_mode, PasswordSaveMode::SavePassword);
    assert!(list_kbi_challenges(&sock).await.is_empty());

    let _ = rpc(&sock, 999, "daemon.stop", json!({})).await;
    let _ = daemon_task.await;
}

#[tokio::test]
async fn ai_exec_2fa_exec_and_bastion_shell_via_daemon_ipc() {
    let pw = "vault-pw-exec-and-bastion-03";
    let otp = "867530";
    let (exec_port, _, _) = start_mock_ssh(
        FirstFactor::PasswordThenOtp {
            expected_password: pw.into(),
        },
        otp,
        false,
    )
    .await;
    let (bastion_port, shell_opens, exec_rejections) = start_mock_ssh(
        FirstFactor::PasswordThenOtp {
            expected_password: pw.into(),
        },
        otp,
        true,
    )
    .await;

    let tmp = tempdir().unwrap();
    let (sock, daemon_task) = start_daemon_ipc_only(tmp.path()).await;

    let secret_id = init_vault_and_put_password(&sock, "shared-2fa-pw", pw).await;
    add_host(
        &sock,
        20,
        "exec-2fa",
        exec_port,
        AuthRef::VaultSecret { secret_id },
        TransportMode::Exec,
    )
    .await;
    add_host(
        &sock,
        21,
        "bastion-2fa",
        bastion_port,
        AuthRef::VaultSecret { secret_id },
        TransportMode::BastionShell {
            steps: vec![BastionStep {
                expect: "Select target:".into(),
                send: "1".into(),
                send_newline: true,
                timeout_ms: 5_000,
            }],
            ready_prompt: Some("ops@prod-api:~$ ".into()),
        },
    )
    .await;

    // 1. Cold-pool `ai.exec` hitting 2FA Exec host goes through `ssh_pool.get_or_connect` -> KBI broker.
    let sock_exec = sock.clone();
    let exec_task = tokio::spawn(async move {
        rpc_ok(
            &sock_exec,
            30,
            "ai.exec",
            json!({ "host": "exec-2fa", "command": "echo exec-2fa-ok" }),
        )
        .await
    });
    let ch_exec = wait_for_kbi_challenge(&sock, "exec-2fa").await;
    assert_eq!(ch_exec.prompts.len(), 1);
    assert_eq!(ch_exec.prompts[0].prompt, "Verification code (OTP): ");
    assert!(!serde_json::to_string(&ch_exec).unwrap().contains(pw));
    respond_kbi_otp(&sock, 31, ch_exec.challenge_id, otp).await;

    let out_exec: AiExecResponse = serde_json::from_value(exec_task.await.unwrap()).unwrap();
    assert_eq!(out_exec.status, AiExecStatus::Ok, "{:?}", out_exec.summary);
    assert_eq!(out_exec.exit_code, Some(0));
    assert!(
        out_exec
            .lines
            .iter()
            .any(|l| l.contains("EXEC_OK:") && l.contains("echo exec-2fa-ok")),
        "unexpected out_exec.lines: {:?}",
        out_exec.lines
    );
    assert!(list_kbi_challenges(&sock).await.is_empty());

    // Follow-up `ai.exec` reuses the pooled SSH session without prompting for OTP again.
    let out_exec_reuse: AiExecResponse = serde_json::from_value(
        rpc_ok(
            &sock,
            32,
            "ai.exec",
            json!({ "host": "exec-2fa", "command": "echo exec-2fa-reuse" }),
        )
        .await,
    )
    .unwrap();
    assert_eq!(out_exec_reuse.status, AiExecStatus::Ok);
    assert!(
        out_exec_reuse
            .lines
            .iter()
            .any(|l| l.contains("EXEC_OK:") && l.contains("echo exec-2fa-reuse")),
        "unexpected out_exec_reuse.lines: {:?}",
        out_exec_reuse.lines
    );
    assert!(list_kbi_challenges(&sock).await.is_empty());

    // 2. Cold-pool `ai.exec` hitting 2FA + BastionShell host goes through `ssh_pool.exec_on_bastion` -> KBI broker.
    let sock_bastion = sock.clone();
    let bastion_task = tokio::spawn(async move {
        rpc_ok(
            &sock_bastion,
            40,
            "ai.exec",
            json!({ "host": "bastion-2fa", "command": "echo bastion-2fa-ok" }),
        )
        .await
    });
    let ch_bastion = wait_for_kbi_challenge(&sock, "bastion-2fa").await;
    assert_eq!(ch_bastion.prompts.len(), 1);
    assert_eq!(ch_bastion.prompts[0].prompt, "Verification code (OTP): ");
    assert!(!serde_json::to_string(&ch_bastion).unwrap().contains(pw));
    respond_kbi_otp(&sock, 41, ch_bastion.challenge_id, otp).await;

    let out_bastion: AiExecResponse = serde_json::from_value(bastion_task.await.unwrap()).unwrap();
    assert_eq!(
        out_bastion.status,
        AiExecStatus::Ok,
        "{:?}",
        out_bastion.summary
    );
    assert_eq!(out_bastion.exit_code, Some(0));
    assert_eq!(out_bastion.lines, vec!["bastion-2fa-ok"]);
    assert!(list_kbi_challenges(&sock).await.is_empty());

    // Follow-up `ai.exec` reuses the isolated BastionShell with zero extra OTP or raw exec attempts.
    let out_bastion_reuse: AiExecResponse = serde_json::from_value(
        rpc_ok(
            &sock,
            42,
            "ai.exec",
            json!({ "host": "bastion-2fa", "command": "echo bastion-2fa-reuse" }),
        )
        .await,
    )
    .unwrap();
    assert_eq!(out_bastion_reuse.status, AiExecStatus::Ok);
    assert_eq!(out_bastion_reuse.exit_code, Some(0));
    assert_eq!(out_bastion_reuse.lines, vec!["bastion-2fa-reuse"]);
    assert_eq!(shell_opens.load(Ordering::Relaxed), 1);
    assert_eq!(exec_rejections.load(Ordering::Relaxed), 0);
    assert!(list_kbi_challenges(&sock).await.is_empty());

    let _ = rpc(&sock, 999, "daemon.stop", json!({})).await;
    let _ = daemon_task.await;
}
