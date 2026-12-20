use std::collections::HashMap;
use std::path::Path;
use std::sync::Arc;
use std::time::Duration;

use portico_protocol::{AuthRef, Host, HostId};
use russh::client::{self, Handle};
use russh::keys::{
    HashAlg, PrivateKey, PrivateKeyWithHashAlg, PublicKeyOrCertificate, decode_secret_key,
};
use russh::ChannelMsg;
use tokio::sync::Mutex;
use uuid::Uuid;

use crate::ssh::endpoint::format_host_port;
use crate::{CoreError, CoreResult, SecretPayload, VaultManager};

#[derive(Debug, Clone)]
pub enum ResolvedAuth {
    Password(String),
    PrivateKey(Arc<PrivateKey>),
}

#[derive(Debug, Clone)]
pub struct ExecOutput {
    pub stdout: String,
    pub stderr: String,
    pub exit_code: Option<u32>,
}

struct PorticoClientHandler {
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
        AuthRef::AgentOrDefault => {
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
                "no credential bound for host '{}'; enroll a key or bind a vault secret",
                host.name
            )))
        }
    }
}

fn load_key_from_file(path: &Path, passphrase: Option<&str>) -> CoreResult<ResolvedAuth> {
    let pem = std::fs::read_to_string(path)?;
    let key = decode_secret_key(&pem, passphrase)
        .map_err(|e| CoreError::Crypto(format!("failed to decode key {}: {e}", path.display())))?;
    Ok(ResolvedAuth::PrivateKey(Arc::new(key)))
}

struct PooledSession {
    endpoint_id: Uuid,
    fingerprint: String,
    handle: Arc<Mutex<Handle<PorticoClientHandler>>>,
}

/// Maintains reusable persistent SSH sessions per host for zero-overhead probe/exec channels.
#[derive(Default)]
pub struct SshSessionPool {
    sessions: Mutex<HashMap<HostId, Arc<PooledSession>>>,
}

impl SshSessionPool {
    pub fn new() -> Self {
        Self::default()
    }

    pub async fn exec_on_host(
        &self,
        host: &Host,
        endpoint_id: Uuid,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        command: &str,
        timeout: Duration,
    ) -> CoreResult<(ExecOutput, String)> {
        // First attempt: reuse cached connection if endpoint matches.
        if let Some(pooled) = self.get_cached(host.id, endpoint_id).await {
            let attempt = {
                let handle = pooled.handle.lock().await;
                run_exec_on_handle(&handle, command, timeout).await
            };
            if let Ok(output) = attempt {
                return Ok((output, pooled.fingerprint.clone()));
            }
            self.evict(host.id).await;
        }

        // Fresh connection + cache for subsequent probes.
        let (handle, fingerprint) = connect_ssh(
            &host.name,
            address,
            port,
            &host.username,
            auth,
            host.fingerprint.clone(),
            true,
            timeout,
        )
        .await?;

        let output = run_exec_on_handle(&handle, command, timeout).await?;
        let pooled = Arc::new(PooledSession {
            endpoint_id,
            fingerprint: fingerprint.clone(),
            handle: Arc::new(Mutex::new(handle)),
        });
        self.sessions.lock().await.insert(host.id, pooled);
        Ok((output, fingerprint))
    }

    pub async fn evict(&self, host_id: HostId) {
        self.sessions.lock().await.remove(&host_id);
    }

    async fn get_cached(&self, host_id: HostId, endpoint_id: Uuid) -> Option<Arc<PooledSession>> {
        let guard = self.sessions.lock().await;
        guard
            .get(&host_id)
            .filter(|p| p.endpoint_id == endpoint_id)
            .cloned()
    }
}

pub async fn connect_and_exec(
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    auth: &ResolvedAuth,
    expected_fingerprint: Option<String>,
    trust_new_fingerprint: bool,
    command: &str,
    timeout: Duration,
) -> CoreResult<(ExecOutput, String)> {
    let (handle, fp) = connect_ssh(
        host_name,
        address,
        port,
        username,
        auth,
        expected_fingerprint,
        trust_new_fingerprint,
        timeout,
    )
    .await?;
    let output = run_exec_on_handle(&handle, command, timeout).await?;
    let _ = handle
        .disconnect(russh::Disconnect::ByApplication, "", "en")
        .await;
    Ok((output, fp))
}

async fn connect_ssh(
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    auth: &ResolvedAuth,
    expected_fingerprint: Option<String>,
    trust_new_fingerprint: bool,
    timeout: Duration,
) -> CoreResult<(Handle<PorticoClientHandler>, String)> {
    let mut config = client::Config::default();
    config.inactivity_timeout = Some(Duration::from_secs(120));
    config.keepalive_interval = Some(Duration::from_secs(20));
    config.keepalive_max = 3;

    let observed = Arc::new(std::sync::Mutex::new(None));
    let handler = PorticoClientHandler {
        host_name: host_name.to_string(),
        expected_fingerprint: expected_fingerprint.clone(),
        observed_fingerprint: Arc::clone(&observed),
        trust_new_fingerprint,
    };

    let addr = format_host_port(address, port);
    let mut handle = tokio::time::timeout(timeout, client::connect(Arc::new(config), addr, handler))
        .await
        .map_err(|_| CoreError::Ssh(format!("SSH handshake timed out after {}ms", timeout.as_millis())))?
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

    let auth_res = match auth {
        ResolvedAuth::Password(pw) => tokio::time::timeout(
            timeout,
            handle.authenticate_password(username, pw),
        )
        .await
        .map_err(|_| CoreError::Ssh("password authentication timed out".into()))?
        .map_err(|e| CoreError::Ssh(format!("password auth error: {e}")))?,
        ResolvedAuth::PrivateKey(key) => {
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
            tokio::time::timeout(
                timeout,
                handle.authenticate_publickey(username, key_with_alg),
            )
            .await
            .map_err(|_| CoreError::Ssh("publickey authentication timed out".into()))?
            .map_err(|e| CoreError::Ssh(format!("publickey auth error: {e}")))?
        }
    };

    if !auth_res.success() {
        return Err(CoreError::Ssh(format!(
            "authentication rejected by remote host '{host_name}' for user '{username}'"
        )));
    }

    let fp = observed
        .lock()
        .ok()
        .and_then(|g| g.clone())
        .unwrap_or_default();
    Ok((handle, fp))
}

async fn run_exec_on_handle(
    handle: &Handle<PorticoClientHandler>,
    command: &str,
    timeout: Duration,
) -> CoreResult<ExecOutput> {
    tokio::time::timeout(timeout, async {
        let mut channel = handle
            .channel_open_session()
            .await
            .map_err(|e| CoreError::Ssh(format!("channel open failed: {e}")))?;
        channel
            .exec(true, command)
            .await
            .map_err(|e| CoreError::Ssh(format!("exec failed: {e}")))?;

        let mut stdout = Vec::new();
        let mut stderr = Vec::new();
        let mut exit_code = None;

        while let Some(msg) = channel.wait().await {
            match msg {
                ChannelMsg::Data { data } => stdout.extend_from_slice(&data),
                ChannelMsg::ExtendedData { data, ext } if ext == 1 => {
                    stderr.extend_from_slice(&data)
                }
                ChannelMsg::ExitStatus { exit_status } => exit_code = Some(exit_status),
                ChannelMsg::Close => break,
                _ => {}
            }
        }

        Ok(ExecOutput {
            stdout: String::from_utf8_lossy(&stdout).into_owned(),
            stderr: String::from_utf8_lossy(&stderr).into_owned(),
            exit_code,
        })
    })
    .await
    .map_err(|_| CoreError::Ssh(format!("remote command timed out after {}ms", timeout.as_millis())))?
}
