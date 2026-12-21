use std::collections::{HashMap, VecDeque};
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use chrono::{Duration, Local, NaiveDate, Utc};
use portico_protocol::{
    DailyStats, DiagExportResult, PROTOCOL_VERSION, SshPoolStats, StatsSummaryReport,
    TelemetryConfig, TelemetryEventInput, TelemetryLogEntry,
};
use serde_json::json;
use tokio::sync::mpsc;

use crate::paths::atomic_write_file;
use crate::{CoreError, CoreResult};

const MAX_SAMPLES_PER_METHOD: usize = 256;
const SLOW_RPC_THRESHOLD_MS: u64 = 1_000;
const SLOW_SSH_RPC_THRESHOLD_MS: u64 = 5_000;
const SLOW_REMOTE_EXEC_THRESHOLD_MS: u64 = 60_000;

fn slow_rpc_threshold_ms(method: &str) -> u64 {
    if matches!(
        method,
        "ai.exec"
            | "exec.run"
            | "ai.run_atomic"
            | "cmd.run"
            | "remote.sync"
            | "remote.cp"
            | "ai.host_inspect"
            | "host.inspect"
            | "ai.overview"
            | "fleet.overview"
            | "ai.service_status"
            | "host.service"
            | "ai.fs_search"
            | "remote.fs_search"
            | "ai.repo_status"
            | "remote.repo_status"
    ) {
        SLOW_REMOTE_EXEC_THRESHOLD_MS
    } else if method.starts_with("sftp.")
        || method.starts_with("docker.")
        || method.starts_with("ai.fs_")
        || method.starts_with("remote.fs_")
        || method.starts_with("host.services")
        || method.starts_with("remote.services")
        || method == "host.probe"
    {
        SLOW_SSH_RPC_THRESHOLD_MS
    } else {
        SLOW_RPC_THRESHOLD_MS
    }
}

fn is_remote_agent_method(method: &str) -> bool {
    method.starts_with("ai.")
        || method.starts_with("exec.")
        || method.starts_with("remote.")
        || method.starts_with("fleet.")
        || matches!(
            method,
            "host.inspect" | "host.service" | "cmd.run" | "tunnel.open" | "tunnel.list" | "tunnel.close"
        )
}
const LOG_CHANNEL_CAPACITY: usize = 512;
const MAX_DAILY_LOG_BYTES: u64 = 10 * 1024 * 1024; // 10 MiB per day cap
const LOG_RETENTION_DAYS: i64 = 14;
const STATS_RETENTION_DAYS: i64 = 30;

struct TelemetryInner {
    today: DailyStats,
    dirty: bool,
    config: TelemetryConfig,
    method_samples: HashMap<String, VecDeque<u64>>,
    last_pool_snapshot: SshPoolStats,
}

/// Local-first, zero-blocking telemetry & daily stats engine shared across daemon, CLI, and MCP.
pub struct TelemetryHub {
    stats_dir: PathBuf,
    logs_dir: PathBuf,
    config_file: PathBuf,
    inner: Arc<Mutex<TelemetryInner>>,
    log_tx: Mutex<Option<mpsc::Sender<TelemetryLogEntry>>>,
}

impl TelemetryHub {
    pub fn open(stats_dir: PathBuf, logs_dir: PathBuf) -> CoreResult<Arc<Self>> {
        fs::create_dir_all(&stats_dir)?;
        fs::create_dir_all(&logs_dir)?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let _ = fs::set_permissions(&stats_dir, fs::Permissions::from_mode(0o700));
            let _ = fs::set_permissions(&logs_dir, fs::Permissions::from_mode(0o700));
        }

        let config_file = stats_dir
            .parent()
            .unwrap_or(&stats_dir)
            .join("telemetry.json");
        let config = load_telemetry_config(&config_file);

        let today_str = today_date_string();
        let mut today = load_day_file(&stats_dir, &today_str)
            .unwrap_or_else(|| DailyStats::new(today_str.clone()));
        today.daemon_starts = today.daemon_starts.saturating_add(1);
        today.updated_at = Utc::now();

        let hub = Arc::new(Self {
            stats_dir,
            logs_dir,
            config_file,
            inner: Arc::new(Mutex::new(TelemetryInner {
                today,
                dirty: true,
                config,
                method_samples: HashMap::new(),
                last_pool_snapshot: SshPoolStats::default(),
            })),
            log_tx: Mutex::new(None),
        });

        let _ = hub.prune_old_files();
        let _ = hub.flush_now();
        Ok(hub)
    }

    /// Starts the non-blocking JSONL log writer task and 30-second periodic stats flusher.
    pub fn start_background_tasks(self: &Arc<Self>, mut shutdown_rx: tokio::sync::watch::Receiver<bool>) {
        let (tx, mut rx) = mpsc::channel::<TelemetryLogEntry>(LOG_CHANNEL_CAPACITY);
        if let Ok(mut slot) = self.log_tx.lock() {
            *slot = Some(tx);
        }

        let logs_dir = self.logs_dir.clone();
        tokio::spawn(async move {
            while let Some(entry) = rx.recv().await {
                let dir = logs_dir.clone();
                let _ = tokio::task::spawn_blocking(move || append_log_entry(&dir, &entry)).await;
            }
        });

        let hub = Arc::clone(self);
        tokio::spawn(async move {
            let mut interval = tokio::time::interval(std::time::Duration::from_secs(30));
            interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
            loop {
                tokio::select! {
                    _ = shutdown_rx.changed() => {
                        if *shutdown_rx.borrow() {
                            let _ = hub.flush_now();
                            break;
                        }
                    }
                    _ = interval.tick() => {
                        let rss = tokio::task::spawn_blocking(current_process_rss_mb).await.unwrap_or(0);
                        if rss > 0 {
                            hub.record_rss_mb(rss);
                        }
                        let _ = hub.flush_now();
                    }
                }
            }
        });
    }

    pub fn stats_dir(&self) -> &Path {
        &self.stats_dir
    }

    pub fn logs_dir(&self) -> &Path {
        &self.logs_dir
    }

    pub fn config(&self) -> TelemetryConfig {
        self.inner
            .lock()
            .map(|g| g.config)
            .unwrap_or_default()
    }

    pub fn set_config(&self, config: TelemetryConfig) -> CoreResult<TelemetryConfig> {
        let bytes = serde_json::to_vec_pretty(&config)?;
        atomic_write_file(&self.config_file, &bytes, true)?;
        if let Ok(mut g) = self.inner.lock() {
            g.config = config;
        }
        self.emit_log(TelemetryLogEntry {
            ts: Utc::now(),
            level: "info".into(),
            category: "telemetry".into(),
            event: "telemetry.config.set".into(),
            duration_ms: None,
            host: None,
            source: None,
            error_code: None,
            detail: Some(format!("verbose_logging={}", config.verbose_logging)),
        });
        Ok(config)
    }

    pub fn record_rss_mb(&self, rss_mb: u64) {
        if let Ok(mut g) = self.inner.lock() {
            self.rollover_if_needed(&mut g);
            if rss_mb > g.today.peak_rss_mb {
                g.today.peak_rss_mb = rss_mb;
                g.dirty = true;
            }
        }
    }

    /// Syncs delta counters from the live `SshSessionPool` into today's persistent `DailyStats`.
    pub fn sync_pool_stats(&self, live: &SshPoolStats) {
        if let Ok(mut g) = self.inner.lock() {
            self.rollover_if_needed(&mut g);
            let d_hits = live
                .reuse_hits
                .saturating_sub(g.last_pool_snapshot.reuse_hits);
            let d_hs = live
                .new_handshakes
                .saturating_sub(g.last_pool_snapshot.new_handshakes);
            let d_rec = live
                .reconnects
                .saturating_sub(g.last_pool_snapshot.reconnects);

            if d_hits > 0 || d_hs > 0 || d_rec > 0 {
                g.today.ssh_pool.reuse_hits = g.today.ssh_pool.reuse_hits.saturating_add(d_hits);
                g.today.ssh_pool.new_handshakes =
                    g.today.ssh_pool.new_handshakes.saturating_add(d_hs);
                g.today.ssh_pool.reconnects = g.today.ssh_pool.reconnects.saturating_add(d_rec);
                let total = g.today.ssh_pool.reuse_hits + g.today.ssh_pool.new_handshakes;
                g.today.ssh_pool.hit_rate_pct = if total == 0 {
                    0.0
                } else {
                    ((g.today.ssh_pool.reuse_hits as f64 / total as f64) * 1000.0).round() as f32
                        / 10.0
                };
                g.dirty = true;
            }
            g.today.ssh_pool.active_sessions = live.active_sessions;
            g.last_pool_snapshot = live.clone();
        }
    }

    /// Records every IPC RPC invocation with latency buckets, error codes, and optional host/source.
    pub fn record_rpc(
        &self,
        method: &str,
        duration_ms: u64,
        host: Option<&str>,
        source: Option<&str>,
        error_code: Option<&str>,
        error_detail: Option<&str>,
    ) {
        // Avoid noisy self-telemetry polling loops inflating metrics.
        if matches!(
            method,
            "telemetry.stats"
                | "telemetry.logs"
                | "telemetry.config.get"
                | "ai.activity"
        ) {
            return;
        }

        let is_err = error_code.is_some();
        let is_slow = duration_ms >= slow_rpc_threshold_ms(method);
        let mut verbose_enabled = false;

        if let Ok(mut g) = self.inner.lock() {
            verbose_enabled = g.config.verbose_logging;
            self.rollover_if_needed(&mut g);
            g.today.total_rpc_calls = g.today.total_rpc_calls.saturating_add(1);
            if is_err {
                g.today.total_rpc_errors = g.today.total_rpc_errors.saturating_add(1);
                if let Some(code) = error_code {
                    *g.today
                        .errors_by_code
                        .entry(code.to_string())
                        .or_insert(0) += 1;
                }
            }
            if is_slow {
                g.today.slow_rpc_calls = g.today.slow_rpc_calls.saturating_add(1);
            }

            let samples = g.method_samples.entry(method.to_string()).or_default();
            if samples.len() >= MAX_SAMPLES_PER_METHOD {
                samples.pop_front();
            }
            samples.push_back(duration_ms);
            let (p50, p95) = compute_p50_p95(samples);

            let m = g.today.methods.entry(method.to_string()).or_default();
            m.calls = m.calls.saturating_add(1);
            if is_err {
                m.errors = m.errors.saturating_add(1);
            }
            m.latency.record(duration_ms);
            m.latency.p50_ms = p50;
            m.latency.p95_ms = p95;

            if is_remote_agent_method(method)
                && !matches!(
                    method,
                    "ai.session_register"
                        | "ai.session_heartbeat"
                        | "ai.session_unregister"
                        | "ai.activity_clear"
                )
            {
                let src = source.unwrap_or("cli-ai");
                *g.today
                    .ai
                    .calls_by_source
                    .entry(src.to_string())
                    .or_insert(0) += 1;
            }

            if let Some(host_name) = host.filter(|h| !h.is_empty()) {
                let h = g.today.hosts.entry(host_name.to_string()).or_default();
                if matches!(method, "host.connect_plan" | "host.launch_terminal") {
                    h.connects = h.connects.saturating_add(1);
                } else if matches!(
                    method,
                    "ai.exec" | "exec.run" | "ai.run_atomic" | "cmd.run" | "remote.sync" | "remote.cp"
                ) {
                    h.execs = h.execs.saturating_add(1);
                    if is_err {
                        h.exec_errors = h.exec_errors.saturating_add(1);
                    }
                }
                if let Some(detail) = error_detail {
                    h.last_error = Some(sanitize_detail(detail));
                }
            }

            g.today.updated_at = Utc::now();
            g.dirty = true;
        }

        let should_log_verbose = verbose_enabled && !is_noisy_poll_method(method);
        if is_err || is_slow || should_log_verbose {
            self.emit_log(TelemetryLogEntry {
                ts: Utc::now(),
                level: if is_err {
                    "error"
                } else if is_slow {
                    "warn"
                } else {
                    "info"
                }
                .into(),
                category: if is_remote_agent_method(method) || method.starts_with("approval.") {
                    "ai"
                } else {
                    "rpc"
                }
                .into(),
                event: method.to_string(),
                duration_ms: Some(duration_ms),
                host: host.map(str::to_string),
                source: source.map(str::to_string),
                error_code: error_code.map(str::to_string),
                detail: error_detail.map(sanitize_detail).or_else(|| {
                    if is_slow {
                        Some(format!("slow rpc call ({duration_ms}ms)"))
                    } else {
                        None
                    }
                }),
            });
        }
    }

    pub fn record_probe(&self, host: &str, duration_ms: u64, error: Option<&str>) {
        if let Ok(mut g) = self.inner.lock() {
            self.rollover_if_needed(&mut g);
            let h = g.today.hosts.entry(host.to_string()).or_default();
            h.probes = h.probes.saturating_add(1);
            h.probe_total_ms = h.probe_total_ms.saturating_add(duration_ms);
            if duration_ms > h.max_probe_ms {
                h.max_probe_ms = duration_ms;
            }
            if let Some(err) = error {
                h.probe_errors = h.probe_errors.saturating_add(1);
                h.last_error = Some(sanitize_detail(err));
            }
            g.today.updated_at = Utc::now();
            g.dirty = true;
        }

        if error.is_some() || duration_ms >= 3_000 {
            self.emit_log(TelemetryLogEntry {
                ts: Utc::now(),
                level: if error.is_some() { "warn" } else { "info" }.into(),
                category: "probe".into(),
                event: "host.probe".into(),
                duration_ms: Some(duration_ms),
                host: Some(host.to_string()),
                source: None,
                error_code: error.map(|_| "probe_failed".into()),
                detail: error
                    .map(sanitize_detail)
                    .or_else(|| Some(format!("slow host probe ({duration_ms}ms)"))),
            });
        }
    }

    pub fn record_ai_compaction(&self, raw_bytes: usize, compacted_bytes: usize, spikes: usize) {
        let raw = raw_bytes as u64;
        let cmp = compacted_bytes as u64;
        let saved = raw.saturating_sub(cmp);
        // Conservative UTF-8/log token estimate (~4 bytes per token).
        let est_tokens = saved / 4;

        if let Ok(mut g) = self.inner.lock() {
            self.rollover_if_needed(&mut g);
            g.today.ai.compactions = g.today.ai.compactions.saturating_add(1);
            g.today.ai.raw_bytes = g.today.ai.raw_bytes.saturating_add(raw);
            g.today.ai.compacted_bytes = g.today.ai.compacted_bytes.saturating_add(cmp);
            g.today.ai.saved_bytes = g.today.ai.saved_bytes.saturating_add(saved);
            g.today.ai.estimated_tokens_saved = g
                .today
                .ai
                .estimated_tokens_saved
                .saturating_add(est_tokens);
            g.today.ai.spikes_detected = g
                .today
                .ai
                .spikes_detected
                .saturating_add(spikes as u64);
            g.dirty = true;
        }
    }

    pub fn record_ai_output_page_read(&self) {
        if let Ok(mut g) = self.inner.lock() {
            self.rollover_if_needed(&mut g);
            g.today.ai.output_pages_read = g.today.ai.output_pages_read.saturating_add(1);
            g.dirty = true;
        }
    }

    pub fn record_approval_outcome(&self, outcome: &str) {
        if let Ok(mut g) = self.inner.lock() {
            self.rollover_if_needed(&mut g);
            match outcome {
                "pending" => g.today.ai.approvals_pending += 1,
                "approved" => g.today.ai.approvals_approved += 1,
                "rejected" | "handover" => g.today.ai.approvals_rejected += 1,
                _ => {}
            }
            g.dirty = true;
        }
        self.emit_log(TelemetryLogEntry {
            ts: Utc::now(),
            level: "info".into(),
            category: "approval".into(),
            event: format!("approval.{outcome}"),
            duration_ms: None,
            host: None,
            source: None,
            error_code: None,
            detail: None,
        });
    }

    pub fn record_client_event(&self, input: TelemetryEventInput) {
        let kind = input.kind.trim().to_ascii_lowercase();
        let is_err_kind = matches!(kind.as_str(), "ui_error" | "ipc_error" | "crash");
        let mut verbose_enabled = false;
        if let Ok(mut g) = self.inner.lock() {
            verbose_enabled = g.config.verbose_logging;
            self.rollover_if_needed(&mut g);
            match kind.as_str() {
                "cold_start" => {
                    let ms = input.duration_ms.unwrap_or(0);
                    g.today.client.cold_starts += 1;
                    g.today.client.cold_start_total_ms =
                        g.today.client.cold_start_total_ms.saturating_add(ms);
                    if ms > g.today.client.max_cold_start_ms {
                        g.today.client.max_cold_start_ms = ms;
                    }
                }
                "ui_error" | "ipc_error" | "crash" => {
                    g.today.client.ui_errors += 1;
                }
                _ => {
                    let key = input.name.clone().unwrap_or_else(|| kind.clone());
                    *g.today.client.custom_events.entry(key).or_insert(0) += 1;
                }
            }
            g.today.updated_at = Utc::now();
            g.dirty = true;
        }

        if is_err_kind || kind == "cold_start" || verbose_enabled {
            self.emit_log(TelemetryLogEntry {
                ts: Utc::now(),
                level: if is_err_kind { "error" } else { "info" }.into(),
                category: "client".into(),
                event: input.name.unwrap_or(kind),
                duration_ms: input.duration_ms,
                host: None,
                source: input.source,
                error_code: if is_err_kind {
                    Some("client_error".into())
                } else {
                    None
                },
                detail: input.detail.map(|d| sanitize_detail(&d)),
            });
        }
    }

    pub fn emit_log(&self, entry: TelemetryLogEntry) {
        if let Ok(guard) = self.log_tx.lock() {
            if let Some(ref tx) = *guard {
                if tx.try_send(entry).is_err() {
                    if let Ok(mut g) = self.inner.lock() {
                        g.today.dropped_events = g.today.dropped_events.saturating_add(1);
                    }
                }
                return;
            }
        }
        // Fallback when background worker wasn't started (e.g. unit tests / offline tools).
        let _ = append_log_entry(&self.logs_dir, &entry);
    }

    pub fn flush_now(&self) -> CoreResult<()> {
        let snapshot = {
            let mut g = self
                .inner
                .lock()
                .map_err(|_| CoreError::InvalidInput("telemetry lock poisoned".into()))?;
            self.rollover_if_needed(&mut g);
            if !g.dirty {
                return Ok(());
            }
            g.dirty = false;
            g.today.updated_at = Utc::now();
            g.today.clone()
        };
        write_day_file(&self.stats_dir, &snapshot)
    }

    pub fn build_summary(
        &self,
        days: usize,
        daemon_online: bool,
        live_pool: SshPoolStats,
        active_tunnels: usize,
    ) -> CoreResult<StatsSummaryReport> {
        self.sync_pool_stats(&live_pool);
        let live_rss = current_process_rss_mb();
        if live_rss > 0 {
            self.record_rss_mb(live_rss);
        }
        let _ = self.flush_now();

        let clamped_days = days.clamp(1, 30);
        let loaded = load_recent_days(&self.stats_dir, clamped_days);
        let aggregate = aggregate_days(&loaded);

        Ok(StatsSummaryReport {
            days_requested: clamped_days,
            daemon_online,
            live_rss_mb: live_rss,
            active_tunnels,
            live_pool,
            aggregate,
            days: loaded,
            stats_dir: self.stats_dir.to_string_lossy().to_string(),
            logs_dir: self.logs_dir.to_string_lossy().to_string(),
        })
    }

    pub fn read_recent_logs(
        &self,
        date: Option<&str>,
        level_filter: Option<&str>,
        limit: usize,
    ) -> Vec<TelemetryLogEntry> {
        read_logs_from_dir(&self.logs_dir, date, level_filter, limit)
    }

    pub fn export_diag_bundle(
        &self,
        output_path: Option<PathBuf>,
        days: usize,
        daemon_version: &str,
        live_pool: SshPoolStats,
        active_tunnels: usize,
        user_note: Option<String>,
    ) -> CoreResult<DiagExportResult> {
        let summary = self.build_summary(days, true, live_pool, active_tunnels)?;
        let recent_logs = self.read_recent_logs(None, None, 300);
        let recent_errors: Vec<TelemetryLogEntry> = recent_logs
            .iter()
            .filter(|e| {
                e.level.eq_ignore_ascii_case("error") || e.level.eq_ignore_ascii_case("warn")
            })
            .cloned()
            .rev()
            .take(50)
            .collect::<Vec<_>>()
            .into_iter()
            .rev()
            .collect();
        let cfg = self.config();
        let sanitized_note = user_note
            .map(|n| sanitize_detail(&n))
            .filter(|n| !n.is_empty());

        let target = output_path.unwrap_or_else(|| {
            let stamp = Local::now().format("%Y%m%d-%H%M%S");
            self.stats_dir
                .parent()
                .unwrap_or(&self.stats_dir)
                .join(format!("portico-diag-{stamp}.json"))
        });

        let payload = json!({
            "schema": "portico.diag.v2",
            "exported_at": Utc::now(),
            "daemon_version": daemon_version,
            "protocol_version": PROTOCOL_VERSION,
            "os": std::env::consts::OS,
            "arch": std::env::consts::ARCH,
            "verbose_logging": cfg.verbose_logging,
            "user_note": sanitized_note,
            "privacy_note": "Sanitized local telemetry only; contains no private keys, passwords, tokens, or file contents.",
            "recent_errors": recent_errors,
            "summary": summary,
            "recent_logs": recent_logs,
        });
        let bytes = serde_json::to_vec_pretty(&payload)?;
        atomic_write_file(&target, &bytes, true)?;

        Ok(DiagExportResult {
            output_path: target.to_string_lossy().to_string(),
            days_included: summary.days.len(),
            log_entries_included: recent_logs.len(),
            recent_errors_included: recent_errors.len(),
            bytes_written: bytes.len() as u64,
        })
    }

    pub fn clear_all(&self) -> CoreResult<()> {
        if let Ok(entries) = fs::read_dir(&self.stats_dir) {
            for e in entries.flatten() {
                let _ = fs::remove_file(e.path());
            }
        }
        if let Ok(entries) = fs::read_dir(&self.logs_dir) {
            for e in entries.flatten() {
                let _ = fs::remove_file(e.path());
            }
        }
        if let Ok(mut g) = self.inner.lock() {
            g.today = DailyStats::new(today_date_string());
            g.method_samples.clear();
            g.dirty = true;
        }
        self.flush_now()
    }

    fn rollover_if_needed(&self, inner: &mut TelemetryInner) {
        let now_date = today_date_string();
        if inner.today.date != now_date {
            let previous = inner.today.clone();
            let _ = write_day_file(&self.stats_dir, &previous);
            inner.today = DailyStats::new(now_date);
            inner.method_samples.clear();
            inner.dirty = true;
            let _ = self.prune_old_files();
        }
    }

    fn prune_old_files(&self) -> CoreResult<()> {
        let today = Local::now().date_naive();
        prune_dir_by_date(&self.stats_dir, "", ".json", today - Duration::days(STATS_RETENTION_DAYS));
        prune_dir_by_date(
            &self.logs_dir,
            "porticod-",
            ".jsonl",
            today - Duration::days(LOG_RETENTION_DAYS),
        );
        Ok(())
    }
}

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
    let target_date = date
        .map(str::to_string)
        .unwrap_or_else(today_date_string);
    let path = logs_dir.join(format!("porticod-{target_date}.jsonl"));
    let Ok(raw) = fs::read_to_string(&path) else {
        return Vec::new();
    };
    let level_needle = level_filter.map(|l| l.to_ascii_lowercase());
    let mut matched: Vec<TelemetryLogEntry> = raw
        .lines()
        .filter_map(|l| serde_json::from_str::<TelemetryLogEntry>(l).ok())
        .filter(|e| {
            level_needle
                .as_deref()
                .map(|want| e.level.eq_ignore_ascii_case(want))
                .unwrap_or(true)
        })
        .collect();
    let max = limit.clamp(1, 500);
    if matched.len() > max {
        matched = matched.split_off(matched.len() - max);
    }
    matched
}

/// Strips potential secrets (private key blocks, passwords, tokens) before persisting any log detail.
pub fn sanitize_detail(input: &str) -> String {
    let trimmed = input.trim();
    if trimmed.contains("PRIVATE KEY") {
        return "[redacted private key material]".into();
    }
    let mut out = String::with_capacity(trimmed.len().min(220));
    for tok in trimmed.split_whitespace() {
        if !out.is_empty() {
            out.push(' ');
        }
        let lower = tok.to_ascii_lowercase();
        if let Some((k, _)) = tok.split_once('=') {
            let kl = k.to_ascii_lowercase();
            if kl.contains("pass") || kl.contains("token") || kl.contains("secret") || kl.contains("key") {
                out.push_str(&format!("{k}=[REDACTED]"));
                continue;
            }
        }
        if lower.starts_with("bearer") || lower.starts_with("ssh-ed25519") || lower.starts_with("ssh-rsa") {
            out.push_str("[REDACTED]");
            continue;
        }
        out.push_str(tok);
        if out.len() >= 210 {
            let mut end = 210.min(out.len());
            while end > 0 && !out.is_char_boundary(end) {
                end -= 1;
            }
            out.truncate(end);
            out.push('…');
            break;
        }
    }
    out
}

pub fn current_process_rss_mb() -> u64 {
    #[cfg(target_os = "linux")]
    {
        if let Ok(status) = fs::read_to_string("/proc/self/status") {
            for line in status.lines() {
                if let Some(rest) = line.strip_prefix("VmRSS:") {
                    if let Some(kb) = rest.split_whitespace().next().and_then(|s| s.parse::<u64>().ok()) {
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
fn parse_tasklist_csv_rss_mb(text: &str) -> u64 {
    // CSV fields are quoted (`"porticod.exe","1234","Console","1","42,560 K"`),
    // and the memory field itself contains thousands-separator commas — split on `","`!
    if let Some(line) = text.lines().find(|l| !l.trim().is_empty()) {
        let last_col = line.rsplit("\",\"").next().unwrap_or(line);
        let digits: String = last_col.chars().filter(|c| c.is_ascii_digit()).collect();
        if let Ok(kb) = digits.parse::<u64>() {
            return kb / 1024;
        }
    }
    0
}

fn today_date_string() -> String {
    Local::now().format("%Y-%m-%d").to_string()
}

fn load_day_file(stats_dir: &Path, date: &str) -> Option<DailyStats> {
    let path = stats_dir.join(format!("{date}.json"));
    let raw = fs::read_to_string(path).ok()?;
    serde_json::from_str(&raw).ok()
}

fn write_day_file(stats_dir: &Path, stats: &DailyStats) -> CoreResult<()> {
    let path = stats_dir.join(format!("{}.json", stats.date));
    let bytes = serde_json::to_vec_pretty(stats)?;
    atomic_write_file(&path, &bytes, true)
}

fn load_recent_days(stats_dir: &Path, days: usize) -> Vec<DailyStats> {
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

fn aggregate_days(days: &[DailyStats]) -> DailyStats {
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

fn append_log_entry(logs_dir: &Path, entry: &TelemetryLogEntry) -> CoreResult<()> {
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

fn prune_dir_by_date(dir: &Path, prefix: &str, suffix: &str, cutoff: NaiveDate) {
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(name_str) = name.to_str() else {
            continue;
        };
        let Some(rest) = name_str.strip_prefix(prefix).and_then(|s| s.strip_suffix(suffix)) else {
            continue;
        };
        if let Ok(file_date) = NaiveDate::parse_from_str(rest, "%Y-%m-%d") {
            if file_date < cutoff {
                let _ = fs::remove_file(entry.path());
            }
        }
    }
}

fn compute_p50_p95(samples: &VecDeque<u64>) -> (u64, u64) {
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

fn load_telemetry_config(path: &Path) -> TelemetryConfig {
    fs::read_to_string(path)
        .ok()
        .and_then(|raw| serde_json::from_str::<TelemetryConfig>(&raw).ok())
        .unwrap_or_default()
}

fn is_noisy_poll_method(method: &str) -> bool {
    matches!(
        method,
        "daemon.status"
            | "host.list"
            | "host.snapshots"
            | "approval.list"
            | "tunnel.list"
            | "transfer.list"
            | "transfer.get"
            | "docker.list"
            | "ai.session_heartbeat"
            | "telemetry.event"
    )
}

#[cfg(test)]
mod tests {
    use tempfile::tempdir;

    use super::*;

    #[test]
    fn records_daily_stats_ai_savings_logs_and_persists_across_restarts() {
        let dir = tempdir().unwrap();
        let stats_dir = dir.path().join("stats");
        let logs_dir = dir.path().join("logs");

        let hub = TelemetryHub::open(stats_dir.clone(), logs_dir.clone()).unwrap();
        // Local RPC over 1000ms counts as slow; 1250ms remote ai.exec is normal and must NOT.
        hub.record_rpc("host.snapshot", 1_250, Some("macmini"), None, None, None);
        hub.record_rpc("ai.exec", 1_250, Some("mt6000"), Some("codex"), None, None);
        hub.record_rpc(
            "ai.exec",
            320,
            Some("mt6000"),
            Some("codex"),
            Some("ssh_error"),
            Some("auth failed password=supersecret token=abc123"),
        );
        hub.record_probe("mt6000", 85, None);
        hub.record_ai_compaction(10_000, 1_200, 2);
        hub.record_ai_output_page_read();
        hub.record_approval_outcome("approved");
        hub.record_client_event(TelemetryEventInput {
            kind: "cold_start".into(),
            name: None,
            duration_ms: Some(180),
            source: Some("macos".into()),
            detail: None,
        });
        hub.flush_now().unwrap();

        // Reload in a fresh TelemetryHub instance to verify persistence + accumulation.
        let hub2 = TelemetryHub::open(stats_dir.clone(), logs_dir.clone()).unwrap();
        let summary = hub2
            .build_summary(
                7,
                true,
                SshPoolStats {
                    reuse_hits: 9,
                    new_handshakes: 1,
                    reconnects: 0,
                    active_sessions: 1,
                    hit_rate_pct: 90.0,
                },
                1,
            )
            .unwrap();

        assert_eq!(summary.aggregate.daemon_starts, 2);
        assert_eq!(summary.aggregate.total_rpc_calls, 3);
        assert_eq!(summary.aggregate.total_rpc_errors, 1);
        assert_eq!(summary.aggregate.slow_rpc_calls, 1);
        assert_eq!(summary.aggregate.ai.saved_bytes, 8_800);
        assert_eq!(summary.aggregate.ai.estimated_tokens_saved, 2_200);
        assert_eq!(summary.aggregate.ai.spikes_detected, 2);
        assert_eq!(summary.aggregate.ai.output_pages_read, 1);
        assert_eq!(summary.aggregate.ai.approvals_approved, 1);
        assert_eq!(summary.aggregate.client.cold_starts, 1);
        assert_eq!(summary.aggregate.client.avg_cold_start_ms(), 180);
        assert!((summary.aggregate.ssh_pool.hit_rate_pct - 90.0).abs() < 0.2);

        // Verify privacy redaction in persisted JSONL logs.
        let logs = hub2.read_recent_logs(None, Some("error"), 20);
        assert_eq!(logs.len(), 1);
        let detail = logs[0].detail.as_deref().unwrap_or("");
        assert!(!detail.contains("supersecret"));
        assert!(!detail.contains("abc123"));
        assert!(detail.contains("password=[REDACTED]"));

        // Verify diagnostic export creates a valid JSON bundle with recent_errors + user_note.
        let out_file = dir.path().join("diag.json");
        let exp = hub2
            .export_diag_bundle(
                Some(out_file.clone()),
                7,
                "0.1.0",
                SshPoolStats::default(),
                0,
                Some("internal test feedback password=leak".into()),
            )
            .unwrap();
        assert_eq!(exp.days_included, 1);
        assert!(exp.recent_errors_included >= 1);
        assert!(out_file.exists());
        let bundle_raw = fs::read_to_string(&out_file).unwrap();
        assert!(bundle_raw.contains("\"schema\": \"portico.diag.v2\""));
        assert!(bundle_raw.contains("\"recent_errors\""));
        assert!(!bundle_raw.contains("leak"));

        // Verify verbose_logging config toggle persists across reloads.
        assert!(hub2.config().verbose_logging);
        hub2.set_config(TelemetryConfig {
            verbose_logging: false,
        })
        .unwrap();
        let hub3 = TelemetryHub::open(stats_dir, logs_dir).unwrap();
        assert!(!hub3.config().verbose_logging);
    }

    #[test]
    fn sanitizes_private_key_blocks() {
        let s = sanitize_detail("-----BEGIN OPENSSH PRIVATE KEY-----\nabcdef");
        assert_eq!(s, "[redacted private key material]");

        // Regression test: truncating multi-byte Chinese UTF-8 text must never panic on char boundary!
        let long_zh = "连接主 windows 失败：".repeat(30);
        let truncated = sanitize_detail(&long_zh);
        assert!(truncated.ends_with('…'));
        assert!(truncated.len() <= 216);
    }

    #[test]
    fn slow_rpc_threshold_distinguishes_remote_exec_from_local_rpc() {
        assert_eq!(slow_rpc_threshold_ms("host.list"), SLOW_RPC_THRESHOLD_MS);
        assert_eq!(slow_rpc_threshold_ms("sftp.list"), SLOW_SSH_RPC_THRESHOLD_MS);
        assert_eq!(slow_rpc_threshold_ms("ai.exec"), SLOW_REMOTE_EXEC_THRESHOLD_MS);
        assert_eq!(slow_rpc_threshold_ms("exec.run"), SLOW_REMOTE_EXEC_THRESHOLD_MS);
        assert_eq!(slow_rpc_threshold_ms("remote.sync"), SLOW_REMOTE_EXEC_THRESHOLD_MS);
        assert_eq!(slow_rpc_threshold_ms("remote.cp"), SLOW_REMOTE_EXEC_THRESHOLD_MS);
    }

    #[test]
    fn parses_windows_tasklist_csv_including_lossy_non_utf8_locale() {
        let en = "\"porticod.exe\",\"1234\",\"Console\",\"1\",\"42,560 K\"\r\n";
        assert_eq!(parse_tasklist_csv_rss_mb(en), 41);

        // Simulated GBK replacement characters in Chinese locale ("控制台" decoded via lossy UTF-8).
        let zh_lossy = "\"porticod.exe\",\"1234\",\"\u{FFFD}\u{FFFD}\u{FFFD}\",\"1\",\"102,400 K\"\r\n";
        assert_eq!(parse_tasklist_csv_rss_mb(zh_lossy), 100);
    }
}
