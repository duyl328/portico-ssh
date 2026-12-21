use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};

use crate::HostId;

/// Normalized runtime state of a host service or startup entry.
#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq, Hash)]
#[serde(rename_all = "snake_case")]
pub enum ServiceRuntimeState {
    /// Actively starting, activating, reloading, or auto-restarting.
    Starting,
    /// Currently running / active.
    Running,
    /// Active oneshot / completed cleanly.
    Exited,
    /// Actively stopping / deactivating.
    Stopping,
    /// Failed, crashed, or exited with non-zero error.
    Failed,
    /// Loaded / idle / stopped / inactive.
    Stopped,
    /// Unable to determine runtime state.
    Unknown,
}

impl ServiceRuntimeState {
    pub fn is_active_or_starting(self) -> bool {
        matches!(self, Self::Starting | Self::Running | Self::Stopping | Self::Failed)
    }

    pub fn is_starting_or_failed(self) -> bool {
        matches!(self, Self::Starting | Self::Failed)
    }
}

/// Normalized boot/login auto-start configuration state.
#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq, Hash)]
#[serde(rename_all = "snake_case")]
pub enum ServiceAutoStartState {
    Enabled,
    EnabledRuntime,
    Static,
    Disabled,
    Masked,
    Indirect,
    Manual,
    Unknown,
}

impl ServiceAutoStartState {
    pub fn is_auto_start(self) -> bool {
        matches!(self, Self::Enabled | Self::EnabledRuntime)
    }
}

/// Filter mode for querying host services.
#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq, Hash)]
#[serde(rename_all = "snake_case")]
pub enum HostServicesFilter {
    /// Return all discovered services (starting, running, auto-start, stopped).
    #[default]
    All,
    /// Focus on active / running / starting / failed services.
    Active,
    /// Focus specifically on services currently starting / activating / reloading / failed.
    Starting,
    /// Focus on services configured to auto-start on boot or login.
    Autostart,
}

impl HostServicesFilter {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::All => "all",
            Self::Active => "active",
            Self::Starting => "starting",
            Self::Autostart => "autostart",
        }
    }
}

/// A single service or startup entry discovered on a remote host (zero-agent read-only probe).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct HostServiceEntry {
    /// Unit / service / label name (e.g. `nginx.service`, `homebrew.mxcl.redis`, `wuauserv`).
    pub name: String,
    /// Optional human-friendly display name or description.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    /// Service manager source: `systemd`, `systemd_user`, `openwrt`, `sysv`, `openrc`,
    /// `launchd`, `brew`, `cron`, `rc_local`, `windows_service`, `windows_startup`.
    pub manager: String,
    /// Execution scope: `system` or `user`.
    pub scope: String,
    /// Normalized runtime state (`starting`, `running`, `failed`, `stopped`, etc.).
    pub state: ServiceRuntimeState,
    /// Raw sub-state / status string from the OS (e.g. `activating/start`, `Start Pending`, `exit=1`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub raw_state: Option<String>,
    /// Whether this service is configured to start automatically on boot or login.
    pub auto_start: bool,
    /// Normalized auto-start configuration (`enabled`, `disabled`, `static`, `masked`, `manual`, etc.).
    pub auto_start_state: ServiceAutoStartState,
    /// Optional PID when known (e.g. launchd, Windows service, startup process).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pid: Option<u32>,
    /// Optional executable path, plist path, or command snippet.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub command_or_path: Option<String>,
    /// Optional boot startup duration in milliseconds (e.g. from `systemd-analyze blame`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub startup_duration_ms: Option<u64>,
    /// True for OS built-in / low-level plumbing services (e.g. `systemd-*`, `com.apple.*`, core Windows)
    /// so UIs & AI summaries can deprioritize or filter OS noise by default.
    #[serde(default)]
    pub is_system: bool,
}

/// Aggregated counters for quick UI badges and AI token-efficient reporting.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct HostServicesSummary {
    pub total: usize,
    pub running: usize,
    pub starting: usize,
    pub failed: usize,
    pub stopped: usize,
    pub auto_start_enabled: usize,
    /// Auto-start services that are currently not running (stopped or failed).
    pub auto_start_inactive: usize,
}

impl HostServicesSummary {
    pub fn from_entries(entries: &[HostServiceEntry]) -> Self {
        let mut s = Self {
            total: entries.len(),
            ..Default::default()
        };
        for e in entries {
            match e.state {
                ServiceRuntimeState::Running => s.running += 1,
                ServiceRuntimeState::Starting => s.starting += 1,
                ServiceRuntimeState::Failed => s.failed += 1,
                ServiceRuntimeState::Stopped | ServiceRuntimeState::Stopping => s.stopped += 1,
                ServiceRuntimeState::Exited | ServiceRuntimeState::Unknown => {}
            }
            if e.auto_start {
                s.auto_start_enabled += 1;
                if matches!(e.state, ServiceRuntimeState::Stopped | ServiceRuntimeState::Failed) {
                    s.auto_start_inactive += 1;
                }
            }
        }
        s
    }
}

/// Complete read-only host services & startup inspection report.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct HostServicesReport {
    pub host_id: HostId,
    pub host_name: String,
    /// Detected service manager(s), e.g. `["systemd", "systemd_user"]`, `["launchd", "brew"]`.
    #[serde(default)]
    pub managers: Vec<String>,
    /// Detected platform hint (`linux`, `darwin`, `openwrt`, `windows`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub platform: Option<String>,
    pub summary: HostServicesSummary,
    #[serde(default)]
    pub services: Vec<HostServiceEntry>,
    /// Optional non-fatal warnings (e.g. user bus unavailable or restricted permissions).
    #[serde(default)]
    pub warnings: Vec<String>,
    pub sampled_at: DateTime<Utc>,
}

/// Lifecycle and auto-start control actions supported on a host service.
#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq, Hash)]
#[serde(rename_all = "snake_case")]
pub enum ServiceAction {
    Start,
    Stop,
    Restart,
    Reload,
    Enable,
    Disable,
    ResetFailed,
}

impl ServiceAction {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Start => "start",
            Self::Stop => "stop",
            Self::Restart => "restart",
            Self::Reload => "reload",
            Self::Enable => "enable",
            Self::Disable => "disable",
            Self::ResetFailed => "reset_failed",
        }
    }
}

/// Deep on-demand inspection details for a single host service (P0 diagnostics + P2 startup timing).
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct ServiceInspectInfo {
    pub name: String,
    pub manager: String,
    pub scope: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub load_state: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub active_state: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sub_state: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub active_enter_timestamp: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exec_start: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub working_dir: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub unit_file_path: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub main_pid: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub memory_bytes: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tasks_current: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exit_code: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub startup_duration_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub unit_file_content: Option<String>,
    #[serde(default)]
    pub recent_errors: Vec<String>,
    #[serde(default)]
    pub listening_ports: Vec<u16>,
}

/// Result of executing a service lifecycle or auto-start action on a remote host.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ServiceActionResult {
    pub ok: bool,
    pub service: String,
    pub manager: String,
    pub action: ServiceAction,
    /// True when the remote OS rejected the action due to insufficient privileges (e.g. sudo/admin needed).
    #[serde(default)]
    pub requires_privilege: bool,
    /// Safe terminal command the user can run interactively (e.g. `sudo systemctl restart nginx.service`).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub suggested_terminal_command: Option<String>,
    pub message: String,
}
