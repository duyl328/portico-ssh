use std::sync::Arc;
use std::time::Duration;

use clap::Args;
use portico_core::ai::{
    agent_display_name, derive_session_label, detect_caller_attribution_from_env,
    normalize_agent_kind,
};
use portico_core::AppPaths;
use portico_protocol::AiClientSession;
use serde::Deserialize;
use serde_json::{Value, json};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::sync::Mutex;
use tokio::task::JoinHandle;

use crate::client::{CliResult, IpcClient};

const MCP_PROTOCOL_VERSION: &str = "2024-11-05";
const DEFAULT_MCP_WAIT_APPROVAL_SECS: u64 = 300;
const MCP_PROGRESS_KEEPALIVE_INTERVAL_SECS: u64 = 10;

const MCP_INSTRUCTIONS: &str = "\
Portico Native Multi-Host Execution Plane (`pssh`): Every registered Windows, Linux, macOS, GPU, or edge host is embedded directly as a local-like native environment—issue native OS commands and read/edit/create files directly while Portico transparently handles auth, multi-network routing, shell/UTF-8 compatibility, long scripts, atomic backups, and long-running builds. \
Start with portico_overview (Tier 1: role/metrics) and call portico_inspect (Tier 2: living host dossier, architecture/why, cautions, workspaces, top commands). Maintain each host's living dossier via portico_update_host_dossier when exploring a blank host or changing gateway/Docker/services/toolchains/hardware cautions (<=40 lines, never secrets). \
For code & files use portico_repo_status, portico_fs_search, portico_fs_read, portico_fs_patch (single or atomic batch `edits[]`), portico_fs_write (create/overwrite with `.bak`), portico_fs_undo, portico_cp, portico_sync (`only_git_changed`, skips build artifacts), and portico_tunnel_open. \
For commands & builds use portico_exec (`workspace`/`cwd`/`env`/`raw`; auto-promotes long runs to background `job_id` -> portico_exec_poll, paginate via portico_read_output). Use portico_open_terminal when the user wants an interactive shell. \
Self-review every mutating/high-risk command before calling; Portico acts as an optional L3 safety fuse. \
For sudo/password commands, still call portico_exec directly (never raw ssh or interactive-ssh/tmux, skip sudo -n): Portico's approval popup offers one-click 'Run in Terminal' handover (waits for completion and returns exit_code). Pass a clear `task` (concise intent in the user's language naming the target service/file) and optional `project` (current local repo/project name) on exec/exec_start/fs_patch/fs_write calls (powers activity, approval provenance & distilled command purpose; omit on polls/reads). \
Status: pending_approval -> wait; handed_over -> wait for user and verify read-only (don't re-run); rejected -> stop.";

#[derive(Debug, Deserialize)]
struct JsonRpcReq {
    #[serde(default)]
    id: Option<Value>,
    method: String,
    #[serde(default)]
    params: Value,
}

#[derive(Debug, Args, Default, Clone)]
pub struct McpArgs {
    /// Explicit calling AI client hint (e.g. codex, claude-code, cursor, antigravity)
    #[arg(long, env = "PORTICO_AGENT")]
    pub client: Option<String>,
    /// Optional human-readable session label (e.g. project or workspace name)
    #[arg(long, env = "PORTICO_SESSION_LABEL")]
    pub label: Option<String>,
}

struct McpSessionState {
    session_id: Option<String>,
    client_label: String,
    agent_kind: String,
    session_label: Option<String>,
    cwd: Option<String>,
    configured_client: Option<String>,
    configured_label: Option<String>,
    heartbeat_task: Option<JoinHandle<()>>,
}

impl McpSessionState {
    fn from_args(args: McpArgs) -> Self {
        let env_attr = detect_caller_attribution_from_env();
        let configured_client = args
            .client
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty());
        let configured_label = args
            .label
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty());
        let agent_kind = configured_client
            .as_deref()
            .map(normalize_agent_kind)
            .unwrap_or_else(|| {
                if env_attr.agent_kind != "cli" {
                    env_attr.agent_kind.clone()
                } else {
                    "mcp".into()
                }
            });
        let client_label = configured_client
            .clone()
            .unwrap_or_else(|| agent_display_name(&agent_kind, "mcp"));
        let session_label = derive_session_label(
            configured_label.as_deref().or(env_attr.session_label.as_deref()),
            env_attr.cwd.as_deref(),
            None,
        );
        Self {
            session_id: None,
            client_label,
            agent_kind,
            session_label,
            cwd: env_attr.cwd,
            configured_client,
            configured_label,
            heartbeat_task: None,
        }
    }
}

/// Runs a standard stdio MCP server (JSON-RPC 2.0 over newline-delimited stdin/stdout)
/// backed by the local `porticod` daemon, registering live session telemetry with `porticod`.
pub async fn run(args: McpArgs, paths: &AppPaths) -> CliResult<()> {
    let endpoint = paths.ipc_endpoint();
    let client = IpcClient::new(endpoint.clone());
    let mut session = McpSessionState::from_args(args);
    let stdin = tokio::io::stdin();
    let stdout = Arc::new(Mutex::new(tokio::io::stdout()));
    let mut reader = BufReader::new(stdin);
    let mut line = String::new();

    loop {
        line.clear();
        let n = reader.read_line(&mut line).await?;
        if n == 0 {
            break;
        }
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        let req: JsonRpcReq = match serde_json::from_str(trimmed) {
            Ok(r) => r,
            Err(err) => {
                let err_resp = json!({
                    "jsonrpc": "2.0",
                    "id": Value::Null,
                    "error": { "code": -32700, "message": format!("parse error: {err}") }
                });
                write_line_shared(&stdout, &err_resp).await?;
                continue;
            }
        };

        // Notifications have no `id` and expect no reply.
        let Some(id) = req.id else {
            continue;
        };

        let resp = match handle_mcp_method(
            &client,
            &endpoint,
            &stdout,
            &mut session,
            &req.method,
            req.params,
        )
        .await
        {
            Ok(result) => json!({
                "jsonrpc": "2.0",
                "id": id,
                "result": result
            }),
            Err(msg) => json!({
                "jsonrpc": "2.0",
                "id": id,
                "error": { "code": -32000, "message": msg }
            }),
        };
        write_line_shared(&stdout, &resp).await?;
    }

    if let Some(task) = session.heartbeat_task.take() {
        task.abort();
    }
    if let Some(sid) = session.session_id.take() {
        let _: Result<Value, _> = client
            .call("ai.session_unregister", json!({ "session_id": sid }))
            .await;
    }

    Ok(())
}

async fn handle_mcp_method(
    client: &IpcClient,
    endpoint: &str,
    stdout: &Arc<Mutex<tokio::io::Stdout>>,
    session: &mut McpSessionState,
    method: &str,
    params: Value,
) -> Result<Value, String> {
    match method {
        "initialize" => {
            let reported_name = params
                .get("clientInfo")
                .and_then(|c| c.get("name"))
                .and_then(|v| v.as_str())
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_string);
            let client_version = params
                .get("clientInfo")
                .and_then(|c| c.get("version"))
                .and_then(|v| v.as_str())
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_string);
            let init_cwd = extract_initialize_cwd(&params).or_else(|| session.cwd.clone());

            let (resolved_name, resolved_kind) = resolve_mcp_client_identity(
                session.configured_client.as_deref(),
                reported_name.as_deref(),
                &session.agent_kind,
            );
            session.client_label = resolved_name.clone();
            session.agent_kind = resolved_kind.clone();
            session.cwd = init_cwd.clone();
            session.session_label = derive_session_label(
                session.configured_label.as_deref(),
                init_cwd.as_deref(),
                session.session_id.as_deref(),
            );

            if session.session_id.is_none() {
                if let Ok(reg) = client
                    .call::<AiClientSession>(
                        "ai.session_register",
                        json!({
                            "client_name": resolved_name,
                            "client_version": client_version,
                            "agent_kind": resolved_kind,
                            "session_label": session.session_label,
                            "cwd": init_cwd,
                            "transport": "mcp",
                            "pid": std::process::id()
                        }),
                    )
                    .await
                {
                    let sid = reg.session_id.clone();
                    session.session_id = Some(sid.clone());
                    if session.session_label.is_none() {
                        session.session_label = reg.session_label.clone();
                    }
                    let hb_client = IpcClient::new(endpoint.to_string());
                    session.heartbeat_task = Some(tokio::spawn(async move {
                        loop {
                            tokio::time::sleep(Duration::from_secs(30)).await;
                            let _: Result<Value, _> = hb_client
                                .call("ai.session_heartbeat", json!({ "session_id": sid }))
                                .await;
                        }
                    }));
                }
            }

            Ok(json!({
                "protocolVersion": MCP_PROTOCOL_VERSION,
                "capabilities": {
                    "tools": { "listChanged": false },
                    "resources": { "subscribe": false, "listChanged": false }
                },
                "serverInfo": {
                    "name": "portico",
                    "version": env!("CARGO_PKG_VERSION")
                },
                "instructions": MCP_INSTRUCTIONS
            }))
        }
        "ping" => Ok(json!({})),
        "tools/list" => Ok(json!({ "tools": tool_definitions() })),
        "tools/call" => handle_tool_call(client, stdout, session, params).await,
        "resources/list" => Ok(json!({
            "resources": [
                {
                    "uri": "portico://fleet",
                    "name": "Portico Fleet Overview",
                    "description": "Compact live summary of all managed SSH hosts",
                    "mimeType": "application/json"
                },
                {
                    "uri": "portico://commands",
                    "name": "Portico Atomic Commands & Playbooks",
                    "description": "User-saved atomic commands and composed playbooks",
                    "mimeType": "application/json"
                }
            ]
        })),
        "resources/read" => {
            let uri = params
                .get("uri")
                .and_then(|v| v.as_str())
                .ok_or_else(|| "missing resource uri".to_string())?;
            let data: Value = match uri {
                "portico://fleet" => client
                    .call("ai.overview", json!({ "refresh": false }))
                    .await
                    .map_err(|e| e.to_string())?,
                "portico://commands" => {
                    let cmds: Value = client
                        .call("cmd.list", json!({}))
                        .await
                        .map_err(|e| e.to_string())?;
                    let pbs: Value = client
                        .call("cmd.playbook_list", json!({}))
                        .await
                        .map_err(|e| e.to_string())?;
                    let suggestions: Value = client
                        .call("cmd.suggestion_list", json!({ "status": "pending" }))
                        .await
                        .unwrap_or_else(|_| json!([]));
                    json!({ "commands": cmds, "playbooks": pbs, "suggestions": suggestions })
                }
                _ => return Err(format!("unknown resource '{uri}'")),
            };
            Ok(json!({
                "contents": [{
                    "uri": uri,
                    "mimeType": "application/json",
                    "text": serde_json::to_string(&data).unwrap_or_default()
                }]
            }))
        }
        _ => Err(format!("unsupported MCP method '{method}'")),
    }
}

async fn handle_tool_call(
    client: &IpcClient,
    stdout: &Arc<Mutex<tokio::io::Stdout>>,
    session: &McpSessionState,
    params: Value,
) -> Result<Value, String> {
    let name = params
        .get("name")
        .and_then(|v| v.as_str())
        .ok_or_else(|| "missing tool name".to_string())?;
    let progress_token = extract_progress_token(&params);
    let mut args = params.get("arguments").cloned().unwrap_or_else(|| json!({}));
    if let Some(obj) = args.as_object_mut() {
        obj.insert("_ai_source".into(), json!(session.client_label));
        obj.insert("_ai_agent_kind".into(), json!(session.agent_kind));
        if let Some(ref sid) = session.session_id {
            obj.insert("_ai_session_id".into(), json!(sid));
        }
        if let Some(ref lbl) = session.session_label {
            obj.insert("_ai_session_label".into(), json!(lbl));
        }
        if let Some(ref cwd) = session.cwd {
            obj.insert("_ai_cwd".into(), json!(cwd));
        }
    }

    // Emit periodic MCP `notifications/progress` keepalives while a tool call waits on
    // user approval, sudo/2FA input, or tracked terminal handover so host clients don't
    // prematurely time out long interactive waits.
    let keepalive_task = progress_token.map(|token| {
        let out = Arc::clone(stdout);
        let tool_name = name.to_string();
        tokio::spawn(async move {
            let mut ticker = tokio::time::interval(Duration::from_secs(
                MCP_PROGRESS_KEEPALIVE_INTERVAL_SECS,
            ));
            ticker.tick().await; // skip immediate tick at t=0
            let mut step: u64 = 0;
            loop {
                ticker.tick().await;
                step += 1;
                let notif = build_progress_notification(&token, step, &tool_name);
                if write_line_shared(&out, &notif).await.is_err() {
                    break;
                }
            }
        })
    });

    let rpc_res: Result<Value, String> = match name {
        "portico_overview" => client
            .call("fleet.overview", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_inspect" => client
            .call("host.inspect", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_service" => client
            .call("host.service", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_services" => client
            .call("remote.services", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_fs_list" => client
            .call("remote.fs_list", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_fs_read" => client
            .call("remote.fs_read", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_fs_search" => client
            .call("remote.fs_search", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_fs_patch" => {
            inject_approval_wait_defaults(&mut args, &session.client_label);
            client
                .call("remote.fs_patch", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_fs_write" => {
            inject_approval_wait_defaults(&mut args, &session.client_label);
            client
                .call("remote.fs_write", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_fs_undo" => {
            inject_approval_wait_defaults(&mut args, &session.client_label);
            client
                .call("remote.fs_undo", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_repo_status" => client
            .call("remote.repo_status", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_tunnel_open" => {
            inject_approval_wait_defaults(&mut args, &session.client_label);
            client
                .call("tunnel.open", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_tunnel_list" => client
            .call("tunnel.list", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_tunnel_close" => client
            .call("tunnel.close", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_run_atomic" => {
            inject_approval_wait_defaults(&mut args, &session.client_label);
            client
                .call("cmd.run", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_save_command" => {
            if let Some(obj) = args.as_object_mut() {
                obj.entry("description").or_insert_with(|| json!("AI 收藏的常用命令"));
                obj.entry("risk_level").or_insert_with(|| json!("read_only"));
                obj.entry("target_tags").or_insert_with(|| json!(["ai"]));
            }
            client
                .call("cmd.add", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_exec" => {
            inject_approval_wait_defaults(&mut args, &session.client_label);
            if let Some(obj) = args.as_object_mut() {
                obj.entry("auto_async").or_insert_with(|| json!(true));
            }
            client
                .call("exec.run", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_exec_start" => {
            inject_approval_wait_defaults(&mut args, &session.client_label);
            client
                .call("exec.start", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_exec_poll" => client
            .call("exec.poll", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_exec_cancel" => client
            .call("exec.cancel", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_read_output" => client
            .call("exec.read_output", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_cp" => {
            inject_approval_wait_defaults(&mut args, &session.client_label);
            client
                .call("remote.cp", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_sync" => {
            inject_approval_wait_defaults(&mut args, &session.client_label);
            client
                .call("remote.sync", args)
                .await
                .map_err(|e| e.to_string())
        }
        "portico_open_terminal" => client
            .call("host.launch_terminal", args)
            .await
            .map_err(|e| e.to_string()),
        "portico_update_host_dossier" => {
            if let Some(obj) = args.as_object_mut() {
                obj.entry("updated_by")
                    .or_insert_with(|| json!(format!("agent:{}", session.client_label)));
            }
            client
                .call("host.dossier_update", args)
                .await
                .map_err(|e| e.to_string())
        }
        _ => Err(format!("unknown tool '{name}'")),
    };

    if let Some(task) = keepalive_task {
        task.abort();
    }

    match rpc_res {
        Ok(val) => Ok(json!({
            "content": [{
                "type": "text",
                "text": serde_json::to_string(&val).unwrap_or_default()
            }],
            "isError": false
        })),
        Err(err) => Ok(json!({
            "content": [{
                "type": "text",
                "text": serde_json::to_string(&json!({ "error": err })).unwrap_or_default()
            }],
            "isError": true
        })),
    }
}

fn tool_definitions() -> Value {
    let ro = json!({ "readOnlyHint": true, "destructiveHint": false, "idempotentHint": true });
    let local_ux = json!({ "readOnlyHint": false, "destructiveHint": false, "idempotentHint": false });
    let mutating = json!({ "readOnlyHint": false, "destructiveHint": true, "idempotentHint": false });

    let mut tools = match json!([
        {
            "name": "portico_overview",
            "description": "List all embedded Portico hosts (OS, online/RTT, disk/CPU/mem/GPU/Docker, alerts).",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "properties": { "refresh": { "type": "boolean" } }
            }
        },
        {
            "name": "portico_inspect",
            "description": "Inspect host disk/metrics, workspaces, cautions, containers, recipes (fuzzy match).",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "required": ["host"],
                "properties": {
                    "host": { "type": "string" },
                    "refresh": { "type": "boolean" },
                    "full_containers": { "type": "boolean" }
                }
            }
        },
        {
            "name": "portico_service",
            "description": "Check service (Docker/systemd/launchd) + logs.",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "required": ["host", "service"],
                "properties": {
                    "host": { "type": "string" },
                    "service": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_services",
            "description": "List running, failed & autostart services.",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "required": ["host"],
                "properties": {
                    "host": { "type": "string" },
                    "mode": { "type": "string", "enum": ["all", "active", "starting", "autostart"] },
                    "include_system": { "type": "boolean" },
                    "query": { "type": "string" },
                    "max_items": { "type": "integer" }
                }
            }
        },
        {
            "name": "portico_fs_list",
            "description": "List remote directory.",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "required": ["host"],
                "properties": {
                    "host": { "type": "string" },
                    "path": { "type": "string" },
                    "workspace": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_fs_read",
            "description": "Read remote file lines + content_hash.",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "required": ["host", "path"],
                "properties": {
                    "host": { "type": "string" },
                    "path": { "type": "string" },
                    "workspace": { "type": "string" },
                    "start": { "type": "integer" },
                    "count": { "type": "integer" }
                }
            }
        },
        {
            "name": "portico_fs_search",
            "description": "Search remote code (rg/grep).",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "required": ["host", "pattern"],
                "properties": {
                    "host": { "type": "string" },
                    "pattern": { "type": "string" },
                    "path": { "type": "string" },
                    "workspace": { "type": "string" },
                    "glob": { "type": "string" },
                    "max_results": { "type": "integer" }
                }
            }
        },
        {
            "name": "portico_fs_patch",
            "description": "Atomic search-replace (single or batch `edits[]`) with hash lock + .bak.",
            "annotations": mutating,
            "inputSchema": {
                "type": "object",
                "required": ["host", "path"],
                "properties": {
                    "host": { "type": "string" },
                    "path": { "type": "string" },
                    "workspace": { "type": "string" },
                    "old_text": { "type": "string" },
                    "new_text": { "type": "string" },
                    "replace_all": { "type": "boolean" },
                    "edits": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "required": ["old_text", "new_text"],
                            "properties": {
                                "old_text": { "type": "string" },
                                "new_text": { "type": "string" },
                                "replace_all": { "type": "boolean" }
                            }
                        }
                    },
                    "expected_hash": { "type": "string" },
                    "approval_id": { "type": "string" },
                    "task": { "type": "string" },
                    "project": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_fs_write",
            "description": "Create or atomically overwrite remote file (<=1MiB, auto .bak, parent dirs).",
            "annotations": mutating,
            "inputSchema": {
                "type": "object",
                "required": ["host", "path", "content"],
                "properties": {
                    "host": { "type": "string" },
                    "path": { "type": "string" },
                    "workspace": { "type": "string" },
                    "content": { "type": "string" },
                    "overwrite": { "type": "boolean" },
                    "create_parents": { "type": "boolean" },
                    "expected_hash": { "type": "string" },
                    "task": { "type": "string" },
                    "project": { "type": "string" },
                    "approval_id": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_fs_undo",
            "description": "Restore remote file from `.portico.bak`.",
            "annotations": mutating,
            "inputSchema": {
                "type": "object",
                "required": ["host", "path"],
                "properties": {
                    "host": { "type": "string" },
                    "path": { "type": "string" },
                    "workspace": { "type": "string" },
                    "backup_path": { "type": "string" },
                    "task": { "type": "string" },
                    "project": { "type": "string" },
                    "approval_id": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_repo_status",
            "description": "Remote git branch, dirty files, diff stat, tree.",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "required": ["host"],
                "properties": {
                    "host": { "type": "string" },
                    "path": { "type": "string" },
                    "workspace": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_tunnel_open",
            "description": "Open 127.0.0.1 SSH port forward with TTL.",
            "annotations": local_ux,
            "inputSchema": {
                "type": "object",
                "required": ["host", "remote_port"],
                "properties": {
                    "host": { "type": "string" },
                    "remote_host": { "type": "string" },
                    "remote_port": { "type": "integer" },
                    "local_port": { "type": "integer" },
                    "ttl_secs": { "type": "integer" },
                    "label": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_tunnel_list",
            "description": "List active SSH local port forwards.",
            "annotations": ro,
            "inputSchema": { "type": "object", "properties": {} }
        },
        {
            "name": "portico_tunnel_close",
            "description": "Close SSH tunnel by ID.",
            "annotations": local_ux,
            "inputSchema": {
                "type": "object",
                "required": ["id"],
                "properties": { "id": { "type": "string" } }
            }
        }
    ]) {
        Value::Array(items) => items,
        _ => Vec::new(),
    };
    if let Value::Array(extra) = json!([
        {
            "name": "portico_run_atomic",
            "description": "Run saved atomic command or playbook.",
            "annotations": mutating,
            "inputSchema": {
                "type": "object",
                "required": ["host", "command"],
                "properties": {
                    "host": { "type": "string" },
                    "command": { "type": "string" },
                    "params": { "type": "object", "additionalProperties": { "type": "string" } },
                    "task": { "type": "string" },
                    "approval_id": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_save_command",
            "description": "Save reusable ops/diagnostic command snippet.",
            "annotations": local_ux,
            "inputSchema": {
                "type": "object",
                "required": ["name", "command_template"],
                "properties": {
                    "name": { "type": "string" },
                    "command_template": { "type": "string" },
                    "description": { "type": "string" },
                    "risk_level": { "type": "string", "enum": ["read_only", "controlled", "high_risk"] },
                    "target_tags": { "type": "array", "items": { "type": "string" } }
                }
            }
        },
        {
            "name": "portico_exec",
            "description": "Run native OS command/build on embedded host (cross-OS compat, auto-async job_id).",
            "annotations": mutating,
            "inputSchema": {
                "type": "object",
                "required": ["host", "command"],
                "properties": {
                    "host": { "type": "string" },
                    "command": { "type": "string" },
                    "cwd": { "type": "string" },
                    "workspace": { "type": "string" },
                    "env": { "type": "object" },
                    "sample_secs": { "type": "integer" },
                    "max_lines": { "type": "integer" },
                    "raw": { "type": "boolean" },
                    "auto_async": { "type": "boolean" },
                    "task": { "type": "string" },
                    "project": { "type": "string" },
                    "approval_id": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_exec_start",
            "description": "Start async remote job; returns job_id.",
            "annotations": mutating,
            "inputSchema": {
                "type": "object",
                "required": ["host", "command"],
                "properties": {
                    "host": { "type": "string" },
                    "command": { "type": "string" },
                    "cwd": { "type": "string" },
                    "workspace": { "type": "string" },
                    "env": { "type": "object" },
                    "timeout_secs": { "type": "integer" },
                    "task": { "type": "string" },
                    "project": { "type": "string" },
                    "approval_id": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_exec_poll",
            "description": "Poll async job output lines by cursor.",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "required": ["job_id"],
                "properties": {
                    "job_id": { "type": "string" },
                    "cursor": { "type": "integer" },
                    "max_lines": { "type": "integer" }
                }
            }
        },
        {
            "name": "portico_exec_cancel",
            "description": "Cancel async remote job by job_id.",
            "annotations": mutating,
            "inputSchema": {
                "type": "object",
                "required": ["job_id"],
                "properties": { "job_id": { "type": "string" } }
            }
        },
        {
            "name": "portico_read_output",
            "description": "Paginate 1-based lines from output_ref.",
            "annotations": ro,
            "inputSchema": {
                "type": "object",
                "required": ["output_ref"],
                "properties": {
                    "output_ref": { "type": "string" },
                    "start_line": { "type": "integer" },
                    "count": { "type": "integer" }
                }
            }
        },
        {
            "name": "portico_cp",
            "description": "Upload or download file/dir via SFTP.",
            "annotations": mutating,
            "inputSchema": {
                "type": "object",
                "required": ["host", "direction", "local_path", "remote_path"],
                "properties": {
                    "host": { "type": "string" },
                    "direction": { "type": "string", "enum": ["upload", "download"] },
                    "local_path": { "type": "string" },
                    "remote_path": { "type": "string" },
                    "workspace": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_sync",
            "description": "Sync local dir/git changes to remote workspace (tar+SFTP, auto-excludes build dirs).",
            "annotations": mutating,
            "inputSchema": {
                "type": "object",
                "required": ["host", "local_dir"],
                "properties": {
                    "host": { "type": "string" },
                    "local_dir": { "type": "string" },
                    "workspace": { "type": "string" },
                    "remote_dir": { "type": "string" },
                    "paths": { "type": "array", "items": { "type": "string" } },
                    "exclude": { "type": "array", "items": { "type": "string" } },
                    "only_git_changed": { "type": "boolean" },
                    "dry_run": { "type": "boolean" }
                }
            }
        },
        {
            "name": "portico_open_terminal",
            "description": "Open external terminal window to host.",
            "annotations": local_ux,
            "inputSchema": {
                "type": "object",
                "required": ["host"],
                "properties": {
                    "host": { "type": "string" },
                    "working_dir": { "type": "string" }
                }
            }
        },
        {
            "name": "portico_update_host_dossier",
            "description": "Update host living dossier (role, architecture, services, cautions; no secrets).",
            "annotations": local_ux,
            "inputSchema": {
                "type": "object",
                "required": ["host"],
                "properties": {
                    "host": { "type": "string" },
                    "purpose": { "type": "string" },
                    "architecture": { "type": "string" },
                    "key_services": { "type": "array", "items": { "type": "string" } },
                    "remove_key_services": { "type": "array", "items": { "type": "string" } },
                    "cautions": { "type": "array", "items": { "type": "string" } },
                    "remove_cautions": { "type": "array", "items": { "type": "string" } },
                    "notes": { "type": "string" },
                    "work_dir": { "type": "string" }
                }
            }
        }
    ]) {
        tools.extend(extra);
    }
    Value::Array(tools)
}

fn inject_approval_wait_defaults(args: &mut Value, client_label: &str) {
    if let Some(obj) = args.as_object_mut() {
        obj.entry("source").or_insert_with(|| json!(client_label));
        obj.entry("wait_approval_secs")
            .or_insert_with(|| json!(DEFAULT_MCP_WAIT_APPROVAL_SECS));
    }
}

fn extract_progress_token(params: &Value) -> Option<Value> {
    params
        .get("_meta")
        .and_then(|m| m.get("progressToken"))
        .filter(|v| v.is_string() || v.is_number())
        .cloned()
}

fn build_progress_notification(token: &Value, step: u64, tool_name: &str) -> Value {
    json!({
        "jsonrpc": "2.0",
        "method": "notifications/progress",
        "params": {
            "progressToken": token,
            "progress": step,
            "message": format!("Portico `{tool_name}` is running or waiting for user confirmation ({}s)...", step * MCP_PROGRESS_KEEPALIVE_INTERVAL_SECS)
        }
    })
}

fn resolve_mcp_client_identity(
    configured_client: Option<&str>,
    reported_name: Option<&str>,
    fallback_kind: &str,
) -> (String, String) {
    let is_generic = |s: &str| {
        let lower = s.trim().to_ascii_lowercase();
        lower.is_empty() || matches!(lower.as_str(), "mcp" | "mcp-client" | "ai client" | "client")
    };

    let kind = if let Some(cfg) = configured_client.filter(|s| !is_generic(s)) {
        normalize_agent_kind(cfg)
    } else if let Some(rep) = reported_name.filter(|s| !is_generic(s)) {
        normalize_agent_kind(rep)
    } else {
        normalize_agent_kind(fallback_kind)
    };

    let display = if let Some(rep) = reported_name.filter(|s| !is_generic(s)) {
        rep.to_string()
    } else if let Some(cfg) = configured_client.filter(|s| !is_generic(s)) {
        agent_display_name(&kind, cfg)
    } else {
        agent_display_name(&kind, "mcp")
    };

    (display, kind)
}

fn extract_initialize_cwd(params: &Value) -> Option<String> {
    if let Some(uri) = params
        .get("roots")
        .and_then(|r| r.as_array())
        .and_then(|arr| arr.first())
        .and_then(|r| r.get("uri"))
        .and_then(|v| v.as_str())
    {
        let trimmed = uri.trim();
        if !trimmed.is_empty() {
            return Some(trimmed.strip_prefix("file://").unwrap_or(trimmed).to_string());
        }
    }
    None
}

async fn write_line_shared(stdout: &Arc<Mutex<tokio::io::Stdout>>, val: &Value) -> CliResult<()> {
    let mut bytes = serde_json::to_vec(val)?;
    bytes.push(b'\n');
    let mut guard = stdout.lock().await;
    guard.write_all(&bytes).await?;
    guard.flush().await?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mcp_tool_definitions_are_complete_annotated_and_token_compact() {
        let tools = tool_definitions();
        let arr = tools.as_array().expect("tools must be JSON array");
        let names: Vec<&str> = arr
            .iter()
            .filter_map(|t| t.get("name").and_then(|v| v.as_str()))
            .collect();
        for required in [
            "portico_overview",
            "portico_inspect",
            "portico_update_host_dossier",
            "portico_service",
            "portico_services",
            "portico_fs_list",
            "portico_fs_read",
            "portico_fs_search",
            "portico_fs_patch",
            "portico_fs_write",
            "portico_fs_undo",
            "portico_repo_status",
            "portico_tunnel_open",
            "portico_tunnel_list",
            "portico_tunnel_close",
            "portico_run_atomic",
            "portico_save_command",
            "portico_exec",
            "portico_exec_start",
            "portico_exec_poll",
            "portico_exec_cancel",
            "portico_read_output",
            "portico_cp",
            "portico_sync",
            "portico_open_terminal",
        ] {
            assert!(names.contains(&required), "missing MCP tool {required}");
        }
        for tool in arr {
            assert!(tool.get("annotations").is_some(), "missing annotations on {tool}");
            assert!(tool.get("inputSchema").is_some(), "missing inputSchema on {tool}");
        }
        // Keep full tool schema payload compact (< 10 KB ≈ < 2500 tokens across all 24 tools)
        let compact_bytes = serde_json::to_string(&tools).unwrap().len();
        assert!(
            compact_bytes < 10240,
            "MCP tool schema bloated to {compact_bytes} bytes"
        );
    }

    #[test]
    fn mcp_progress_keepalive_and_wait_defaults_work() {
        let params_str = json!({
            "name": "portico_exec",
            "_meta": { "progressToken": "tok-42" }
        });
        let tok = extract_progress_token(&params_str).expect("string token");
        assert_eq!(tok, json!("tok-42"));

        let notif = build_progress_notification(&tok, 3, "portico_exec");
        assert_eq!(notif["jsonrpc"], json!("2.0"));
        assert_eq!(notif["method"], json!("notifications/progress"));
        assert_eq!(notif["params"]["progressToken"], json!("tok-42"));
        assert_eq!(notif["params"]["progress"], json!(3));
        assert!(notif["params"]["message"].as_str().unwrap().contains("30s"));

        let params_num = json!({ "_meta": { "progressToken": 7 } });
        assert_eq!(extract_progress_token(&params_num), Some(json!(7)));
        assert_eq!(extract_progress_token(&json!({})), None);

        let mut args = json!({ "host": "prod-1", "command": "sudo ls" });
        inject_approval_wait_defaults(&mut args, "antigravity");
        assert_eq!(args["source"], json!("antigravity"));
        assert_eq!(args["wait_approval_secs"], json!(300));

        // Caller-supplied wait_approval_secs must be respected
        let mut custom = json!({ "host": "prod-1", "wait_approval_secs": 45 });
        inject_approval_wait_defaults(&mut custom, "claude");
        assert_eq!(custom["wait_approval_secs"], json!(45));
    }

    #[test]
    fn resolves_mcp_client_identity_with_configured_hint_and_generic_fallback() {
        let (name, kind) = resolve_mcp_client_identity(Some("antigravity"), Some("mcp-client"), "mcp");
        assert_eq!(kind, "antigravity");
        assert_eq!(name, "Antigravity");

        let (name2, kind2) = resolve_mcp_client_identity(Some("codex"), Some("codex-cli"), "mcp");
        assert_eq!(kind2, "codex");
        assert_eq!(name2, "codex-cli");

        let (name3, kind3) = resolve_mcp_client_identity(None, Some("claude-code"), "mcp");
        assert_eq!(kind3, "claude-code");
        assert_eq!(name3, "claude-code");

        let cwd = extract_initialize_cwd(&json!({
            "roots": [{ "uri": "file:///Users/dev/code/portico-ssh" }]
        }));
        assert_eq!(cwd.as_deref(), Some("/Users/dev/code/portico-ssh"));
    }

    #[test]
    fn mcp_fs_patch_batch_edits_and_fs_write_payloads_deserialize_cleanly() {
        let patch_only_edits = json!({
            "host": "win-host",
            "path": "src/App.cs",
            "edits": [
                { "old_text": "foo", "new_text": "bar" },
                { "old_text": "baz", "new_text": "qux", "replace_all": true }
            ]
        });
        let parsed_patch: portico_protocol::AiFsPatchRequest =
            serde_json::from_value(patch_only_edits).unwrap();
        assert!(parsed_patch.old_text.is_empty());
        assert_eq!(parsed_patch.edits.len(), 2);
        assert!(parsed_patch.edits[1].replace_all);

        let write_minimal = json!({
            "host": "win-host",
            "path": "src/New.cs",
            "content": "class New {}"
        });
        let parsed_write: portico_protocol::AiFsWriteRequest =
            serde_json::from_value(write_minimal).unwrap();
        assert!(!parsed_write.overwrite, "overwrite must default to false");
        assert!(parsed_write.create_parents, "create_parents must default to true");
    }
}
