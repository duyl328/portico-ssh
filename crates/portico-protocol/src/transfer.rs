use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::{HostId, TransferConflictPolicy};

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum TransferDirection {
    Upload,
    Download,
    CrossHost,
    SameHost,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum TransferMode {
    Sftp,
    DirectServerToServer,
    LocalStreamRelay,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq, Default)]
#[serde(rename_all = "snake_case")]
pub enum TransferOperation {
    #[default]
    Copy,
    Move,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(tag = "state", rename_all = "snake_case")]
pub enum TransferStatus {
    Queued,
    Running,
    Paused,
    Completed,
    Cancelled,
    Failed { message: String },
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TransferJob {
    pub id: Uuid,
    pub file_name: String,
    pub source_label: String,
    pub target_label: String,
    #[serde(default)]
    pub source_host_id: Option<HostId>,
    pub source_path: String,
    #[serde(default)]
    pub target_host_id: Option<HostId>,
    pub target_path: String,
    pub direction: TransferDirection,
    pub operation: TransferOperation,
    pub mode: TransferMode,
    pub conflict_policy: TransferConflictPolicy,
    pub total_bytes: u64,
    pub completed_bytes: u64,
    pub speed_bytes_per_sec: f64,
    pub resumed_from_bytes: u64,
    pub status: TransferStatus,
    pub created_at: DateTime<Utc>,
    pub updated_at: DateTime<Utc>,
}
