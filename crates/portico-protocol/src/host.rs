use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::{HostSecurityPolicy, HostTier, TransportMode};

pub type HostId = Uuid;

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Host {
    pub id: HostId,
    pub name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub alias: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub group: Option<String>,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub profile: HostProfile,
    pub endpoints: Vec<Endpoint>,
    pub username: String,
    #[serde(default)]
    pub auth: AuthRef,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub proxy_jump: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fingerprint: Option<String>,
    #[serde(default)]
    pub probe_policy: ProbePolicy,
    #[serde(default)]
    pub tier: HostTier,
    #[serde(default)]
    pub transport_mode: TransportMode,
    #[serde(default)]
    pub security_policy: HostSecurityPolicy,
    pub created_at: DateTime<Utc>,
    pub updated_at: DateTime<Utc>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct WorkspaceProfile {
    pub name: String,
    pub root: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub env_bootstrap: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub build_cmd: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub test_cmd: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct HostProfile {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub purpose: Option<String>,
    /// Concise living architecture / topology & design intent ("Why") + key config paths (<= 40 lines).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub architecture: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hardware: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub os_hint: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub work_dir: Option<String>,
    #[serde(default)]
    pub key_services: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub notes: Option<String>,
    #[serde(default)]
    pub cautions: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub workspaces: Vec<WorkspaceProfile>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dossier_updated_at: Option<DateTime<Utc>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dossier_updated_by: Option<String>,
    /// Field names explicitly authored by a human (`purpose`, `architecture`, `notes`, etc.)
    /// that autonomous agent dossier updates must never overwrite.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub human_locked_fields: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Endpoint {
    #[serde(default = "Uuid::new_v4")]
    pub id: Uuid,
    pub label: String,
    pub address: String,
    #[serde(default = "default_ssh_port")]
    pub port: u16,
    #[serde(default)]
    pub priority: u16,
    #[serde(default)]
    pub locked: bool,
}

impl Endpoint {
    pub fn new(label: impl Into<String>, address: impl Into<String>, port: u16, priority: u16) -> Self {
        Self {
            id: Uuid::new_v4(),
            label: label.into(),
            address: address.into(),
            port,
            priority,
            locked: false,
        }
    }
}

pub const fn default_ssh_port() -> u16 {
    22
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum AuthRef {
    #[default]
    AgentOrDefault,
    VaultSecret {
        secret_id: Uuid,
    },
    ExternalKeyFile {
        path: String,
    },
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ProbePolicy {
    pub mode: ProbeMode,
    #[serde(default = "default_probe_interval_secs")]
    pub interval_secs: u64,
    #[serde(default = "default_true")]
    pub collect_docker: bool,
    #[serde(default = "default_true")]
    pub collect_gpu: bool,
}

impl Default for ProbePolicy {
    fn default() -> Self {
        Self {
            mode: ProbeMode::FocusAuto,
            interval_secs: default_probe_interval_secs(),
            collect_docker: true,
            collect_gpu: true,
        }
    }
}

#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum ProbeMode {
    #[default]
    FocusAuto,
    Manual,
    Off,
}

const fn default_probe_interval_secs() -> u64 {
    5
}

const fn default_true() -> bool {
    true
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CreateHostInput {
    pub name: String,
    #[serde(default)]
    pub alias: Option<String>,
    #[serde(default)]
    pub group: Option<String>,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub profile: HostProfile,
    pub endpoints: Vec<Endpoint>,
    pub username: String,
    #[serde(default)]
    pub auth: AuthRef,
    #[serde(default)]
    pub proxy_jump: Option<String>,
    #[serde(default)]
    pub probe_policy: ProbePolicy,
    #[serde(default)]
    pub tier: HostTier,
    #[serde(default)]
    pub transport_mode: TransportMode,
    #[serde(default)]
    pub security_policy: HostSecurityPolicy,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct UpdateHostInput {
    pub host: String,
    #[serde(default)]
    pub name: Option<String>,
    #[serde(default)]
    pub group: Option<String>,
    #[serde(default)]
    pub tags: Option<Vec<String>>,
    #[serde(default)]
    pub username: Option<String>,
    #[serde(default)]
    pub endpoints: Option<Vec<Endpoint>>,
    #[serde(default)]
    pub auth: Option<AuthRef>,
    #[serde(default)]
    pub proxy_jump: Option<String>,
    #[serde(default)]
    pub work_dir: Option<String>,
    #[serde(default)]
    pub probe_policy: Option<ProbePolicy>,
    #[serde(default)]
    pub tier: Option<HostTier>,
    #[serde(default)]
    pub transport_mode: Option<TransportMode>,
    #[serde(default)]
    pub security_policy: Option<HostSecurityPolicy>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct UpdateHostProfileInput {
    pub host: String,
    pub purpose: Option<String>,
    #[serde(default)]
    pub architecture: Option<String>,
    pub hardware: Option<String>,
    pub os_hint: Option<String>,
    pub work_dir: Option<String>,
    pub key_services: Option<Vec<String>>,
    pub notes: Option<String>,
    pub cautions: Option<Vec<String>>,
    #[serde(default)]
    pub workspaces: Option<Vec<WorkspaceProfile>>,
}

/// Incremental, secret-scrubbed host dossier update submitted by an AI Agent (`host.dossier_update`).
/// Preserves human-locked fields and enforces compact per-host size budgets.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct AgentHostDossierPatch {
    pub host: String,
    #[serde(default)]
    pub purpose: Option<String>,
    #[serde(default)]
    pub architecture: Option<String>,
    #[serde(default)]
    pub hardware: Option<String>,
    #[serde(default)]
    pub os_hint: Option<String>,
    #[serde(default)]
    pub work_dir: Option<String>,
    #[serde(default)]
    pub key_services: Option<Vec<String>>,
    #[serde(default)]
    pub remove_key_services: Option<Vec<String>>,
    #[serde(default)]
    pub cautions: Option<Vec<String>>,
    #[serde(default)]
    pub remove_cautions: Option<Vec<String>>,
    #[serde(default)]
    pub notes: Option<String>,
    #[serde(default)]
    pub workspaces: Option<Vec<WorkspaceProfile>>,
    #[serde(default)]
    pub updated_by: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ImportSshConfigResult {
    pub source_path: String,
    pub imported: usize,
    pub skipped: usize,
    pub host_names: Vec<String>,
}
