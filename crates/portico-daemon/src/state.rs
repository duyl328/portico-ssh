use std::collections::HashMap;
use std::sync::Arc;

use chrono::{DateTime, Utc};
use portico_core::ssh::{AskpassStore, IsolatedAgentRegistry, SshSessionPool};
use portico_core::{AppPaths, CoreResult, HostStore, VaultManager};
use portico_protocol::{DaemonStatus, HostId, HostSnapshot, PROTOCOL_VERSION};
use tokio::sync::{RwLock, watch};

pub struct DaemonState {
    pub paths: AppPaths,
    pub hosts: RwLock<HostStore>,
    pub vault: RwLock<VaultManager>,
    pub ssh_pool: SshSessionPool,
    pub agents: IsolatedAgentRegistry,
    pub askpass: AskpassStore,
    pub snapshots: RwLock<HashMap<HostId, HostSnapshot>>,
    pub cpu_samples: RwLock<HashMap<HostId, (u64, u64)>>,
    pub portico_bin: String,
    pub started_at: DateTime<Utc>,
    shutdown_tx: watch::Sender<bool>,
}

impl DaemonState {
    pub fn load(paths: AppPaths) -> CoreResult<(Arc<Self>, watch::Receiver<bool>)> {
        paths.ensure_dirs()?;
        let hosts = HostStore::load(paths.hosts_file())?;
        let vault = VaultManager::new(paths.vault_file());
        let (shutdown_tx, shutdown_rx) = watch::channel(false);

        let state = Arc::new(Self {
            paths,
            hosts: RwLock::new(hosts),
            vault: RwLock::new(vault),
            ssh_pool: SshSessionPool::new(),
            agents: IsolatedAgentRegistry::new(),
            askpass: AskpassStore::new(),
            snapshots: RwLock::new(HashMap::new()),
            cpu_samples: RwLock::new(HashMap::new()),
            portico_bin: resolve_portico_cli_binary(),
            started_at: Utc::now(),
            shutdown_tx,
        });
        Ok((state, shutdown_rx))
    }

    pub fn request_shutdown(&self) {
        let _ = self.shutdown_tx.send(true);
    }

    pub async fn status(&self) -> DaemonStatus {
        let hosts = self.hosts.read().await;
        let vault = self.vault.read().await;
        DaemonStatus {
            version: env!("CARGO_PKG_VERSION").to_string(),
            protocol_version: PROTOCOL_VERSION.to_string(),
            pid: std::process::id(),
            started_at: self.started_at,
            data_dir: self.paths.data_dir().to_string_lossy().to_string(),
            socket_path: self.paths.ipc_endpoint(),
            host_count: hosts.len(),
            vault_initialized: vault.is_initialized(),
            vault_unlocked: vault.is_unlocked(),
        }
    }
}

fn resolve_portico_cli_binary() -> String {
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            let sibling = dir.join(if cfg!(windows) {
                "portico.exe"
            } else {
                "portico"
            });
            if sibling.is_file() {
                return sibling.to_string_lossy().to_string();
            }
        }
    }
    "portico".into()
}
