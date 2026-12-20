use std::collections::{HashMap, VecDeque};

use chrono::Utc;
use portico_protocol::{AiActivityEntry, AiActivitySnapshot, AiClientSession};
use tokio::sync::Mutex;
use uuid::Uuid;

const MAX_ACTIVITY_EVENTS: usize = 80;
const MAX_PREVIEW_LINES: usize = 18;
const MAX_PREVIEW_LINE_CHARS: usize = 200;
const SESSION_STALE_SECS: i64 = 180; // 3 min without heartbeat or calls

#[derive(Default)]
struct ActivityInner {
    sessions: HashMap<String, AiClientSession>,
    events: VecDeque<AiActivityEntry>,
    total_calls: u64,
}

/// In-memory tracker for live MCP/CLI AI sessions and recent audited AI tool invocations
/// (capturing both what the AI invoked and a concise preview of what it received back).
#[derive(Default)]
pub struct AiActivityTracker {
    inner: Mutex<ActivityInner>,
}

impl AiActivityTracker {
    pub fn new() -> Self {
        Self::default()
    }

    pub async fn register_session(
        &self,
        client_name: String,
        client_version: Option<String>,
        transport: String,
        pid: Option<u32>,
    ) -> AiClientSession {
        let now = Utc::now();
        let id = format!("ai_{}", &Uuid::new_v4().simple().to_string()[..8]);
        let session = AiClientSession {
            session_id: id.clone(),
            client_name: if client_name.trim().is_empty() {
                "AI Client".into()
            } else {
                client_name.trim().to_string()
            },
            client_version: client_version.filter(|s| !s.trim().is_empty()),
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
            }
        }

        if guard.events.len() >= MAX_ACTIVITY_EVENTS {
            guard.events.pop_front();
        }
        guard.events.push_back(entry);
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
        self.inner.lock().await.events.clear();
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

#[cfg(not(unix))]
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
        assert_eq!(snap.active_sessions[0].last_host.as_deref(), Some("mt6000"));
        assert_eq!(snap.recent_events.len(), 50);
        assert_eq!(snap.recent_events[0].command, "cmd-89");
        assert_eq!(snap.total_calls, 90);

        tracker.unregister_session(&sess.session_id).await;
        let snap2 = tracker.snapshot(10).await;
        assert!(snap2.active_sessions.is_empty());
    }
}
