use std::path::Path;
use std::sync::Arc;
use std::time::Duration;

use portico_protocol::{AuthRef, Host};
use russh::MethodKind;
use russh::client::{self, AuthResult, Handle};
use russh::keys::{
    HashAlg, PrivateKey, PrivateKeyWithHashAlg, PublicKeyOrCertificate, decode_secret_key,
};
use tokio::io::{AsyncRead, AsyncWrite};

use crate::ssh::endpoint::format_host_port;
use crate::ssh::kbi_challenge::{
    KbiAuthContext, KbiChallengeBroker, KeyboardInteractiveAuthOutcome,
    drive_keyboard_interactive_auth,
};
use crate::{CoreError, CoreResult, SecretPayload, VaultManager};

#[derive(Debug, Clone)]
pub enum ResolvedAuth {
    Password(String),
    PrivateKey(Arc<PrivateKey>),
}

pub struct PorticoClientHandler {
    host_name: String,
    expected_fingerprint: Option<String>,
    observed_fingerprint: Arc<std::sync::Mutex<Option<String>>>,
    trust_new_fingerprint: bool,
}

impl client::Handler for PorticoClientHandler {
    type Error = russh::Error;

    async fn check_server_key(
        &mut self,
        server_public_key: &PublicKeyOrCertificate,
    ) -> Result<bool, Self::Error> {
        let fp = server_public_key
            .public_key()
            .fingerprint(HashAlg::Sha256)
            .to_string();

        if let Ok(mut slot) = self.observed_fingerprint.lock() {
            *slot = Some(fp.clone());
        }

        match &self.expected_fingerprint {
            Some(expected) => Ok(expected == &fp),
            None => {
                // Accept TOFU when explicitly allowed or when no pinned fingerprint exists yet.
                let _ = (&self.host_name, self.trust_new_fingerprint);
                Ok(true)
            }
        }
    }
}

pub fn resolve_host_auth(host: &Host, vault: &VaultManager) -> CoreResult<ResolvedAuth> {
    match &host.auth {
        AuthRef::VaultSecret { secret_id } => {
            let (_, payload) = vault.get_secret(&secret_id.to_string())?;
            match &payload {
                SecretPayload::Password { password } => Ok(ResolvedAuth::Password(password.clone())),
                SecretPayload::SshPrivateKey {
                    private_key_pem,
                    passphrase,
                    ..
                } => {
                    let key = decode_secret_key(private_key_pem, passphrase.as_deref())
                        .map_err(|e| CoreError::Crypto(format!("invalid vault SSH key: {e}")))?;
                    Ok(ResolvedAuth::PrivateKey(Arc::new(key)))
                }
            }
        }
        AuthRef::ExternalKeyFile { path } => load_key_from_file(Path::new(path), None),
        AuthRef::AgentOrDefault => resolve_default_local_key_auth(&host.name),
    }
}

pub(crate) fn resolve_default_local_key_auth(host_label: &str) -> CoreResult<ResolvedAuth> {
    // Try common default user key files if no explicit vault secret is bound.
    if let Ok(home) = std::env::var("HOME").or_else(|_| std::env::var("USERPROFILE")) {
        for candidate in ["id_ed25519", "id_ecdsa", "id_rsa"] {
            let p = Path::new(&home).join(".ssh").join(candidate);
            if p.is_file() {
                if let Ok(auth) = load_key_from_file(&p, None) {
                    return Ok(auth);
                }
            }
        }
    }
    Err(CoreError::Ssh(format!(
        "no credential bound for host '{host_label}'; enroll a key or bind a vault secret"
    )))
}

fn load_key_from_file(path: &Path, passphrase: Option<&str>) -> CoreResult<ResolvedAuth> {
    let pem = std::fs::read_to_string(path)?;
    let key = decode_secret_key(&pem, passphrase)
        .map_err(|e| CoreError::Crypto(format!("failed to decode key {}: {e}", path.display())))?;
    Ok(ResolvedAuth::PrivateKey(Arc::new(key)))
}

pub(crate) fn build_client_config(
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> Arc<client::Config> {
    let mut config = client::Config::default();
    config.inactivity_timeout = Some(Duration::from_secs(idle_timeout_secs.clamp(30, 3600)));
    if keepalive_interval_secs > 0 {
        config.keepalive_interval = Some(Duration::from_secs(keepalive_interval_secs));
        config.keepalive_max = keepalive_count_max as usize;
    } else {
        config.keepalive_interval = None;
    }
    Arc::new(config)
}

#[allow(clippy::too_many_arguments)]
pub(crate) async fn open_ssh_handshake_on_stream<S>(
    host_name: &str,
    expected_fingerprint: Option<String>,
    trust_new_fingerprint: bool,
    stream: S,
    timeout: Duration,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> CoreResult<(
    Handle<PorticoClientHandler>,
    Arc<std::sync::Mutex<Option<String>>>,
)>
where
    S: AsyncRead + AsyncWrite + Unpin + Send + 'static,
{
    let config = build_client_config(keepalive_interval_secs, keepalive_count_max, idle_timeout_secs);
    let observed = Arc::new(std::sync::Mutex::new(None));
    let handler = PorticoClientHandler {
        host_name: host_name.to_string(),
        expected_fingerprint: expected_fingerprint.clone(),
        observed_fingerprint: Arc::clone(&observed),
        trust_new_fingerprint,
    };

    let handle = tokio::time::timeout(timeout, client::connect_stream(config, stream, handler))
        .await
        .map_err(|_| {
            CoreError::Ssh(format!(
                "SSH handshake timed out after {}ms",
                timeout.as_millis()
            ))
        })?
        .map_err(|err| {
            if let (Some(expected), Some(actual)) = (
                expected_fingerprint.clone(),
                observed.lock().ok().and_then(|g| g.clone()),
            ) {
                if expected != actual {
                    return CoreError::FingerprintMismatch {
                        host: host_name.to_string(),
                        expected,
                        actual,
                    };
                }
            }
            CoreError::Ssh(format!("SSH connection failed: {err}"))
        })?;

    Ok((handle, observed))
}

#[allow(clippy::too_many_arguments)]
pub(crate) async fn open_ssh_handshake(
    host_name: &str,
    address: &str,
    port: u16,
    expected_fingerprint: Option<String>,
    trust_new_fingerprint: bool,
    timeout: Duration,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> CoreResult<(
    Handle<PorticoClientHandler>,
    Arc<std::sync::Mutex<Option<String>>>,
)> {
    let config = build_client_config(keepalive_interval_secs, keepalive_count_max, idle_timeout_secs);
    let observed = Arc::new(std::sync::Mutex::new(None));
    let handler = PorticoClientHandler {
        host_name: host_name.to_string(),
        expected_fingerprint: expected_fingerprint.clone(),
        observed_fingerprint: Arc::clone(&observed),
        trust_new_fingerprint,
    };

    let addr = format_host_port(address, port);
    let handle = tokio::time::timeout(timeout, client::connect(config, addr, handler))
        .await
        .map_err(|_| {
            CoreError::Ssh(format!(
                "SSH handshake timed out after {}ms",
                timeout.as_millis()
            ))
        })?
        .map_err(|err| {
            if let (Some(expected), Some(actual)) = (
                expected_fingerprint.clone(),
                observed.lock().ok().and_then(|g| g.clone()),
            ) {
                if expected != actual {
                    return CoreError::FingerprintMismatch {
                        host: host_name.to_string(),
                        expected,
                        actual,
                    };
                }
            }
            CoreError::Ssh(format!("SSH connection failed: {err}"))
        })?;

    Ok((handle, observed))
}

#[allow(clippy::too_many_arguments)]
pub(crate) async fn connect_ssh_over_stream<S>(
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    auth: &ResolvedAuth,
    expected_fingerprint: Option<String>,
    trust_new_fingerprint: bool,
    stream: S,
    timeout: Duration,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> CoreResult<(Handle<PorticoClientHandler>, String)>
where
    S: AsyncRead + AsyncWrite + Unpin + Send + 'static,
{
    let (mut handle, observed) = open_ssh_handshake_on_stream(
        host_name,
        expected_fingerprint,
        trust_new_fingerprint,
        stream,
        timeout,
        keepalive_interval_secs,
        keepalive_count_max,
        idle_timeout_secs,
    )
    .await?;
    authenticate_handle(&mut handle, host_name, address, port, username, auth, timeout).await?;
    let fp = observed
        .lock()
        .ok()
        .and_then(|g| g.clone())
        .unwrap_or_default();
    Ok((handle, fp))
}

#[allow(clippy::too_many_arguments)]
pub(crate) async fn connect_ssh(
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    auth: &ResolvedAuth,
    expected_fingerprint: Option<String>,
    trust_new_fingerprint: bool,
    timeout: Duration,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> CoreResult<(Handle<PorticoClientHandler>, String)> {
    connect_ssh_with_kbi(
        host_name,
        address,
        port,
        username,
        auth,
        expected_fingerprint,
        trust_new_fingerprint,
        timeout,
        keepalive_interval_secs,
        keepalive_count_max,
        idle_timeout_secs,
        None,
        None,
    )
    .await
}

/// Connects and authenticates over SSH with optional dynamic `keyboard-interactive` 2FA/OTP support.
#[allow(clippy::too_many_arguments)]
pub async fn connect_ssh_with_kbi(
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    auth: &ResolvedAuth,
    expected_fingerprint: Option<String>,
    trust_new_fingerprint: bool,
    timeout: Duration,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
    kbi_broker: Option<&KbiChallengeBroker>,
    kbi_challenge_timeout: Option<Duration>,
) -> CoreResult<(Handle<PorticoClientHandler>, String)> {
    let (mut handle, observed) = open_ssh_handshake(
        host_name,
        address,
        port,
        expected_fingerprint,
        trust_new_fingerprint,
        timeout,
        keepalive_interval_secs,
        keepalive_count_max,
        idle_timeout_secs,
    )
    .await?;
    authenticate_handle_with_kbi(
        &mut handle,
        host_name,
        address,
        port,
        username,
        auth,
        timeout,
        kbi_broker,
        kbi_challenge_timeout,
    )
    .await?;
    let fp = observed
        .lock()
        .ok()
        .and_then(|g| g.clone())
        .unwrap_or_default();
    Ok((handle, fp))
}

async fn try_private_key_on_handle<H>(
    handle: &mut Handle<H>,
    username: &str,
    key: &Arc<PrivateKey>,
    timeout: Duration,
) -> CoreResult<AuthResult>
where
    H: client::Handler + Send + 'static,
{
    let hash_alg = match key.algorithm() {
        russh::keys::Algorithm::Rsa { .. } => handle
            .best_supported_rsa_hash()
            .await
            .ok()
            .flatten()
            .flatten(),
        _ => None,
    };
    let key_with_alg = PrivateKeyWithHashAlg::new(Arc::clone(key), hash_alg);
    tokio::time::timeout(timeout, handle.authenticate_publickey(username, key_with_alg))
        .await
        .map_err(|_| CoreError::Ssh("publickey authentication timed out".into()))?
        .map_err(|e| CoreError::Ssh(format!("publickey auth error: {e}")))
}

pub(crate) async fn authenticate_generic_handle<H>(
    handle: &mut Handle<H>,
    host_name: &str,
    username: &str,
    auth: &ResolvedAuth,
    timeout: Duration,
) -> CoreResult<()>
where
    H: client::Handler + Send + 'static,
{
    match auth {
        ResolvedAuth::Password(pw) => {
            let pw = pw.trim_end_matches(['\r', '\n']);
            let res = tokio::time::timeout(timeout, handle.authenticate_password(username, pw))
                .await
                .map_err(|_| CoreError::Ssh("password authentication timed out".into()))?
                .map_err(|e| CoreError::Ssh(format!("password auth error: {e}")))?;
            if !res.success() {
                return Err(CoreError::Ssh(format!(
                    "authentication rejected by remote host '{host_name}' for user '{username}'"
                )));
            }
            Ok(())
        }
        ResolvedAuth::PrivateKey(key) => {
            let res = try_private_key_on_handle(handle, username, key, timeout).await?;
            if !res.success() {
                return Err(CoreError::Ssh(format!(
                    "authentication rejected by remote host '{host_name}' for user '{username}'"
                )));
            }
            Ok(())
        }
    }
}

pub(crate) async fn authenticate_handle(
    handle: &mut Handle<PorticoClientHandler>,
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    auth: &ResolvedAuth,
    timeout: Duration,
) -> CoreResult<()> {
    authenticate_handle_with_kbi(
        handle, host_name, address, port, username, auth, timeout, None, None,
    )
    .await
}

#[allow(clippy::too_many_arguments)]
pub(crate) async fn authenticate_handle_with_kbi(
    handle: &mut Handle<PorticoClientHandler>,
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    auth: &ResolvedAuth,
    timeout: Duration,
    kbi_broker: Option<&KbiChallengeBroker>,
    kbi_challenge_timeout: Option<Duration>,
) -> CoreResult<()> {
    match auth {
        ResolvedAuth::Password(pw) => {
            authenticate_password_or_kbd_interactive_with_kbi(
                handle,
                host_name,
                address,
                port,
                username,
                pw,
                timeout,
                kbi_broker,
                kbi_challenge_timeout,
            )
            .await
        }
        ResolvedAuth::PrivateKey(key) => {
            let auth_res = try_private_key_on_handle(handle, username, key, timeout).await?;
            if auth_res.success() {
                return Ok(());
            }
            if let AuthResult::Failure {
                remaining_methods,
                partial_success: true,
            } = auth_res
            {
                if remaining_methods.contains(&MethodKind::KeyboardInteractive) {
                    let outcome = drive_keyboard_interactive_auth(
                        handle,
                        KbiAuthContext {
                            host_name,
                            username,
                            vault_password: None,
                            broker: kbi_broker,
                            network_timeout: timeout,
                            challenge_timeout: kbi_challenge_timeout,
                        },
                    )
                    .await?;
                    if matches!(outcome, KeyboardInteractiveAuthOutcome::Success) {
                        return Ok(());
                    }
                }
            }
            Err(CoreError::Ssh(format!(
                "authentication rejected by remote host '{host_name}' for user '{username}'"
            )))
        }
    }
}

/// Authenticates with SSH `password`, automatically falling back to `keyboard-interactive`
/// when advertised by the remote server (common on macOS, PAM Linux, and some Windows sshd setups),
/// and routing OTP/2FA prompts through `kbi_broker` when provided.
#[allow(clippy::too_many_arguments)]
pub(crate) async fn authenticate_password_or_kbd_interactive_with_kbi(
    handle: &mut Handle<PorticoClientHandler>,
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    pw: &str,
    timeout: Duration,
    kbi_broker: Option<&KbiChallengeBroker>,
    kbi_challenge_timeout: Option<Duration>,
) -> CoreResult<()> {
    let pw = pw.trim_end_matches(['\r', '\n']);

    // Match OpenSSH wire order: query `none` first so servers like Dropbear/PAM initialize
    // per-user auth state and advertise supported methods before receiving `password`.
    if let Ok(Ok(AuthResult::Success)) =
        tokio::time::timeout(timeout, handle.authenticate_none(username)).await
    {
        return Ok(());
    }

    let first = tokio::time::timeout(timeout, handle.authenticate_password(username, pw))
        .await
        .map_err(|_| CoreError::Ssh("password authentication timed out".into()))?
        .map_err(|e| CoreError::Ssh(format!("password auth error: {e}")))?;

    if first.success() {
        return Ok(());
    }

    let (remaining, partial_success) = match &first {
        AuthResult::Failure {
            remaining_methods,
            partial_success,
        } => (Some(remaining_methods.clone()), *partial_success),
        AuthResult::Success => return Ok(()),
    };

    let allows_kbd = remaining
        .as_ref()
        .map(|m| m.contains(&MethodKind::KeyboardInteractive))
        .unwrap_or(false);
    let allows_pw = remaining
        .as_ref()
        .map(|m| m.contains(&MethodKind::Password))
        .unwrap_or(true);

    if allows_kbd {
        let outcome = drive_keyboard_interactive_auth(
            handle,
            KbiAuthContext {
                host_name,
                username,
                // If `password` already passed as factor 1 (`partial_success`), do not replay it.
                vault_password: if partial_success { None } else { Some(pw) },
                broker: kbi_broker,
                network_timeout: timeout,
                challenge_timeout: kbi_challenge_timeout,
            },
        )
        .await?;
        if matches!(outcome, KeyboardInteractiveAuthOutcome::Success) {
            return Ok(());
        }
    }

    if !allows_pw && !allows_kbd {
        return Err(CoreError::Ssh(format!(
            "远端主机 '{host_name}' 已禁用密码登录（仅允许公钥认证）"
        )));
    }

    Err(CoreError::Ssh(format!(
        "用户名或密码被 '{host_name}'（{username}@{address}:{port}）拒绝；请核对端口号、用户名与密码，或确认远端已允许该用户密码登录"
    )))
}
