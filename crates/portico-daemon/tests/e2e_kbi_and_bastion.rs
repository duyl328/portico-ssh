#![cfg(unix)]

use std::borrow::Cow;
use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::{Duration, Instant};

use chrono::Utc;
use portico_core::AppPaths;
use portico_core::ssh::{
    AuthCandidatePlan, AuthCascadeOptions, CascadeOutcome, KbiChallengeBroker, MAX_BASTION_STEPS,
    ResolvedAuth, connect_ssh_with_cascade_in_pool_with_kbi, connect_ssh_with_kbi,
    generate_ed25519_key,
};
use portico_daemon::DaemonServer;
use portico_daemon::DaemonState;
use portico_protocol::{
    AiExecResponse, AiExecStatus, AuthRef, BastionStep, CreateHostInput, Endpoint, Host,
    HostProfile, HostSecurityPolicy, HostTier, IpcRequest, IpcResponse, KbiChallenge, ProbePolicy,
    TransportMode,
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
enum MockKbiMode {
    /// Rejects `password` method and runs KBI: step 1 `"Password: "`, step 2 `"Verification code (OTP): "`.
    PasswordThenOtp { allow_otp_retry: bool },
    /// Single KBI InfoRequest with `["Password: ", "Google Authenticator OTP: "]`.
    CombinedPasswordAndOtp,
    /// RFC 4256 informational 0-prompt banner followed by `"Password: "` and `"OTP code: "`.
    BannerThenPasswordThenOtp,
    /// Password-only KBI server (must complete silently with zero `KbiChallenge` published).
    PasswordOnly,
    /// Accepts an Ed25519 public key with `partial_success: true`, then requires KBI OTP.
    PublicKeyThenOtp { authorized_openssh: String },
}

#[derive(Clone)]
struct MockTwoFactorSshServer {
    mode: MockKbiMode,
    expected_password: String,
    expected_otp: String,
}

impl server::Server for MockTwoFactorSshServer {
    type Handler = MockTwoFactorSession;

    fn new_client(&mut self, _peer_addr: Option<SocketAddr>) -> Self::Handler {
        MockTwoFactorSession {
            server: self.clone(),
            stage: SessionStage::Initial,
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum SessionStage {
    Initial,
    AwaitingPassword,
    AwaitingCombined,
    AwaitingOtp { attempts: u8 },
}

struct MockTwoFactorSession {
    server: MockTwoFactorSshServer,
    stage: SessionStage,
}

impl MockTwoFactorSession {
    fn reject_kbi_only() -> Auth {
        Auth::Reject {
            proceed_with_methods: Some(MethodSet::from(&[MethodKind::KeyboardInteractive][..])),
            partial_success: false,
        }
    }

    fn key_matches(&self, offered: &str) -> bool {
        let MockKbiMode::PublicKeyThenOtp {
            ref authorized_openssh,
        } = self.server.mode
        else {
            return false;
        };
        let offered_core: Vec<&str> = offered.split_whitespace().take(2).collect();
        let auth_core: Vec<&str> = authorized_openssh.split_whitespace().take(2).collect();
        !offered_core.is_empty() && offered_core == auth_core
    }
}

impl server::Handler for MockTwoFactorSession {
    type Error = russh::Error;

    async fn auth_none(&mut self, _user: &str) -> Result<Auth, Self::Error> {
        match self.server.mode {
            MockKbiMode::PublicKeyThenOtp { .. } => Ok(Auth::Reject {
                proceed_with_methods: Some(MethodSet::from(&[MethodKind::PublicKey][..])),
                partial_success: false,
            }),
            _ => Ok(Auth::Reject {
                proceed_with_methods: Some(MethodSet::from(
                    &[MethodKind::Password, MethodKind::KeyboardInteractive][..],
                )),
                partial_success: false,
            }),
        }
    }

    async fn auth_password(&mut self, _user: &str, _password: &str) -> Result<Auth, Self::Error> {
        // Force RFC 4256 keyboard-interactive path just like PAM/MFA OpenSSH servers.
        Ok(Self::reject_kbi_only())
    }

    async fn auth_publickey_offered(
        &mut self,
        _user: &str,
        key: PublicKeyOffer<'_>,
    ) -> Result<Auth, Self::Error> {
        let offered = key.public_key.to_openssh().unwrap_or_default();
        if self.key_matches(&offered) {
            Ok(Auth::Accept)
        } else {
            Ok(Auth::reject())
        }
    }

    async fn auth_publickey(
        &mut self,
        _user: &str,
        key: VerifiedPublicKey<'_>,
    ) -> Result<Auth, Self::Error> {
        let offered = key.public_key.to_openssh().unwrap_or_default();
        if self.key_matches(&offered) {
            self.stage = SessionStage::AwaitingOtp { attempts: 0 };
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

        match (self.stage, &self.server.mode) {
            (SessionStage::Initial, MockKbiMode::BannerThenPasswordThenOtp) => {
                self.stage = SessionStage::AwaitingPassword;
                Ok(Auth::Partial {
                    name: Cow::Borrowed("Notice"),
                    instructions: Cow::Borrowed("Authorized access only"),
                    prompts: Cow::Owned(vec![]),
                })
            }
            (
                SessionStage::Initial,
                MockKbiMode::PasswordThenOtp { .. } | MockKbiMode::PasswordOnly,
            ) => {
                self.stage = SessionStage::AwaitingPassword;
                Ok(Auth::Partial {
                    name: Cow::Borrowed("PAM Auth"),
                    instructions: Cow::Borrowed("Enter account password"),
                    prompts: Cow::Owned(vec![(Cow::Borrowed("Password: "), false)]),
                })
            }
            (SessionStage::AwaitingPassword, MockKbiMode::BannerThenPasswordThenOtp)
                if answers.is_empty() =>
            {
                Ok(Auth::Partial {
                    name: Cow::Borrowed("PAM Auth"),
                    instructions: Cow::Borrowed("Enter account password"),
                    prompts: Cow::Owned(vec![(Cow::Borrowed("Password: "), false)]),
                })
            }
            (SessionStage::Initial, MockKbiMode::CombinedPasswordAndOtp) => {
                self.stage = SessionStage::AwaitingCombined;
                Ok(Auth::Partial {
                    name: Cow::Borrowed("Combined MFA"),
                    instructions: Cow::Borrowed("Provide password and TOTP"),
                    prompts: Cow::Owned(vec![
                        (Cow::Borrowed("Password: "), false),
                        (Cow::Borrowed("Google Authenticator OTP: "), false),
                    ]),
                })
            }
            (SessionStage::AwaitingPassword, MockKbiMode::PasswordOnly) => {
                if answers.len() == 1 && answers[0] == self.server.expected_password {
                    Ok(Auth::Accept)
                } else {
                    Ok(Self::reject_kbi_only())
                }
            }
            (
                SessionStage::AwaitingPassword,
                MockKbiMode::PasswordThenOtp { .. } | MockKbiMode::BannerThenPasswordThenOtp,
            ) => {
                if answers.len() == 1 && answers[0] == self.server.expected_password {
                    self.stage = SessionStage::AwaitingOtp { attempts: 0 };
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
            (SessionStage::AwaitingCombined, MockKbiMode::CombinedPasswordAndOtp) => {
                if answers.len() == 2
                    && answers[0] == self.server.expected_password
                    && answers[1] == self.server.expected_otp
                {
                    Ok(Auth::Accept)
                } else {
                    Ok(Self::reject_kbi_only())
                }
            }
            (SessionStage::AwaitingOtp { attempts }, mode) => {
                if answers.is_empty() && matches!(mode, MockKbiMode::PublicKeyThenOtp { .. }) {
                    return Ok(Auth::Partial {
                        name: Cow::Borrowed("2FA"),
                        instructions: Cow::Borrowed("Key accepted; enter 2FA token"),
                        prompts: Cow::Owned(vec![(Cow::Borrowed("Enter 2FA token: "), false)]),
                    });
                }
                if answers.len() == 1 && answers[0] == self.server.expected_otp {
                    return Ok(Auth::Accept);
                }
                let allow_retry = matches!(
                    mode,
                    MockKbiMode::PasswordThenOtp {
                        allow_otp_retry: true
                    }
                );
                if allow_retry && attempts == 0 {
                    self.stage = SessionStage::AwaitingOtp { attempts: 1 };
                    return Ok(Auth::Partial {
                        name: Cow::Borrowed("Two-Factor Authentication"),
                        instructions: Cow::Borrowed("Invalid code, retry once"),
                        prompts: Cow::Owned(vec![(
                            Cow::Borrowed("Verification code (OTP): "),
                            false,
                        )]),
                    });
                }
                Ok(Self::reject_kbi_only())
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

    async fn exec_request(
        &mut self,
        channel: ChannelId,
        data: &[u8],
        session: &mut Session,
    ) -> Result<(), Self::Error> {
        let cmd = String::from_utf8_lossy(data);
        session.channel_success(channel)?;
        let out = format!("EXEC_OK:{cmd}\n");
        session.data(channel, out.into_bytes())?;
        session.exit_status_request(channel, 0)?;
        session.eof(channel)?;
        session.close(channel)?;
        Ok(())
    }
}

async fn start_mock_2fa_ssh(mode: MockKbiMode, password: &str, otp: &str) -> u16 {
    let host_key = generate_ed25519_key("mock-2fa-server").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    cfg.auth_rejection_time = Duration::from_millis(10);
    cfg.auth_rejection_time_initial = Some(Duration::from_millis(10));
    cfg.max_auth_attempts = 10;
    let cfg = Arc::new(cfg);

    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let mut srv = MockTwoFactorSshServer {
        mode,
        expected_password: password.to_string(),
        expected_otp: otp.to_string(),
    };
    tokio::spawn(async move {
        let _ = srv.run_on_socket(cfg, &listener).await;
    });
    port
}

async fn start_daemon_with_state(tmp: &Path) -> (PathBuf, Arc<DaemonState>, tokio::task::JoinHandle<()>) {
    let sock = tmp.join("porticod.sock");
    let paths =
        AppPaths::from_data_dir(tmp).with_ipc_override(sock.to_string_lossy().to_string());
    let server = DaemonServer::new(paths).unwrap();
    let state = server.state();
    let handle = tokio::spawn(async move {
        let _ = server.run().await;
    });
    for _ in 0..40 {
        if sock.exists() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    (sock, state, handle)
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

async fn wait_for_challenge(sock: &Path, method: &str) -> KbiChallenge {
    for _ in 0..80 {
        let resp = rpc(sock, 100, method, json!({})).await;
        assert!(resp.error.is_none(), "{method} failed: {:?}", resp.error);
        let list: Vec<KbiChallenge> = serde_json::from_value(resp.result.unwrap()).unwrap();
        if let Some(first) = list.into_iter().next() {
            return first;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    panic!("timed out waiting for KbiChallenge via {method}");
}

async fn exec_echo(handle: &russh::client::Handle<portico_core::ssh::PorticoClientHandler>, cmd: &str) -> String {
    let mut ch = handle.channel_open_session().await.unwrap();
    ch.exec(true, cmd).await.unwrap();
    let mut out = Vec::new();
    while let Some(msg) = ch.wait().await {
        match msg {
            russh::ChannelMsg::Data { data } => out.extend_from_slice(&data),
            russh::ChannelMsg::Close => break,
            _ => {}
        }
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn make_test_host(port: u16) -> Host {
    let now = Utc::now();
    Host {
        id: Uuid::new_v4(),
        name: "bastion-2fa".into(),
        alias: None,
        group: None,
        tags: vec![],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("lo", "127.0.0.1", port, 0)],
        username: "ops".into(),
        auth: AuthRef::VaultSecret {
            secret_id: Uuid::new_v4(),
        },
        proxy_jump: None,
        fingerprint: None,
        probe_policy: ProbePolicy::default(),
        tier: HostTier::Prod,
        transport_mode: TransportMode::Exec,
        security_policy: HostSecurityPolicy::default(),
        created_at: now,
        updated_at: now,
    }
}

#[tokio::test]
async fn multistep_2fa_kbi_auto_fills_password_and_completes_via_ipc() {
    let secret_pw = "vault-super-secret-pw-991";
    let otp = "482910";
    let port = start_mock_2fa_ssh(
        MockKbiMode::PasswordThenOtp {
            allow_otp_retry: true,
        },
        secret_pw,
        otp,
    )
    .await;

    let tmp = tempdir().unwrap();
    let (sock, state, daemon_task) = start_daemon_with_state(tmp.path()).await;
    let broker = Arc::clone(&state.kbi_broker);

    let auth_task = tokio::spawn(async move {
        connect_ssh_with_kbi(
            "bastion-2fa",
            "127.0.0.1",
            port,
            "ops",
            &ResolvedAuth::Password(secret_pw.into()),
            None,
            true,
            Duration::from_secs(5),
            20,
            3,
            300,
            Some(broker.as_ref()),
            Some(Duration::from_secs(10)),
        )
        .await
    });

    // Step 1 password prompt must have been auto-filled; first visible challenge is OTP.
    let ch1 = wait_for_challenge(&sock, "kbi.list").await;
    assert_eq!(ch1.host_name, "bastion-2fa");
    assert_eq!(ch1.username, "ops");
    assert_eq!(ch1.name, "Two-Factor Authentication");
    assert_eq!(ch1.prompts.len(), 1);
    assert_eq!(ch1.prompts[0].prompt, "Verification code (OTP): ");
    assert!(!ch1.prompts[0].echo);
    assert!(!serde_json::to_string(&ch1).unwrap().contains(secret_pw));

    // Legacy CLI alias `auth.kbi_list` exposes the exact same pending challenge.
    let alias_resp = rpc(&sock, 101, "auth.kbi_list", json!({})).await;
    let alias_list: Vec<KbiChallenge> = serde_json::from_value(alias_resp.result.unwrap()).unwrap();
    assert_eq!(alias_list.len(), 1);
    assert_eq!(alias_list[0].challenge_id, ch1.challenge_id);

    // Wrong response length returns invalid_input and keeps challenge active.
    let bad_len = rpc(
        &sock,
        102,
        "kbi.respond",
        json!({ "challenge_id": ch1.challenge_id, "responses": [] }),
    )
    .await;
    assert_eq!(bad_len.error.as_ref().unwrap().code, "invalid_input");

    // Submit a wrong OTP first; mock server requests a retry with a new challenge.
    let wrong_otp = rpc(
        &sock,
        103,
        "kbi.respond",
        json!({ "challenge_id": ch1.challenge_id, "responses": ["000000"] }),
    )
    .await;
    assert!(wrong_otp.error.is_none(), "{:?}", wrong_otp.error);

    let ch2 = wait_for_challenge(&sock, "kbi.list").await;
    assert_ne!(ch2.challenge_id, ch1.challenge_id);
    assert!(ch2.instructions.contains("Invalid code"));

    let ok_otp = rpc(
        &sock,
        104,
        "kbi.respond",
        json!({ "challenge_id": ch2.challenge_id, "responses": [otp] }),
    )
    .await;
    assert!(ok_otp.error.is_none(), "{:?}", ok_otp.error);
    assert_eq!(ok_otp.result.unwrap()["accepted"], json!(true));

    let (handle, _fp) = auth_task.await.unwrap().expect("2FA SSH auth should succeed");
    assert_eq!(exec_echo(&handle, "whoami").await, "EXEC_OK:whoami\n");

    let after: Vec<KbiChallenge> =
        serde_json::from_value(rpc(&sock, 105, "kbi.list", json!({})).await.result.unwrap())
            .unwrap();
    assert!(after.is_empty());

    let _ = rpc(&sock, 999, "daemon.stop", json!({})).await;
    let _ = daemon_task.await;
}
#[tokio::test]
async fn combined_prompt_banner_and_password_only_kbi_behave_accurately() {
    let pw = "combined-secret-pw";
    let otp = "739204";
    let combined_port =
        start_mock_2fa_ssh(MockKbiMode::CombinedPasswordAndOtp, pw, otp).await;
    let banner_port =
        start_mock_2fa_ssh(MockKbiMode::BannerThenPasswordThenOtp, pw, otp).await;
    let pw_only_port = start_mock_2fa_ssh(MockKbiMode::PasswordOnly, pw, otp).await;

    let tmp = tempdir().unwrap();
    let (sock, state, daemon_task) = start_daemon_with_state(tmp.path()).await;

    // 1. Password-only KBI completes silently with zero pending challenges.
    let broker_pw = Arc::clone(&state.kbi_broker);
    let (h_pw, _) = connect_ssh_with_kbi(
        "pw-only",
        "127.0.0.1",
        pw_only_port,
        "ops",
        &ResolvedAuth::Password(pw.into()),
        None,
        true,
        Duration::from_secs(5),
        20,
        3,
        300,
        Some(broker_pw.as_ref()),
        Some(Duration::from_secs(5)),
    )
    .await
    .unwrap();
    assert_eq!(exec_echo(&h_pw, "ok").await, "EXEC_OK:ok\n");
    assert!(state.kbi_broker.list().is_empty());

    // 2. Single InfoRequest with [Password, OTP] only publishes OTP prompt and preserves order.
    let broker_comb = Arc::clone(&state.kbi_broker);
    let comb_task = tokio::spawn(async move {
        connect_ssh_with_kbi(
            "combined-2fa",
            "127.0.0.1",
            combined_port,
            "ops",
            &ResolvedAuth::Password(pw.into()),
            None,
            true,
            Duration::from_secs(5),
            20,
            3,
            300,
            Some(broker_comb.as_ref()),
            Some(Duration::from_secs(10)),
        )
        .await
    });
    let ch = wait_for_challenge(&sock, "kbi.list").await;
    assert_eq!(ch.prompts.len(), 1);
    assert_eq!(ch.prompts[0].prompt, "Google Authenticator OTP: ");
    let reply = rpc(
        &sock,
        201,
        "auth.kbi_reply",
        json!({ "challenge_id": ch.challenge_id, "responses": [otp], "cancelled": false }),
    )
    .await;
    assert!(reply.error.is_none());
    let (h_comb, _) = comb_task.await.unwrap().unwrap();
    assert_eq!(exec_echo(&h_comb, "comb").await, "EXEC_OK:comb\n");

    // 3. RFC 4256 0-prompt banner followed by Password + OTP succeeds smoothly.
    let broker_ban = Arc::clone(&state.kbi_broker);
    let ban_task = tokio::spawn(async move {
        connect_ssh_with_kbi(
            "banner-2fa",
            "127.0.0.1",
            banner_port,
            "ops",
            &ResolvedAuth::Password(pw.into()),
            None,
            true,
            Duration::from_secs(5),
            20,
            3,
            300,
            Some(broker_ban.as_ref()),
            Some(Duration::from_secs(10)),
        )
        .await
    });
    let ch_ban = wait_for_challenge(&sock, "kbi.list").await;
    assert_eq!(ch_ban.host_name, "banner-2fa");
    let reply_ban = rpc(
        &sock,
        202,
        "kbi.respond",
        json!({ "challenge_id": ch_ban.challenge_id, "responses": [otp] }),
    )
    .await;
    assert!(reply_ban.error.is_none());
    let (h_ban, _) = ban_task.await.unwrap().unwrap();
    assert_eq!(exec_echo(&h_ban, "ban").await, "EXEC_OK:ban\n");

    let _ = rpc(&sock, 999, "daemon.stop", json!({})).await;
    let _ = daemon_task.await;
}
#[tokio::test]
async fn cancel_and_timeout_clean_up_pending_kbi_challenges_and_pubkey_2fa_works() {
    let pw = "pw-cancel-test";
    let otp = "551122";
    let kp = generate_ed25519_key("ops-2fa").unwrap();

    let port_cancel = start_mock_2fa_ssh(
        MockKbiMode::PasswordThenOtp {
            allow_otp_retry: false,
        },
        pw,
        otp,
    )
    .await;
    let port_pk = start_mock_2fa_ssh(
        MockKbiMode::PublicKeyThenOtp {
            authorized_openssh: kp.public_key_openssh.clone(),
        },
        pw,
        otp,
    )
    .await;

    let tmp = tempdir().unwrap();
    let (sock, state, daemon_task) = start_daemon_with_state(tmp.path()).await;

    // 1. `kbi.cancel` aborts the waiting SSH handshake and removes challenge from `kbi.list`.
    let broker_cancel = Arc::clone(&state.kbi_broker);
    let cancel_task = tokio::spawn(async move {
        connect_ssh_with_kbi(
            "cancel-2fa",
            "127.0.0.1",
            port_cancel,
            "ops",
            &ResolvedAuth::Password(pw.into()),
            None,
            true,
            Duration::from_secs(5),
            20,
            3,
            300,
            Some(broker_cancel.as_ref()),
            Some(Duration::from_secs(10)),
        )
        .await
    });
    let ch = wait_for_challenge(&sock, "kbi.list").await;
    let cancel_resp = rpc(
        &sock,
        301,
        "kbi.cancel",
        json!({ "challenge_id": ch.challenge_id }),
    )
    .await;
    assert!(cancel_resp.error.is_none());
    let err = cancel_task.await.unwrap().err().expect("cancel must fail auth");
    assert!(err.to_string().contains("cancelled"));
    assert!(state.kbi_broker.list().is_empty());

    // 2. Short challenge timeout automatically expires and prunes the pending entry.
    let broker_timeout = KbiChallengeBroker::with_default_timeout(Duration::from_millis(120));
    let timeout_err = connect_ssh_with_kbi(
        "timeout-2fa",
        "127.0.0.1",
        port_cancel,
        "ops",
        &ResolvedAuth::Password(pw.into()),
        None,
        true,
        Duration::from_secs(5),
        20,
        3,
        300,
        Some(&broker_timeout),
        Some(Duration::from_millis(120)),
    )
    .await
    .err()
    .expect("timeout must fail auth");
    assert!(timeout_err.to_string().contains("timed out"));
    assert!(broker_timeout.list().is_empty());

    // 3. `publickey,keyboard-interactive` (`partial_success: true`) through auth cascade.
    let host = make_test_host(port_pk);
    let plan = AuthCandidatePlan {
        host_is_auto: false,
        vault_locked: false,
        explicit_auth: Some(Ok(ResolvedAuth::PrivateKey(kp.private_key))),
        explicit_label: Some("ops-2fa-key".into()),
        vault_keys: Vec::new(),
        local_keys: Vec::new(),
        system_agent_socket: None,
        one_password_agent_socket: None,
    };
    let broker_pk = Arc::clone(&state.kbi_broker);
    let pool = Arc::clone(&state.ssh_pool);
    let cascade_task = tokio::spawn(async move {
        connect_ssh_with_cascade_in_pool_with_kbi(
            Some(&pool),
            &host,
            "127.0.0.1",
            port_pk,
            &plan,
            AuthCascadeOptions {
                allow_interactive_agent: false,
                probe_one_password_silently: false,
                max_handshakes: 2,
                timeout: Duration::from_secs(5),
                trust_new_fingerprint: true,
            },
            20,
            3,
            300,
            Some(broker_pk.as_ref()),
            Some(Duration::from_secs(10)),
        )
        .await
    });
    let ch_pk = wait_for_challenge(&sock, "kbi.list").await;
    assert_eq!(ch_pk.prompts[0].prompt, "Enter 2FA token: ");
    let reply_pk = rpc(
        &sock,
        302,
        "kbi.respond",
        json!({ "challenge_id": ch_pk.challenge_id, "responses": [otp] }),
    )
    .await;
    assert!(reply_pk.error.is_none());

    match cascade_task.await.unwrap() {
        CascadeOutcome::Authenticated(authed) => {
            assert_eq!(exec_echo(&authed.handle, "pk2fa").await, "EXEC_OK:pk2fa\n");
        }
        CascadeOutcome::Failed(f) => panic!("expected pk+2fa success, got: {}", f.error),
    }

    let _ = rpc(&sock, 999, "daemon.stop", json!({})).await;
    let _ = daemon_task.await;
}

// =============================================================================
// BastionShell E2E Mock Server & Tests
// =============================================================================

#[derive(Clone)]
struct MockBastionSshServer {
    authorized_openssh: String,
    stalling_menu: bool,
    shell_opens: Arc<AtomicUsize>,
    exec_rejections: Arc<AtomicUsize>,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum BastionMenuStage {
    Step1Target,
    Step2Confirm,
    TargetShell,
}

struct MockBastionSession {
    server: MockBastionSshServer,
    stage: BastionMenuStage,
    line_buf: Vec<u8>,
}

impl server::Server for MockBastionSshServer {
    type Handler = MockBastionSession;
    fn new_client(&mut self, _peer_addr: Option<SocketAddr>) -> Self::Handler {
        MockBastionSession {
            server: self.clone(),
            stage: BastionMenuStage::Step1Target,
            line_buf: Vec::new(),
        }
    }
}

impl MockBastionSession {
    fn key_matches(&self, offered: &str) -> bool {
        let a: Vec<&str> = offered.split_whitespace().take(2).collect();
        let b: Vec<&str> = self.server.authorized_openssh.split_whitespace().take(2).collect();
        !a.is_empty() && a == b
    }
}

impl server::Handler for MockBastionSession {
    type Error = russh::Error;

    async fn auth_publickey_offered(&mut self, _: &str, key: PublicKeyOffer<'_>) -> Result<Auth, Self::Error> {
        let offered = key.public_key.to_openssh().unwrap_or_default();
        Ok(if self.key_matches(&offered) { Auth::Accept } else { Auth::reject() })
    }

    async fn auth_publickey(&mut self, _: &str, key: VerifiedPublicKey<'_>) -> Result<Auth, Self::Error> {
        let offered = key.public_key.to_openssh().unwrap_or_default();
        Ok(if self.key_matches(&offered) { Auth::Accept } else { Auth::reject() })
    }

    async fn channel_open_session(
        &mut self,
        _: Channel<Msg>,
        reply: ChannelOpenHandle,
        _: &mut Session,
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

    async fn shell_request(&mut self, channel: ChannelId, session: &mut Session) -> Result<(), Self::Error> {
        self.server.shell_opens.fetch_add(1, Ordering::Relaxed);
        session.channel_success(channel)?;
        let banner = if self.server.stalling_menu {
            "\x1b[33mBastion booting, please wait...\x1b[0m\r\n"
        } else {
            "\x1b[36m=== Corp Jump Bastion ===\x1b[0m\r\n1) staging-web\r\n2) prod-api-01\r\nSelect target: "
        };
        session.data(channel, banner.as_bytes().to_vec())?;
        Ok(())
    }

    async fn exec_request(&mut self, channel: ChannelId, _: &[u8], session: &mut Session) -> Result<(), Self::Error> {
        self.server.exec_rejections.fetch_add(1, Ordering::Relaxed);
        session.channel_failure(channel)?;
        session.close(channel)?;
        Ok(())
    }

    async fn data(&mut self, channel: ChannelId, data: &[u8], session: &mut Session) -> Result<(), Self::Error> {
        for &b in data {
            if b == b'\n' || b == b'\r' {
                let line = String::from_utf8_lossy(&self.line_buf).to_string();
                self.line_buf.clear();
                session.data(channel, format!("{line}\r\n").into_bytes())?;
                match self.stage {
                    BastionMenuStage::Step1Target => {
                        if line.trim() == "2" {
                            self.stage = BastionMenuStage::Step2Confirm;
                            session.data(channel, b"Connecting to prod-api-01...\r\nConfirm environment (prod/staging): ".to_vec())?;
                        } else {
                            session.data(channel, b"Invalid selection\r\nSelect target: ".to_vec())?;
                        }
                    }
                    BastionMenuStage::Step2Confirm => {
                        if line.trim() == "prod" {
                            self.stage = BastionMenuStage::TargetShell;
                            session.data(channel, b"\x1b[32mWelcome to prod-api-01!\x1b[0m\r\n\x1b[32mops@prod-api-01:~$\x1b[0m ".to_vec())?;
                        } else {
                            session.data(channel, b"Confirm environment (prod/staging): ".to_vec())?;
                        }
                    }
                    BastionMenuStage::TargetShell => {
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
                        session.data(channel, b"\x1b[32mops@prod-api-01:~$\x1b[0m ".to_vec())?;
                    }
                }
            } else {
                self.line_buf.push(b);
            }
        }
        Ok(())
    }
}

async fn start_mock_bastion_ssh(
    authorized_openssh: String,
    stalling_menu: bool,
) -> (u16, Arc<AtomicUsize>, Arc<AtomicUsize>) {
    let host_key = generate_ed25519_key("mock-bastion-server").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    cfg.auth_rejection_time = Duration::from_millis(10);
    cfg.auth_rejection_time_initial = Some(Duration::from_millis(10));
    let cfg = Arc::new(cfg);

    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let shell_opens = Arc::new(AtomicUsize::new(0));
    let exec_rejections = Arc::new(AtomicUsize::new(0));
    let mut srv = MockBastionSshServer {
        authorized_openssh,
        stalling_menu,
        shell_opens: Arc::clone(&shell_opens),
        exec_rejections: Arc::clone(&exec_rejections),
    };
    tokio::spawn(async move { let _ = srv.run_on_socket(cfg, &listener).await; });
    (port, shell_opens, exec_rejections)
}

fn bastion_step(expect: &str, send: &str, timeout_ms: u64) -> BastionStep {
    BastionStep {
        expect: expect.into(),
        send: send.into(),
        send_newline: true,
        timeout_ms,
    }
}

fn bastion_host_input(
    name: &str,
    port: u16,
    key_path: String,
    tier: HostTier,
    steps: Vec<BastionStep>,
    ready_prompt: Option<String>,
) -> CreateHostInput {
    CreateHostInput {
        name: name.into(),
        alias: None,
        group: Some("bastion".into()),
        tags: vec!["bastion".into()],
        profile: HostProfile::default(),
        endpoints: vec![Endpoint::new("lo", "127.0.0.1", port, 0)],
        username: "ops".into(),
        auth: AuthRef::ExternalKeyFile { path: key_path },
        proxy_jump: None,
        probe_policy: ProbePolicy::default(),
        tier,
        transport_mode: TransportMode::BastionShell { steps, ready_prompt },
        security_policy: HostSecurityPolicy::default(),
    }
}

async fn ai_exec_call(sock: &Path, id: u64, host: &str, command: &str) -> AiExecResponse {
    let resp = rpc(sock, id, "ai.exec", json!({ "host": host, "command": command })).await;
    assert!(resp.error.is_none(), "ai.exec RPC error: {:?}", resp.error);
    serde_json::from_value(resp.result.unwrap()).unwrap()
}

#[tokio::test]
async fn bastion_shell_menu_navigation_sentinel_exec_compactor_and_policy_e2e() {
    let tmp = tempdir().unwrap();
    let kp = generate_ed25519_key("bastion-client").unwrap();
    let key_path = tmp.path().join("bastion_id_ed25519");
    std::fs::write(&key_path, &kp.private_key_pem).unwrap();

    let (bastion_port, shell_opens, exec_rejections) =
        start_mock_bastion_ssh(kp.public_key_openssh.clone(), false).await;
    let (sock, _state, daemon_task) = start_daemon_with_state(tmp.path()).await;

    let add_in = bastion_host_input(
        "prod-bastion",
        bastion_port,
        key_path.to_string_lossy().to_string(),
        HostTier::Prod,
        vec![
            bastion_step("Select target:", "2", 5_000),
            bastion_step("Confirm environment (prod/staging):", "prod", 5_000),
        ],
        Some("ops@prod-api-01:~$ ".into()),
    );
    assert!(rpc(&sock, 401, "host.add", serde_json::to_value(&add_in).unwrap()).await.error.is_none());

    // 1. Read-only command over BastionShell: pure stdout, exit=0, zero menu/prompt/sentinel noise.
    let out1 = ai_exec_call(&sock, 402, "prod-bastion", "echo bastion-hello-world").await;
    assert_eq!(out1.status, AiExecStatus::Ok);
    assert_eq!(out1.exit_code, Some(0));
    assert_eq!(out1.lines, vec!["bastion-hello-world"]);

    // 2. Output without trailing newline (`printf`) is extracted accurately.
    let out2 = ai_exec_call(&sock, 403, "prod-bastion", "printf 'no-newline-body'").await;
    assert_eq!(out2.status, AiExecStatus::Ok);
    assert_eq!(out2.exit_code, Some(0));
    assert_eq!(out2.lines, vec!["no-newline-body"]);

    // 3. Non-zero exit code (L1 `false` -> exit 1) is parsed faithfully without killing the shell.
    let out3 = ai_exec_call(&sock, 404, "prod-bastion", "echo failing-step; false").await;
    assert_eq!(out3.status, AiExecStatus::Ok);
    assert_eq!(out3.exit_code, Some(1));
    assert!(out3.lines.iter().any(|l| l.contains("failing-step")));

    // 4. Repetitive output flows seamlessly through Drain-lite OutputCompactor + OutputBufferStore.
    let out4 = ai_exec_call(
        &sock,
        405,
        "prod-bastion",
        "awk 'BEGIN { for (i = 1; i <= 80; i++) printf \"worker-%d processed req=%d latency=%dms\\n\", i, i, i }'",
    )
    .await;
    assert_eq!(out4.status, AiExecStatus::Ok);
    assert_eq!(out4.exit_code, Some(0));
    assert_eq!(out4.total_lines, 80);
    assert!(out4.truncated, "Drain-lite compactor should fold 80 repetitive lines");
    assert!(out4.lines.len() < 80);
    assert!(out4.output_ref.is_some());

    // 5. 3D PolicyGate enforces hard path boundaries (/etc) and Prod L2 approval, then runs exit 42 once approved.
    let out5 = ai_exec_call(&sock, 406, "prod-bastion", "rm -rf /etc/hosts").await;
    assert_eq!(out5.status, AiExecStatus::Rejected);

    let out6_pending = ai_exec_call(&sock, 407, "prod-bastion", "echo approved-rc; exit 42").await;
    assert_eq!(out6_pending.status, AiExecStatus::PendingApproval);
    let approval_id = out6_pending.approval_id.expect("pending approval_id");
    assert!(rpc(&sock, 408, "approval.decide", json!({ "id": approval_id, "approve": true })).await.error.is_none());
    let r6_approved = rpc(
        &sock,
        409,
        "ai.exec",
        json!({ "host": "prod-bastion", "command": "echo approved-rc; exit 42", "approval_id": approval_id }),
    )
    .await;
    let out6: AiExecResponse = serde_json::from_value(r6_approved.result.unwrap()).unwrap();
    assert_eq!(out6.status, AiExecStatus::Ok);
    assert_eq!(out6.exit_code, Some(42));
    assert!(out6.lines.iter().any(|l| l.contains("approved-rc")));

    // All 5 executed commands reused the SAME persistent BastionShell with zero raw exec channel attempts.
    assert_eq!(shell_opens.load(Ordering::Relaxed), 1);
    assert_eq!(exec_rejections.load(Ordering::Relaxed), 0);

    let _ = rpc(&sock, 999, "daemon.stop", json!({})).await;
    let _ = daemon_task.await;
}

#[tokio::test]
async fn bastion_shell_sftp_degradation_validation_and_step_timeout_e2e() {
    let tmp = tempdir().unwrap();
    let kp = generate_ed25519_key("bastion-edge").unwrap();
    let key_path = tmp.path().join("bastion_edge_ed25519");
    std::fs::write(&key_path, &kp.private_key_pem).unwrap();
    let key_str = key_path.to_string_lossy().to_string();

    let (stall_port, stall_opens, _) =
        start_mock_bastion_ssh(kp.public_key_openssh.clone(), true).await;
    let (sock, _state, daemon_task) = start_daemon_with_state(tmp.path()).await;

    let stall_host = bastion_host_input(
        "stall-bastion",
        stall_port,
        key_str.clone(),
        HostTier::Dev,
        vec![bastion_step("Select target:", "2", 150)],
        Some("$ ".into()),
    );
    assert!(rpc(&sock, 501, "host.add", serde_json::to_value(&stall_host).unwrap()).await.error.is_none());

    // 1. SFTP & transfer operations return an immediate, readable degradation error (never hang).
    let sftp_start = Instant::now();
    for (idx, (method, params)) in [
        ("sftp.list", json!({ "host": "stall-bastion", "path": "/tmp" })),
        ("sftp.stat", json!({ "host": "stall-bastion", "path": "/tmp" })),
        ("sftp.mkdir", json!({ "host": "stall-bastion", "path": "/tmp/x" })),
        ("transfer.upload", json!({ "host": "stall-bastion", "local_path": "/tmp/a", "remote_dir": "/tmp" })),
        ("transfer.download", json!({ "host": "stall-bastion", "remote_path": "/tmp/a", "local_dir": "/tmp" })),
    ]
    .into_iter()
    .enumerate()
    {
        let resp = rpc(&sock, 510 + idx as u64, method, params).await;
        let err = resp.error.unwrap_or_else(|| panic!("{method} on BastionShell must degrade"));
        assert_eq!(err.code, "invalid_input");
        assert!(err.message.contains("BastionShell") && err.message.contains("not supported"), "{}", err.message);
        assert!(err.message.contains("ai.exec"), "{}", err.message);
    }
    assert!(sftp_start.elapsed() < Duration::from_secs(2));
    assert_eq!(stall_opens.load(Ordering::Relaxed), 0);

    // 2. Step timeout returns a clear BastionShell menu timeout error.
    let timeout_resp = rpc(
        &sock,
        520,
        "ai.exec",
        json!({ "host": "stall-bastion", "command": "echo hi", "sample_secs": 3 }),
    )
    .await;
    let timeout_out: AiExecResponse = serde_json::from_value(timeout_resp.result.unwrap()).unwrap();
    assert_eq!(timeout_out.status, AiExecStatus::Error);
    let summary = timeout_out.summary.unwrap_or_default();
    assert!(summary.contains("menu step #1") && summary.contains("timed out"), "{summary}");
    assert!(timeout_out.action_hint.unwrap_or_default().contains("BastionStep"));

    // 3. Static validation rejects plaintext password/OTP keywords at save time (host.add).
    let bad_secret_host = bastion_host_input(
        "bad-secret-bastion",
        stall_port,
        key_str.clone(),
        HostTier::Dev,
        vec![bastion_step("Select target:", "otp:482910", 1_000)],
        None,
    );
    let bad_secret_add = rpc(&sock, 530, "host.add", serde_json::to_value(&bad_secret_host).unwrap()).await;
    let bad_secret_err = bad_secret_add.error.expect("host.add must reject plaintext OTP");
    assert_eq!(bad_secret_err.code, "invalid_input");
    assert!(bad_secret_err.message.contains("must never be stored"), "{}", bad_secret_err.message);
    assert!(!bad_secret_err.message.contains("482910"));

    // 4. Static validation rejects menus exceeding MAX_BASTION_STEPS (20) at save time (host.add).
    let too_many: Vec<BastionStep> = (0..=MAX_BASTION_STEPS)
        .map(|i| bastion_step("Menu:", &i.to_string(), 1_000))
        .collect();
    let bad_count_host = bastion_host_input(
        "too-many-steps-bastion",
        stall_port,
        key_str.clone(),
        HostTier::Dev,
        too_many,
        None,
    );
    let bad_count_add = rpc(&sock, 532, "host.add", serde_json::to_value(&bad_count_host).unwrap()).await;
    let bad_count_err = bad_count_add.error.expect("host.add must reject >20 steps");
    assert_eq!(bad_count_err.code, "invalid_input");
    assert!(bad_count_err.message.contains("maximum of 20 steps"), "{}", bad_count_err.message);

    // 5. Defense-in-depth: hand-edited legacy hosts.json loaded directly is still blocked before SSH connect.
    let legacy_tmp = tempdir().unwrap();
    let now = Utc::now().to_rfc3339();
    let legacy_hosts: Vec<Value> = [bad_secret_host, bad_count_host]
        .into_iter()
        .map(|h| {
            json!({
                "id": Uuid::new_v4(),
                "name": h.name,
                "endpoints": h.endpoints,
                "username": h.username,
                "auth": h.auth,
                "transport_mode": h.transport_mode,
                "created_at": now,
                "updated_at": now
            })
        })
        .collect();
    let legacy_doc = json!({
        "version": 1,
        "hosts": legacy_hosts
    });
    std::fs::write(legacy_tmp.path().join("hosts.json"), serde_json::to_vec_pretty(&legacy_doc).unwrap()).unwrap();
    let (legacy_sock, _legacy_state, legacy_task) = start_daemon_with_state(legacy_tmp.path()).await;
    let opens_before = stall_opens.load(Ordering::Relaxed);
    let bad_secret_out = ai_exec_call(&legacy_sock, 533, "bad-secret-bastion", "echo hi").await;
    assert_eq!(bad_secret_out.status, AiExecStatus::Error);
    let bad_summary = bad_secret_out.summary.unwrap_or_default();
    assert!(bad_summary.contains("must never be stored"), "{bad_summary}");
    assert!(!bad_summary.contains("482910"));
    let too_many_out = ai_exec_call(&legacy_sock, 534, "too-many-steps-bastion", "echo hi").await;
    assert_eq!(too_many_out.status, AiExecStatus::Error);
    assert!(too_many_out.summary.unwrap_or_default().contains("maximum of 20 steps"));
    assert_eq!(stall_opens.load(Ordering::Relaxed), opens_before);

    let _ = rpc(&legacy_sock, 998, "daemon.stop", json!({})).await;
    let _ = legacy_task.await;
    let _ = rpc(&sock, 999, "daemon.stop", json!({})).await;
    let _ = daemon_task.await;
}
