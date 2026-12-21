use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use rand::RngCore;
use russh::keys::PrivateKey;
use tokio::sync::Mutex;
use zeroize::{Zeroize, ZeroizeOnDrop};

use crate::{CoreError, CoreResult};

const ASKPASS_TTL: Duration = Duration::from_secs(60);

#[derive(Zeroize, ZeroizeOnDrop)]
struct AskpassEntry {
    secret: String,
    #[zeroize(skip)]
    expires_at: Instant,
}

/// One-time short-lived askpass token store held strictly in daemon memory.
#[derive(Default)]
pub struct AskpassStore {
    tokens: Mutex<HashMap<String, AskpassEntry>>,
}

impl AskpassStore {
    pub fn new() -> Self {
        Self::default()
    }

    pub async fn issue(&self, secret: String) -> String {
        let mut raw = [0u8; 24];
        rand::rngs::OsRng.fill_bytes(&mut raw);
        let token = hex_encode(&raw);

        let mut guard = self.tokens.lock().await;
        purge_expired(&mut guard);
        guard.insert(
            token.clone(),
            AskpassEntry {
                secret,
                expires_at: Instant::now() + ASKPASS_TTL,
            },
        );
        token
    }

    /// Consumes a token once (immediately removing and zeroizing it).
    pub async fn consume(&self, token: &str) -> CoreResult<String> {
        let mut guard = self.tokens.lock().await;
        purge_expired(&mut guard);
        let entry = guard
            .remove(token)
            .ok_or_else(|| CoreError::NotFound("askpass token expired or already used".into()))?;
        Ok(entry.secret.clone())
    }
}

fn purge_expired(map: &mut HashMap<String, AskpassEntry>) {
    let now = Instant::now();
    map.retain(|_, v| v.expires_at > now);
}

fn hex_encode(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        use std::fmt::Write;
        let _ = write!(&mut out, "{b:02x}");
    }
    out
}

#[cfg(any(unix, windows))]
#[derive(Clone)]
struct ReadOnlySingleKeyAgent {
    sealed: Arc<AtomicBool>,
}

#[cfg(any(unix, windows))]
impl russh::keys::agent::server::Agent for ReadOnlySingleKeyAgent {
    async fn confirm_request(&self, msg: russh::keys::agent::server::MessageType) -> bool {
        use russh::keys::agent::server::MessageType;
        match msg {
            MessageType::RequestKeys | MessageType::Sign => true,
            MessageType::AddKeys => !self.sealed.load(Ordering::Acquire),
            MessageType::RemoveKeys
            | MessageType::RemoveAllKeys
            | MessageType::Lock
            | MessageType::Unlock => false,
        }
    }
}

struct ActiveAgentHandle {
    socket_path: Option<PathBuf>,
    task: tokio::task::JoinHandle<()>,
}

impl Drop for ActiveAgentHandle {
    fn drop(&mut self) {
        self.task.abort();
        if let Some(ref path) = self.socket_path {
            let _ = std::fs::remove_file(path);
        }
    }
}

/// Manages per-host isolated SSH agent sockets so external `ssh` processes receive
/// ONLY the single private key for the target host without ever writing keys to disk.
#[derive(Default)]
pub struct IsolatedAgentRegistry {
    agents: Mutex<HashMap<String, ActiveAgentHandle>>,
}

impl IsolatedAgentRegistry {
    pub fn new() -> Self {
        Self::default()
    }

    #[cfg(unix)]
    pub async fn ensure_key_agent(
        &self,
        slot_id: &str,
        key: &PrivateKey,
    ) -> CoreResult<String> {
        use std::os::unix::fs::PermissionsExt;
        use tokio::net::{UnixListener, UnixStream};
        use tokio_stream::wrappers::UnixListenerStream;

        let mut guard = self.agents.lock().await;
        // Replace any stale agent for this slot so key rotation takes effect immediately.
        guard.remove(slot_id);

        let short_id: String = slot_id
            .chars()
            .filter(|c| c.is_ascii_alphanumeric())
            .take(12)
            .collect();
        let runtime_dir = PathBuf::from("/tmp").join(format!("portico-{}", current_uid_tag()));
        std::fs::create_dir_all(&runtime_dir)?;
        std::fs::set_permissions(&runtime_dir, std::fs::Permissions::from_mode(0o700))?;
        let socket_path = runtime_dir.join(format!("ag-{short_id}.sock"));
        if socket_path.exists() {
            let _ = std::fs::remove_file(&socket_path);
        }

        let listener = UnixListener::bind(&socket_path)?;
        std::fs::set_permissions(&socket_path, std::fs::Permissions::from_mode(0o600))?;

        let sealed = Arc::new(AtomicBool::new(false));
        let agent_impl = ReadOnlySingleKeyAgent {
            sealed: Arc::clone(&sealed),
        };

        let task = tokio::spawn(async move {
            let _ = russh::keys::agent::server::serve(UnixListenerStream::new(listener), agent_impl)
                .await;
        });

        // Pre-load the single host key into our local agent, then seal writes immediately.
        let stream = UnixStream::connect(&socket_path).await?;
        let mut client = russh::keys::agent::client::AgentClient::connect(stream);
        client
            .add_identity(key, &[])
            .await
            .map_err(|e| CoreError::Crypto(format!("failed to load key into isolated agent: {e}")))?;
        sealed.store(true, Ordering::Release);

        let path_str = socket_path.to_string_lossy().to_string();
        guard.insert(
            slot_id.to_string(),
            ActiveAgentHandle {
                socket_path: Some(socket_path),
                task,
            },
        );
        Ok(path_str)
    }

    #[cfg(windows)]
    pub async fn ensure_key_agent(
        &self,
        slot_id: &str,
        key: &PrivateKey,
    ) -> CoreResult<String> {
        use tokio::net::windows::named_pipe::{ClientOptions, NamedPipeServer, ServerOptions};
        use tokio_stream::wrappers::ReceiverStream;

        let mut guard = self.agents.lock().await;
        // Replace any stale agent for this slot so key rotation takes effect immediately.
        guard.remove(slot_id);

        let short_id: String = slot_id
            .chars()
            .filter(|c| c.is_ascii_alphanumeric())
            .take(12)
            .collect();
        let pipe_name = format!(
            r"\\.\pipe\portico-ag-{}-{short_id}-{}",
            std::process::id(),
            &uuid::Uuid::new_v4().simple().to_string()[..6]
        );

        let first_server = ServerOptions::new()
            .first_pipe_instance(true)
            .create(&pipe_name)?;

        let (tx, rx) = tokio::sync::mpsc::channel::<std::io::Result<NamedPipeServer>>(16);
        let pipe_name_accept = pipe_name.clone();
        let sealed = Arc::new(AtomicBool::new(false));
        let agent_impl = ReadOnlySingleKeyAgent {
            sealed: Arc::clone(&sealed),
        };

        let task = tokio::spawn(async move {
            let accept_task = tokio::spawn(async move {
                let mut current = first_server;
                loop {
                    if current.connect().await.is_err() {
                        break;
                    }
                    let connected = current;
                    if tx.send(Ok(connected)).await.is_err() {
                        break;
                    }
                    match ServerOptions::new().create(&pipe_name_accept) {
                        Ok(next) => current = next,
                        Err(_) => break,
                    }
                }
            });
            let _ = russh::keys::agent::server::serve(ReceiverStream::new(rx), agent_impl).await;
            accept_task.abort();
        });

        // Pre-load the single host key into our isolated Windows Named Pipe agent, then seal writes.
        let stream = ClientOptions::new().open(&pipe_name)?;
        let mut client = russh::keys::agent::client::AgentClient::connect(stream);
        client
            .add_identity(key, &[])
            .await
            .map_err(|e| CoreError::Crypto(format!("failed to load key into isolated agent: {e}")))?;
        sealed.store(true, Ordering::Release);

        guard.insert(
            slot_id.to_string(),
            ActiveAgentHandle {
                socket_path: None,
                task,
            },
        );
        Ok(pipe_name)
    }

    #[cfg(not(any(unix, windows)))]
    pub async fn ensure_key_agent(
        &self,
        _slot_id: &str,
        _key: &PrivateKey,
    ) -> CoreResult<String> {
        Err(CoreError::Ssh(
            "isolated SSH agent is not supported on this platform".into(),
        ))
    }

    pub async fn remove_slot(&self, slot_id: &str) {
        self.agents.lock().await.remove(slot_id);
    }

    pub async fn clear_all(&self) {
        self.agents.lock().await.clear();
    }
}

#[cfg(unix)]
fn current_uid_tag() -> String {
    std::env::var("USER")
        .unwrap_or_else(|_| std::process::id().to_string())
        .chars()
        .filter(|c| c.is_ascii_alphanumeric())
        .take(12)
        .collect()
}

#[cfg(all(test, windows))]
mod windows_agent_tests {
    use tokio::net::windows::named_pipe::ClientOptions;

    use super::*;

    #[tokio::test]
    async fn isolated_windows_named_pipe_agent_serves_single_key_and_seals() {
        let generated = crate::ssh::enroll::generate_ed25519_key("win-agent-test").unwrap();
        let key = generated.private_key.as_ref();
        let expected_fp = key.public_key().fingerprint(russh::keys::HashAlg::Sha256);

        let registry = IsolatedAgentRegistry::new();
        let pipe = registry.ensure_key_agent("host-win-test", key).await.unwrap();
        assert!(pipe.starts_with(r"\\.\pipe\portico-ag-"));

        let stream = ClientOptions::new().open(&pipe).unwrap();
        let mut client = russh::keys::agent::client::AgentClient::connect(stream);
        let ids = client.request_identities().await.unwrap();
        assert_eq!(ids.len(), 1);
        match &ids[0] {
            russh::keys::agent::AgentIdentity::PublicKey { key: pk, .. } => {
                assert_eq!(pk.fingerprint(russh::keys::HashAlg::Sha256), expected_fp);
            }
            _ => panic!("expected public key identity"),
        }

        // Adding a second key must fail because the isolated agent is sealed.
        let other = crate::ssh::enroll::generate_ed25519_key("win-agent-other").unwrap();
        assert!(client.add_identity(other.private_key.as_ref(), &[]).await.is_err());

        registry.clear_all().await;
    }
}
