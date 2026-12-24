use std::collections::HashMap;
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};

use chrono::{DateTime, Utc};
use portico_core::ai::{
    AiActivityTracker, ApprovalQueue, DossierSignalTracker, FrictionRadar, OutputBufferStore,
};
use portico_core::paths::atomic_write_file;
use portico_core::ssh::{
    AskpassStore, BoxFuture, IsolatedAgentRegistry, JumpHop, JumpResolver, KbiChallengeBroker,
    SshSessionPool, TunnelManager, resolve_jump_chain_from_hosts,
};
use portico_core::{
    AppPaths, CommandStore, CoreResult, HostStore, TelemetryHub, TransferManager, TunnelRuleStore,
    VaultManager,
};
use portico_protocol::{
    AiApprovalMode, AiApprovalPolicyConfig, DAEMON_CAPABILITIES, DaemonStatus, Host, HostId,
    HostSnapshot, NetworkPolicy, PROTOCOL_VERSION,
};
use tokio::sync::{Mutex, RwLock, watch};

use crate::async_exec::AsyncJobRegistry;

#[path = "policy_gate.rs"]
pub mod policy_gate;

use policy_gate::PolicyGate;

struct DaemonJumpResolver {
    hosts: Arc<RwLock<HostStore>>,
    vault: Arc<RwLock<VaultManager>>,
}

impl JumpResolver for DaemonJumpResolver {
    fn resolve_hops<'a>(
        &'a self,
        host: &'a Host,
        timeout: std::time::Duration,
    ) -> BoxFuture<'a, CoreResult<Vec<JumpHop>>> {
        Box::pin(async move {
            let host_list: Vec<Host> = self.hosts.read().await.list().to_vec();
            let vault = self.vault.read().await;
            resolve_jump_chain_from_hosts(host, &host_list, &vault, timeout).await
        })
    }
}

pub struct DaemonState {
    pub paths: AppPaths,
    pub hosts: Arc<RwLock<HostStore>>,
    pub commands: RwLock<CommandStore>,
    pub tunnel_rules: RwLock<TunnelRuleStore>,
    pub vault: Arc<RwLock<VaultManager>>,
    pub network_policy: RwLock<NetworkPolicy>,
    pub ai_approval_mode: RwLock<AiApprovalMode>,
    pub ssh_pool: Arc<SshSessionPool>,
    pub tunnels: TunnelManager,
    pub transfers: TransferManager,
    pub async_jobs: AsyncJobRegistry,
    pub agents: IsolatedAgentRegistry,
    pub askpass: AskpassStore,
    pub kbi_broker: Arc<KbiChallengeBroker>,
    pub output_buffer: OutputBufferStore,
    pub approvals: ApprovalQueue,
    pub policy_gate: Arc<PolicyGate>,
    pub ai_activity: AiActivityTracker,
    pub friction_radar: Mutex<FrictionRadar>,
    pub dossier_signals: Mutex<DossierSignalTracker>,
    pub telemetry: Arc<TelemetryHub>,
    pub snapshots: RwLock<HashMap<HostId, HostSnapshot>>,
    pub cpu_samples: RwLock<HashMap<HostId, (u64, u64)>>,
    pub portico_bin: String,
    pub started_at: DateTime<Utc>,
    in_flight_rpcs: Arc<AtomicUsize>,
    in_flight_execs: Arc<AtomicUsize>,
    shutdown_tx: watch::Sender<bool>,
    trace_reloader: std::sync::Mutex<Option<Arc<dyn Fn(bool) + Send + Sync>>>,
}

pub struct InFlightCallGuard {
    rpcs: Arc<AtomicUsize>,
    execs: Option<Arc<AtomicUsize>>,
}

impl Drop for InFlightCallGuard {
    fn drop(&mut self) {
        self.rpcs.fetch_sub(1, Ordering::AcqRel);
        if let Some(ref e) = self.execs {
            e.fetch_sub(1, Ordering::AcqRel);
        }
    }
}

impl DaemonState {
    pub fn load(paths: AppPaths) -> CoreResult<(Arc<Self>, watch::Receiver<bool>)> {
        paths.ensure_dirs()?;
        let hosts = Arc::new(RwLock::new(HostStore::load(paths.hosts_file())?));
        let commands = CommandStore::load(paths.commands_file())?;
        let tunnel_rules = TunnelRuleStore::load(paths.tunnels_file())?;
        let vault = Arc::new(RwLock::new(VaultManager::new(paths.vault_file())));
        let network_policy = load_network_policy(&paths.network_config_file());
        let ai_approval_mode = load_ai_approval_mode(&paths.ai_config_file());
        let kbi_broker = Arc::new(KbiChallengeBroker::new());
        let ssh_pool = Arc::new(SshSessionPool::new());
        ssh_pool.set_kbi_broker(Arc::clone(&kbi_broker));
        ssh_pool.set_jump_resolver(Arc::new(DaemonJumpResolver {
            hosts: Arc::clone(&hosts),
            vault: Arc::clone(&vault),
        }));
        ssh_pool.set_keepalive(
            network_policy.keepalive_interval_secs,
            network_policy.keepalive_count_max,
        );
        let telemetry = TelemetryHub::open(paths.stats_dir(), paths.logs_dir())?;
        let ai_activity = AiActivityTracker::load(paths.ai_activity_file());
        let (shutdown_tx, shutdown_rx) = watch::channel(false);

        let state = Arc::new(Self {
            paths,
            hosts,
            commands: RwLock::new(commands),
            tunnel_rules: RwLock::new(tunnel_rules),
            vault,
            network_policy: RwLock::new(network_policy),
            ai_approval_mode: RwLock::new(ai_approval_mode),
            ssh_pool,
            tunnels: TunnelManager::new(),
            transfers: TransferManager::new(),
            async_jobs: AsyncJobRegistry::new(),
            agents: IsolatedAgentRegistry::new(),
            askpass: AskpassStore::new(),
            kbi_broker,
            output_buffer: OutputBufferStore::new(),
            approvals: ApprovalQueue::new(),
            policy_gate: Arc::new(PolicyGate::new()),
            ai_activity,
            friction_radar: Mutex::new(FrictionRadar::new()),
            dossier_signals: Mutex::new(DossierSignalTracker::new()),
            telemetry,
            snapshots: RwLock::new(HashMap::new()),
            cpu_samples: RwLock::new(HashMap::new()),
            portico_bin: resolve_portico_cli_binary(),
            started_at: Utc::now(),
            in_flight_rpcs: Arc::new(AtomicUsize::new(0)),
            in_flight_execs: Arc::new(AtomicUsize::new(0)),
            shutdown_tx,
            trace_reloader: std::sync::Mutex::new(None),
        });
        Ok((state, shutdown_rx))
    }

    pub async fn update_network_policy(&self, policy: NetworkPolicy) -> CoreResult<NetworkPolicy> {
        let clamped = policy.clamped();
        let bytes = serde_json::to_vec_pretty(&clamped)?;
        atomic_write_file(&self.paths.network_config_file(), &bytes, true)?;
        *self.network_policy.write().await = clamped;
        self.ssh_pool
            .set_keepalive(clamped.keepalive_interval_secs, clamped.keepalive_count_max);
        self.ssh_pool.evict_all().await;
        Ok(clamped)
    }

    pub async fn update_ai_approval_mode(
        &self,
        mode: AiApprovalMode,
    ) -> CoreResult<AiApprovalPolicyConfig> {
        let cfg = AiApprovalPolicyConfig { mode };
        let bytes = serde_json::to_vec_pretty(&cfg)?;
        atomic_write_file(&self.paths.ai_config_file(), &bytes, true)?;
        *self.ai_approval_mode.write().await = mode;
        Ok(cfg)
    }

    pub fn request_shutdown(&self) {
        let _ = self.shutdown_tx.send(true);
    }

    pub fn set_trace_reloader(&self, reloader: Arc<dyn Fn(bool) + Send + Sync>) {
        if let Ok(mut slot) = self.trace_reloader.lock() {
            *slot = Some(reloader);
        }
    }

    pub fn apply_trace_verbosity(&self, verbose: bool) {
        if let Ok(slot) = self.trace_reloader.lock() {
            if let Some(ref f) = *slot {
                f(verbose);
            }
        }
    }

    pub fn track_rpc_call(&self, method: &str) -> InFlightCallGuard {
        let is_exec = matches!(
            method,
            "ai.exec"
                | "exec.run"
                | "ai.run_atomic"
                | "cmd.run"
                | "ai.service"
                | "host.service"
                | "ai.fs_patch"
                | "fs.patch"
                | "ai.fs_write"
                | "fs.write"
                | "remote.fs_write"
                | "ai.fs_undo"
                | "fs.undo"
                | "remote.cp"
                | "remote.sync"
                | "ai.remote_cp"
                | "ai.remote_sync"
        );
        self.in_flight_rpcs.fetch_add(1, Ordering::AcqRel);
        let execs = if is_exec {
            self.in_flight_execs.fetch_add(1, Ordering::AcqRel);
            Some(Arc::clone(&self.in_flight_execs))
        } else {
            None
        };
        InFlightCallGuard {
            rpcs: Arc::clone(&self.in_flight_rpcs),
            execs,
        }
    }

    pub fn active_rpc_count(&self) -> usize {
        self.in_flight_rpcs.load(Ordering::Acquire)
    }

    pub fn active_exec_count(&self) -> usize {
        self.in_flight_execs.load(Ordering::Acquire)
    }

    pub async fn status(&self) -> DaemonStatus {
        let hosts = self.hosts.read().await;
        let vault = self.vault.read().await;
        let active_async_jobs = self.async_jobs.active_count().await;
        let active_transfers = self.transfers.active_count().await;
        let active_exec_calls = self.active_exec_count();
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
            capabilities: DAEMON_CAPABILITIES.iter().map(|s| (*s).to_string()).collect(),
            binary_path: std::env::current_exe()
                .ok()
                .map(|p| p.to_string_lossy().to_string()),
            active_async_jobs,
            active_transfers,
            active_exec_calls,
        }
    }
}

fn load_network_policy(path: &std::path::Path) -> NetworkPolicy {
    std::fs::read_to_string(path)
        .ok()
        .and_then(|raw| serde_json::from_str::<NetworkPolicy>(&raw).ok())
        .map(NetworkPolicy::clamped)
        .unwrap_or_default()
}

fn load_ai_approval_mode(path: &std::path::Path) -> AiApprovalMode {
    std::fs::read_to_string(path)
        .ok()
        .and_then(|raw| serde_json::from_str::<AiApprovalPolicyConfig>(&raw).ok())
        .map(|cfg| cfg.mode)
        .unwrap_or_default()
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
