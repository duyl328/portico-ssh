use std::collections::VecDeque;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::Path;

use chrono::{Duration, Local, NaiveDate};
use portico_protocol::{DailyStats, StatsSummaryReport, TelemetryConfig, TelemetryLogEntry};

use crate::CoreResult;
use crate::paths::atomic_write_file;

pub(crate) const MAX_DAILY_LOG_BYTES: u64 = 30 * 1024 * 1024; // 30 MiB per day cap

/// Offline helper so `portico stats` works even when `porticod` is stopped.
pub fn load_offline_summary(stats_dir: &Path, logs_dir: &Path, days: usize) -> StatsSummaryReport {
    let clamped = days.clamp(1, 30);
    let loaded = load_recent_days(stats_dir, clamped);
    let aggregate = aggregate_days(&loaded);
    StatsSummaryReport {
        days_requested: clamped,
        daemon_online: false,
        live_rss_mb: 0,
        active_tunnels: 0,
        live_pool: aggregate.ssh_pool.clone(),
        aggregate,
        days: loaded,
        stats_dir: stats_dir.to_string_lossy().to_string(),
        logs_dir: logs_dir.to_string_lossy().to_string(),
    }
}

pub fn read_logs_from_dir(
    logs_dir: &Path,
    date: Option<&str>,
    level_filter: Option<&str>,
    limit: usize,
) -> Vec<TelemetryLogEntry> {
    let dates: Vec<String> = match date {
        Some(d) => vec![d.to_string()],
        None => {
            let today = Local::now().date_naive();
            vec![
                (today - Duration::days(1)).format("%Y-%m-%d").to_string(),
                today.format("%Y-%m-%d").to_string(),
            ]
        }
    };
    let level_needle = level_filter.map(|l| l.to_ascii_lowercase());
    let mut matched: Vec<TelemetryLogEntry> = Vec::new();
    for target_date in dates {
        let path = logs_dir.join(format!("porticod-{target_date}.jsonl"));
        let Ok(raw) = fs::read_to_string(&path) else {
            continue;
        };
        for line in raw.lines() {
            let Ok(entry) = serde_json::from_str::<TelemetryLogEntry>(line) else {
                continue;
            };
            let matches_level = level_needle
                .as_deref()
                .map(|want| entry.level.eq_ignore_ascii_case(want))
                .unwrap_or(true);
            if matches_level {
                matched.push(entry);
            }
        }
    }
    let max = limit.clamp(1, 1000);
    if matched.len() > max {
        matched = matched.split_off(matched.len() - max);
    }
    matched
}

pub fn current_process_rss_mb() -> u64 {
    #[cfg(target_os = "linux")]
    {
        if let Ok(status) = fs::read_to_string("/proc/self/status") {
            for line in status.lines() {
                if let Some(rest) = line.strip_prefix("VmRSS:") {
                    if let Some(kb) = rest
                        .split_whitespace()
                        .next()
                        .and_then(|s| s.parse::<u64>().ok())
                    {
                        return kb / 1024;
                    }
                }
            }
        }
        0
    }
    #[cfg(target_os = "macos")]
    {
        let pid = std::process::id().to_string();
        std::process::Command::new("ps")
            .args(["-o", "rss=", "-p", &pid])
            .output()
            .ok()
            .and_then(|o| String::from_utf8(o.stdout).ok())
            .and_then(|s| s.trim().parse::<u64>().ok())
            .map(|kb| kb / 1024)
            .unwrap_or(0)
    }
    #[cfg(target_os = "windows")]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        let pid = std::process::id();
        let output = std::process::Command::new("tasklist")
            .args(["/FI", &format!("PID eq {pid}"), "/FO", "CSV", "/NH"])
            .creation_flags(CREATE_NO_WINDOW)
            .output()
            .ok();
        if let Some(o) = output {
            let text = String::from_utf8_lossy(&o.stdout);
            return parse_tasklist_csv_rss_mb(&text);
        }
        0
    }
    #[cfg(not(any(target_os = "linux", target_os = "macos", target_os = "windows")))]
    {
        0
    }
}

#[allow(dead_code)]
pub(crate) fn parse_tasklist_csv_rss_mb(text: &str) -> u64 {
    if let Some(line) = text.lines().find(|l| !l.trim().is_empty()) {
        let last_col = line.rsplit("\",\"").next().unwrap_or(line);
        let digits: String = last_col.chars().filter(|c| c.is_ascii_digit()).collect();
        if let Ok(kb) = digits.parse::<u64>() {
            return kb / 1024;
        }
    }
    0
}

pub(crate) fn today_date_string() -> String {
    Local::now().format("%Y-%m-%d").to_string()
}

pub(crate) fn load_day_file(stats_dir: &Path, date: &str) -> Option<DailyStats> {
    let path = stats_dir.join(format!("{date}.json"));
    let raw = fs::read_to_string(path).ok()?;
    serde_json::from_str(&raw).ok()
}

pub(crate) fn write_day_file(stats_dir: &Path, stats: &DailyStats) -> CoreResult<()> {
    let path = stats_dir.join(format!("{}.json", stats.date));
    let bytes = serde_json::to_vec_pretty(stats)?;
    atomic_write_file(&path, &bytes, true)
}

pub(crate) fn load_recent_days(stats_dir: &Path, days: usize) -> Vec<DailyStats> {
    let today = Local::now().date_naive();
    let mut out = Vec::new();
    for offset in (0..days).rev() {
        let d = (today - Duration::days(offset as i64))
            .format("%Y-%m-%d")
            .to_string();
        if let Some(day) = load_day_file(stats_dir, &d) {
            out.push(day);
        }
    }
    out
}

pub(crate) fn aggregate_days(days: &[DailyStats]) -> DailyStats {
    let label = match (days.first(), days.last()) {
        (Some(a), Some(b)) if a.date != b.date => format!("{}..{}", a.date, b.date),
        (Some(a), _) => a.date.clone(),
        _ => today_date_string(),
    };
    let mut agg = DailyStats::new(label);
    for d in days {
        agg.daemon_starts += d.daemon_starts;
        agg.peak_rss_mb = agg.peak_rss_mb.max(d.peak_rss_mb);
        agg.dropped_events += d.dropped_events;
        agg.total_rpc_calls += d.total_rpc_calls;
        agg.total_rpc_errors += d.total_rpc_errors;
        agg.slow_rpc_calls += d.slow_rpc_calls;
        for (k, v) in &d.methods {
            let entry = agg.methods.entry(k.clone()).or_default();
            entry.calls += v.calls;
            entry.errors += v.errors;
            entry.latency.merge_from(&v.latency);
        }
        for (k, v) in &d.errors_by_code {
            *agg.errors_by_code.entry(k.clone()).or_insert(0) += *v;
        }
        for (k, v) in &d.hosts {
            let entry = agg.hosts.entry(k.clone()).or_default();
            entry.probes += v.probes;
            entry.probe_errors += v.probe_errors;
            entry.probe_total_ms += v.probe_total_ms;
            entry.max_probe_ms = entry.max_probe_ms.max(v.max_probe_ms);
            entry.execs += v.execs;
            entry.exec_errors += v.exec_errors;
            entry.connects += v.connects;
            if v.last_error.is_some() {
                entry.last_error = v.last_error.clone();
            }
        }
        agg.ssh_pool.reuse_hits += d.ssh_pool.reuse_hits;
        agg.ssh_pool.new_handshakes += d.ssh_pool.new_handshakes;
        agg.ssh_pool.reconnects += d.ssh_pool.reconnects;
        agg.ssh_pool.active_sessions = d.ssh_pool.active_sessions;

        for (k, v) in &d.ai.calls_by_source {
            *agg.ai.calls_by_source.entry(k.clone()).or_insert(0) += *v;
        }
        agg.ai.compactions += d.ai.compactions;
        agg.ai.raw_bytes += d.ai.raw_bytes;
        agg.ai.compacted_bytes += d.ai.compacted_bytes;
        agg.ai.saved_bytes += d.ai.saved_bytes;
        agg.ai.estimated_tokens_saved += d.ai.estimated_tokens_saved;
        agg.ai.spikes_detected += d.ai.spikes_detected;
        agg.ai.output_pages_read += d.ai.output_pages_read;
        agg.ai.approvals_pending += d.ai.approvals_pending;
        agg.ai.approvals_approved += d.ai.approvals_approved;
        agg.ai.approvals_rejected += d.ai.approvals_rejected;

        agg.client.cold_starts += d.client.cold_starts;
        agg.client.cold_start_total_ms += d.client.cold_start_total_ms;
        agg.client.max_cold_start_ms = agg.client.max_cold_start_ms.max(d.client.max_cold_start_ms);
        agg.client.ui_errors += d.client.ui_errors;
        for (k, v) in &d.client.custom_events {
            *agg.client.custom_events.entry(k.clone()).or_insert(0) += *v;
        }
    }
    let total_ssh = agg.ssh_pool.reuse_hits + agg.ssh_pool.new_handshakes;
    agg.ssh_pool.hit_rate_pct = if total_ssh == 0 {
        0.0
    } else {
        ((agg.ssh_pool.reuse_hits as f64 / total_ssh as f64) * 1000.0).round() as f32 / 10.0
    };
    agg
}

pub(crate) fn append_log_entry(logs_dir: &Path, entry: &TelemetryLogEntry) -> CoreResult<()> {
    let date = Local::now().format("%Y-%m-%d").to_string();
    let path = logs_dir.join(format!("porticod-{date}.jsonl"));
    if let Ok(meta) = fs::metadata(&path) {
        if meta.len() >= MAX_DAILY_LOG_BYTES {
            return Ok(());
        }
    }
    let mut file = OpenOptions::new().create(true).append(true).open(&path)?;
    let line = serde_json::to_string(entry)?;
    writeln!(file, "{line}")?;
    Ok(())
}

pub(crate) fn prune_dir_by_date(dir: &Path, prefix: &str, suffix: &str, cutoff: NaiveDate) {
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(name_str) = name.to_str() else {
            continue;
        };
        let Some(rest) = name_str
            .strip_prefix(prefix)
            .and_then(|s| s.strip_suffix(suffix))
        else {
            continue;
        };
        if let Ok(file_date) = NaiveDate::parse_from_str(rest, "%Y-%m-%d") {
            if file_date < cutoff {
                let _ = fs::remove_file(entry.path());
            }
        }
    }
}

pub(crate) fn compute_p50_p95(samples: &VecDeque<u64>) -> (u64, u64) {
    if samples.is_empty() {
        return (0, 0);
    }
    let mut sorted: Vec<u64> = samples.iter().copied().collect();
    sorted.sort_unstable();
    let n = sorted.len();
    let p50 = sorted[(n - 1) * 50 / 100];
    let p95 = sorted[(n - 1) * 95 / 100];
    (p50, p95)
}

pub(crate) fn load_telemetry_config(path: &Path) -> TelemetryConfig {
    fs::read_to_string(path)
        .ok()
        .and_then(|raw| serde_json::from_str::<TelemetryConfig>(&raw).ok())
        .unwrap_or_default()
}
