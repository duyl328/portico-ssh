use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Duration;

use portico_protocol::{AuthRef, Host};
use russh::keys::{HashAlg, PrivateKey, decode_secret_key};
use uuid::Uuid;

use crate::VaultManager;
use crate::ssh::client::{ResolvedAuth, resolve_host_auth};
use crate::ssh_config::{
    discover_identity_agents_from_ssh_config, discover_identity_files_for_host,
};

/// Controls how aggressive the automatic SSH authentication cascade should be.
#[derive(Debug, Clone, Copy)]
pub struct AuthCascadeOptions {
    /// Allow triggering interactive external SSH agents (e.g. 1Password Touch ID).
    /// Must stay `false` during background telemetry probes and `true` for user-triggered auth.
    pub allow_interactive_agent: bool,
    /// When `allow_interactive_agent == false`, perform a zero-prompt unsigned publickey probe
    /// against 1Password SSH Agent identities so guidance can tell the user with certainty
    /// whether 1Password holds a key accepted by this server.
    pub probe_one_password_silently: bool,
    /// Maximum number of fresh SSH handshakes when rotating past server `MaxAuthTries`.
    pub max_handshakes: usize,
    /// Timeout per handshake / auth step.
    pub timeout: Duration,
    /// Trust new host key fingerprints (TOFU).
    pub trust_new_fingerprint: bool,
}

impl Default for AuthCascadeOptions {
    fn default() -> Self {
        Self {
            allow_interactive_agent: false,
            probe_one_password_silently: true,
            max_handshakes: 4,
            timeout: Duration::from_secs(10),
            trust_new_fingerprint: true,
        }
    }
}

#[derive(Debug, Clone)]
pub struct VaultKeyCandidate {
    pub secret_id: Uuid,
    pub name: String,
    pub key: Arc<PrivateKey>,
    pub fingerprint: String,
    pub relevance_score: u32,
}

#[derive(Debug, Clone)]
pub struct LocalKeyCandidate {
    pub path: String,
    pub key: Arc<PrivateKey>,
    pub fingerprint: String,
}

/// Snapshot of candidate credentials assembled synchronously before network I/O
/// (so callers never hold a Vault lock across SSH roundtrips).
#[derive(Debug, Clone)]
pub struct AuthCandidatePlan {
    pub host_is_auto: bool,
    pub vault_locked: bool,
    pub explicit_auth: Option<Result<ResolvedAuth, String>>,
    pub explicit_label: Option<String>,
    pub vault_keys: Vec<VaultKeyCandidate>,
    pub local_keys: Vec<LocalKeyCandidate>,
    pub system_agent_socket: Option<String>,
    pub one_password_agent_socket: Option<String>,
}

#[derive(Debug, Clone)]
pub enum MatchedCredential {
    Explicit { label: String },
    VaultSecret { secret_id: Uuid, name: String },
    LocalKeyFile { path: String },
    SystemAgent { comment: String },
    OnePasswordAgent { comment: String },
}

impl MatchedCredential {
    pub fn source_kind(&self) -> &'static str {
        match self {
            Self::Explicit { .. } => "explicit",
            Self::VaultSecret { .. } => "vault",
            Self::LocalKeyFile { .. } => "local_key",
            Self::SystemAgent { .. } => "system_agent",
            Self::OnePasswordAgent { .. } => "onepassword_agent",
        }
    }

    pub fn display_label(&self) -> String {
        match self {
            Self::Explicit { label } => label.clone(),
            Self::VaultSecret { name, .. } => name.clone(),
            Self::LocalKeyFile { path } => path.clone(),
            Self::SystemAgent { comment } => {
                if comment.is_empty() {
                    "系统 SSH Agent".into()
                } else {
                    format!("系统 Agent ({comment})")
                }
            }
            Self::OnePasswordAgent { comment } => {
                if comment.is_empty() {
                    "1Password SSH Agent".into()
                } else {
                    format!("1Password ({comment})")
                }
            }
        }
    }
}

/// Collects deduplicated Portico Vault keys (ranked by host relevance) followed by local `~/.ssh`
/// private keys, skipping any key fingerprints already recorded in `seen_fps`.
fn collect_ordered_fallback_keys(
    host: &Host,
    vault: &VaultManager,
    seen_fps: &mut HashSet<String>,
) -> (Vec<VaultKeyCandidate>, Vec<LocalKeyCandidate>) {
    // Tier 1: Portico Vault SSH private keys, ranked by host name/alias/endpoint similarity.
    let mut vault_keys = Vec::new();
    for (meta, pem, passphrase) in vault.list_ssh_private_keys() {
        if let Ok(key) = decode_secret_key(&pem, passphrase.as_deref()) {
            let fp = key.public_key().fingerprint(HashAlg::Sha256).to_string();
            if seen_fps.insert(fp.clone()) {
                let score = score_key_relevance(&meta.name, host);
                vault_keys.push(VaultKeyCandidate {
                    secret_id: meta.id,
                    name: meta.name,
                    key: Arc::new(key),
                    fingerprint: fp,
                    relevance_score: score,
                });
            }
        }
    }
    vault_keys.sort_by(|a, b| b.relevance_score.cmp(&a.relevance_score));

    // Tier 2: System ~/.ssh/config IdentityFiles + local ~/.ssh private key files.
    let local_keys = discover_local_private_keys(host, seen_fps);
    (vault_keys, local_keys)
}

/// Builds the ordered 4-tier candidate plan synchronously while holding a brief read lock on Vault.
/// Even when a host has an explicit binding (`VaultSecret` or `ExternalKeyFile`), Portico still
/// populates deduplicated fallback tiers so cascade recovery tries our bound credential FIRST and
/// then steps deterministically through remaining Vault keys -> local keys -> system agent -> 1Password.
pub fn build_auth_candidate_plan(host: &Host, vault: &VaultManager) -> AuthCandidatePlan {
    let vault_locked = vault.is_initialized() && !vault.is_unlocked();
    let (system_agent_socket, one_password_agent_socket) = discover_agent_sockets();

    match &host.auth {
        AuthRef::VaultSecret { secret_id } => {
            let label = vault
                .list_meta()
                .ok()
                .and_then(|list| list.into_iter().find(|m| m.id == *secret_id).map(|m| m.name))
                .unwrap_or_else(|| "密钥库凭证".into());
            let explicit = resolve_host_auth(host, vault).map_err(|e| e.to_string());
            let mut seen_fps = HashSet::new();
            if let Ok(ResolvedAuth::PrivateKey(ref key)) = explicit {
                seen_fps.insert(key.public_key().fingerprint(HashAlg::Sha256).to_string());
            }
            let (vault_keys, local_keys) = collect_ordered_fallback_keys(host, vault, &mut seen_fps);
            AuthCandidatePlan {
                host_is_auto: false,
                vault_locked,
                explicit_auth: Some(explicit),
                explicit_label: Some(label),
                vault_keys,
                local_keys,
                system_agent_socket,
                one_password_agent_socket,
            }
        }
        AuthRef::ExternalKeyFile { path } => {
            let explicit = resolve_host_auth(host, vault).map_err(|e| e.to_string());
            let mut seen_fps = HashSet::new();
            if let Ok(ResolvedAuth::PrivateKey(ref key)) = explicit {
                seen_fps.insert(key.public_key().fingerprint(HashAlg::Sha256).to_string());
            }
            let (vault_keys, local_keys) = collect_ordered_fallback_keys(host, vault, &mut seen_fps);
            AuthCandidatePlan {
                host_is_auto: false,
                vault_locked,
                explicit_auth: Some(explicit),
                explicit_label: Some(path.clone()),
                vault_keys,
                local_keys,
                system_agent_socket,
                one_password_agent_socket,
            }
        }
        AuthRef::AgentOrDefault => {
            let mut seen_fps = HashSet::new();
            let (vault_keys, local_keys) = collect_ordered_fallback_keys(host, vault, &mut seen_fps);

            AuthCandidatePlan {
                host_is_auto: true,
                vault_locked,
                explicit_auth: None,
                explicit_label: None,
                vault_keys,
                local_keys,
                system_agent_socket,
                one_password_agent_socket,
            }
        }
    }
}

/// Computes a simple relevance score between a secret/comment name and a host's identity.
pub fn score_key_relevance(label: &str, host: &Host) -> u32 {
    let label_lower = label.trim().to_ascii_lowercase();
    if label_lower.is_empty() {
        return 0;
    }
    let label_norm = normalize_token(&label_lower);

    let mut targets: Vec<String> = vec![host.name.to_ascii_lowercase()];
    if let Some(ref alias) = host.alias {
        targets.push(alias.to_ascii_lowercase());
    }
    for ep in &host.endpoints {
        targets.push(ep.address.to_ascii_lowercase());
    }

    let mut best = 0u32;
    for target in &targets {
        if target.is_empty() {
            continue;
        }
        let target_norm = normalize_token(target);
        if label_lower == *target {
            best = best.max(100);
        } else if !label_norm.is_empty() && label_norm == target_norm {
            best = best.max(90);
        } else if label_lower.contains(target) || target.contains(&label_lower) {
            best = best.max(70);
        } else if !label_norm.is_empty()
            && !target_norm.is_empty()
            && (label_norm.contains(&target_norm) || target_norm.contains(&label_norm))
        {
            best = best.max(60);
        } else {
            let label_tokens: HashSet<&str> = label_lower
                .split(|c: char| !c.is_ascii_alphanumeric())
                .filter(|t| t.len() >= 2)
                .collect();
            let target_tokens: HashSet<&str> = target
                .split(|c: char| !c.is_ascii_alphanumeric())
                .filter(|t| t.len() >= 2)
                .collect();
            let overlap = label_tokens.intersection(&target_tokens).count();
            if overlap > 0 {
                best = best.max((overlap as u32 * 25).min(55));
            }
        }
    }
    best
}

fn normalize_token(s: &str) -> String {
    s.chars()
        .filter(|c| c.is_ascii_alphanumeric())
        .collect()
}

/// Discovers local unencrypted private keys from `~/.ssh/config` matches and `~/.ssh/` directory.
fn discover_local_private_keys(
    host: &Host,
    seen_fps: &mut HashSet<String>,
) -> Vec<LocalKeyCandidate> {
    let Some(home) = std::env::var("HOME")
        .ok()
        .or_else(|| std::env::var("USERPROFILE").ok())
    else {
        return Vec::new();
    };
    let ssh_dir = PathBuf::from(&home).join(".ssh");
    if !ssh_dir.is_dir() {
        return Vec::new();
    }

    let mut candidate_paths: Vec<PathBuf> = Vec::new();
    let mut seen_paths: HashSet<PathBuf> = HashSet::new();

    let config_path = ssh_dir.join("config");
    if config_path.is_file() {
        let addrs: Vec<&str> = host.endpoints.iter().map(|e| e.address.as_str()).collect();
        for p in discover_identity_files_for_host(
            &config_path,
            &host.name,
            host.alias.as_deref(),
            &addrs,
        ) {
            let pb = PathBuf::from(p);
            if pb.is_file() && seen_paths.insert(pb.clone()) {
                candidate_paths.push(pb);
            }
        }
    }

    for name in ["id_ed25519", "id_ecdsa", "id_rsa"] {
        let pb = ssh_dir.join(name);
        if pb.is_file() && seen_paths.insert(pb.clone()) {
            candidate_paths.push(pb);
        }
    }

    let mut extra_paths: Vec<(u32, PathBuf)> = Vec::new();
    if let Ok(entries) = std::fs::read_dir(&ssh_dir) {
        for entry in entries.flatten() {
            let pb = entry.path();
            if !pb.is_file() {
                continue;
            }
            let Some(fname) = pb.file_name().and_then(|s| s.to_str()) else {
                continue;
            };
            if fname.ends_with(".pub")
                || fname.starts_with("known_hosts")
                || fname.starts_with("config")
                || fname.starts_with("authorized_keys")
                || fname == "environment"
                || fname == "rc"
                || seen_paths.contains(&pb)
            {
                continue;
            }
            if let Ok(meta) = entry.metadata() {
                if meta.len() == 0 || meta.len() > 32 * 1024 {
                    continue;
                }
            }
            extra_paths.push((score_key_relevance(fname, host), pb));
        }
    }
    extra_paths.sort_by(|a, b| b.0.cmp(&a.0));
    for (_, pb) in extra_paths {
        if seen_paths.insert(pb.clone()) {
            candidate_paths.push(pb);
        }
    }

    let mut out = Vec::new();
    for pb in candidate_paths {
        let Ok(pem) = std::fs::read_to_string(&pb) else {
            continue;
        };
        if !pem.contains("PRIVATE KEY") {
            continue;
        }
        if let Ok(key) = decode_secret_key(&pem, None) {
            let fp = key.public_key().fingerprint(HashAlg::Sha256).to_string();
            if seen_fps.insert(fp.clone()) {
                out.push(LocalKeyCandidate {
                    path: pb.to_string_lossy().to_string(),
                    key: Arc::new(key),
                    fingerprint: fp,
                });
            }
        }
    }
    out
}

/// Discovers `(system_agent_socket, one_password_agent_socket)` on the current host.
///
/// On macOS/Linux this inspects `~/.ssh/config` `IdentityAgent`, known 1Password Unix socket
/// paths, and `SSH_AUTH_SOCK`. On Windows, 1Password for Windows takes over the standard
/// OpenSSH Authentication Agent named pipe (`\\.\pipe\openssh-ssh-agent`), so we detect that
/// pipe and classify it as 1Password when the 1Password desktop IPC pipe is present.
pub fn discover_agent_sockets() -> (Option<String>, Option<String>) {
    let mut system_sock: Option<String> = None;
    let mut op_sock: Option<String> = None;

    if let Some(home) = std::env::var("HOME")
        .ok()
        .or_else(|| std::env::var("USERPROFILE").ok())
    {
        let config_path = Path::new(&home).join(".ssh").join("config");
        for agent_path in discover_identity_agents_from_ssh_config(&config_path) {
            if Path::new(&agent_path).exists() {
                if is_one_password_socket(&agent_path) {
                    op_sock.get_or_insert(agent_path);
                } else {
                    system_sock.get_or_insert(agent_path);
                }
            }
        }

        if op_sock.is_none() {
            let candidates = [
                PathBuf::from(&home)
                    .join("Library/Group Containers/2BUA8C4S2C.com.1password/t/agent.sock"),
                PathBuf::from(&home).join(".1password/agent.sock"),
            ];
            for p in candidates {
                if p.exists() {
                    op_sock = Some(p.to_string_lossy().to_string());
                    break;
                }
            }
        }
    }

    if let Ok(env_sock) = std::env::var("SSH_AUTH_SOCK") {
        let trimmed = env_sock.trim();
        if !trimmed.is_empty() && Path::new(trimmed).exists() {
            if is_one_password_socket(trimmed) {
                op_sock.get_or_insert_with(|| trimmed.to_string());
            } else {
                system_sock.get_or_insert_with(|| trimmed.to_string());
            }
        }
    }

    #[cfg(windows)]
    {
        const WIN_OPENSSH_AGENT_PIPE: &str = r"\\.\pipe\openssh-ssh-agent";
        if Path::new(WIN_OPENSSH_AGENT_PIPE).exists() {
            let one_password_active = Path::new(r"\\.\pipe\1Password").exists()
                || Path::new(r"\\.\pipe\1password-sdk-integrations").exists();
            if one_password_active {
                op_sock.get_or_insert_with(|| WIN_OPENSSH_AGENT_PIPE.to_string());
            } else {
                system_sock.get_or_insert_with(|| WIN_OPENSSH_AGENT_PIPE.to_string());
            }
        }
    }

    (system_sock, op_sock)
}

pub(crate) fn is_one_password_socket(path: &str) -> bool {
    let lower = path.to_ascii_lowercase();
    lower.contains("1password") || lower.contains("2bua8c4s2c")
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::Utc;
    use portico_protocol::{Endpoint, HostProfile, ProbePolicy};

    fn dummy_host(name: &str, alias: Option<&str>, addr: &str) -> Host {
        let now = Utc::now();
        Host {
            id: Uuid::new_v4(),
            name: name.into(),
            alias: alias.map(Into::into),
            group: None,
            tags: Vec::new(),
            profile: HostProfile::default(),
            endpoints: vec![Endpoint::new("LAN", addr, 22, 0)],
            username: "root".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            fingerprint: None,
            probe_policy: ProbePolicy::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
            created_at: now,
            updated_at: now,
        }
    }

    #[test]
    fn score_key_relevance_ranks_exact_and_normalized_matches_first() {
        let host = dummy_host("tokyo-vps", None, "203.0.113.10");
        let exact = score_key_relevance("Tokyo-VPS", &host);
        let normalized = score_key_relevance("tokyo_vps", &host);
        let partial = score_key_relevance("my-tokyo-key", &host);
        let unrelated = score_key_relevance("GitHub", &host);

        assert_eq!(exact, 100);
        assert!(normalized >= 90);
        assert!(partial > unrelated);
        assert_eq!(unrelated, 0);
    }

    #[test]
    fn is_one_password_socket_detects_macos_and_linux_paths() {
        assert!(is_one_password_socket(
            "/Users/alice/Library/Group Containers/2BUA8C4S2C.com.1password/t/agent.sock"
        ));
        assert!(is_one_password_socket("/home/alice/.1password/agent.sock"));
        assert!(!is_one_password_socket("/tmp/ssh-XXXX/agent.1234"));
    }
}
