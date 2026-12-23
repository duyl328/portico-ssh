use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::{PolicyEffect, PolicyScope};

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq, PartialOrd, Ord)]
#[serde(rename_all = "snake_case")]
pub enum RiskLevel {
    /// Strict read-only operations that can auto-approve.
    ReadOnly,
    /// Controlled mutations requiring lightweight desktop approval.
    Controlled,
    /// High-risk or hardware-affecting operations requiring explicit strong approval.
    HighRisk,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ParamSpec {
    pub name: String,
    pub description: String,
    #[serde(default)]
    pub required: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub default_value: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct AtomicCommand {
    pub id: Uuid,
    pub name: String,
    pub description: String,
    pub risk_level: RiskLevel,
    pub command_template: String,
    #[serde(default)]
    pub params: Vec<ParamSpec>,
    #[serde(default)]
    pub target_tags: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PlaybookStep {
    pub command_id: Uuid,
    #[serde(default)]
    pub stop_on_error: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Playbook {
    pub id: Uuid,
    pub name: String,
    pub description: String,
    pub steps: Vec<PlaybookStep>,
    #[serde(default)]
    pub target_tags: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PolicyRule {
    pub id: Uuid,
    pub pattern: String,
    pub risk_level: RiskLevel,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(default)]
    pub scope: PolicyScope,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub effect: Option<PolicyEffect>,
}

/// Lifecycle state of an auto-discovered controlled/mutating command suggestion.
#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum CommandSuggestionStatus {
    #[default]
    Pending,
    Accepted,
    Dismissed,
}

/// Parameter slot inferred deterministically from repeated command invocations.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct InferredParamSpec {
    pub name: String,
    pub description: String,
    #[serde(default = "default_true_required")]
    pub required: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub default_value: Option<String>,
    /// Up to 5 recent sanitized concrete values observed for this slot.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub sample_values: Vec<String>,
}

impl InferredParamSpec {
    pub fn to_param_spec(&self) -> ParamSpec {
        ParamSpec {
            name: self.name.clone(),
            description: self.description.clone(),
            required: self.required,
            default_value: self.default_value.clone(),
        }
    }
}

/// Persisted draft suggestion for a controlled/high-risk command distilled from AI history.
/// Never auto-promoted into `atomic_commands` without explicit user confirmation.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct CommandSuggestion {
    pub id: Uuid,
    pub skeleton_hash: String,
    pub suggested_name: String,
    /// Human-readable purpose of this command (preferring AI-supplied `task`, with deterministic fallback).
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub description: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub host_id: Option<Uuid>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub host_name: Option<String>,
    pub os_family: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub workspace: Option<String>,
    pub skeleton_template: String,
    #[serde(default)]
    pub inferred_params: Vec<InferredParamSpec>,
    pub inferred_risk: RiskLevel,
    pub success_count: u32,
    pub prevented_retries: u32,
    #[serde(default)]
    pub shell_friction_bonus: u32,
    pub friction_score: u32,
    #[serde(default)]
    pub sample_commands: Vec<String>,
    pub last_seen_at: DateTime<Utc>,
    #[serde(default)]
    pub status: CommandSuggestionStatus,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub accepted_command_id: Option<Uuid>,
}

const fn default_true_required() -> bool {
    true
}
