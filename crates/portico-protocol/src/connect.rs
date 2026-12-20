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
