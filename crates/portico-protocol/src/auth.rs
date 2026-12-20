use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::{AuthRef, HostId};

/// Recommended next user action when automatic SSH credential resolution cannot authenticate.
#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum AuthRecommendedAction {
    UnlockVault,
    AuthorizeOnePassword,
    #[default]
    EnterPassword,
    BindKey,
}

/// Structured guidance returned when automatic credential cascade fails, enabling the UI/CLI
/// to walk the user through the next best action instead of showing a raw SSH error.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct AuthFailureGuidance {
    /// Human-readable summary of credential sources already tried automatically.
    #[serde(default)]
    pub tried_sources: Vec<String>,
    /// Portico vault is initialized (or needed) but currently locked.
    #[serde(default)]
    pub vault_locked: bool,
    /// Number of SSH keys currently available in Portico Vault (when unlocked).
    #[serde(default)]
    pub vault_key_count: usize,
    /// Number of local `~/.ssh` private keys tried.
    #[serde(default)]
    pub local_key_count: usize,
    /// A non-1Password system SSH agent (`SSH_AUTH_SOCK`) was detected.
    #[serde(default)]
    pub system_agent_available: bool,
    /// 1Password SSH Agent socket was detected on this machine.
    #[serde(default)]
    pub one_password_agent_available: bool,
    /// Unsigned SSH public-key probe confirmed 1Password holds a key accepted by this server.
    #[serde(default)]
    pub one_password_key_matched: bool,
    /// Remote SSH server advertised password or keyboard-interactive authentication.
    #[serde(default)]
    pub remote_allows_password: bool,
    /// Primary recommended next step for the user.
    #[serde(default = "default_recommended_action")]
    pub recommended_action: AuthRecommendedAction,
    /// Friendly summary sentence for display.
    #[serde(default)]
    pub summary: String,
}

fn default_recommended_action() -> AuthRecommendedAction {
    AuthRecommendedAction::EnterPassword
}

/// Request payload for `host.auto_auth`: runs the smart credential cascade
/// (Portico Vault -> local keys / system agent -> optional interactive 1Password Agent),
/// optionally auto-binding a matched key or enrolling a dedicated Ed25519 key.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AutoAuthInput {
    pub host: String,
    /// When true, allows triggering interactive external SSH agents (e.g. 1Password Touch ID).
    #[serde(default)]
    pub allow_interactive_agent: bool,
    /// When true, persists matched Vault/local key onto the host so future connects are 1-shot.
    #[serde(default = "default_true")]
    pub auto_bind: bool,
    /// When authenticated via an external agent (such as 1Password), generate and deploy a
    /// dedicated per-host Ed25519 key into remote `~/.ssh/authorized_keys`, save it to Vault,
    /// and bind the host so future sessions never trigger repeated agent prompts.
    #[serde(default)]
    pub enroll_dedicated_key: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub key_name: Option<String>,
    #[serde(default = "default_true")]
    pub trust_new_fingerprint: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AutoAuthResult {
    pub host_id: HostId,
    pub host_name: String,
    pub authenticated: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub matched_source: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub matched_label: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub bound_auth: Option<AuthRef>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub enrolled_secret_id: Option<Uuid>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub enrolled_secret_name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub host_fingerprint: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub guidance: Option<AuthFailureGuidance>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum PasswordSaveMode {
    /// Verify password, deploy a dedicated Ed25519 key into `~/.ssh/authorized_keys`, save to Vault, and bind.
    #[default]
    EnrollKey,
    /// Verify password, save encrypted password in Portico Vault, and bind without modifying remote files.
    SavePassword,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ConnectWithPasswordInput {
    pub host: String,
    pub password: String,
    #[serde(default)]
    pub save_mode: PasswordSaveMode,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub key_name: Option<String>,
    #[serde(default = "default_true")]
    pub trust_new_fingerprint: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ConnectWithPasswordResult {
    pub host_id: HostId,
    pub host_name: String,
    pub save_mode: PasswordSaveMode,
    pub secret_id: Uuid,
    pub secret_name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub public_key: Option<String>,
    pub host_fingerprint: String,
    pub verified: bool,
}

/// Request payload for `host.upgrade_to_dedicated_key`: reuses the host's current working
/// authentication (existing Vault password, imported/shared key, local `~/.ssh` key, or
/// external SSH agent) to deploy a fresh per-host Portico Ed25519 key into remote
/// `~/.ssh/authorized_keys`, verify passwordless login, save it to Vault, and bind the host.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct UpgradeToDedicatedKeyInput {
    pub host: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub key_name: Option<String>,
    #[serde(default = "default_true")]
    pub allow_interactive_agent: bool,
    #[serde(default = "default_true")]
    pub trust_new_fingerprint: bool,
}

fn default_true() -> bool {
    true
}
