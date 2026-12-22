use std::fmt;
use std::str::FromStr;

use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::RiskLevel;

/// Security classification tier of a managed host, driving default approval and path policies.
#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq, Hash)]
#[serde(rename_all = "snake_case")]
pub enum HostTier {
    /// Development / sandbox host: L1 & L2 auto-allow inside allowed paths, L3 still asks.
    #[default]
    Dev,
    /// Staging / pre-production host: L1 allow, L2 countdown auto-approve, L3 asks.
    Staging,
    /// Production host: L1 allow, L2 & L3 require explicit approval.
    Prod,
    /// Physical hardware / robot / edge controller: L1 allow, L2 asks, L3 handover-only.
    Hardware,
    /// Strictly read-only host: L1 allow, any mutation (L2/L3/fs_patch/sync/sftp write) denied.
    ReadOnly,
}

impl HostTier {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Dev => "dev",
            Self::Staging => "staging",
            Self::Prod => "prod",
            Self::Hardware => "hardware",
            Self::ReadOnly => "read_only",
        }
    }
}

impl fmt::Display for HostTier {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

impl FromStr for HostTier {
    type Err = String;

    fn from_str(s: &str) -> Result<Self, Self::Err> {
        match s.trim().to_ascii_lowercase().as_str() {
            "dev" | "development" => Ok(Self::Dev),
            "staging" | "stage" => Ok(Self::Staging),
            "prod" | "production" => Ok(Self::Prod),
            "hardware" | "hw" | "robot" => Ok(Self::Hardware),
            "read_only" | "readonly" | "ro" => Ok(Self::ReadOnly),
            other => Err(format!(
                "invalid host tier '{other}' (expected dev|staging|prod|hardware|read_only)"
            )),
        }
    }
}

/// Single interactive expect/send step used to navigate a bastion menu before reaching the target shell.
/// Passwords and OTP codes must NEVER be stored in plaintext here; interactive auth uses Vault/KBI channels.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct BastionStep {
    /// Substring or pattern to wait for in bastion PTY output before sending `send`.
    pub expect: String,
    /// Menu selection or target host identifier to send once `expect` matches.
    /// Never store passwords or OTP codes in this field.
    pub send: String,
    /// Whether to append a newline (`\n`) after `send` (defaults to `true`).
    #[serde(default = "default_true")]
    pub send_newline: bool,
    /// Per-step expect wait timeout in milliseconds (defaults to 10_000 ms).
    #[serde(default = "default_bastion_step_timeout_ms")]
    pub timeout_ms: u64,
}

/// How Portico executes non-interactive remote commands on a host.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum TransportMode {
    /// Standard SSH `exec` channel (default for direct and ProxyJump hosts).
    #[default]
    Exec,
    /// Isolated interactive PTY shell through a menu-driven bastion host, navigated via `steps`
    /// and framed with deterministic boundary sentinels.
    BastionShell {
        /// Ordered menu navigation steps executed after opening the bastion shell.
        #[serde(default)]
        steps: Vec<BastionStep>,
        /// Optional prompt hint indicating the target shell is ready after menu navigation.
        #[serde(default, skip_serializing_if = "Option::is_none")]
        ready_prompt: Option<String>,
    },
}

/// Per-host security boundary and approval overrides.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct HostSecurityPolicy {
    /// Explicit allowlist of directory/file prefixes where AI writes are permitted.
    /// When empty, non-protected paths outside `deny_paths` remain eligible subject to tier policy.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub allowed_write_paths: Vec<String>,
    /// Explicit denylist of path prefixes blocked from AI modification (in addition to built-in
    /// protected system paths such as `/etc` and `~/.ssh`).
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub deny_paths: Vec<String>,
    /// When true on macOS, allows Touch ID-authenticated sudo elevation via Portico's secure stdin pipe.
    /// Sudo is NEVER silently or countdown auto-approved regardless of this setting.
    #[serde(default)]
    pub touch_id_sudo_enabled: bool,
    /// Optional per-host override for L2 `CountdownAuto` delay in seconds.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub countdown_secs: Option<u64>,
}

/// Scope selector for policy rules and JIT grants, ordered from broadest to most specific.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq, Hash)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum PolicyScope {
    /// Applies to every managed host.
    #[default]
    Global,
    /// Applies to all hosts in the given security tier.
    Tier { tier: HostTier },
    /// Applies to all hosts in the given group (case-insensitive).
    Group { group: String },
    /// Applies to all hosts carrying the given tag (case-insensitive).
    Tag { tag: String },
    /// Applies to a specific host matched by UUID, name, or alias.
    Host { host: String },
}

impl PolicyScope {
    /// Precedence rank (`Global=0 < Tier=1 < Group=2 < Tag=3 < Host=4`).
    pub const fn specificity(&self) -> u8 {
        match self {
            Self::Global => 0,
            Self::Tier { .. } => 1,
            Self::Group { .. } => 2,
            Self::Tag { .. } => 3,
            Self::Host { .. } => 4,
        }
    }
}

/// Deterministic enforcement effect produced by the 3D policy engine (Host × Command × Path).
#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize, PartialEq, Eq, PartialOrd, Ord, Hash)]
#[serde(rename_all = "snake_case")]
pub enum PolicyEffect {
    /// Execute immediately without blocking for user approval.
    Allow,
    /// Auto-approve after a visible countdown when an active UI/CLI watcher is connected;
    /// degrades safely to `Ask` when no watcher is connected; never valid for L3 or sudo.
    CountdownAuto,
    /// Pause and require explicit human approval via desktop card, CLI watcher, or native prompt.
    #[default]
    Ask,
    /// Refuse direct AI execution and require interactive terminal handover.
    HandoverOnly,
    /// Hard-block execution (e.g. ReadOnly host mutation or protected path violation).
    Deny,
}

impl PolicyEffect {
    pub const fn is_auto_allow(self) -> bool {
        matches!(self, Self::Allow | Self::CountdownAuto)
    }

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Allow => "allow",
            Self::CountdownAuto => "countdown_auto",
            Self::Ask => "ask",
            Self::HandoverOnly => "handover_only",
            Self::Deny => "deny",
        }
    }
}

/// Time-bounded Just-In-Time (JIT) approval exemption for controlled (L2) operations.
/// Invariant: A JIT grant NEVER exempts `RiskLevel::HighRisk` (L3), `sudo`, or path-boundary violations.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct JitGrant {
    pub id: Uuid,
    #[serde(default)]
    pub scope: PolicyScope,
    #[serde(default = "default_jit_max_risk")]
    pub max_risk: RiskLevel,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub allowed_paths: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    pub created_at: DateTime<Utc>,
    pub expires_at: DateTime<Utc>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub revoked_at: Option<DateTime<Utc>>,
    #[serde(default = "default_jit_max_writes_per_min")]
    pub max_writes_per_min: u32,
}

impl JitGrant {
    /// Default JIT grant duration: 15 minutes (900 seconds).
    pub const DEFAULT_TTL_SECS: i64 = 900;
    /// Default sliding-window write-rate circuit breaker threshold per minute.
    pub const DEFAULT_MAX_WRITES_PER_MIN: u32 = 12;

    pub fn is_active_at(&self, now: DateTime<Utc>) -> bool {
        self.revoked_at.is_none() && now < self.expires_at
    }

    pub fn is_active(&self) -> bool {
        self.is_active_at(Utc::now())
    }

    /// Hard invariant: JIT grants can only cover `ReadOnly` or `Controlled`, NEVER `HighRisk`.
    pub fn allows_risk(&self, risk: RiskLevel) -> bool {
        risk < RiskLevel::HighRisk && risk <= self.max_risk
    }
}

/// Single prompt item inside an SSH RFC 4256 `keyboard-interactive` authentication challenge.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct KbiPrompt {
    pub prompt: String,
    /// Whether the client UI may echo user input (`false` for OTP / password prompts).
    #[serde(default)]
    pub echo: bool,
}

/// Pending SSH `keyboard-interactive` 2FA/OTP authentication challenge awaiting user input.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct KbiChallenge {
    pub challenge_id: Uuid,
    pub host_name: String,
    #[serde(default)]
    pub username: String,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub instructions: String,
    #[serde(default)]
    pub prompts: Vec<KbiPrompt>,
    pub created_at: DateTime<Utc>,
    pub expires_at: DateTime<Utc>,
}

/// User response submitted to resolve a pending `KbiChallenge`. Secret values must never be logged.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct KbiChallengeReply {
    pub challenge_id: Uuid,
    #[serde(default)]
    pub responses: Vec<String>,
    #[serde(default)]
    pub cancelled: bool,
}

const fn default_true() -> bool {
    true
}

const fn default_bastion_step_timeout_ms() -> u64 {
    10_000
}

const fn default_jit_max_risk() -> RiskLevel {
    RiskLevel::Controlled
}

const fn default_jit_max_writes_per_min() -> u32 {
    JitGrant::DEFAULT_MAX_WRITES_PER_MIN
}

#[cfg(test)]
mod tests {
    use chrono::Duration;
    use serde_json::json;

    use super::*;
    use crate::{ApprovalRecord, ApprovalState, Host, PolicyRule};

    #[test]
    fn legacy_host_json_deserializes_with_backward_compatible_defaults() {
        let now = Utc::now().to_rfc3339();
        let legacy = json!({
            "id": Uuid::new_v4(),
            "name": "legacy-box",
            "endpoints": [{
                "id": Uuid::new_v4(),
                "label": "LAN",
                "address": "10.0.0.10",
                "port": 22
            }],
            "username": "ops",
            "created_at": now,
            "updated_at": now
        });

        let host: Host = serde_json::from_value(legacy).expect("legacy host must deserialize");
        assert_eq!(host.tier, HostTier::Dev);
        assert_eq!(host.transport_mode, TransportMode::Exec);
        assert_eq!(host.security_policy, HostSecurityPolicy::default());
        assert!(!host.security_policy.touch_id_sudo_enabled);
        assert!(host.security_policy.allowed_write_paths.is_empty());
        assert!(host.security_policy.deny_paths.is_empty());
        assert_eq!(host.security_policy.countdown_secs, None);
    }

    #[test]
    fn legacy_approval_and_policy_rule_json_deserialize_cleanly() {
        let legacy_approval = json!({
            "id": Uuid::new_v4(),
            "host_name": "prod-01",
            "command": "systemctl restart nginx",
            "risk": "controlled",
            "reason": "service mutation",
            "state": "pending",
            "created_at": Utc::now().to_rfc3339()
        });
        let rec: ApprovalRecord =
            serde_json::from_value(legacy_approval).expect("legacy approval must deserialize");
        assert_eq!(rec.state, ApprovalState::Pending);
        assert_eq!(rec.host_tier, HostTier::Dev);
        assert_eq!(rec.effect, PolicyEffect::Ask);
        assert_eq!(rec.countdown_secs, None);
        assert_eq!(rec.matched_rule, None);
        assert!(!rec.requires_touch_id);

        let legacy_rule = json!({
            "id": Uuid::new_v4(),
            "pattern": "motor_enable",
            "risk_level": "high_risk"
        });
        let rule: PolicyRule =
            serde_json::from_value(legacy_rule).expect("legacy policy rule must deserialize");
        assert_eq!(rule.scope, PolicyScope::Global);
        assert_eq!(rule.effect, None);
    }

    #[test]
    fn bastion_transport_jit_grant_and_kbi_challenge_roundtrip() {
        let transport = TransportMode::BastionShell {
            steps: vec![BastionStep {
                expect: "Select target:".into(),
                send: "2".into(),
                send_newline: true,
                timeout_ms: 8_000,
            }],
            ready_prompt: Some("$ ".into()),
        };
        let encoded = serde_json::to_value(&transport).unwrap();
        assert_eq!(encoded["type"], "bastion_shell");
        let decoded: TransportMode = serde_json::from_value(encoded).unwrap();
        assert_eq!(decoded, transport);

        let now = Utc::now();
        let grant = JitGrant {
            id: Uuid::new_v4(),
            scope: PolicyScope::Host {
                host: "prod-api".into(),
            },
            max_risk: RiskLevel::HighRisk, // Even if forced, invariant rejects HighRisk!
            allowed_paths: vec!["/srv/api".into()],
            source: Some("mcp".into()),
            reason: Some("deploy window".into()),
            created_at: now,
            expires_at: now + Duration::seconds(JitGrant::DEFAULT_TTL_SECS),
            revoked_at: None,
            max_writes_per_min: JitGrant::DEFAULT_MAX_WRITES_PER_MIN,
        };
        assert!(grant.is_active_at(now));
        assert!(grant.allows_risk(RiskLevel::Controlled));
        assert!(!grant.allows_risk(RiskLevel::HighRisk));

        let kbi = KbiChallenge {
            challenge_id: Uuid::new_v4(),
            host_name: "bastion-prod".into(),
            username: "ops".into(),
            name: "2FA".into(),
            instructions: "Enter TOTP code".into(),
            prompts: vec![KbiPrompt {
                prompt: "Verification code: ".into(),
                echo: false,
            }],
            created_at: now,
            expires_at: now + Duration::seconds(120),
        };
        let kbi_rt: KbiChallenge =
            serde_json::from_str(&serde_json::to_string(&kbi).unwrap()).unwrap();
        assert_eq!(kbi_rt, kbi);
    }
}
