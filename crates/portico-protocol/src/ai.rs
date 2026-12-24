use std::collections::BTreeMap;

use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::{
    HostProfile, HostServicesSummary, HostTier, PolicyEffect, RiskLevel, ServiceAutoStartState,
    ServiceRuntimeState,
};

/// Compact host summary optimized for minimal LLM token consumption.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiHostBrief {
    pub name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub group: Option<String>,
    pub up: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub via: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cpu: Option<u8>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mem: Option<u8>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub disk: Option<u8>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub gpu: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub docker: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hw: Option<String>,
    /// Tier 1 Progressive Disclosure: concise one-line role/purpose from the host dossier.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub purpose: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub warn: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub err: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiFleetOverview {
    pub total: usize,
    pub online: usize,
    pub hosts: Vec<AiHostBrief>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action_hint: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiAtomicBrief {
    pub name: String,
    pub description: String,
    pub risk: RiskLevel,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub params: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub signature: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiPlaybookBrief {
    pub name: String,
    pub description: String,
    pub step_count: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiContainerBrief {
    pub name: String,
    pub state: String,
    pub status: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cpu: Option<f32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiHostInspect {
    pub name: String,
    pub up: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub via: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub os: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub remote_shell: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cpu_pct: Option<f32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mem_summary: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub disks: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub gpus: Vec<String>,
    /// Compact summary e.g. "21/22 running"
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub containers_summary: Option<String>,
    /// Only non-running/unhealthy containers are expanded in full by default.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub unhealthy_containers: Vec<AiContainerBrief>,
    /// Healthy running containers compressed to compact strings ("name (cpu%)") to cut ~65% tokens.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub running_containers: Vec<String>,
    /// Full container objects only populated when caller explicitly requests `full_containers: true`.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub containers: Vec<AiContainerBrief>,
    pub profile: HostProfile,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub atomic_commands: Vec<AiAtomicBrief>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub playbooks: Vec<AiPlaybookBrief>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub err: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action_hint: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiServiceReport {
    pub host: String,
    pub service: String,
    pub kind: String,
    pub state: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub detail: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub errors_recent: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub tail: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub output_ref: Option<String>,
    pub total_lines: usize,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action_hint: Option<String>,
}

/// Compact per-service item for token-efficient AI reporting.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiServiceBrief {
    pub name: String,
    pub state: ServiceRuntimeState,
    pub auto_start: bool,
    pub auto_start_state: ServiceAutoStartState,
    pub manager: String,
    pub scope: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub raw_state: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pid: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
}

/// Compact token-efficient report of running/starting & auto-start services on a host.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiHostServicesReport {
    pub host: String,
    pub mode: String,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub managers: Vec<String>,
    pub summary: HostServicesSummary,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub starting: Vec<AiServiceBrief>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub failed: Vec<AiServiceBrief>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub services: Vec<AiServiceBrief>,
    pub truncated: bool,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub warnings: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiExecRequest {
    pub host: String,
    pub command: String,
    #[serde(default)]
    pub cwd: Option<String>,
    #[serde(default)]
    pub workspace: Option<String>,
    #[serde(default)]
    pub sample_secs: Option<u64>,
    #[serde(default)]
    pub max_lines: Option<usize>,
    /// Skip structural folding and return exact cleaned lines (still bounded by budget/pagination).
    #[serde(default)]
    pub raw: bool,
    /// Optional cross-platform environment variables injected before running the command.
    #[serde(default)]
    pub env: BTreeMap<String, String>,
    /// When true and the command outlives `sample_secs`, keep it running in the background and
    /// return `status="running"` with `job_id` + `next_cursor` instead of aborting on timeout.
    #[serde(default)]
    pub auto_async: Option<bool>,
    /// If an approval was already granted, caller can supply its approval_id.
    #[serde(default)]
    pub approval_id: Option<Uuid>,
    /// Optional caller identifier (e.g. "codex", "claude-code", "antigravity", "mcp").
    #[serde(default)]
    pub source: Option<String>,
    /// Optional brief human-readable task / intent shown in Portico approval popups.
    #[serde(default)]
    pub task: Option<String>,
    /// If > 0 and Portico approval is required, hold the RPC open waiting up to this many seconds
    /// for the user to approve/reject, then automatically execute and return the result in one call.
    #[serde(default)]
    pub wait_approval_secs: Option<u64>,
    #[serde(default, rename = "_ai_session_id", skip_serializing_if = "Option::is_none")]
    pub session_id: Option<String>,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum AiExecStatus {
    Ok,
    Running,
    PendingApproval,
    HandedOver,
    Rejected,
    Error,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiExecResponse {
    pub status: AiExecStatus,
    pub host: String,
    pub risk: RiskLevel,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exit_code: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub summary: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub errors: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub lines: Vec<String>,
    pub total_lines: usize,
    pub truncated: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub output_ref: Option<String>,
    /// Optimistic lock hash returned by `ai.fs_read` so callers can pass `expected_hash` to `ai.fs_patch`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub content_hash: Option<String>,
    /// Populated when `status == Running` (auto-promoted from sync exec to background async job).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub job_id: Option<String>,
    /// Next 0-based line cursor to pass to `exec.poll` when `status == Running`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub next_cursor: Option<usize>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub approval_id: Option<Uuid>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action_hint: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiOutputPage {
    pub output_ref: String,
    pub start_line: usize,
    pub end_line: usize,
    pub total_lines: usize,
    pub lines: Vec<String>,
    pub has_more: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiRunAtomicRequest {
    pub host: String,
    pub command: String,
    #[serde(default)]
    pub params: BTreeMap<String, String>,
    #[serde(default)]
    pub approval_id: Option<Uuid>,
    #[serde(default)]
    pub source: Option<String>,
    #[serde(default)]
    pub task: Option<String>,
    #[serde(default)]
    pub wait_approval_secs: Option<u64>,
}

#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum AiApprovalMode {
    /// Portico enforces approval for both L2 Controlled and L3 HighRisk operations.
    Strict,
    /// Delegate L1 & L2 to the calling host Agent (Codex/Claude); Portico acts as a deterministic L3 safety fuse.
    #[default]
    GuardHighRisk,
    /// Pure bridge mode: delegate all approval decisions to the user's host Agent.
    DelegateToAgent,
}

impl AiApprovalMode {
    pub fn requires_portico_approval(self, risk: RiskLevel) -> bool {
        match self {
            Self::Strict => risk != RiskLevel::ReadOnly,
            Self::GuardHighRisk => risk == RiskLevel::HighRisk,
            Self::DelegateToAgent => false,
        }
    }
}

#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct AiApprovalPolicyConfig {
    pub mode: AiApprovalMode,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum ApprovalState {
    Pending,
    Approved,
    HandedOver,
    Rejected,
    Expired,
}

/// Compact summary of a recent AI action executed just before an approval prompt,
/// giving the user instant context on *why* the current command is being requested.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApprovalContextStep {
    pub action: String,
    pub summary: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub host: Option<String>,
    pub timestamp: DateTime<Utc>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ApprovalRecord {
    pub id: Uuid,
    pub host_name: String,
    pub command: String,
    pub risk: RiskLevel,
    pub reason: String,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub host_cautions: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source: Option<String>,
    /// Optional brief human-readable task / intent supplied by the calling AI agent.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub task: Option<String>,
    /// Optional AI session identifier propagated from MCP/CLI activity tracking.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub session_id: Option<String>,
    /// Normalized agent family (`antigravity`, `claude`, `codex`, `cursor`, etc.).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent_kind: Option<String>,
    /// Short session label (e.g. `#731edb` or configured MCP label).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub session_label: Option<String>,
    /// Caller project or workspace name (explicit `project`/`workspace` or basename of caller cwd).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub caller_project: Option<String>,
    /// Up to 3 recent meaningful actions in the same AI session/host prior to this approval.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub recent_context: Vec<ApprovalContextStep>,
    pub state: ApprovalState,
    pub created_at: DateTime<Utc>,
    #[serde(default)]
    pub host_tier: HostTier,
    #[serde(default)]
    pub effect: PolicyEffect,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub countdown_secs: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub matched_rule: Option<String>,
    #[serde(default)]
    pub requires_touch_id: bool,
}

/// Result of handing an AI approval request over to a human interactive terminal.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ApprovalHandoverResult {
    pub approval: ApprovalRecord,
    pub launched: bool,
    pub terminal_used: String,
    pub host_name: String,
    pub endpoint_label: String,
    pub endpoint_address: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CreateAtomicCommandInput {
    pub name: String,
    pub description: String,
    pub risk_level: RiskLevel,
    pub command_template: String,
    #[serde(default)]
    pub params: Vec<crate::ParamSpec>,
    #[serde(default)]
    pub target_tags: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CreatePlaybookInput {
    pub name: String,
    pub description: String,
    /// Step command names or UUIDs.
    pub steps: Vec<String>,
    #[serde(default)]
    pub target_tags: Vec<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct CommandSuggestionListRequest {
    #[serde(default)]
    pub status: Option<crate::CommandSuggestionStatus>,
    #[serde(default)]
    pub host: Option<String>,
    #[serde(default)]
    pub limit: Option<usize>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CommandSuggestionAcceptRequest {
    pub id: Uuid,
    #[serde(default)]
    pub name: Option<String>,
    #[serde(default)]
    pub description: Option<String>,
    #[serde(default)]
    pub command_template: Option<String>,
    #[serde(default)]
    pub params: Option<Vec<crate::ParamSpec>>,
    #[serde(default)]
    pub risk_level: Option<RiskLevel>,
    #[serde(default)]
    pub target_tags: Option<Vec<String>>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CommandSuggestionAcceptResponse {
    pub suggestion: crate::CommandSuggestion,
    pub command: crate::AtomicCommand,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CommandSuggestionDismissRequest {
    pub id: Uuid,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CommandSuggestionExportRequest {
    pub id: Uuid,
    /// Target script shell (`"sh"` or `"ps1"`). Auto-selected from `os_family` when omitted.
    #[serde(default)]
    pub shell: Option<String>,
    /// Optional repo-relative script path (e.g. `scripts/build-win.ps1`).
    #[serde(default)]
    pub script_path: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CommandSuggestionExportResponse {
    pub suggestion_id: Uuid,
    pub shell: String,
    pub filename: String,
    pub script_content: String,
    pub atomic_command: CreateAtomicCommandInput,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DetectedAgent {
    pub id: String,
    pub display_name: String,
    pub detected: bool,
    pub base_dir: String,
    pub skill_path: String,
    pub skill_installed: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mcp_config_path: Option<String>,
    pub mcp_installed: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AgentInstallReport {
    pub action: String,
    pub portico_bin: String,
    pub results: Vec<AgentInstallItem>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AgentInstallItem {
    pub agent_id: String,
    pub display_name: String,
    pub skill_updated: bool,
    pub mcp_updated: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub skill_path: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mcp_config_path: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub note: Option<String>,
}

// --- IDE / Agent Remote Dev Bridge Types ---

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiTunnelOpenRequest {
    pub host: String,
    #[serde(default = "default_loopback")]
    pub remote_host: String,
    pub remote_port: u16,
    #[serde(default)]
    pub local_port: Option<u16>,
    #[serde(default)]
    pub ttl_secs: Option<u64>,
    #[serde(default)]
    pub label: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiTunnelInfo {
    pub id: String,
    pub host: String,
    pub local_addr: String,
    pub local_port: u16,
    pub remote_host: String,
    pub remote_port: u16,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub label: Option<String>,
    pub created_at: DateTime<Utc>,
    pub expires_at: DateTime<Utc>,
    pub active_connections: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiFsSearchRequest {
    pub host: String,
    pub pattern: String,
    #[serde(default)]
    pub path: Option<String>,
    #[serde(default)]
    pub workspace: Option<String>,
    #[serde(default)]
    pub glob: Option<String>,
    #[serde(default)]
    pub max_results: Option<usize>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiFsSearchHit {
    pub path: String,
    pub line: usize,
    pub text: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiFsSearchResponse {
    pub host: String,
    pub root: String,
    pub tool_used: String,
    pub total_hits: usize,
    pub truncated: bool,
    pub hits: Vec<AiFsSearchHit>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiFsPatchEdit {
    pub old_text: String,
    pub new_text: String,
    #[serde(default)]
    pub replace_all: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiFsPatchRequest {
    pub host: String,
    pub path: String,
    #[serde(default)]
    pub workspace: Option<String>,
    #[serde(default)]
    pub old_text: String,
    #[serde(default)]
    pub new_text: String,
    #[serde(default)]
    pub replace_all: bool,
    /// Optional multi-edit batch applied atomically in order (all-or-nothing).
    /// When non-empty, supersedes single `old_text`/`new_text`.
    #[serde(default)]
    pub edits: Vec<AiFsPatchEdit>,
    #[serde(default)]
    pub expected_hash: Option<String>,
    #[serde(default)]
    pub approval_id: Option<Uuid>,
    #[serde(default)]
    pub source: Option<String>,
    #[serde(default)]
    pub task: Option<String>,
    #[serde(default)]
    pub wait_approval_secs: Option<u64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiFsWriteRequest {
    pub host: String,
    pub path: String,
    #[serde(default)]
    pub workspace: Option<String>,
    pub content: String,
    /// Must be true to overwrite an existing file (default false prevents accidental clobbering).
    #[serde(default)]
    pub overwrite: bool,
    /// Automatically create missing parent directories (default true).
    #[serde(default = "default_true_bool")]
    pub create_parents: bool,
    /// Optional optimistic lock hash when overwriting an existing file.
    #[serde(default)]
    pub expected_hash: Option<String>,
    #[serde(default)]
    pub approval_id: Option<Uuid>,
    #[serde(default)]
    pub source: Option<String>,
    #[serde(default)]
    pub task: Option<String>,
    #[serde(default)]
    pub wait_approval_secs: Option<u64>,
}

const fn default_true_bool() -> bool {
    true
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiFsPatchResponse {
    pub status: AiExecStatus,
    pub host: String,
    pub path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub backup_path: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub old_hash: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub new_hash: Option<String>,
    pub replacements: usize,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub diff_preview: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub approval_id: Option<Uuid>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action_hint: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiFsUndoRequest {
    pub host: String,
    pub path: String,
    #[serde(default)]
    pub workspace: Option<String>,
    #[serde(default)]
    pub backup_path: Option<String>,
    #[serde(default)]
    pub approval_id: Option<Uuid>,
    #[serde(default)]
    pub source: Option<String>,
    #[serde(default)]
    pub task: Option<String>,
    #[serde(default)]
    pub wait_approval_secs: Option<u64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiRepoStatusResponse {
    pub host: String,
    pub root: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub branch: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub dirty_files: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub diff_stat: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub tree: Vec<String>,
}

// --- Live AI Connection & Activity Observability ---

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiClientSession {
    pub session_id: String,
    pub client_name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub client_version: Option<String>,
    /// Canonical normalized agent identifier (e.g. "codex", "claude-code", "cursor", "antigravity").
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent_kind: Option<String>,
    /// Human-friendly context tag distinguishing multiple sessions (e.g. project dir name or short id).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub session_label: Option<String>,
    /// Optional local working directory of the connected agent session.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cwd: Option<String>,
    pub transport: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pid: Option<u32>,
    pub connected_at: DateTime<Utc>,
    pub last_seen_at: DateTime<Utc>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_host: Option<String>,
    pub call_count: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiActivityEntry {
    pub id: Uuid,
    pub timestamp: DateTime<Utc>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub session_id: Option<String>,
    pub source: String,
    /// Canonical normalized agent identifier (e.g. "codex", "claude-code", "cursor", "antigravity").
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent_kind: Option<String>,
    /// Human-friendly context tag distinguishing concurrent sessions/windows.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub session_label: Option<String>,
    /// Optional brief human-readable task / intent supplied by the calling AI agent.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub task: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub host: Option<String>,
    pub action: String,
    pub command: String,
    pub risk: RiskLevel,
    pub status: String,
    pub duration_ms: u64,
    pub result_summary: String,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub result_preview: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub output_ref: Option<String>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct AiActivitySnapshot {
    pub active_sessions: Vec<AiClientSession>,
    pub recent_events: Vec<AiActivityEntry>,
    pub total_calls: u64,
}

/// Request to start a long-running remote command asynchronously (e.g. `cargo build`, `docker build`)
/// with policy enforcement and incremental cursor-based log polling.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiAsyncJobStartRequest {
    pub host: String,
    pub command: String,
    #[serde(default)]
    pub cwd: Option<String>,
    #[serde(default)]
    pub workspace: Option<String>,
    /// Optional cross-platform environment variables injected before running the command.
    #[serde(default)]
    pub env: BTreeMap<String, String>,
    #[serde(default)]
    pub timeout_secs: Option<u64>,
    #[serde(default)]
    pub approval_id: Option<Uuid>,
    #[serde(default)]
    pub source: Option<String>,
    #[serde(default)]
    pub task: Option<String>,
    #[serde(default)]
    pub wait_approval_secs: Option<u64>,
    #[serde(default, rename = "_ai_session_id", skip_serializing_if = "Option::is_none")]
    pub session_id: Option<String>,
}

/// Incremental status & log slice for an async remote job started via `ai.exec_start`.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AiAsyncJobStatus {
    pub job_id: String,
    pub host: String,
    pub status: AiExecStatus,
    pub risk: RiskLevel,
    pub running: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exit_code: Option<i32>,
    pub elapsed_ms: u64,
    pub cursor: usize,
    pub next_cursor: usize,
    pub total_lines: usize,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub lines: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub approval_id: Option<Uuid>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub action_hint: Option<String>,
}

/// Request for MCP/CLI single-file or directory upload/download via Portico's SFTP transfer engine.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RemoteCpRequest {
    pub host: String,
    /// `"upload"` (local -> remote) or `"download"` (remote -> local).
    pub direction: String,
    pub local_path: String,
    /// Remote destination/source path (absolute or relative to `workspace` / `work_dir`).
    pub remote_path: String,
    #[serde(default)]
    pub workspace: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RemoteCpResponse {
    pub host: String,
    pub direction: String,
    pub local_path: String,
    pub remote_path: String,
    pub bytes_transferred: u64,
    pub duration_ms: u64,
    pub status: String,
}

/// Request to sync a local project directory into a remote host directory/workspace via a single
/// compressed archive upload (automatically excluding build artifacts, `.git`, and macOS `._*`).
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RemoteSyncRequest {
    pub host: String,
    pub local_dir: String,
    #[serde(default)]
    pub workspace: Option<String>,
    #[serde(default)]
    pub remote_dir: Option<String>,
    /// Optional subpaths relative to `local_dir` (e.g. `["crates", "apps/windows"]`).
    #[serde(default)]
    pub paths: Vec<String>,
    /// Additional glob/name exclude patterns appended to the smart defaults.
    #[serde(default)]
    pub exclude: Vec<String>,
    /// When true, sync only git-modified and untracked files under `local_dir`.
    #[serde(default)]
    pub only_git_changed: bool,
    /// When true, compute file list without uploading or extracting.
    #[serde(default)]
    pub dry_run: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RemoteSyncResponse {
    pub host: String,
    pub local_dir: String,
    pub remote_dir: String,
    pub files_synced: usize,
    pub archive_bytes: u64,
    pub duration_ms: u64,
    pub dry_run: bool,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub sample_files: Vec<String>,
}

fn default_loopback() -> String {
    "127.0.0.1".to_string()
}
