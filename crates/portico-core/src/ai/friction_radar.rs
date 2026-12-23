use std::collections::{HashMap, HashSet, VecDeque};

use chrono::{DateTime, Duration, Utc};

use super::command_distiller::{
    base_tool_name, contains_sensitive_or_ephemeral, is_env_assignment, normalize_whitespace,
    strip_outer_quotes, tokenize_shell,
};

pub const FRICTION_WINDOW_SECS: i64 = 600; // 10 minutes
const MAX_FAILURES_PER_BUCKET: usize = 32;
const MAX_BUCKETS: usize = 128;

#[derive(Debug, Clone, Hash, PartialEq, Eq)]
pub struct FrictionBucketKey {
    pub session_id: String,
    pub host: String,
    pub workspace: String,
}

impl FrictionBucketKey {
    pub fn new(session_id: Option<&str>, host: Option<&str>, workspace: Option<&str>) -> Self {
        Self {
            session_id: session_id
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .unwrap_or("default")
                .to_string(),
            host: host
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .unwrap_or("unknown")
                .to_ascii_lowercase(),
            workspace: workspace
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .unwrap_or("-")
                .to_ascii_lowercase(),
        }
    }
}

#[derive(Debug, Clone)]
struct FailedAttempt {
    timestamp: DateTime<Utc>,
    tool_prefix: String,
    norm_tokens: HashSet<String>,
    shell_friction_bonus: u32,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct FrictionMatch {
    pub prevented_retries: u32,
    pub shell_friction_bonus: u32,
}

/// Sliding-window tracker correlating `failed_attempt(1..k) -> final_success` within the same
/// `(session_id, host, workspace)` bucket over 10 minutes.
#[derive(Debug, Default)]
pub struct FrictionRadar {
    buckets: HashMap<FrictionBucketKey, VecDeque<FailedAttempt>>,
}

impl FrictionRadar {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn record_failure(
        &mut self,
        key: FrictionBucketKey,
        command: &str,
        exit_code: Option<i64>,
        error_text: &str,
        now: DateTime<Utc>,
    ) {
        let norm = normalize_whitespace(command);
        if norm.is_empty() || contains_sensitive_or_ephemeral(&norm) {
            return;
        }
        let bonus = score_shell_friction(exit_code, error_text);
        let attempt = FailedAttempt {
            timestamp: now,
            tool_prefix: extract_tool_prefix(&norm),
            norm_tokens: normalized_token_set(&norm),
            shell_friction_bonus: bonus,
        };

        if self.buckets.len() >= MAX_BUCKETS && !self.buckets.contains_key(&key) {
            self.prune_all(now);
            if self.buckets.len() >= MAX_BUCKETS {
                if let Some(oldest_key) = self
                    .buckets
                    .iter()
                    .min_by_key(|(_, q)| q.back().map(|a| a.timestamp))
                    .map(|(k, _)| k.clone())
                {
                    self.buckets.remove(&oldest_key);
                }
            }
        }

        let queue = self.buckets.entry(key).or_default();
        prune_queue(queue, now);
        if queue.len() >= MAX_FAILURES_PER_BUCKET {
            queue.pop_front();
        }
        queue.push_back(attempt);
    }

    /// Correlates a successful command against prior failed attempts in the same bucket,
    /// consuming matched failures so they are counted once.
    pub fn correlate_success(
        &mut self,
        key: &FrictionBucketKey,
        command: &str,
        now: DateTime<Utc>,
    ) -> FrictionMatch {
        let Some(queue) = self.buckets.get_mut(key) else {
            return FrictionMatch::default();
        };
        prune_queue(queue, now);
        if queue.is_empty() {
            return FrictionMatch::default();
        }

        let norm = normalize_whitespace(command);
        let success_tool = extract_tool_prefix(&norm);
        let success_tokens = normalized_token_set(&norm);

        let mut remaining = VecDeque::with_capacity(queue.len());
        let mut prevented_retries = 0u32;
        let mut shell_friction_bonus = 0u32;

        while let Some(attempt) = queue.pop_front() {
            let related = (!success_tool.is_empty() && attempt.tool_prefix == success_tool)
                || jaccard_similarity(&attempt.norm_tokens, &success_tokens) >= 0.35;
            if related {
                prevented_retries = prevented_retries.saturating_add(1);
                shell_friction_bonus =
                    shell_friction_bonus.saturating_add(attempt.shell_friction_bonus);
            } else {
                remaining.push_back(attempt);
            }
        }
        *queue = remaining;

        FrictionMatch {
            prevented_retries,
            shell_friction_bonus,
        }
    }

    fn prune_all(&mut self, now: DateTime<Utc>) {
        self.buckets.retain(|_, q| {
            prune_queue(q, now);
            !q.is_empty()
        });
    }
}

/// Evaluates shell-friction bonus points for a failed execution based on error output and exit code.
pub fn score_shell_friction(exit_code: Option<i64>, error_text: &str) -> u32 {
    let lower = error_text.to_ascii_lowercase();
    let mut bonus = 0u32;
    if lower.contains("parsererror")
        || lower.contains("clixml")
        || lower.contains("commandnotfound")
        || lower.contains("is not recognized as")
        || lower.contains("command not found")
        || lower.contains("running scripts is disabled")
    {
        bonus += 2;
    }
    if lower.contains("syntax error")
        || lower.contains("unexpected eof")
        || lower.contains("unterminated")
        || lower.contains("missing closing")
        || lower.contains("missingendquote")
        || lower.contains("utf-8")
        || lower.contains("utf8")
        || lower.contains("gbk")
        || lower.contains("encoding")
        || lower.contains("invaliddata")
    {
        bonus += 2;
    }
    if exit_code.map(|c| c != 0).unwrap_or(false) {
        bonus += 1;
    }
    bonus
}

fn prune_queue(queue: &mut VecDeque<FailedAttempt>, now: DateTime<Utc>) {
    let cutoff = now - Duration::seconds(FRICTION_WINDOW_SECS);
    queue.retain(|a| a.timestamp >= cutoff);
}

fn extract_tool_prefix(cmd: &str) -> String {
    for tok in tokenize_shell(cmd) {
        let unq = strip_outer_quotes(&tok).to_ascii_lowercase();
        if matches!(unq.as_str(), "sudo" | "env" | "command" | "nohup" | "&&" | "||" | "|" | ";")
            || is_env_assignment(&unq)
        {
            continue;
        }
        return base_tool_name(&unq);
    }
    String::new()
}

fn normalized_token_set(cmd: &str) -> HashSet<String> {
    tokenize_shell(cmd)
        .into_iter()
        .map(|t| strip_outer_quotes(&t).to_ascii_lowercase())
        .filter(|t| t.len() >= 2 && !matches!(t.as_str(), "&&" | "||" | "sudo" | "env"))
        .collect()
}

fn jaccard_similarity(a: &HashSet<String>, b: &HashSet<String>) -> f64 {
    if a.is_empty() || b.is_empty() {
        return 0.0;
    }
    let inter = a.intersection(b).count() as f64;
    let union = a.union(b).count() as f64;
    if union == 0.0 { 0.0 } else { inter / union }
}
