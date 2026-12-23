use portico_protocol::RiskLevel;
use serde_json::Value;

pub(super) fn summarize_request_command(action: &str, params: &Value) -> String {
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
            if p.is_empty() { "ls .".into() } else { format!("ls {p}") }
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

pub(super) fn extract_result_details(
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
            for key in ["errors_recent", "tail"] {
                let cap = if key == "errors_recent" { 5 } else { 10 };
                if let Some(arr) = val.get(key).and_then(|v| v.as_array()) {
                    for item in arr.iter().take(cap) {
                        if let Some(s) = item.as_str() {
                            preview.push(s.to_string());
                        }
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
            for key in ["dirty_files", "tree"] {
                if let Some(arr) = val.get(key).and_then(|v| v.as_array()) {
                    for item in arr.iter().take(8) {
                        if let Some(s) = item.as_str() {
                            preview.push(s.to_string());
                        }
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
