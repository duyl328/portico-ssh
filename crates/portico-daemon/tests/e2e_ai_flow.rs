#![cfg(unix)]

use std::net::SocketAddr;
use std::sync::Arc;

use portico_core::AppPaths;
use portico_core::ssh::generate_ed25519_key;
use portico_daemon::DaemonServer;
use portico_protocol::{
    AiExecResponse, AiExecStatus, AiFleetOverview, AiHostInspect, AiHostServicesReport,
    AiOutputPage, AiServiceReport, ApprovalRecord, ApprovalState, CreateAtomicCommandInput,
    CreateHostInput, Endpoint, EnrollKeyInput, HostProfile, HostServicesReport, IpcRequest,
    IpcResponse, ParamSpec, RiskLevel, ServiceActionResult, ServiceInspectInfo,
    ServiceRuntimeState,
};
use russh::server::{self, Auth, ChannelOpenHandle, Msg, PublicKeyOffer, Server as _, Session, VerifiedPublicKey};
use russh::{Channel, ChannelId};
use serde_json::{Value, json};
use tempfile::tempdir;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, UnixStream};

#[derive(Clone)]
struct AiMockServer;

impl server::Server for AiMockServer {
    type Handler = AiMockHandler;
    fn new_client(&mut self, _peer: Option<SocketAddr>) -> Self::Handler {
        AiMockHandler
    }
}

struct AiMockHandler;

impl server::Handler for AiMockHandler {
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

        let reply = if cmd.contains("PORTICO_KEY_DEPLOYED") {
            "PORTICO_KEY_DEPLOYED\n".to_string()
        } else if cmd.contains("PORTICO_KEY_VERIFIED") {
            "PORTICO_KEY_VERIFIED\n".to_string()
        } else if cmd.contains("---PORTICO:CPU---") {
            "\
---PORTICO:CPU---
cpu  1000 0 500 8500 0 0 0 0 0 0
cpu  1200 0 550 9250 0 0 0 0 0 0
---PORTICO:MEM---
MemTotal:        8192000 kB
MemAvailable:    4096000 kB
---PORTICO:DISK---
Filesystem     1B-blocks        Used   Available Use% Mounted on
/dev/disk3s1   500000000000 300000000000 200000000000  60% /
---PORTICO:DOCKER_PS---
aaa111bbb222\tnginx\tnginx:alpine\trunning\tUp 5 days
"
            .to_string()
        } else if cmd.contains("---PORTICO:INSPECT_SHOW---") {
            "\
---PORTICO:INSPECT_SHOW---
LoadState=loaded
ActiveState=active
SubState=running
WorkingDirectory=/srv/nginx
MainPID=2048
MemoryCurrent=10485760
---PORTICO:INSPECT_BLAME---
820ms nginx.service
---PORTICO:INSPECT_PORTS---
LISTEN 0 511 0.0.0.0:8080 0.0.0.0:* users:((\"nginx\",pid=2048,fd=6))
"
            .to_string()
        } else if cmd.contains("PORTICO_SVC_OK") {
            "PORTICO_SVC_OK\n".to_string()
        } else if cmd.contains("---PORTICO:SVC_META---") {
            "\
---PORTICO:SVC_META---
OS=Linux
MGR=systemd
---PORTICO:SYSTEMD_UNITS---
nginx.service loaded active running Nginx HTTP Server
deploy-worker.service loaded activating start-pre Deploy Worker
broken-job.service loaded failed failed Broken Job
systemd-udevd.service loaded active running Rule-based Manager
---PORTICO:SYSTEMD_FILES---
nginx.service enabled enabled
deploy-worker.service enabled enabled
broken-job.service enabled enabled
caddy.service enabled enabled
systemd-udevd.service static -
---PORTICO:CRON_REBOOT---
@reboot /usr/local/bin/warm-cache.sh
"
            .to_string()
        } else if cmd.contains("KIND=brew_service") || cmd.contains("SVC=nginx") {
            let mut out = String::from(
                "KIND=brew_service\nSTATE=started\nDETAIL=nginx started\n---LOGS---\n",
            );
            for _ in 0..8 {
                out.push_str("\x1b[31mERROR\x1b[0m upstream 127.0.0.1:8080 connection refused\n");
            }
            for i in 1..=50 {
                out.push_str(&format!("access log entry {i}\n"));
            }
            out
        } else if cmd.contains("cat /var/log/long.log") {
            (1..=90)
                .map(|i| format!("log-line-{i}"))
                .collect::<Vec<_>>()
                .join("\n")
        } else if cmd.contains("systemctl restart nginx") {
            "restarted nginx ok\n".to_string()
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
    let host_key = generate_ed25519_key("ai-mock").unwrap();
    let mut cfg = server::Config::default();
    cfg.keys.push((*host_key.private_key).clone());
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let mut srv = AiMockServer;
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
async fn full_phase2_ai_overview_service_compaction_and_approval_flow() {
    let port = start_mock_ssh().await;
    let dir = tempdir().unwrap();
    let sock = dir.path().join("ai.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
    let daemon = DaemonServer::new(paths).unwrap();
    let task = tokio::spawn(async move { daemon.run().await.unwrap() });

    for _ in 0..30 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    // Setup vault + host (macmini) + enrolled key + custom atomic command
    rpc(&sock, 1, "vault.init", json!({ "passphrase": "pass" })).await;
    let host_in = CreateHostInput {
        name: "MacMini-Home".into(),
        alias: Some("macmini".into()),
        group: Some("home".into()),
        tags: vec!["macos".into(), "docker".into()],
        profile: HostProfile {
            purpose: Some("Home gateway & reverse proxy".into()),
            hardware: Some("Mac mini M4".into()),
            work_dir: Some("/Users/ops/srv".into()),
            key_services: vec!["nginx".into()],
            cautions: vec!["Do not reboot during daytime backup".into()],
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
    assert!(rpc(&sock, 2, "host.add", serde_json::to_value(host_in).unwrap()).await.error.is_none());
    let enroll = EnrollKeyInput {
        host: "macmini".into(),
        password: "init-pass".into(),
        key_name: None,
        trust_new_fingerprint: true,
    };
    assert!(rpc(&sock, 3, "host.enroll_key", serde_json::to_value(enroll).unwrap()).await.error.is_none());

    let cmd_in = CreateAtomicCommandInput {
        name: "restart-svc".into(),
        description: "Restart a system service safely".into(),
        risk_level: RiskLevel::Controlled,
        command_template: "systemctl restart {{svc}}".into(),
        params: vec![ParamSpec {
            name: "svc".into(),
            description: "Service name".into(),
            required: true,
            default_value: None,
        }],
        target_tags: vec!["macos".into()],
    };
    assert!(rpc(&sock, 4, "cmd.add", serde_json::to_value(cmd_in).unwrap()).await.error.is_none());

    // 1. User asks AI: "What hosts are online?" -> ai.overview
    let ov_resp = rpc(&sock, 5, "ai.overview", json!({ "refresh": true })).await;
    let ov: AiFleetOverview = serde_json::from_value(ov_resp.result.unwrap()).unwrap();
    assert_eq!(ov.total, 1);
    assert_eq!(ov.online, 1);
    assert_eq!(ov.hosts[0].name, "MacMini-Home");

    // 2. AI inspects host -> receives HostProfile cautions + applicable atomic commands
    let ins_resp = rpc(&sock, 6, "ai.inspect", json!({ "host": "macmini" })).await;
    let ins: AiHostInspect = serde_json::from_value(ins_resp.result.unwrap()).unwrap();
    assert_eq!(ins.profile.cautions.len(), 1);
    assert_eq!(ins.atomic_commands.len(), 1);
    assert_eq!(ins.atomic_commands[0].name, "restart-svc");

    // 3. User asks AI: "Check nginx service on Mac Mini" -> single-shot compacted service report
    let svc_resp = rpc(&sock, 7, "ai.service", json!({ "host": "macmini", "service": "nginx" })).await;
    let svc: AiServiceReport = serde_json::from_value(svc_resp.result.unwrap()).unwrap();
    assert_eq!(svc.kind, "brew_service");
    assert_eq!(svc.state, "started");
    assert!(svc.errors_recent[0].contains("(x8)"));
    assert!(svc.output_ref.is_some());

    // 3b. Host running/starting services & auto-start list inspection (`host.services` & `ai.services`)
    let host_svcs_resp = rpc(&sock, 70, "host.services", json!({ "host": "macmini" })).await;
    let host_svcs: HostServicesReport = serde_json::from_value(host_svcs_resp.result.unwrap()).unwrap();
    assert_eq!(host_svcs.summary.starting, 1);
    assert_eq!(host_svcs.summary.failed, 1);
    assert_eq!(host_svcs.summary.auto_start_enabled, 5);
    assert_eq!(host_svcs.services[0].name, "deploy-worker.service");
    assert_eq!(host_svcs.services[0].state, ServiceRuntimeState::Starting);

    let ai_autostart_resp = rpc(
        &sock,
        71,
        "ai.services",
        json!({ "host": "macmini", "mode": "autostart", "include_system": false }),
    )
    .await;
    let ai_autostart: AiHostServicesReport =
        serde_json::from_value(ai_autostart_resp.result.unwrap()).unwrap();
    assert_eq!(ai_autostart.starting.len(), 1);
    assert_eq!(ai_autostart.failed.len(), 1);
    assert!(ai_autostart.services.iter().all(|s| s.auto_start));
    assert!(ai_autostart.services.iter().any(|s| s.name == "caddy.service"));
    assert!(ai_autostart.services.iter().any(|s| s.name == "cron:@reboot#1"));

    let svc_inspect_resp = rpc(
        &sock,
        72,
        "host.service_inspect",
        json!({ "host": "macmini", "service": "nginx.service", "manager": "systemd", "scope": "system" }),
    )
    .await;
    let svc_inspect: ServiceInspectInfo =
        serde_json::from_value(svc_inspect_resp.result.unwrap()).unwrap();
    assert_eq!(svc_inspect.main_pid, Some(2048));
    assert_eq!(svc_inspect.startup_duration_ms, Some(820));
    assert_eq!(svc_inspect.listening_ports, vec![8080]);

    let svc_act_resp = rpc(
        &sock,
        73,
        "host.service_action",
        json!({ "host": "macmini", "service": "nginx.service", "manager": "systemd", "scope": "system", "action": "restart" }),
    )
    .await;
    let svc_act: ServiceActionResult =
        serde_json::from_value(svc_act_resp.result.unwrap()).unwrap();
    assert!(svc_act.ok);

    // 4. L1 ReadOnly long output -> auto-compacted + paginated via ai.read_output
    let exec_ro = rpc(
        &sock,
        8,
        "ai.exec",
        json!({ "host": "macmini", "command": "cat /var/log/long.log", "max_lines": 15 }),
    )
    .await;
    let ro: AiExecResponse = serde_json::from_value(exec_ro.result.unwrap()).unwrap();
    assert_eq!(ro.status, AiExecStatus::Ok);
    assert!(ro.truncated);
    let out_ref = ro.output_ref.unwrap();

    let page_resp = rpc(
        &sock,
        9,
        "ai.read_output",
        json!({ "output_ref": out_ref, "start_line": 40, "count": 10 }),
    )
    .await;
    let page: AiOutputPage = serde_json::from_value(page_resp.result.unwrap()).unwrap();
    assert_eq!(page.lines.len(), 10);
    assert_eq!(page.lines[0], "log-line-40");

    // 5a. Default GuardHighRisk mode: L2 atomic command delegates straight to host Agent (no Portico double-prompt),
    //     while L3 high-risk (`sudo`) is STILL caught by Portico's deterministic safety fuse!
    let l3_pending = rpc(
        &sock,
        10,
        "ai.exec",
        json!({ "host": "macmini", "command": "sudo reboot" }),
    )
    .await;
    let l3_res: AiExecResponse = serde_json::from_value(l3_pending.result.unwrap()).unwrap();
    assert_eq!(l3_res.status, AiExecStatus::PendingApproval);
    assert_eq!(l3_res.risk, RiskLevel::HighRisk);

    // 5b. Switch to Strict mode -> L2 Controlled atomic command is blocked as PendingApproval, then succeeds after approval
    assert!(
        rpc(&sock, 100, "config.ai_approval.set", json!({ "mode": "strict" }))
            .await
            .error
            .is_none()
    );
    let run_pending = rpc(
        &sock,
        101,
        "ai.run_atomic",
        json!({ "host": "macmini", "command": "restart-svc", "params": { "svc": "nginx" } }),
    )
    .await;
    let pending: AiExecResponse = serde_json::from_value(run_pending.result.unwrap()).unwrap();
    assert_eq!(pending.status, AiExecStatus::PendingApproval);
    let approval_id = pending.approval_id.unwrap();

    // Verify pending queue includes host cautions for desktop UI display
    let list_resp = rpc(&sock, 11, "approval.list", json!({ "only_pending": true })).await;
    let pending_list: Vec<ApprovalRecord> = serde_json::from_value(list_resp.result.unwrap()).unwrap();
    assert!(pending_list.iter().any(|r| r.id == approval_id && r.host_cautions[0] == "Do not reboot during daytime backup"));

    // Human approves -> AI retries with approval_id -> executes cleanly
    let dec_resp = rpc(
        &sock,
        12,
        "approval.decide",
        json!({ "id": approval_id, "approve": true }),
    )
    .await;
    let dec: ApprovalRecord = serde_json::from_value(dec_resp.result.unwrap()).unwrap();
    assert_eq!(dec.state, ApprovalState::Approved);

    let run_ok = rpc(
        &sock,
        13,
        "ai.run_atomic",
        json!({
            "host": "macmini",
            "command": "restart-svc",
            "params": { "svc": "nginx" },
            "approval_id": approval_id
        }),
    )
    .await;
    let ok_res: AiExecResponse = serde_json::from_value(run_ok.result.unwrap()).unwrap();
    assert_eq!(ok_res.status, AiExecStatus::Ok);
    assert!(ok_res.lines.iter().any(|l| l.contains("restarted nginx ok")));

    // 5c. Blocking wait-for-approval: agent calls ai.run_atomic with wait_approval_secs=10;
    //     human clicks Approve while the call is waiting -> same RPC auto-resumes & returns Ok!
    let sock_wait = sock.clone();
    let waiting_call = tokio::spawn(async move {
        rpc(
            &sock_wait,
            130,
            "ai.run_atomic",
            json!({
                "host": "macmini",
                "command": "restart-svc",
                "params": { "svc": "nginx" },
                "wait_approval_secs": 10
            }),
        )
        .await
    });
    let mut waited_id = None;
    for _ in 0..40 {
        let lr = rpc(&sock, 131, "approval.list", json!({ "only_pending": true })).await;
        let items: Vec<ApprovalRecord> = serde_json::from_value(lr.result.unwrap()).unwrap();
        if let Some(found) = items.into_iter().find(|r| r.command.contains("systemctl restart")) {
            waited_id = Some(found.id);
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(25)).await;
    }
    let waited_id = waited_id.expect("waiting approval should appear in queue");
    let dec2 = rpc(&sock, 132, "approval.decide", json!({ "id": waited_id, "approve": true })).await;
    assert!(dec2.error.is_none());
    let resumed_resp = waiting_call.await.unwrap();
    let resumed: AiExecResponse = serde_json::from_value(resumed_resp.result.unwrap()).unwrap();
    assert_eq!(resumed.status, AiExecStatus::Ok);
    assert!(resumed.lines.iter().any(|l| l.contains("restarted nginx ok")));

    let _ = rpc(&sock, 14, "daemon.stop", json!({})).await;
    task.await.unwrap();
}

#[tokio::test]
async fn daemon_ipc_tracks_multi_agent_sessions_attribution_and_task_intent_end_to_end() {
    let dir = tempdir().unwrap();
    let sock = dir.path().join("attr.sock").to_string_lossy().to_string();
    let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());

    let daemon = DaemonServer::new(paths).unwrap();
    let task = tokio::spawn(async move { daemon.run().await.unwrap() });
    for _ in 0..30 {
        if std::path::Path::new(&sock).exists() {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
    }

    // Register two distinct concurrent AI sessions (Antigravity + Codex)
    let reg1 = rpc(
        &sock,
        1,
        "ai.session_register",
        json!({
            "client_name": "Antigravity",
            "client_version": "1.2.0",
            "agent_kind": "antigravity",
            "session_label": "portico-ssh",
            "cwd": "/Users/dev/code/portico-ssh",
            "transport": "mcp",
            "pid": std::process::id()
        }),
    )
    .await;
    assert!(reg1.error.is_none());
    let sess1: portico_protocol::AiClientSession =
        serde_json::from_value(reg1.result.unwrap()).unwrap();
    assert_eq!(sess1.agent_kind.as_deref(), Some("antigravity"));
    assert_eq!(sess1.session_label.as_deref(), Some("portico-ssh"));

    let reg2 = rpc(
        &sock,
        2,
        "ai.session_register",
        json!({
            "client_name": "codex-cli",
            "agent_kind": "codex",
            "cwd": "/Users/dev/work/api-gateway",
            "transport": "mcp",
            "pid": std::process::id()
        }),
    )
    .await;
    assert!(reg2.error.is_none());
    let sess2: portico_protocol::AiClientSession =
        serde_json::from_value(reg2.result.unwrap()).unwrap();
    assert_eq!(sess2.agent_kind.as_deref(), Some("codex"));
    assert_eq!(sess2.session_label.as_deref(), Some("api-gateway"));

    // Session 1 calls fleet.overview with task intent
    let ov1 = rpc(
        &sock,
        3,
        "fleet.overview",
        json!({
            "refresh": false,
            "_ai_source": "Antigravity",
            "_ai_agent_kind": "antigravity",
            "_ai_session_id": sess1.session_id,
            "_ai_session_label": "portico-ssh",
            "task": "巡检在线主机状态"
        }),
    )
    .await;
    assert!(ov1.error.is_none());

    // Session 2 calls fleet.overview without explicit _ai_agent_kind/_ai_session_label ->
    // daemon must enrich from registered session_id!
    let ov2 = rpc(
        &sock,
        4,
        "fleet.overview",
        json!({
            "refresh": false,
            "_ai_source": "codex-cli",
            "_ai_session_id": sess2.session_id,
            "task": "核对部署目标机"
        }),
    )
    .await;
    assert!(ov2.error.is_none());

    // Fetch live activity snapshot and verify full attribution separation
    let act_resp = rpc(&sock, 5, "ai.activity", json!({ "limit": 20 })).await;
    assert!(act_resp.error.is_none());
    let snap: portico_protocol::AiActivitySnapshot =
        serde_json::from_value(act_resp.result.unwrap()).unwrap();

    assert_eq!(snap.active_sessions.len(), 2);
    assert!(snap.active_sessions.iter().any(|s| {
        s.session_id == sess1.session_id
            && s.agent_kind.as_deref() == Some("antigravity")
            && s.session_label.as_deref() == Some("portico-ssh")
            && s.call_count == 1
    }));
    assert!(snap.active_sessions.iter().any(|s| {
        s.session_id == sess2.session_id
            && s.agent_kind.as_deref() == Some("codex")
            && s.session_label.as_deref() == Some("api-gateway")
            && s.call_count == 1
    }));

    assert_eq!(snap.recent_events.len(), 2);
    // Newest first: sess2 then sess1
    assert_eq!(snap.recent_events[0].session_id.as_deref(), Some(sess2.session_id.as_str()));
    assert_eq!(snap.recent_events[0].agent_kind.as_deref(), Some("codex"));
    assert_eq!(snap.recent_events[0].session_label.as_deref(), Some("api-gateway"));
    assert_eq!(snap.recent_events[0].task.as_deref(), Some("核对部署目标机"));

    assert_eq!(snap.recent_events[1].session_id.as_deref(), Some(sess1.session_id.as_str()));
    assert_eq!(snap.recent_events[1].agent_kind.as_deref(), Some("antigravity"));
    assert_eq!(snap.recent_events[1].session_label.as_deref(), Some("portico-ssh"));
    assert_eq!(snap.recent_events[1].task.as_deref(), Some("巡检在线主机状态"));

    let _ = rpc(&sock, 6, "daemon.stop", json!({})).await;
    task.await.unwrap();
}
