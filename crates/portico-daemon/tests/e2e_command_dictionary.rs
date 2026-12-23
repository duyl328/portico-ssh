#![cfg(unix)]

use std::net::SocketAddr;
use std::sync::Arc;

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AiApprovalMode, AiHostInspect, AtomicCommand, CommandSuggestion,
    CommandSuggestionAcceptResponse, CommandSuggestionExportResponse, CommandSuggestionStatus,
    CreateHostInput, Endpoint, EnrollKeyInput, HostProfile, IpcRequest, IpcResponse, RiskLevel,
};
use russh::server::{self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey};
use russh::{Channel, ChannelId};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, UnixStream};

#[derive(Clone)]
struct DictMockServer;

impl server::Server for DictMockServer {
    type Handler = DictMockHandler;
    fn new_client(&mut self, _peer: Option<SocketAddr>) -> Self::Handler {
        DictMockHandler
    }
}

struct DictMockHandler;

impl server::Handler for DictMockHandler {
    type Error = russh::Error;

    async fn auth_password(&mut self, _u: &str, pw: &str) -> Result<Auth, Self::Error> {
        Ok(if pw == "init-pass" { Auth::Accept } else { Auth::reject() })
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

        let (reply, exit_code) = if cmd.contains("PORTICO_KEY_DEPLOYED") {
            ("PORTICO_KEY_DEPLOYED\n".to_string(), 0u32)
        } else if cmd.contains("PORTICO_KEY_VERIFIED") {
            ("PORTICO_KEY_VERIFIED\n".to_string(), 0u32)
        } else if cmd.contains("---PORTICO:CPU---") {
            (
                "---PORTICO:CPU---\ncpu 100 0 50 850\n---PORTICO:MEM---\nMemTotal: 8192000 kB\nMemAvailable: 4096000 kB\n"
                    .to_string(),
                0u32,
            )
        } else if cmd.contains("SLOW_BUILD_OK") {
            tokio::time::sleep(std::time::Duration::from_millis(1300)).await;
            ("Compiling portico v0.1.0\nFinished release target\n".to_string(), 0u32)
        } else if cmd.contains("FAIL_PARSER") {
            ("#< CLIXML ParserError: MissingEndQuote\n".to_string(), 1u32)
        } else if cmd.contains("FAIL_NOTFOUND") {
            ("CommandNotFoundException: cargo not recognized\n".to_string(), 127u32)
        } else {
            (format!("ok:{cmd}\n"), 0u32)
        };

        session.data(channel, reply.into_bytes())?;
        session.exit_status_request(channel, exit_code)?;
        session.eof(channel)?;
        session.close(channel)?;
        Ok(())
    }
}

async fn start_mock_ssh() -> u16 {
    let host_key = generate_ed25519_key("dict-mock").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let mut srv = DictMockServer;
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
async fn self_evolving_command_dictionary_e2e_dual_track_friction_and_inspect() {
    let port = start_mock_ssh().await;
    let dir = tempdir().unwrap();
    let sock = dir.path().join("dict.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let daemon = DaemonServer::new(paths).unwrap();
    let task = tokio::spawn(async move { daemon.run().await.unwrap() });

    for _ in 0..30 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    // Allow L2/L3 exec to run smoothly through mock SSH by delegating approvals in this test
    rpc(&sock, 1, "vault.init", json!({ "passphrase": "pass" })).await;
    rpc(
        &sock,
        2,
        "config.ai_approval.set",
        json!({ "mode": AiApprovalMode::DelegateToAgent }),
    )
    .await;

    let host_in = CreateHostInput {
        name: "gpu-linux".into(),
        alias: Some("gpu".into()),
        group: Some("servers".into()),
        tags: vec!["linux".into(), "docker".into()],
        profile: HostProfile {
            os_hint: Some("Ubuntu 24.04 Linux".into()),
            work_dir: Some("/srv/app".into()),
            ..Default::default()
        },
        endpoints: vec![Endpoint::new("LAN", "127.0.0.1", port, 0)],
        username: "ops".into(),
        auth: Default::default(),
        proxy_jump: None,
        probe_policy: Default::default(),
        tier: Default::default(),
        transport_mode: Default::default(),
        security_policy: Default::default(),
    };
    assert!(rpc(&sock, 3, "host.add", serde_json::to_value(host_in).unwrap()).await.error.is_none());
    let enroll = EnrollKeyInput {
        host: "gpu-linux".into(),
        password: "init-pass".into(),
        key_name: None,
        trust_new_fingerprint: true,
    };
    assert!(rpc(&sock, 4, "host.enroll_key", serde_json::to_value(enroll).unwrap()).await.error.is_none());

    // 1. Track A (Read-Only): two different services cluster into ONE parameterized atomic_command
    for (id, svc) in [(10, "nginx.service"), (11, "caddy.service")] {
        let r = rpc(
            &sock,
            id,
            "exec.run",
            json!({
                "host": "gpu-linux",
                "command": format!("systemctl status {svc}"),
                "_ai_session_id": "sess-a"
            }),
        )
        .await;
        assert!(r.error.is_none(), "read-only exec failed: {:?}", r.error);
    }

    // 2. Sensitive / ephemeral commands must NEVER enter atomic_commands or suggestions
    for (id, bad) in [
        (12, "curl -H 'Authorization: Bearer secret123' http://127.0.0.1:8080"),
        (13, "curl -H 'Authorization: Bearer secret456' http://127.0.0.1:8080"),
        (14, "grep ERROR /tmp/oneoff.log && wc -l /tmp/oneoff.log"),
        (15, "grep ERROR /tmp/oneoff.log && wc -l /tmp/oneoff.log"),
    ] {
        let r = rpc(
            &sock,
            id,
            "exec.run",
            json!({ "host": "gpu-linux", "command": bad, "_ai_session_id": "sess-a" }),
        )
        .await;
        assert!(r.error.is_none());
    }

    // 3. Track B (Friction Radar): fail -> fail -> ok for cargo build (high friction)
    for (id, cmd) in [
        (20, "cargo build --profile release FAIL_PARSER"),
        (21, "cargo build --profile release FAIL_NOTFOUND"),
        (22, "cargo build --profile release"),
    ] {
        let r = rpc(
            &sock,
            id,
            "exec.run",
            json!({
                "host": "gpu-linux",
                "command": cmd,
                "_ai_session_id": "sess-b",
                "cwd": "/srv/app"
            }),
        )
        .await;
        assert!(r.error.is_none(), "exec.run failed: {:?}", r.error);
    }

    // 4. Track B (Clean repeated mutation): 2x docker restart (lower friction than cargo build)
    for (id, c) in [(23, "docker restart web-api"), (24, "docker restart worker-1")] {
        let r = rpc(
            &sock,
            id,
            "exec.run",
            json!({
                "host": "gpu-linux",
                "command": c,
                "_ai_session_id": "sess-c",
                "cwd": "/srv/app"
            }),
        )
        .await;
        assert!(r.error.is_none(), "exec.run failed: {:?}", r.error);
    }

    // Verify SAFETY LOCK: ONLY Track-A read-only command auto-promoted to atomic_commands!
    let cmds_resp = rpc(&sock, 30, "cmd.list", json!({})).await;
    let cmds: Vec<AtomicCommand> = serde_json::from_value(cmds_resp.result.unwrap()).unwrap();
    assert_eq!(cmds.len(), 1, "only Track-A read-only command may auto-promote: {cmds:?}");
    assert_eq!(cmds[0].risk_level, RiskLevel::ReadOnly);
    assert_eq!(cmds[0].command_template, "systemctl status {{service}}");
    assert_eq!(cmds[0].description, "查看 systemd 服务 {{service}} 运行状态");
    assert_eq!(cmds[0].params.len(), 1);
    assert_eq!(cmds[0].params[0].name, "service");

    // Verify Track-B suggestions sorted by friction_score DESC (cargo build > docker restart)
    let sug_resp = rpc(
        &sock,
        31,
        "cmd.suggestion_list",
        json!({ "status": "pending", "host": "gpu-linux" }),
    )
    .await;
    let suggestions: Vec<CommandSuggestion> =
        serde_json::from_value(sug_resp.result.unwrap()).unwrap();
    assert_eq!(suggestions.len(), 2, "expected 2 Track-B suggestions: {suggestions:?}");
    assert_eq!(suggestions[0].skeleton_template, "cargo build --profile {{config}}");
    assert_eq!(suggestions[0].description, "使用 {{config}} 配置编译 Rust 项目");
    assert_eq!(suggestions[0].prevented_retries, 2);
    assert!(suggestions[0].friction_score > suggestions[1].friction_score);
    assert_eq!(suggestions[1].skeleton_template, "docker restart {{service}}");
    assert_eq!(suggestions[1].description, "重启 Docker 容器 {{service}}");
    assert_eq!(suggestions[1].success_count, 2);
    assert_eq!(suggestions[1].prevented_retries, 0);

    // Export script RPC
    let export_resp = rpc(
        &sock,
        32,
        "cmd.suggestion_export_script",
        json!({ "id": suggestions[0].id }),
    )
    .await;
    let exported: CommandSuggestionExportResponse =
        serde_json::from_value(export_resp.result.unwrap()).unwrap();
    assert_eq!(exported.shell, "sh");
    assert!(exported.script_content.contains("set -euo pipefail"));
    assert!(exported.atomic_command.command_template.contains("bash ./scripts/"));

    // Accept high-friction suggestion with custom name + verify idempotency
    let acc_resp = rpc(
        &sock,
        33,
        "cmd.suggestion_accept",
        json!({
            "id": suggestions[0].id,
            "name": "build-app-release",
            "description": "构建生产版本",
            "risk_level": "controlled",
            "target_tags": ["linux", "host:gpu-linux"]
        }),
    )
    .await;
    let accepted: CommandSuggestionAcceptResponse =
        serde_json::from_value(acc_resp.result.unwrap()).unwrap();
    assert_eq!(accepted.suggestion.status, CommandSuggestionStatus::Accepted);
    assert_eq!(accepted.command.name, "build-app-release");

    // Dismiss second suggestion and confirm same skeleton_hash never resurfaces
    let dis_resp = rpc(
        &sock,
        34,
        "cmd.suggestion_dismiss",
        json!({ "id": suggestions[1].id }),
    )
    .await;
    let dismissed: CommandSuggestion = serde_json::from_value(dis_resp.result.unwrap()).unwrap();
    assert_eq!(dismissed.status, CommandSuggestionStatus::Dismissed);

    // Run `docker restart` again -> must NOT resurface
    let _ = rpc(
        &sock,
        35,
        "exec.run",
        json!({
            "host": "gpu-linux",
            "command": "docker restart billing",
            "_ai_session_id": "sess-c",
            "cwd": "/srv/app"
        }),
    )
    .await;
    let pending_after: Vec<CommandSuggestion> = serde_json::from_value(
        rpc(&sock, 36, "cmd.suggestion_list", json!({ "status": "pending" }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert!(pending_after.is_empty(), "dismissed/accepted suggestions must not resurface");

    // Verify Agent discovery loop in `host.inspect`: returns matched atomic_commands with signature
    let inspect_resp = rpc(
        &sock,
        37,
        "host.inspect",
        json!({ "host": "gpu-linux", "refresh": false }),
    )
    .await;
    let inspect: AiHostInspect = serde_json::from_value(inspect_resp.result.unwrap()).unwrap();
    assert!(
        inspect.atomic_commands.iter().any(|c| c.name == "build-app-release"
            && c.signature.as_deref().unwrap_or("").contains("config=")),
        "host.inspect must surface accepted atomic command with param signature: {:?}",
        inspect.atomic_commands
    );
    assert!(
        inspect
            .action_hint
            .as_deref()
            .unwrap_or("")
            .contains("portico_run_atomic"),
        "host.inspect should hint portico_run_atomic when commands match"
    );

    // 5. Async long-running build: exec.start fails, then auto_async exec.run outlives sample_secs=1
    //    and finishes in background -> must feed FrictionRadar & surface as Track-B suggestion!
    let async_fail = rpc(
        &sock,
        40,
        "exec.start",
        json!({
            "host": "gpu-linux",
            "command": "swift build --configuration release FAIL_PARSER",
            "_ai_session_id": "sess-async",
            "cwd": "/srv/app"
        }),
    )
    .await;
    assert!(async_fail.error.is_none());
    let fail_job_id = async_fail.result.as_ref().unwrap()["job_id"]
        .as_str()
        .unwrap()
        .to_string();
    for _ in 0..30 {
        let p = rpc(&sock, 41, "exec.poll", json!({ "job_id": fail_job_id })).await;
        if p.result.as_ref().unwrap()["running"] == json!(false) {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(40)).await;
    }

    let async_ok = rpc(
        &sock,
        42,
        "exec.run",
        json!({
            "host": "gpu-linux",
            "command": "swift build --configuration release && echo SLOW_BUILD_OK",
            "task": "编译 macOS Release 客户端",
            "auto_async": true,
            "sample_secs": 1,
            "_ai_session_id": "sess-async",
            "cwd": "/srv/app"
        }),
    )
    .await;
    assert!(async_ok.error.is_none());
    let async_val = async_ok.result.unwrap();
    assert_eq!(async_val["status"], json!("running"), "expected auto_async promotion");
    let ok_job_id = async_val["job_id"].as_str().unwrap().to_string();
    for _ in 0..40 {
        let p = rpc(&sock, 43, "exec.poll", json!({ "job_id": ok_job_id })).await;
        if p.result.as_ref().unwrap()["running"] == json!(false) {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(80)).await;
    }
    // Give background completion hook a brief moment to persist
    tokio::time::sleep(std::time::Duration::from_millis(120)).await;

    let async_suggestions: Vec<CommandSuggestion> = serde_json::from_value(
        rpc(&sock, 44, "cmd.suggestion_list", json!({ "status": "pending" }))
            .await
            .result
            .unwrap(),
    )
    .unwrap();
    assert_eq!(
        async_suggestions.len(),
        1,
        "auto_async promoted build must surface in pending suggestions: {async_suggestions:?}"
    );
    assert_eq!(async_suggestions[0].prevented_retries, 1);
    assert_eq!(async_suggestions[0].description, "编译 macOS Release 客户端");
    assert!(async_suggestions[0].skeleton_template.contains("swift build --configuration {{config}}"));

    // Verify SAFETY LOCK still holds: async build NEVER silently entered atomic_commands
    let final_cmds: Vec<AtomicCommand> = serde_json::from_value(
        rpc(&sock, 45, "cmd.list", json!({})).await.result.unwrap(),
    )
    .unwrap();
    assert!(
        !final_cmds.iter().any(|c| c.command_template.contains("swift build")),
        "async build must never auto-promote silently into atomic_commands"
    );

    let _ = rpc(&sock, 99, "daemon.stop", json!({})).await;
    let _ = task.await;
}
