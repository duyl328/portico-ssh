use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};

use crate::HostId;

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct RemoteFileEntry {
    pub name: String,
    pub path: String,
    pub is_dir: bool,
    pub is_symlink: bool,
    #[serde(default)]
    pub symlink_target: Option<String>,
    pub permissions: String,
    pub mode: u32,
    pub size_bytes: u64,
    #[serde(default)]
    pub modified_at: Option<DateTime<Utc>>,
    pub owner: String,
    pub group: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SftpListResult {
    pub host_id: HostId,
    pub path: String,
    pub canonical_path: String,
    pub entries: Vec<RemoteFileEntry>,
    pub fetched_at: DateTime<Utc>,
    #[serde(default)]
    pub transport_mode: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct BundledHelperInfo {
    pub os: String,
    pub arch: String,
    pub size_bytes: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SftpHelperStatus {
    pub host_id: HostId,
    pub transport_mode: String,
    pub remote_os: String,
    pub remote_arch: String,
    pub helper_installed: bool,
    pub bundled_available: bool,
    pub bundled_size_bytes: Option<u64>,
    pub remote_path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SftpInjectResult {
    pub host_id: HostId,
    pub remote_path: String,
    pub arch: String,
    pub size_bytes: u64,
    pub transport_mode: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SftpStatResult {
    pub host_id: HostId,
    pub entry: RemoteFileEntry,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SftpSearchResult {
    pub host_id: HostId,
    pub root: String,
    pub query: String,
    pub entries: Vec<RemoteFileEntry>,
    pub truncated: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SftpDirSizeResult {
    pub host_id: HostId,
    pub path: String,
    pub total_bytes: u64,
    #[serde(default)]
    pub file_count: Option<u64>,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum ArchiveFormat {
    TarGz,
    Zip,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SftpArchiveResult {
    pub host_id: HostId,
    pub archive_path: String,
    pub target_dir: String,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq, Default)]
#[serde(rename_all = "snake_case")]
pub enum TransferConflictPolicy {
    #[default]
    Overwrite,
    Skip,
    Rename,
}
