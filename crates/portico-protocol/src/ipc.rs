use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::{HostSnapshot, RiskLevel};

pub const PROTOCOL_VERSION: &str = "0.2";
pub const DAEMON_CAPABILITIES: &[&str] = &[
    "hosts",
    "vault",
    "auth_cascade",
    "proxy_jump",
    "ai_bridge",
    "ai_async_exec",
    "approval_handover",
    "sftp_pipelined",
    "transfers",
    "tunnels_persistent",
    "socks5_dynamic",
    "commands_full_crud",
    "telemetry",
    "telemetry_verbose_config",
    "host_services",
    "host_services_ops",
    "command_suggestions",
    "host_dossier",
];

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct IpcRequest {
    pub id: u64,
    pub method: String,
    #[serde(default)]
    pub params: Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct IpcResponse {
    pub id: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub result: Option<Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<IpcError>,
}

impl IpcResponse {
    pub fn ok(id: u64, result: Value) -> Self {
        Self {
            id,
            result: Some(result),
            error: None,
        }
    }

    pub fn err(id: u64, code: impl Into<String>, message: impl Into<String>) -> Self {
        Self {
            id,
            result: None,
            error: Some(IpcError {
                code: code.into(),
                message: message.into(),
            }),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct IpcError {
    pub code: String,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DaemonStatus {
    pub version: String,
    pub protocol_version: String,
    pub pid: u32,
    pub started_at: DateTime<Utc>,
    pub data_dir: String,
    pub socket_path: String,
    pub host_count: usize,
    pub vault_initialized: bool,
    pub vault_unlocked: bool,
    #[serde(default)]
    pub capabilities: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub binary_path: Option<String>,
    #[serde(default)]
    pub active_async_jobs: usize,
    #[serde(default)]
    pub active_transfers: usize,
    #[serde(default)]
    pub active_exec_calls: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "event", rename_all = "snake_case")]
pub enum IpcEvent {
    SnapshotUpdated {
        snapshot: HostSnapshot,
    },
    ApprovalRequested {
        request_id: String,
        host_name: String,
        risk_level: RiskLevel,
        command: String,
        reason: String,
    },
}
