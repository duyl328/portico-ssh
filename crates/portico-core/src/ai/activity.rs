use std::collections::{HashMap, VecDeque};
use std::path::PathBuf;

use chrono::Utc;
use portico_protocol::{AiActivityEntry, AiActivitySnapshot, AiClientSession};
use serde::{Deserialize, Serialize};
use tokio::sync::Mutex;
use uuid::Uuid;

use crate::ai::attribution::{derive_session_label, normalize_agent_kind};
use crate::paths::atomic_write_file;

const MAX_ACTIVITY_EVENTS: usize = 120;
const MAX_COMMAND_COUNTS: usize = 400;
const MAX_PREVIEW_LINES: usize = 18;
const MAX_PREVIEW_LINE_CHARS: usize = 200;
const SESSION_STALE_SECS: i64 = 180; // 3 min without heartbeat or calls
const ACTIVITY_STORE_VERSION: u32 = 1;

#[derive(Debug, Clone, Serialize, Deserialize)]
struct PersistedActivity {
    version: u32,
    total_calls: u64,
    #[serde(default)]
    events: Vec<AiActivityEntry>,
    #[serde(default)]
    command_counts: HashMap<String, u32>,
}

#[derive(Default)]
struct ActivityInner {
    sessions: HashMap<String, AiClientSession>,
    events: VecDeque<AiActivityEntry>,
    total_calls: u64,
    command_counts: HashMap<String, u32>,
}

/// Tracker for live MCP/CLI AI sessions, persisted audited AI tool invocations
/// (capturing both what the AI invoked and a concise preview of what it received back),
/// and command frequency counters used for automatic snippet distillation.
#[derive(Default)]
pub struct AiActivityTracker {
    path: Option<PathBuf>,
    inner: Mutex<ActivityInner>,
}

impl AiActivityTracker {
    pub fn new() -> Self {
        Self::default()
    }

    /// Loads persisted AI activity history & command frequency counters from disk.
    /// Gracefully starts empty if the file does not exist or cannot be parsed.
    pub fn load(path: PathBuf) -> Self {
        let mut inner = ActivityInner::default();
        if let Ok(raw) = std::fs::read_to_string(&path) {
            if let Ok(doc) = serde_json::from_str::<PersistedActivity>(&raw) {
                inner.total_calls = doc.total_calls;
                let mut events = doc.events;
                if events.len() > MAX_ACTIVITY_EVENTS {
                    let drop_n = events.len() - MAX_ACTIVITY_EVENTS;
                    events.drain(0..drop_n);
                }
                for ev in &mut events {
                    if ev.agent_kind.is_none() {
                        ev.agent_kind = Some(normalize_agent_kind(&ev.source));
                    }
                    if ev.session_label.is_none() {
                        ev.session_label =
                            derive_session_label(None, None, ev.session_id.as_deref());
                    }
                }
                inner.events = events.into();
                inner.command_counts = doc.command_counts;
            }
        }
        Self {
            path: Some(path),
            inner: Mutex::new(inner),
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn register_session(
        &self,
        client_name: String,
        client_version: Option<String>,
        agent_kind: Option<String>,
        session_label: Option<String>,
        cwd: Option<String>,
        transport: String,
        pid: Option<u32>,
    ) -> AiClientSession {
        let now = Utc::now();
        let id = format!("ai_{}", &Uuid::new_v4().simple().to_string()[..8]);
        let resolved_name = if client_name.trim().is_empty() {
            "AI Client".to_string()
        } else {
            client_name.trim().to_string()
        };
        let resolved_kind = agent_kind
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(normalize_agent_kind)
            .unwrap_or_else(|| normalize_agent_kind(&resolved_name));
        let cleaned_cwd = cwd.map(|s| s.trim().to_string()).filter(|s| !s.is_empty());
        let resolved_label = derive_session_label(
            session_label.as_deref(),
            cleaned_cwd.as_deref(),
            Some(&id),
        );
        let session = AiClientSession {
            session_id: id.clone(),
            client_name: resolved_name,
            client_version: client_version.filter(|s| !s.trim().is_empty()),
            agent_kind: Some(resolved_kind),
            session_label: resolved_label,
            cwd: cleaned_cwd,
            transport,
            pid,
            connected_at: now,
            last_seen_at: now,
            last_host: None,
            call_count: 0,
        };
        let mut guard = self.inner.lock().await;
        prune_stale_sessions(&mut guard.sessions);
        guard.sessions.insert(id, session.clone());
        session
    }

    pub async fn heartbeat(&self, session_id: &str, last_host: Option<&str>) {
        let mut guard = self.inner.lock().await;
        prune_stale_sessions(&mut guard.sessions);
        if let Some(sess) = guard.sessions.get_mut(session_id) {
            sess.last_seen_at = Utc::now();
            if let Some(h) = last_host {
                if !h.is_empty() {
                    sess.last_host = Some(h.to_string());
                }
            }
        }
    }

    pub async fn unregister_session(&self, session_id: &str) {
        self.inner.lock().await.sessions.remove(session_id);
    }

    pub async fn record_event(&self, mut entry: AiActivityEntry) {
        if entry.result_preview.len() > MAX_PREVIEW_LINES {
            let omitted = entry.result_preview.len() - (MAX_PREVIEW_LINES - 1);
            entry.result_preview.truncate(MAX_PREVIEW_LINES - 1);
            entry
                .result_preview
                .push(format!("... (+{omitted} more lines)"));
        }
        for line in &mut entry.result_preview {
            if line.chars().count() > MAX_PREVIEW_LINE_CHARS {
                let mut clipped: String = line.chars().take(MAX_PREVIEW_LINE_CHARS - 1).collect();
                clipped.push('…');
                *line = clipped;
            }
        }

        let mut guard = self.inner.lock().await;
        prune_stale_sessions(&mut guard.sessions);
        guard.total_calls += 1;

        if let Some(ref sid) = entry.session_id {
            if let Some(sess) = guard.sessions.get_mut(sid) {
                sess.last_seen_at = entry.timestamp;
                sess.call_count += 1;
                if let Some(ref h) = entry.host {
                    sess.last_host = Some(h.clone());
                }
                if entry.agent_kind.is_none() {
                    entry.agent_kind = sess.agent_kind.clone();
                }
                if entry.session_label.is_none() {
                    entry.session_label = sess.session_label.clone();
                }
            }
        }
        if entry.agent_kind.is_none() {
            entry.agent_kind = Some(normalize_agent_kind(&entry.source));
        }
        if entry.session_label.is_none() {
            entry.session_label = derive_session_label(None, None, entry.session_id.as_deref());
        }

        if guard.events.len() >= MAX_ACTIVITY_EVENTS {
            guard.events.pop_front();
        }
        guard.events.push_back(entry);
        self.persist_locked(&guard);
    }

    /// Increments the persisted execution counter for a normalized command and returns the new count.
    pub async fn increment_command_count(&self, normalized_cmd: &str) -> u32 {
        let mut guard = self.inner.lock().await;
        if guard.command_counts.len() >= MAX_COMMAND_COUNTS
            && !guard.command_counts.contains_key(normalized_cmd)
        {
            if let Some(evict_key) = guard
                .command_counts
                .iter()
                .min_by_key(|(_, v)| **v)
                .map(|(k, _)| k.clone())
            {
                guard.command_counts.remove(&evict_key);
            }
        }
        let count = guard
            .command_counts
            .entry(normalized_cmd.to_string())
            .and_modify(|c| *c = c.saturating_add(1))
            .or_insert(1);
        let new_count = *count;
        self.persist_locked(&guard);
        new_count
    }

    pub async fn snapshot(&self, limit: usize) -> AiActivitySnapshot {
        let mut guard = self.inner.lock().await;
        prune_stale_sessions(&mut guard.sessions);
        let mut sessions: Vec<AiClientSession> = guard.sessions.values().cloned().collect();
        sessions.sort_by_key(|s| std::cmp::Reverse(s.last_seen_at));

        let cap = limit.clamp(1, MAX_ACTIVITY_EVENTS);
        let recent_events: Vec<AiActivityEntry> = guard
            .events
            .iter()
            .rev()
            .take(cap)
            .cloned()
            .collect();

        AiActivitySnapshot {
            active_sessions: sessions,
            recent_events,
            total_calls: guard.total_calls,
        }
    }

    pub async fn clear_events(&self) {
        let mut guard = self.inner.lock().await;
        guard.events.clear();
        self.persist_locked(&guard);
    }

    fn persist_locked(&self, guard: &ActivityInner) {
        let Some(ref path) = self.path else {
            return;
        };
        let doc = PersistedActivity {
            version: ACTIVITY_STORE_VERSION,
            total_calls: guard.total_calls,
            events: guard.events.iter().cloned().collect(),
            command_counts: guard.command_counts.clone(),
        };
        if let Ok(bytes) = serde_json::to_vec(&doc) {
            let _ = atomic_write_file(path, &bytes, true);
        }
    }
}

fn prune_stale_sessions(sessions: &mut HashMap<String, AiClientSession>) {
    let now = Utc::now();
    sessions.retain(|_, s| {
        let idle = now.signed_duration_since(s.last_seen_at).num_seconds();
        if idle > SESSION_STALE_SECS {
            return false;
        }
        if let Some(pid) = s.pid {
            if !is_pid_alive(pid) {
                return false;
            }
        }
        true
    });
}

#[cfg(unix)]
fn is_pid_alive(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }
    unsafe extern "C" {
        fn kill(pid: i32, sig: i32) -> i32;
    }
    // `kill(pid, 0)` returns 0 if process exists and is signalable;
    // EPERM (1 on macOS/Linux) means it exists under another user.
    let rc = unsafe { kill(pid as i32, 0) };
    if rc == 0 {
        return true;
    }
    std::io::Error::last_os_error().raw_os_error() == Some(1)
}

#[cfg(windows)]
fn is_pid_alive(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }
    const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;
    const STILL_ACTIVE: u32 = 259;
    const ERROR_ACCESS_DENIED: u32 = 5;

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn OpenProcess(desired_access: u32, inherit_handle: i32, process_id: u32) -> *mut core::ffi::c_void;
        fn GetExitCodeProcess(process: *mut core::ffi::c_void, exit_code: *mut u32) -> i32;
        fn CloseHandle(object: *mut core::ffi::c_void) -> i32;
        fn GetLastError() -> u32;
    }

    unsafe {
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if handle.is_null() {
            // Access denied implies the PID exists under a more privileged account.
            return GetLastError() == ERROR_ACCESS_DENIED;
        }
        let mut exit_code: u32 = 0;
        let ok = GetExitCodeProcess(handle, &mut exit_code);
        CloseHandle(handle);
        ok != 0 && exit_code == STILL_ACTIVE
    }
}

#[cfg(not(any(unix, windows)))]
fn is_pid_alive(_pid: u32) -> bool {
    true
}

#[cfg(test)]
mod tests {
    use portico_protocol::RiskLevel;

    use super::*;

    #[tokio::test]
    async fn tracks_sessions_and_bounded_newest_first_events() {
        let tracker = AiActivityTracker::new();
        let sess = tracker
            .register_session(
                "codex-cli".into(),
                Some("0.179".into()),
                Some("codex".into()),
                Some("portico-ssh".into()),
                Some("/Users/dev/code/portico-ssh".into()),
                "mcp".into(),
                Some(std::process::id()),
            )
            .await;

        for i in 0..90 {
            tracker
                .record_event(AiActivityEntry {
                    id: Uuid::new_v4(),
                    timestamp: Utc::now(),
                    session_id: Some(sess.session_id.clone()),
                    source: "codex-cli".into(),
                    agent_kind: None,
                    session_label: None,
                    task: Some(format!("task-{i}")),
                    host: Some("mt6000".into()),
                    action: "exec".into(),
                    command: format!("cmd-{i}"),
                    risk: RiskLevel::ReadOnly,
                    status: "ok".into(),
                    duration_ms: 12,
                    result_summary: "ok".into(),
                    result_preview: vec![format!("out-{i}")],
                    output_ref: None,
                })
                .await;
        }

        let snap = tracker.snapshot(50).await;
        assert_eq!(snap.active_sessions.len(), 1);
        assert_eq!(snap.active_sessions[0].call_count, 90);
        assert_eq!(snap.active_sessions[0].agent_kind.as_deref(), Some("codex"));
        assert_eq!(snap.active_sessions[0].session_label.as_deref(), Some("portico-ssh"));
        assert_eq!(snap.active_sessions[0].last_host.as_deref(), Some("mt6000"));
        assert_eq!(snap.recent_events.len(), 50);
        assert_eq!(snap.recent_events[0].command, "cmd-89");
        assert_eq!(snap.recent_events[0].agent_kind.as_deref(), Some("codex"));
        assert_eq!(snap.recent_events[0].session_label.as_deref(), Some("portico-ssh"));
        assert_eq!(snap.recent_events[0].task.as_deref(), Some("task-89"));
        assert_eq!(snap.total_calls, 90);

        tracker.unregister_session(&sess.session_id).await;
        let snap2 = tracker.snapshot(10).await;
        assert!(snap2.active_sessions.is_empty());
    }

    #[tokio::test]
    async fn persists_events_and_command_counts_across_reload() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("ai_activity.json");

        let tracker = AiActivityTracker::load(file.clone());
        tracker
            .record_event(AiActivityEntry {
                id: Uuid::new_v4(),
                timestamp: Utc::now(),
                session_id: None,
                source: "mcp".into(),
                agent_kind: None,
                session_label: None,
                task: None,
                host: Some("gpu-box".into()),
                action: "exec".into(),
                command: "df -h / && free -h".into(),
                risk: RiskLevel::ReadOnly,
                status: "ok".into(),
                duration_ms: 42,
                result_summary: "ok".into(),
                result_preview: vec!["Filesystem Size Used".into()],
                output_ref: None,
            })
            .await;
        assert_eq!(tracker.increment_command_count("df -h / && free -h").await, 1);
        assert_eq!(tracker.increment_command_count("df -h / && free -h").await, 2);

        let reloaded = AiActivityTracker::load(file);
        let snap = reloaded.snapshot(10).await;
        assert_eq!(snap.total_calls, 1);
        assert_eq!(snap.recent_events.len(), 1);
        assert_eq!(snap.recent_events[0].command, "df -h / && free -h");
        assert_eq!(reloaded.increment_command_count("df -h / && free -h").await, 3);
    }

    #[tokio::test]
    async fn backfills_agent_kind_and_session_label_for_legacy_persisted_events() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("ai_activity.json");
        let legacy_json = r#"{
          "version": 1,
          "total_calls": 2,
          "events": [
            {
              "id": "11111111-1111-1111-1111-111111111111",
              "timestamp": "2026-12-20T08:00:00Z",
              "session_id": "ai_deadbeef",
              "source": "Claude Desktop",
              "host": "5090",
              "action": "exec",
              "command": "nvidia-smi",
              "risk": "read_only",
              "status": "ok",
              "duration_ms": 20,
              "result_summary": "ok"
            },
            {
              "id": "22222222-2222-2222-2222-222222222222",
              "timestamp": "2026-12-20T08:01:00Z",
              "session_id": null,
              "source": "cli-ai",
              "host": "5090",
              "action": "overview",
              "command": "overview",
              "risk": "read_only",
              "status": "ok",
              "duration_ms": 5,
              "result_summary": "1/1 online"
            }
          ],
          "command_counts": {}
        }"#;
        std::fs::write(&file, legacy_json).unwrap();

        let reloaded = AiActivityTracker::load(file);
        let snap = reloaded.snapshot(10).await;
        assert_eq!(snap.recent_events.len(), 2);
        // Newest-first order
        assert_eq!(snap.recent_events[0].agent_kind.as_deref(), Some("cli"));
        assert_eq!(snap.recent_events[0].session_label, None);
        assert_eq!(snap.recent_events[1].agent_kind.as_deref(), Some("claude-code"));
        assert_eq!(snap.recent_events[1].session_label.as_deref(), Some("#deadbe"));
    }
}
