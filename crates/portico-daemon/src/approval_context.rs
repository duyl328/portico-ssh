use std::path::Path;

use chrono::{Duration, Utc};
use portico_core::ai::{derive_session_label, normalize_agent_kind};
use portico_protocol::{AiActivityEntry, ApprovalContextStep, ApprovalRecord};
use serde_json::Value;
use uuid::Uuid;

use crate::state::DaemonState;
use crate::state::policy_gate::GateCallOptions;

const DEFAULT_RECENT_CONTEXT_LIMIT: usize = 3;
const FALLBACK_HOST_CONTEXT_WINDOW_MINS: i64 = 15;

/// Caller attribution extracted once at the daemon RPC boundary and scoped via
/// `CALLER_CONTEXT` so every `PolicyGate` channel inherits session provenance automatically.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct CallerAttributionContext {
    pub session_id: Option<String>,
    pub source: Option<String>,
    pub agent_kind: Option<String>,
    pub session_label: Option<String>,
    pub caller_project: Option<String>,
}

/// Snapshot attached to a pending `ApprovalRecord` at creation time.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ApprovalAttribution {
    pub session_id: Option<String>,
    pub agent_kind: Option<String>,
    pub session_label: Option<String>,
    pub caller_project: Option<String>,
    pub recent_context: Vec<ApprovalContextStep>,
}

tokio::task_local! {
    pub static CALLER_CONTEXT: CallerAttributionContext;
}

pub fn current_caller_context() -> Option<CallerAttributionContext> {
    CALLER_CONTEXT.try_with(Clone::clone).ok()
}

/// Extracts caller attribution from raw JSON RPC params (`_ai_*` fields injected by `portico mcp`
/// plus optional explicit `project`/`workspace` parameters).
pub fn extract_caller_context(params: &Value) -> CallerAttributionContext {
    let session_id = trimmed_str(params.get("_ai_session_id"));
    let source = trimmed_str(params.get("_ai_source").or_else(|| params.get("source")));
    let agent_kind = trimmed_str(params.get("_ai_agent_kind"))
        .map(|s| normalize_agent_kind(&s))
        .or_else(|| source.as_deref().map(normalize_agent_kind));
    let raw_cwd = trimmed_str(params.get("_ai_cwd"));
    let session_label = derive_session_label(
        trimmed_str(params.get("_ai_session_label")).as_deref(),
        raw_cwd.as_deref(),
        session_id.as_deref(),
    );
    let caller_project = trimmed_str(params.get("project"))
        .or_else(|| trimmed_str(params.get("workspace")))
        .or_else(|| raw_cwd.as_deref().and_then(derive_project_from_path));

    CallerAttributionContext {
        session_id,
        source,
        agent_kind,
        session_label,
        caller_project,
    }
}

/// Extracts optional `approval_id`, `source`/`_ai_source`, `task`, and `wait_approval_secs` fields
/// from raw JSON RPC params without altering shared protocol request structs.
pub fn extract_gate_options(params: &Value) -> GateCallOptions {
    let approval_id = params
        .get("approval_id")
        .and_then(Value::as_str)
        .and_then(|s| Uuid::parse_str(s).ok());
    let source = trimmed_str(params.get("source").or_else(|| params.get("_ai_source")));
    let task = trimmed_str(params.get("task"));
    let wait_approval_secs = params.get("wait_approval_secs").and_then(Value::as_u64);
    GateCallOptions {
        approval_id,
        source,
        task,
        wait_approval_secs,
    }
}

/// Captures caller attribution plus up to 3 recent meaningful steps executed in the same
/// AI session (or on the same host within 15 minutes when `session_id` is absent).
pub async fn build_approval_attribution(
    state: &DaemonState,
    host_name: &str,
    source_hint: Option<&str>,
) -> ApprovalAttribution {
    let ctx = current_caller_context().unwrap_or_default();
    let effective_source = ctx
        .source
        .as_deref()
        .or(source_hint)
        .map(str::trim)
        .filter(|s| !s.is_empty());
    let agent_kind = ctx
        .agent_kind
        .or_else(|| effective_source.map(normalize_agent_kind));

    let snap = state.ai_activity.snapshot(32).await;
    let recent_context = select_recent_context_steps(
        &snap.recent_events,
        host_name,
        ctx.session_id.as_deref(),
        DEFAULT_RECENT_CONTEXT_LIMIT,
    );

    let session_label = ctx.session_label.or_else(|| {
        ctx.session_id.as_deref().and_then(|sid| {
            snap.active_sessions
                .iter()
                .find(|s| s.session_id == sid)
                .and_then(|s| s.session_label.clone())
        })
    });

    ApprovalAttribution {
        session_id: ctx.session_id,
        agent_kind,
        session_label,
        caller_project: ctx.caller_project,
        recent_context,
    }
}

pub fn apply_attribution_to_record(rec: &mut ApprovalRecord, attr: &ApprovalAttribution) {
    if rec.session_id.is_none() {
        rec.session_id = attr.session_id.clone();
    }
    if rec.agent_kind.is_none() {
        rec.agent_kind = attr.agent_kind.clone();
    }
    if rec.session_label.is_none() {
        rec.session_label = attr.session_label.clone();
    }
    if rec.caller_project.is_none() {
        rec.caller_project = attr.caller_project.clone();
    }
    if rec.recent_context.is_empty() && !attr.recent_context.is_empty() {
        rec.recent_context = attr.recent_context.clone();
    }
}

/// Filters noisy poll/status calls and returns the last `limit` meaningful steps in
/// chronological order (oldest -> newest) so the approval HUD reads like a mini timeline.
pub(crate) fn select_recent_context_steps(
    events: &[AiActivityEntry],
    host_name: &str,
    session_id: Option<&str>,
    limit: usize,
) -> Vec<ApprovalContextStep> {
    if limit == 0 || events.is_empty() {
        return Vec::new();
    }
    let cutoff = Utc::now() - Duration::minutes(FALLBACK_HOST_CONTEXT_WINDOW_MINS);

    let mut matched: Vec<&AiActivityEntry> = if let Some(sid) = session_id {
        events
            .iter()
            .filter(|ev| ev.session_id.as_deref() == Some(sid) && is_meaningful_context_event(ev))
            .collect()
    } else {
        events
            .iter()
            .filter(|ev| {
                ev.timestamp >= cutoff
                    && ev
                        .host
                        .as_deref()
                        .is_some_and(|h| h.eq_ignore_ascii_case(host_name))
                    && is_meaningful_context_event(ev)
            })
            .collect()
    };

    // `ai_activity.snapshot` returns newest-first; take up to `limit` distinct steps and
    // reverse to chronological order (oldest -> newest).
    matched.sort_by(|a, b| b.timestamp.cmp(&a.timestamp));
    let mut out = Vec::with_capacity(limit);
    for ev in matched {
        let summary = format_context_step_summary(ev);
        if out
            .last()
            .is_some_and(|prev: &ApprovalContextStep| prev.summary == summary && prev.action == ev.action)
        {
            continue;
        }
        out.push(ApprovalContextStep {
            action: ev.action.clone(),
            summary,
            host: ev.host.clone(),
            timestamp: ev.timestamp,
        });
        if out.len() >= limit {
            break;
        }
    }
    out.reverse();
    out
}

fn is_meaningful_context_event(ev: &AiActivityEntry) -> bool {
    !matches!(
        ev.action.as_str(),
        "exec_poll"
            | "read_output"
            | "overview"
            | "inspect"
            | "tunnel_list"
            | "fs_list"
    )
}

fn format_context_step_summary(ev: &AiActivityEntry) -> String {
    if let Some(task) = ev.task.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
        return truncate_chars(task, 72);
    }
    let cmd = ev.command.trim();
    match ev.action.as_str() {
        "remote.cp" => format!("传输文件 {}", shorten_path_in_command(cmd)),
        "remote.sync" => format!("同步目录 {}", truncate_chars(cmd, 56)),
        "fs_write" => format!("写入 {}", shorten_path_in_command(cmd.strip_prefix("write ").unwrap_or(cmd))),
        "fs_patch" => format!("修改 {}", shorten_path_in_command(cmd.strip_prefix("patch ").unwrap_or(cmd))),
        "fs_read" => format!("读取 {}", shorten_path_in_command(cmd.strip_prefix("read ").unwrap_or(cmd))),
        "exec" | "exec_start" => truncate_chars(cmd, 64),
        other => format!("{other}: {}", truncate_chars(cmd, 52)),
    }
}

fn shorten_path_in_command(raw: &str) -> String {
    if let Some((_, rhs)) = raw.split_once("<->") {
        let target = rhs.trim();
        if let Some(name) = Path::new(target).file_name().and_then(|s| s.to_str()) {
            return name.to_string();
        }
    }
    let token = raw.split_whitespace().next().unwrap_or(raw);
    if let Some(name) = Path::new(token).file_name().and_then(|s| s.to_str())
        && !name.is_empty()
        && token.contains('/')
    {
        return name.to_string();
    }
    truncate_chars(raw, 56)
}

fn derive_project_from_path(raw: &str) -> Option<String> {
    let trimmed = raw.trim().trim_end_matches(['/', '\\']);
    if trimmed.is_empty() {
        return None;
    }
    let name = Path::new(trimmed).file_name()?.to_str()?.trim();
    if name.is_empty() || matches!(name, "Users" | "home" | "root" | "tmp" | "var") {
        return None;
    }
    Some(name.to_string())
}

fn trimmed_str(val: Option<&Value>) -> Option<String> {
    val.and_then(Value::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
}

fn truncate_chars(input: &str, max_chars: usize) -> String {
    let mut chars = input.chars();
    let head: String = chars.by_ref().take(max_chars).collect();
    if chars.next().is_some() {
        format!("{head}…")
    } else {
        head
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use portico_protocol::RiskLevel;
    use serde_json::json;

    fn sample_event(
        session_id: &str,
        host: &str,
        action: &str,
        command: &str,
        task: Option<&str>,
        secs_ago: i64,
    ) -> AiActivityEntry {
        AiActivityEntry {
            id: Uuid::new_v4(),
            timestamp: Utc::now() - Duration::seconds(secs_ago),
            session_id: Some(session_id.into()),
            source: "antigravity-client".into(),
            agent_kind: Some("antigravity".into()),
            session_label: Some("#731edb".into()),
            task: task.map(str::to_string),
            host: Some(host.into()),
            action: action.into(),
            command: command.into(),
            risk: RiskLevel::Controlled,
            status: "ok".into(),
            duration_ms: 100,
            result_summary: "ok".into(),
            result_preview: Vec::new(),
            output_ref: None,
        }
    }

    #[test]
    fn extract_caller_context_prefers_explicit_project_and_normalizes_agent() {
        let params = json!({
            "_ai_source": "antigravity-client",
            "_ai_agent_kind": "antigravity",
            "_ai_session_id": "ai_731edb07",
            "_ai_cwd": "/srv/work/portico-ssh",
            "project": "music-ios"
        });
        let ctx = extract_caller_context(&params);
        assert_eq!(ctx.session_id.as_deref(), Some("ai_731edb07"));
        assert_eq!(ctx.agent_kind.as_deref(), Some("antigravity"));
        assert_eq!(ctx.caller_project.as_deref(), Some("music-ios"));
        assert!(ctx.session_label.is_some());
    }

    #[test]
    fn select_recent_context_steps_filters_polls_and_orders_chronologically() {
        let events = vec![
            sample_event("s1", "macmini", "exec_poll", "poll job_1", None, 5),
            sample_event(
                "s1",
                "macmini",
                "fs_write",
                "write /opt/runner/Library/LaunchAgents/org.gitea.runner.plist",
                Some("Write org.gitea.runner LaunchAgent plist on macmini"),
                10,
            ),
            sample_event(
                "s1",
                "macmini",
                "fs_write",
                "write /opt/runner/gitea-runner/config.yaml",
                Some("Write gitea-runner config.yaml on macmini"),
                20,
            ),
            sample_event(
                "s1",
                "macmini",
                "remote.cp",
                "cp upload /tmp/gitea-runner <-> /opt/runner/gitea-runner/gitea-runner",
                None,
                30,
            ),
            sample_event("s2", "macmini", "exec", "echo other session", None, 2),
        ];

        let steps = select_recent_context_steps(&events, "macmini", Some("s1"), 3);
        assert_eq!(steps.len(), 3);
        assert_eq!(steps[0].action, "remote.cp");
        assert!(steps[0].summary.contains("gitea-runner"));
        assert_eq!(steps[1].summary, "Write gitea-runner config.yaml on macmini");
        assert_eq!(
            steps[2].summary,
            "Write org.gitea.runner LaunchAgent plist on macmini"
        );
    }
}
