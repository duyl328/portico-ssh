use std::collections::BTreeMap;

use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};

/// Fixed-bucket latency distribution with ring-buffer P50/P95 summaries.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct LatencyBuckets {
    pub count: u64,
    pub total_ms: u64,
    pub max_ms: u64,
    #[serde(default)]
    pub p50_ms: u64,
    #[serde(default)]
    pub p95_ms: u64,
    pub lt_50ms: u64,
    pub ms_50_200: u64,
    pub ms_200_1000: u64,
    pub ms_1000_5000: u64,
    pub gt_5000ms: u64,
}

impl LatencyBuckets {
    pub fn record(&mut self, duration_ms: u64) {
        self.count = self.count.saturating_add(1);
        self.total_ms = self.total_ms.saturating_add(duration_ms);
        if duration_ms > self.max_ms {
            self.max_ms = duration_ms;
        }
        match duration_ms {
            0..=49 => self.lt_50ms += 1,
            50..=199 => self.ms_50_200 += 1,
            200..=999 => self.ms_200_1000 += 1,
            1000..=4999 => self.ms_1000_5000 += 1,
            _ => self.gt_5000ms += 1,
        }
    }

    pub fn avg_ms(&self) -> u64 {
        if self.count == 0 {
            0
        } else {
            self.total_ms / self.count
        }
    }

    pub fn merge_from(&mut self, other: &Self) {
        self.count = self.count.saturating_add(other.count);
        self.total_ms = self.total_ms.saturating_add(other.total_ms);
        self.max_ms = self.max_ms.max(other.max_ms);
        self.p50_ms = self.p50_ms.max(other.p50_ms);
        self.p95_ms = self.p95_ms.max(other.p95_ms);
        self.lt_50ms = self.lt_50ms.saturating_add(other.lt_50ms);
        self.ms_50_200 = self.ms_50_200.saturating_add(other.ms_50_200);
        self.ms_200_1000 = self.ms_200_1000.saturating_add(other.ms_200_1000);
        self.ms_1000_5000 = self.ms_1000_5000.saturating_add(other.ms_1000_5000);
        self.gt_5000ms = self.gt_5000ms.saturating_add(other.gt_5000ms);
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct MethodStats {
    pub calls: u64,
    pub errors: u64,
    pub latency: LatencyBuckets,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct HostDailyStats {
    pub probes: u64,
    pub probe_errors: u64,
    pub probe_total_ms: u64,
    pub max_probe_ms: u64,
    pub execs: u64,
    pub exec_errors: u64,
    pub connects: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_error: Option<String>,
}

impl HostDailyStats {
    pub fn avg_probe_ms(&self) -> u64 {
        if self.probes == 0 {
            0
        } else {
            self.probe_total_ms / self.probes
        }
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct SshPoolStats {
    pub reuse_hits: u64,
    pub new_handshakes: u64,
    pub reconnects: u64,
    pub active_sessions: usize,
    pub hit_rate_pct: f32,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct AiDailyStats {
    #[serde(default)]
    pub calls_by_source: BTreeMap<String, u64>,
    pub compactions: u64,
    pub raw_bytes: u64,
    pub compacted_bytes: u64,
    pub saved_bytes: u64,
    pub estimated_tokens_saved: u64,
    pub spikes_detected: u64,
    pub output_pages_read: u64,
    pub approvals_pending: u64,
    pub approvals_approved: u64,
    pub approvals_rejected: u64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct ClientUiStats {
    pub cold_starts: u64,
    pub cold_start_total_ms: u64,
    pub max_cold_start_ms: u64,
    pub ui_errors: u64,
    #[serde(default)]
    pub custom_events: BTreeMap<String, u64>,
}

impl ClientUiStats {
    pub fn avg_cold_start_ms(&self) -> u64 {
        if self.cold_starts == 0 {
            0
        } else {
            self.cold_start_total_ms / self.cold_starts
        }
    }
}

/// Persisted daily aggregate written to `stats/YYYY-MM-DD.json`.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DailyStats {
    pub date: String,
    pub updated_at: DateTime<Utc>,
    pub daemon_starts: u64,
    pub peak_rss_mb: u64,
    pub dropped_events: u64,
    pub total_rpc_calls: u64,
    pub total_rpc_errors: u64,
    pub slow_rpc_calls: u64,
    #[serde(default)]
    pub methods: BTreeMap<String, MethodStats>,
    #[serde(default)]
    pub errors_by_code: BTreeMap<String, u64>,
    #[serde(default)]
    pub hosts: BTreeMap<String, HostDailyStats>,
    #[serde(default)]
    pub ssh_pool: SshPoolStats,
    #[serde(default)]
    pub ai: AiDailyStats,
    #[serde(default)]
    pub client: ClientUiStats,
}

impl DailyStats {
    pub fn new(date: impl Into<String>) -> Self {
        Self {
            date: date.into(),
            updated_at: Utc::now(),
            daemon_starts: 0,
            peak_rss_mb: 0,
            dropped_events: 0,
            total_rpc_calls: 0,
            total_rpc_errors: 0,
            slow_rpc_calls: 0,
            methods: BTreeMap::new(),
            errors_by_code: BTreeMap::new(),
            hosts: BTreeMap::new(),
            ssh_pool: SshPoolStats::default(),
            ai: AiDailyStats::default(),
            client: ClientUiStats::default(),
        }
    }
}

/// Privacy-sanitized structured log record stored in `logs/porticod-YYYY-MM-DD.jsonl`.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetryLogEntry {
    pub ts: DateTime<Utc>,
    pub level: String,
    pub category: String,
    pub event: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub duration_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub host: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error_code: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
}

/// Lightweight client-side telemetry event (e.g. macOS/Windows cold start, UI error, lifecycle) sent via `telemetry.event`.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TelemetryEventInput {
    /// Event kind: "cold_start", "ui_error", "ipc_error", "crash", "ui_action", "feature", etc.
    pub kind: String,
    #[serde(default)]
    pub name: Option<String>,
    #[serde(default)]
    pub level: Option<String>,
    #[serde(default)]
    pub host: Option<String>,
    #[serde(default)]
    pub duration_ms: Option<u64>,
    #[serde(default)]
    pub source: Option<String>,
    #[serde(default)]
    pub detail: Option<String>,
}

/// Multi-day aggregated telemetry summary returned by `telemetry.stats`.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct StatsSummaryReport {
    pub days_requested: usize,
    pub daemon_online: bool,
    pub live_rss_mb: u64,
    pub active_tunnels: usize,
    pub live_pool: SshPoolStats,
    pub aggregate: DailyStats,
    pub days: Vec<DailyStats>,
    pub stats_dir: String,
    pub logs_dir: String,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
pub struct TelemetryConfig {
    /// When true, records non-polling RPCs and UI telemetry events into daily sanitized JSONL logs
    /// for internal dogfooding diagnostics.
    #[serde(default = "default_true_telemetry")]
    pub verbose_logging: bool,
}

impl Default for TelemetryConfig {
    fn default() -> Self {
        Self {
            verbose_logging: true,
        }
    }
}

const fn default_true_telemetry() -> bool {
    true
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DiagExportResult {
    pub output_path: String,
    pub days_included: usize,
    pub log_entries_included: usize,
    #[serde(default)]
    pub recent_errors_included: usize,
    pub bytes_written: u64,
    #[serde(default)]
    pub files_included: usize,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub format: Option<String>,
}
