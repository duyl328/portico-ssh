use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::HostId;

/// Type of SSH port forwarding rule.
#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum PortForwardKind {
    /// Local port forward (`-L`): local `bind_address:local_port` -> remote `remote_host:remote_port`.
    Local,
    /// Remote port forward (`-R`): remote `bind_address:remote_port` -> local `remote_host:local_port`.
    Remote,
    /// Dynamic SOCKS5 proxy (`-D`): local `bind_address:local_port` -> arbitrary targets via SSH host.
    DynamicSocks5,
}

impl PortForwardKind {
    pub fn flag(self) -> &'static str {
        match self {
            Self::Local => "-L",
            Self::Remote => "-R",
            Self::DynamicSocks5 => "-D",
        }
    }
}

/// Persisted port-forwarding rule saved in `tunnels.json` and managed by `porticod`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PortForwardRule {
    pub id: Uuid,
    pub host_id: HostId,
    pub host_name: String,
    pub kind: PortForwardKind,
    #[serde(default)]
    pub label: String,
    /// Bind interface (`127.0.0.1` or `0.0.0.0`).
    #[serde(default = "default_loopback_bind")]
    pub bind_address: String,
    /// Local listening port (for `Local` and `DynamicSocks5`) or local target port (for `Remote`).
    pub local_port: u16,
    /// Remote target address (for `Local`) or local target address (for `Remote`); unused for `DynamicSocks5`.
    #[serde(default = "default_loopback_bind")]
    pub remote_host: String,
    /// Remote target port (for `Local`), remote listening port (for `Remote`), or `0` for `DynamicSocks5`.
    #[serde(default)]
    pub remote_port: u16,
    /// Optional cross-host relay target host ID (for UI-orchestrated 2-hop relay rules).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub target_host_id: Option<HostId>,
    /// Automatically restore this rule on startup or system wake.
    #[serde(default = "default_true")]
    pub auto_start: bool,
    pub created_at: DateTime<Utc>,
}

impl PortForwardRule {
    pub fn access_url(&self) -> String {
        let display_bind = if self.bind_address == "0.0.0.0" {
            "0.0.0.0"
        } else {
            &self.bind_address
        };
        match self.kind {
            PortForwardKind::DynamicSocks5 => {
                format!("socks5h://{display_bind}:{}", self.local_port)
            }
            PortForwardKind::Local => format!("http://{display_bind}:{}", self.local_port),
            PortForwardKind::Remote => {
                format!("{}:{display_bind}:{}", self.host_name, self.remote_port)
            }
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CreatePortForwardRuleInput {
    /// Host name, alias, or UUID.
    pub host: String,
    pub kind: PortForwardKind,
    #[serde(default)]
    pub label: String,
    #[serde(default = "default_loopback_bind")]
    pub bind_address: String,
    pub local_port: u16,
    #[serde(default = "default_loopback_bind")]
    pub remote_host: String,
    #[serde(default)]
    pub remote_port: u16,
    #[serde(default)]
    pub target_host_id: Option<HostId>,
    #[serde(default = "default_true")]
    pub auto_start: bool,
    #[serde(default = "default_true")]
    pub start_now: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PortForwardRuleStatus {
    pub rule: PortForwardRule,
    pub active: bool,
    pub active_connections: u64,
    pub access_url: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_error: Option<String>,
}

fn default_loopback_bind() -> String {
    "127.0.0.1".to_string()
}

fn default_true() -> bool {
    true
}
