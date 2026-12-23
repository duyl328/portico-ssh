#![cfg(unix)]

use std::net::SocketAddr;
use std::sync::Arc;

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AiApprovalMode, AiFleetOverview, AiHostInspect, CreateAtomicCommandInput, CreateHostInput,
    Endpoint, EnrollKeyInput, Host, HostProfile, IpcRequest, IpcResponse, RiskLevel,
};
use russh::server::{
    self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey,
};
use russh::{Channel, ChannelId};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, UnixStream};

#[derive(Clone)]
struct DossierMockServer;

impl server::Server for DossierMockServer {
    type Handler = DossierMockHandler;
    fn new_client(&mut self, _peer: Option<SocketAddr>) -> Self::Handler {
        DossierMockHandler
    }
}

struct DossierMockHandler;

impl server::Handler for DossierMockHandler {
    type Error = russh::Error;

    async fn auth_password(&mut self, _u: &str, pw: &str) -> Result<Auth, Self::Error> {
        Ok(if pw == "init-pass" {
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

    async fn exec_request(
        &mut self,
        channel: ChannelId,
        data: &[u8],
        session: &mut Session,
    ) -> Result<(), Self::Error> {
        let cmd = String::from_utf8_lossy(data).to_string();
        session.channel_success(channel)?;

        let reply = if cmd.contains("PORTICO_KEY_DEPLOYED") {
            "PORTICO_KEY_DEPLOYED\n".to_string()
        } else if cmd.contains("PORTICO_KEY_VERIFIED") {
            "PORTICO_KEY_VERIFIED\n".to_string()
        } else {
            format!("ok:{cmd}\n")
        };

        session.data(channel, reply.into_bytes())?;
        session.exit_status_request(channel, 0)?;
        session.eof(channel)?;
        session.close(channel)?;
        Ok(())
    }
}

async fn start_mock_ssh() -> u16 {
    let host_key = generate_ed25519_key("dossier-mock").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let mut srv = DossierMockServer;
    tokio::spawn(async move {
        let _ = srv.run_on_socket(Arc::new(cfg), &listener).await;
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
async fn host_dossier_moments_human_locks_and_progressive_disclosure_e2e() {
    let port = start_mock_ssh().await;
    let dir = tempdir().unwrap();
    let sock = dir.path().join("dossier.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let daemon = DaemonServer::new(paths).unwrap();
    let task = tokio::spawn(async move { daemon.run().await.unwrap() });

    for _ in 0..30 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    rpc(&sock, 1, "vault.init", json!({ "passphrase": "pass" })).await;
    rpc(
        &sock,
        2,
        "config.ai_approval.set",
        json!({ "mode": AiApprovalMode::DelegateToAgent }),
    )
    .await;

    // Add a blank host (no purpose, no architecture, no key_services)
    let host_in = CreateHostInput {
        name: "us-vps-1".into(),
        alias: Some("us1".into()),
        group: Some("vps".into()),
        tags: vec!["linux".into(), "proxy".into()],
        profile: HostProfile {
            os_hint: Some("Ubuntu 24.04".into()),
            ..Default::default()
        },
        endpoints: vec![Endpoint::new("WAN", "127.0.0.1", port, 0)],
        username: "ops".into(),
        auth: Default::default(),
        proxy_jump: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
    };
    assert!(
        rpc(&sock, 3, "host.add", serde_json::to_value(host_in).unwrap())
            .await
            .error
            .is_none()
    );
    let enroll = EnrollKeyInput {
        host: "us-vps-1".into(),
        password: "init-pass".into(),
        key_name: None,
        trust_new_fingerprint: true,
    };
    assert!(
        rpc(
            &sock,
            4,
            "host.enroll_key",
            serde_json::to_value(enroll).unwrap()
        )
        .await
        .error
        .is_none()
    );

    // 1. M1 (Blank host explored): 3 exploration calls on a blank host emit a compact dossier_hint
    for (id, cmd) in [
        (10, "uname -a"),
        (11, "ls -la /etc"),
    ] {
        let r = rpc(
            &sock,
            id,
            "exec.run",
            json!({ "host": "us-vps-1", "command": cmd, "_ai_session_id": "s1" }),
        )
        .await;
        assert!(r.error.is_none());
    }
    let r3_m1 = rpc(
        &sock,
        12,
        "exec.run",
        json!({ "host": "us-vps-1", "command": "systemctl list-units --type=service", "_ai_session_id": "s1" }),
    )
    .await;
    let hint1 = r3_m1.result.as_ref().unwrap()["action_hint"]
        .as_str()
        .unwrap_or("");
    assert!(
        hint1.contains("portico_update_host_dossier"),
        "expected M1 blank-host dossier_hint on 3rd exploration call, got: {hint1:?}"
    );

    // 2. Cooldown: an immediate follow-up event in same session should NOT spam dossier_hint
    let r_cd = rpc(
        &sock,
        13,
        "exec.run",
        json!({ "host": "us-vps-1", "command": "docker compose up -d", "_ai_session_id": "s1" }),
    )
    .await;
    let hint_cooldown = r_cd.result.as_ref().unwrap()["action_hint"]
        .as_str()
        .unwrap_or("");
    assert!(
        !hint_cooldown.contains("portico_update_host_dossier"),
        "cooldown must suppress immediate repeat dossier_hint, got: {hint_cooldown:?}"
    );

    // 3. Agent writes Living Host Dossier via host.dossier_update
    let secret_reject = rpc(
        &sock,
        13,
        "host.dossier_update",
        json!({
            "host": "us-vps-1",
            "architecture": "Bearer sk-1234567890abcdef1234567890abcdef",
        }),
    )
    .await;
    assert!(
        secret_reject.error.is_some(),
        "secret-bearing dossier patch must be rejected"
    );

    let upd_resp = rpc(
        &sock,
        14,
        "host.dossier_update",
        json!({
            "host": "us-vps-1",
            "purpose": "US ingress gateway & proxy node",
            "architecture": "Nginx:443 SNI -> Caddy -> 3x-ui:2053; config at /etc/nginx/stream.d",
            "key_services": ["nginx", "caddy", "x-ui"],
            "cautions": ["Do not restart nginx without running nginx -t first"]
        }),
    )
    .await;
    assert!(
        upd_resp.error.is_none(),
        "valid dossier update failed: {:?}",
        upd_resp.error
    );
    let updated_host: Host = serde_json::from_value(upd_resp.result.unwrap()).unwrap();
    assert_eq!(
        updated_host.profile.purpose.as_deref(),
        Some("US ingress gateway & proxy node")
    );
    assert_eq!(
        updated_host.profile.dossier_updated_by.as_deref(),
        Some("agent")
    );
    assert_eq!(updated_host.profile.key_services.len(), 3);

    // 4. Fresh session performing M3 (Docker stack change) triggers dossier_hint even when host is no longer blank
    let r_docker = rpc(
        &sock,
        15,
        "exec.run",
        json!({ "host": "us-vps-1", "command": "docker compose up -d", "_ai_session_id": "s2" }),
    )
    .await;
    let hint_m3 = r_docker.result.as_ref().unwrap()["action_hint"]
        .as_str()
        .unwrap_or("");
    assert!(
        hint_m3.contains("portico_update_host_dossier"),
        "expected M3 Docker stack dossier_hint in new session, got: {hint_m3:?}"
    );

    // 5. Human edits purpose via host.update_profile -> locks `purpose` against AI overwrite
    let human_resp = rpc(
        &sock,
        16,
        "host.update_profile",
        json!({
            "host": "us-vps-1",
            "purpose": "Production US Edge Proxy (Human Canonical)"
        }),
    )
    .await;
    assert!(human_resp.error.is_none());
    let human_host: Host = serde_json::from_value(human_resp.result.unwrap()).unwrap();
    assert_eq!(human_host.profile.dossier_updated_by.as_deref(), Some("human"));
    assert!(human_host
        .profile
        .human_locked_fields
        .contains(&"purpose".to_string()));

    // Agent attempts to overwrite `purpose` while also adding a new service `tailscaled`
    let agent_after_lock: Host = serde_json::from_value(
        rpc(
            &sock,
            17,
            "host.dossier_update",
            json!({
                "host": "us-vps-1",
                "purpose": "AI attempted overwrite",
                "key_services": ["tailscaled"]
            }),
        )
        .await
        .result
        .unwrap(),
    )
    .unwrap();
    assert_eq!(
        agent_after_lock.profile.purpose.as_deref(),
        Some("Production US Edge Proxy (Human Canonical)"),
        "human-locked field must NOT be overwritten by agent"
    );
    assert!(
        agent_after_lock
            .profile
            .key_services
            .contains(&"tailscaled".to_string()),
        "unlocked additive list fields must still merge cleanly"
    );

    // 5b. Pruning & in-place service update: agent removes obsolete service and updates existing service label
    let pruned_host: Host = serde_json::from_value(
        rpc(
            &sock,
            18,
            "host.dossier_update",
            json!({
                "host": "us-vps-1",
                "remove_key_services": ["x-ui"],
                "key_services": ["nginx (443 SNI stream)"],
                "remove_cautions": ["nginx -t"]
            }),
        )
        .await
        .result
        .unwrap(),
    )
    .unwrap();
    assert!(
        !pruned_host.profile.key_services.iter().any(|s| s.contains("x-ui")),
        "removed service must be pruned: {:?}",
        pruned_host.profile.key_services
    );
    assert!(
        pruned_host
            .profile
            .key_services
            .iter()
            .filter(|s| s.to_ascii_lowercase().starts_with("nginx"))
            .count()
            == 1
            && pruned_host
                .profile
                .key_services
                .contains(&"nginx (443 SNI stream)".to_string()),
        "updating an existing service token must replace in-place without duplicates: {:?}",
        pruned_host.profile.key_services
    );
    assert!(
        pruned_host.profile.cautions.is_empty(),
        "matching caution must be pruned: {:?}",
        pruned_host.profile.cautions
    );

    // 6. Progressive Disclosure:
    //    - Tier 1 (fleet.overview) surfaces concise `purpose`
    //    - Tier 2 (host.inspect) caps `atomic_commands` to Top 5 prioritizing human commands over `auto`
    for i in 0..4 {
        let cmd = CreateAtomicCommandInput {
            name: format!("auto-cmd-{i}"),
            description: format!("Auto command {i}"),
            risk_level: RiskLevel::ReadOnly,
            command_template: format!("echo auto-{i}"),
            params: vec![],
            target_tags: vec!["linux".into(), "auto".into()],
        };
        assert!(
            rpc(&sock, 20 + i as u64, "cmd.add", serde_json::to_value(cmd).unwrap())
                .await
                .error
                .is_none()
        );
    }
    for i in 0..3 {
        let cmd = CreateAtomicCommandInput {
            name: format!("human-cmd-{i}"),
            description: format!("Human curated command {i}"),
            risk_level: RiskLevel::Controlled,
            command_template: format!("echo human-{i}"),
            params: vec![],
            target_tags: vec!["linux".into()],
        };
        assert!(
            rpc(&sock, 30 + i as u64, "cmd.add", serde_json::to_value(cmd).unwrap())
                .await
                .error
                .is_none()
        );
    }

    let overview: AiFleetOverview = serde_json::from_value(
        rpc(&sock, 40, "fleet.overview", json!({ "refresh": false }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(overview.hosts.len(), 1);
    assert_eq!(
        overview.hosts[0].purpose.as_deref(),
        Some("Production US Edge Proxy (Human Canonical)")
    );

    let inspect: AiHostInspect = serde_json::from_value(
        rpc(
            &sock,
            41,
            "host.inspect",
            json!({ "host": "us-vps-1", "refresh": false }),
        )
        .await
        .result
        .unwrap(),
    )
    .unwrap();
    assert_eq!(
        inspect.profile.architecture.as_deref(),
        Some("Nginx:443 SNI -> Caddy -> 3x-ui:2053; config at /etc/nginx/stream.d")
    );
    assert_eq!(
        inspect.atomic_commands.len(),
        5,
        "host.inspect must cap atomic_commands to Top 5 for progressive disclosure"
    );
    // All 3 human-authored commands must appear in the Top 5 ahead of auto-tagged commands
    for i in 0..3 {
        let expected = format!("human-cmd-{i}");
        assert!(
            inspect.atomic_commands.iter().any(|c| c.name == expected),
            "human-authored command {expected} must be prioritized in Top 5: {:?}",
            inspect.atomic_commands
        );
    }

    let _ = rpc(&sock, 99, "daemon.stop", json!({})).await;
    let _ = task.await;
}
