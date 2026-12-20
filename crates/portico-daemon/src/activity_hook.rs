use std::sync::Arc;

use chrono::Utc;
use portico_core::CoreError;
use portico_protocol::{AiActivityEntry, RiskLevel};
use serde::Deserialize;
use serde_json::{Value, json};
use uuid::Uuid;

use crate::state::DaemonState;

/// Handles `ai.session_*` and `ai.activity*` RPCs for live AI connection observability.
pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        "ai.session_register" => {
            #[derive(Deserialize)]
            struct Params {
                client_name: String,
                #[serde(default)]
                client_version: Option<String>,
                #[serde(default = "default_mcp")]
                transport: String,
                #[serde(default)]
                pid: Option<u32>,
            }
            let p: Params = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))?;
            let sess = state
                .ai_activity
                .register_session(p.client_name, p.client_version, p.transport, p.pid)
                .await;
            Ok(serde_json::to_value(sess)?)
        }
        "ai.session_heartbeat" => {
            #[derive(Deserialize)]
            struct Params {
                session_id: String,
                #[serde(default)]
                last_host: Option<String>,
            }
            let p: Params = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))?;
            state
                .ai_activity
                .heartbeat(&p.session_id, p.last_host.as_deref())
                .await;
            Ok(json!({ "ok": true }))
        }
        "ai.session_unregister" => {
            #[derive(Deserialize)]
            struct Params {
                session_id: String,
            }
            let p: Params = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))?;
            state.ai_activity.unregister_session(&p.session_id).await;
            Ok(json!({ "ok": true }))
        }
        "ai.activity" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default = "default_limit")]
                limit: usize,
            }
            let p: Params = if params.is_null() {
                Params::default()
            } else {
                serde_json::from_value(params)
                    .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))?
            };
            let snap = state.ai_activity.snapshot(p.limit).await;
            Ok(serde_json::to_value(snap)?)
        }
        "ai.activity_clear" => {
            state.ai_activity.clear_events().await;
            Ok(json!({ "ok": true }))
        }
        _ => Err(CoreError::InvalidInput(format!(
            "unknown activity method '{method}'"
        ))),
    }
}

/// Automatically records an audit event for any `ai.*` tool RPC (excluding internal session/activity polls).
pub async fn record_ai_rpc_call(
    state: &Arc<DaemonState>,
    method: &str,
    params: &Value,
    result: &Result<Value, CoreError>,
    duration_ms: u64,
) {
    if matches!(
        method,
        "ai.session_register"
            | "ai.session_heartbeat"
            | "ai.session_unregister"
            | "ai.activity"
            | "ai.activity_clear"
    ) {
        return;
    }

    let action = method.strip_prefix("ai.").unwrap_or(method).to_string();
    let session_id = params
        .get("_ai_session_id")
        .and_then(|v| v.as_str())
        .map(str::to_string);
    let source = params
        .get("_ai_source")
        .or_else(|| params.get("source"))
        .and_then(|v| v.as_str())
        .map(str::to_string)
        .unwrap_or_else(|| "cli-ai".into());

    let host = params
        .get("host")
        .and_then(|v| v.as_str())
        .map(str::to_string)
        .or_else(|| {
            result
                .as_ref()
                .ok()
                .and_then(|v| v.get("host").or_else(|| v.get("name")))
                .and_then(|v| v.as_str())
                .map(str::to_string)
        });

    let command = summarize_request_command(&action, params);

    let (risk, status, result_summary, result_preview, output_ref) = match result {
        Ok(val) => extract_result_details(&action, val),
        Err(err) => (
            RiskLevel::ReadOnly,
            "error".to_string(),
            err.to_string(),
            vec![err.to_string()],
            None,
        ),
    };

    state
        .ai_activity
        .record_event(AiActivityEntry {
            id: Uuid::new_v4(),
            timestamp: Utc::now(),
            session_id,
            source,
            host,
            action,
            command,
            risk,
            status,
            duration_ms,
            result_summary,
            result_preview,
            output_ref,
        })
        .await;
}

fn summarize_request_command(action: &str, params: &Value) -> String {
    let str_field = |k: &str| params.get(k).and_then(|v| v.as_str()).unwrap_or("");
    match action {
        "overview" => {
            if params.get("refresh").and_then(|v| v.as_bool()).unwrap_or(false) {
                "overview --refresh".into()
            } else {
                "overview".into()
            }
        }
        "inspect" => format!("inspect {}", str_field("host")),
        "service" => format!("service {}", str_field("service")),
        "fs_list" => {
            let p = str_field("path");
            if p.is_empty() {
                "ls .".into()
            } else {
                format!("ls {p}")
            }
        }
        "fs_read" => {
            let p = str_field("path");
            let start = params.get("start").and_then(|v| v.as_u64()).unwrap_or(1);
            let count = params.get("count").and_then(|v| v.as_u64()).unwrap_or(80);
            format!("read {p} ({start}..+{count})")
        }
        "fs_search" => {
            let pat = str_field("pattern");
            let p = str_field("path");
            if p.is_empty() {
                format!("search \"{pat}\"")
            } else {
                format!("search \"{pat}\" in {p}")
            }
        }
        "fs_patch" => format!("patch {}", str_field("path")),
        "fs_undo" => format!("undo {}", str_field("path")),
        "repo_status" => {
            let ws = str_field("workspace");
            let p = str_field("path");
            if !ws.is_empty() {
                format!("repo-status [{ws}]")
            } else if !p.is_empty() {
                format!("repo-status {p}")
            } else {
                "repo-status".into()
            }
        }
        "tunnel_open" => {
            let rp = params.get("remote_port").and_then(|v| v.as_u64()).unwrap_or(0);
            let rh = params
                .get("remote_host")
                .and_then(|v| v.as_str())
                .unwrap_or("127.0.0.1");
            format!("tunnel {rh}:{rp}")
        }
        "tunnel_close" => format!("tunnel-close {}", str_field("id")),
        "tunnel_list" => "tunnel-list".into(),
        "read_output" => format!(
            "read-output {} (start={})",
            str_field("output_ref"),
            params.get("start_line").and_then(|v| v.as_u64()).unwrap_or(1)
        ),
        "run_atomic" => format!("run-atomic {}", str_field("command")),
        "exec" => str_field("command").to_string(),
        _ => action.to_string(),
    }
}

fn extract_result_details(
    action: &str,
    val: &Value,
) -> (RiskLevel, String, String, Vec<String>, Option<String>) {
    let risk = val
        .get("risk")
        .and_then(|v| serde_json::from_value::<RiskLevel>(v.clone()).ok())
        .unwrap_or_else(|| match action {
            "fs_patch" | "fs_undo" => RiskLevel::Controlled,
            _ => RiskLevel::ReadOnly,
        });
    let status = val
        .get("status")
        .and_then(|v| v.as_str())
        .unwrap_or("ok")
        .to_string();
    let output_ref = val
        .get("output_ref")
        .and_then(|v| v.as_str())
        .map(str::to_string);

    match action {
        "overview" => {
            let online = val.get("online").and_then(|v| v.as_u64()).unwrap_or(0);
            let total = val.get("total").and_then(|v| v.as_u64()).unwrap_or(0);
            let preview = val
                .get("hosts")
                .and_then(|v| v.as_array())
                .map(|arr| {
                    arr.iter()
                        .map(|h| {
                            let name = h.get("name").and_then(|v| v.as_str()).unwrap_or("?");
                            let up = h.get("up").and_then(|v| v.as_bool()).unwrap_or(false);
                            let via = h.get("via").and_then(|v| v.as_str()).unwrap_or("offline");
                            let disk = h
                                .get("disk")
                                .and_then(|v| v.as_u64())
                                .map(|d| format!(" disk={d}%"))
                                .unwrap_or_default();
                            format!("{} {} ({via}){disk}", if up { "●" } else { "○" }, name)
                        })
                        .collect()
                })
                .unwrap_or_default();
            (risk, status, format!("{online}/{total} online"), preview, None)
        }
        "inspect" => {
            let os = val.get("os").and_then(|v| v.as_str()).unwrap_or("unknown");
            let mem = val.get("mem_summary").and_then(|v| v.as_str()).unwrap_or("-");
            let mut preview = vec![format!("OS: {os}"), format!("Mem: {mem}")];
            if let Some(disks) = val.get("disks").and_then(|v| v.as_array()) {
                for d in disks.iter().take(4) {
                    if let Some(s) = d.as_str() {
                        preview.push(format!("Disk: {s}"));
                    }
                }
            }
            if let Some(c) = val.get("containers_summary").and_then(|v| v.as_str()) {
                preview.push(format!("Docker: {c}"));
            }
            (risk, status, format!("{os} · Mem {mem}"), preview, None)
        }
        "service" => {
            let kind = val.get("kind").and_then(|v| v.as_str()).unwrap_or("unknown");
            let st = val.get("state").and_then(|v| v.as_str()).unwrap_or("unknown");
            let mut preview = Vec::new();
            if let Some(errs) = val.get("errors_recent").and_then(|v| v.as_array()) {
                for e in errs.iter().take(5) {
                    if let Some(s) = e.as_str() {
                        preview.push(s.to_string());
                    }
                }
            }
            if let Some(tail) = val.get("tail").and_then(|v| v.as_array()) {
                for l in tail.iter().take(10) {
                    if let Some(s) = l.as_str() {
                        preview.push(s.to_string());
                    }
                }
            }
            (risk, status, format!("{kind} · {st}"), preview, output_ref)
        }
        "fs_search" => {
            let tool = val.get("tool_used").and_then(|v| v.as_str()).unwrap_or("grep");
            let hits = val.get("total_hits").and_then(|v| v.as_u64()).unwrap_or(0);
            let preview = val
                .get("hits")
                .and_then(|v| v.as_array())
                .map(|arr| {
                    arr.iter()
                        .take(12)
                        .map(|h| {
                            format!(
                                "{}:{}: {}",
                                h.get("path").and_then(|v| v.as_str()).unwrap_or(""),
                                h.get("line").and_then(|v| v.as_u64()).unwrap_or(0),
                                h.get("text").and_then(|v| v.as_str()).unwrap_or("")
                            )
                        })
                        .collect()
                })
                .unwrap_or_default();
            (risk, status, format!("{hits} hits via {tool}"), preview, None)
        }
        "fs_patch" | "fs_undo" => {
            let reps = val.get("replacements").and_then(|v| v.as_u64()).unwrap_or(0);
            let reason = val.get("reason").and_then(|v| v.as_str());
            let summary = reason
                .map(str::to_string)
                .unwrap_or_else(|| format!("{status} · {reps} replacement(s)"));
            let mut preview = Vec::new();
            if let Some(bak) = val.get("backup_path").and_then(|v| v.as_str()) {
                preview.push(format!("backup: {bak}"));
            }
            if let Some(h) = val.get("new_hash").and_then(|v| v.as_str()) {
                preview.push(format!("new_hash: {h}"));
            }
            if let Some(r) = reason {
                preview.push(r.to_string());
            }
            (risk, status, summary, preview, None)
        }
        "repo_status" => {
            let branch = val.get("branch").and_then(|v| v.as_str()).unwrap_or("-");
            let dirty = val
                .get("dirty_files")
                .and_then(|v| v.as_array())
                .map(Vec::len)
                .unwrap_or(0);
            let mut preview = vec![format!("branch: {branch}")];
            if let Some(files) = val.get("dirty_files").and_then(|v| v.as_array()) {
                for f in files.iter().take(8) {
                    if let Some(s) = f.as_str() {
                        preview.push(s.to_string());
                    }
                }
            }
            if let Some(tree) = val.get("tree").and_then(|v| v.as_array()) {
                for t in tree.iter().take(8) {
                    if let Some(s) = t.as_str() {
                        preview.push(s.to_string());
                    }
                }
            }
            (risk, status, format!("branch={branch} · {dirty} dirty"), preview, None)
        }
        "tunnel_open" | "tunnel_close" => {
            let local = val.get("local_addr").and_then(|v| v.as_str()).unwrap_or("");
            let rport = val.get("remote_port").and_then(|v| v.as_u64()).unwrap_or(0);
            let id = val.get("id").and_then(|v| v.as_str()).unwrap_or("");
            (
                risk,
                status,
                format!("{local} -> :{rport} ({id})"),
                vec![format!("tunnel {id}: {local} -> remote:{rport}")],
                None,
            )
        }
        _ => {
            let summary = val
                .get("summary")
                .or_else(|| val.get("reason"))
                .and_then(|v| v.as_str())
                .map(str::to_string)
                .unwrap_or_else(|| status.clone());
            let mut preview = Vec::new();
            if let Some(hash) = val.get("content_hash").and_then(|v| v.as_str()) {
                preview.push(format!("content_hash: {hash}"));
            }
            if let Some(lines) = val.get("lines").and_then(|v| v.as_array()) {
                for l in lines.iter().take(14) {
                    if let Some(s) = l.as_str() {
                        preview.push(s.to_string());
                    }
                }
            }
            if preview.is_empty() {
                if let Some(r) = val.get("reason").and_then(|v| v.as_str()) {
                    preview.push(r.to_string());
                }
            }
            (risk, status, summary, preview, output_ref)
        }
    }
}

fn default_mcp() -> String {
    "mcp".into()
}

const fn default_limit() -> usize {
    50
}
