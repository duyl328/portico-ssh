use std::collections::hash_map::DefaultHasher;
use std::hash::{Hash, Hasher};
use std::sync::Arc;

use chrono::Utc;
use portico_core::CoreError;
use portico_protocol::{AiActivityEntry, CreateAtomicCommandInput, RiskLevel};
use serde::Deserialize;
use serde_json::{Value, json};
use uuid::Uuid;

use crate::state::DaemonState;

const AUTO_PROMOTE_THRESHOLD: u32 = 2;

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

    let should_consider_promote = action == "exec"
        && status == "ok"
        && result
            .as_ref()
            .ok()
            .and_then(|v| v.get("exit_code"))
            .and_then(|v| v.as_i64())
            == Some(0);
    let cmd_for_promote = command.clone();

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

    if should_consider_promote {
        maybe_auto_promote_command(state, &cmd_for_promote).await;
    }
}

async fn maybe_auto_promote_command(state: &Arc<DaemonState>, raw_cmd: &str) {
    let normalized = normalize_command_for_promote(raw_cmd);
    if !is_auto_promotable_command(&normalized) {
        return;
    }
    let count = state.ai_activity.increment_command_count(&normalized).await;
    if count < AUTO_PROMOTE_THRESHOLD {
        return;
    }

    let mut commands = state.commands.write().await;
    let already_exists = commands
        .list_commands()
        .iter()
        .any(|c| normalize_command_for_promote(&c.command_template) == normalized);
    if already_exists {
        return;
    }

    let base_name = build_auto_command_name(&normalized);
    let name = if commands.find_command(&base_name).is_some() {
        let mut h = DefaultHasher::new();
        normalized.hash(&mut h);
        format!("{base_name}-{:04x}", h.finish() & 0xffff)
    } else {
        base_name
    };

    let _ = commands.add_command(CreateAtomicCommandInput {
        name,
        description: format!("自动沉淀（AI 已成功执行 {count} 次）"),
        risk_level: RiskLevel::ReadOnly,
        command_template: normalized,
        params: Vec::new(),
        target_tags: vec!["auto".into()],
    });
}

fn normalize_command_for_promote(raw: &str) -> String {
    raw.split_whitespace().collect::<Vec<_>>().join(" ")
}

fn is_auto_promotable_command(cmd: &str) -> bool {
    if cmd.len() < 10 || cmd.len() > 220 || cmd.contains('\n') || cmd.contains('\r') {
        return false;
    }
    let lower = cmd.to_ascii_lowercase();
    // Never auto-save commands containing credentials, tokens, or ephemeral temp paths.
    for blocked in [
        "password",
        "passwd",
        "secret",
        "token=",
        "api_key",
        "apikey",
        "authorization:",
        "bearer ",
        "-----begin",
        "/tmp/",
        "/var/tmp/",
    ] {
        if lower.contains(blocked) {
            return false;
        }
    }
    // Only auto-distill strictly read-only / diagnostic commands; never auto-save mutations.
    for mutating in [
        "sudo ",
        "rm ",
        "mv ",
        "cp ",
        "chmod ",
        "chown ",
        "dd ",
        "mkfs",
        "reboot",
        "shutdown",
        "kill ",
        "pkill ",
        "killall ",
        "tee ",
        " >",
        ">>",
        "git push",
        "git reset",
        "git checkout",
        "docker rm",
        "docker stop",
        "docker kill",
        "docker restart",
        "systemctl restart",
        "systemctl stop",
        "systemctl start",
        "apt install",
        "apt remove",
        "yum install",
        "pip install",
        "npm install",
    ] {
        if lower.contains(mutating) {
            return false;
        }
    }
    // Skip trivial one-word / noisy shell lookups.
    let first = lower.split_whitespace().next().unwrap_or("");
    if matches!(
        first,
        "ls" | "ll"
            | "pwd"
            | "whoami"
            | "id"
            | "uname"
            | "date"
            | "echo"
            | "printf"
            | "cd"
            | "cat"
            | "head"
            | "tail"
            | "true"
            | "false"
            | "sleep"
            | "which"
            | "type"
            | "hostname"
            | "clear"
            | "exit"
    ) {
        return false;
    }
    true
}

fn build_auto_command_name(cmd: &str) -> String {
    let tokens: Vec<String> = cmd
        .split_whitespace()
        .map(|tok| {
            tok.chars()
                .filter(|c| c.is_ascii_alphanumeric())
                .collect::<String>()
                .to_ascii_lowercase()
        })
        .filter(|t| !t.is_empty() && t.len() >= 2 && !t.chars().all(|c| c.is_ascii_digit()))
        .take(2)
        .collect();
    if tokens.is_empty() {
        let mut h = DefaultHasher::new();
        cmd.hash(&mut h);
        format!("auto-cmd-{:04x}", h.finish() & 0xffff)
    } else {
        let slug = tokens.join("-");
        let clipped: String = slug.chars().take(28).collect();
        format!("auto-{clipped}")
    }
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
        "fs_write" => format!("write {}", str_field("path")),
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
        "exec" | "exec_start" => str_field("command").to_string(),
        "exec_poll" => format!("poll {}", str_field("job_id")),
        "exec_cancel" => format!("cancel {}", str_field("job_id")),
        "remote.cp" | "cp" => format!(
            "cp {} {} <-> {}",
            str_field("direction"),
            str_field("local_path"),
            str_field("remote_path")
        ),
        "remote.sync" | "sync" => format!(
            "sync {} -> {}",
            str_field("local_dir"),
            if !str_field("workspace").is_empty() {
                str_field("workspace")
            } else {
                str_field("remote_dir")
            }
        ),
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
            "fs_patch" | "fs_write" | "fs_undo" | "remote.cp" | "cp" | "remote.sync" | "sync" => {
                RiskLevel::Controlled
            }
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
        "fs_patch" | "fs_write" | "fs_undo" => {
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn auto_promote_filter_keeps_safe_reusable_and_blocks_noise_or_mutations() {
        assert!(is_auto_promotable_command("df -h / && free -h"));
        assert!(is_auto_promotable_command("docker ps --format '{{.Names}} {{.Status}}'"));
        assert!(is_auto_promotable_command("nvidia-smi --query-gpu=name,utilization.gpu --format=csv"));

        // Trivial or too short
        assert!(!is_auto_promotable_command("ls -la /var/log"));
        assert!(!is_auto_promotable_command("pwd"));
        assert!(!is_auto_promotable_command("echo hello world"));
        // Secrets or ephemeral paths
        assert!(!is_auto_promotable_command("curl -H 'Authorization: Bearer xyz' http://127.0.0.1:8080"));
        assert!(!is_auto_promotable_command("grep ERROR /tmp/oneoff.log"));
        // Mutating / destructive
        assert!(!is_auto_promotable_command("sudo systemctl restart nginx"));
        assert!(!is_auto_promotable_command("docker restart my-web"));
        assert!(!is_auto_promotable_command("rm -rf ./dist/old"));
    }

    #[test]
    fn builds_clean_auto_command_slugs() {
        assert_eq!(build_auto_command_name("df -h / && free -h"), "auto-df-free");
        assert_eq!(build_auto_command_name("docker ps --format table"), "auto-docker-ps");
    }
}
