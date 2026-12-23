use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::HostId;

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct EndpointProbeResult {
    pub endpoint_id: Uuid,
    pub label: String,
    pub address: String,
    pub port: u16,
    pub priority: u16,
    pub locked: bool,
    pub reachable: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub rtt_ms: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub ssh_banner: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct EndpointSelection {
    pub host_id: HostId,
    pub host_name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub selected: Option<EndpointProbeResult>,
    pub candidates: Vec<EndpointProbeResult>,
}

#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum TerminalApp {
    #[default]
    Auto,
    SystemDefault,
    Ghostty,
    ITerm2,
    Kitty,
    Warp,
    WindowsTerminal,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ConnectPlan {
    pub host_id: HostId,
    pub host_name: String,
    pub username: String,
    pub endpoint: EndpointProbeResult,
    pub host_key_alias: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent_socket: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub askpass_token: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub identity_file: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub proxy_jump: Option<String>,
    /// Pre-composed ssh CLI arguments (excluding `ssh` executable).
    pub ssh_args: Vec<String>,
    /// Populated when persistent `tmux` terminal mode is active on a POSIX host so clients can
    /// auto-reattach cleanly after network drops or laptop sleep.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tmux_session: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LaunchTerminalInput {
    pub host: String,
    #[serde(default)]
    pub terminal: TerminalApp,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub remote_command: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub working_dir: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LaunchTerminalResult {
    pub launched: bool,
    pub terminal_used: String,
    pub host_name: String,
    pub endpoint_label: String,
    pub endpoint_address: String,
    pub rtt_ms: u32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct EnrollKeyInput {
    pub host: String,
    pub password: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub key_name: Option<String>,
    /// Optional explicit port/address override is not needed; uses best reachable endpoint.
    #[serde(default)]
    pub trust_new_fingerprint: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct EnrollKeyResult {
    pub host_id: HostId,
    pub host_name: String,
    pub secret_id: Uuid,
    pub secret_name: String,
    pub public_key: String,
    pub host_fingerprint: String,
    pub verified: bool,
}

fn default_probe_timeout_ms() -> u64 {
    1200
}

fn default_connect_timeout_secs() -> u64 {
    10
}

fn default_keepalive_interval_secs() -> u64 {
    20
}

fn default_keepalive_count_max() -> u32 {
    3
}

fn default_tmux_idle_ttl_mins() -> u64 {
    480 // 8 hours
}

/// Global SSH connection, endpoint probing, KeepAlive, and persistent terminal policy shared by
/// `porticod`, the CLI, and native desktop clients.
#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
pub struct NetworkPolicy {
    /// TCP + SSH banner endpoint probe timeout in milliseconds (400..=10000).
    #[serde(default = "default_probe_timeout_ms")]
    pub probe_timeout_ms: u64,
    /// SSH handshake / `ConnectTimeout` in seconds (3..=60).
    #[serde(default = "default_connect_timeout_secs")]
    pub connect_timeout_secs: u64,
    /// `ServerAliveInterval` / russh keepalive in seconds (0 disables keepalive; max 300).
    #[serde(default = "default_keepalive_interval_secs")]
    pub keepalive_interval_secs: u64,
    /// `ServerAliveCountMax` / max missed keepalive probes before disconnecting (1..=10).
    #[serde(default = "default_keepalive_count_max")]
    pub keepalive_count_max: u32,
    /// Opt-in persistent interactive terminal mode (`tmux` auto-attach on POSIX hosts) so manual
    /// tasks survive public-network drops & laptop sleep. Default: false.
    #[serde(default)]
    pub persistent_terminal_tmux: bool,
    /// Auto-destroy detached idle Portico `tmux` sessions after N minutes (0 = never; default 480 = 8h; max 43200 = 30d).
    #[serde(default = "default_tmux_idle_ttl_mins")]
    pub tmux_idle_ttl_mins: u64,
}

impl Default for NetworkPolicy {
    fn default() -> Self {
        Self {
            probe_timeout_ms: default_probe_timeout_ms(),
            connect_timeout_secs: default_connect_timeout_secs(),
            keepalive_interval_secs: default_keepalive_interval_secs(),
            keepalive_count_max: default_keepalive_count_max(),
            persistent_terminal_tmux: false,
            tmux_idle_ttl_mins: default_tmux_idle_ttl_mins(),
        }
    }
}

impl NetworkPolicy {
    pub fn clamped(self) -> Self {
        Self {
            probe_timeout_ms: self.probe_timeout_ms.clamp(400, 10_000),
            connect_timeout_secs: self.connect_timeout_secs.clamp(3, 60),
            keepalive_interval_secs: self.keepalive_interval_secs.min(300),
            keepalive_count_max: self.keepalive_count_max.clamp(1, 10),
            persistent_terminal_tmux: self.persistent_terminal_tmux,
            tmux_idle_ttl_mins: self.tmux_idle_ttl_mins.min(43_200),
        }
    }
}
