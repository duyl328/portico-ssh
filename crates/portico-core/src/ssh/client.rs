use std::collections::HashMap;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::Duration;

use portico_protocol::{
    BastionStep, EndpointProbeResult, EndpointSelection, Host, HostId, SshPoolStats, TransportMode,
};
use russh::ChannelMsg;
use russh::client::{self, Handle};
use tokio::sync::Mutex;
use uuid::Uuid;

use crate::ssh::bastion::{BastionShell, validate_bastion_steps};
pub use crate::ssh::client_auth::{PorticoClientHandler, ResolvedAuth, resolve_host_auth};
pub(crate) use crate::ssh::client_auth::{
    authenticate_generic_handle, authenticate_handle_with_kbi, build_client_config, connect_ssh,
    connect_ssh_over_stream, open_ssh_handshake, open_ssh_handshake_on_stream,
    resolve_default_local_key_auth,
};
use crate::ssh::endpoint::{format_host_port, select_endpoint as select_endpoint_direct};
use crate::ssh::kbi_challenge::KbiChallengeBroker;
use crate::ssh::proxy_jump::{
    JumpResolver, host_has_proxy_jump, open_jump_stream, probe_endpoints_via_jumps,
};
use crate::{CoreError, CoreResult};

#[derive(Debug, Clone)]
pub struct ExecOutput {
    pub stdout: String,
    pub stderr: String,
    pub exit_code: Option<u32>,
    pub timed_out: bool,
}

struct PooledSession {
    endpoint_id: Uuid,
    fingerprint: String,
    handle: Arc<Handle<PorticoClientHandler>>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SftpTransportMode {
    NativeSftp,
    InjectedHelper,
    ShellFallback,
}

impl SftpTransportMode {
    pub fn as_wire_str(self) -> &'static str {
        match self {
            Self::NativeSftp => "native_sftp",
            Self::InjectedHelper => "injected_sftp",
            Self::ShellFallback => "shell_fallback",
        }
    }
}

/// Maintains reusable persistent SSH sessions and warm SFTP channels per host
/// for zero-overhead probe/exec/tunnel channels and low-latency directory browsing.
pub struct SshSessionPool {
    sessions: Mutex<HashMap<HostId, Arc<PooledSession>>>,
    bastion_shells: Mutex<HashMap<HostId, Arc<Mutex<BastionShell>>>>,
    sftp_slots: Mutex<HashMap<HostId, Arc<Mutex<Option<crate::sftp::client::SftpClient>>>>>,
    sftp_modes: Mutex<HashMap<HostId, SftpTransportMode>>,
    jump_resolver: std::sync::RwLock<Option<Arc<dyn JumpResolver>>>,
    kbi_broker: std::sync::RwLock<Option<Arc<KbiChallengeBroker>>>,
    keepalive: std::sync::RwLock<(u64, u32)>,
    idle_timeout_secs: AtomicU64,
    reuse_hits: AtomicU64,
    new_handshakes: AtomicU64,
    reconnects: AtomicU64,
}

impl Default for SshSessionPool {
    fn default() -> Self {
        Self {
            sessions: Mutex::new(HashMap::new()),
            bastion_shells: Mutex::new(HashMap::new()),
            sftp_slots: Mutex::new(HashMap::new()),
            sftp_modes: Mutex::new(HashMap::new()),
            jump_resolver: std::sync::RwLock::new(None),
            kbi_broker: std::sync::RwLock::new(None),
            keepalive: std::sync::RwLock::new((20, 3)),
            // 5-minute idle TTL keeps multi-turn AI/IDE sessions feeling local without hogging sockets.
            idle_timeout_secs: AtomicU64::new(300),
            reuse_hits: AtomicU64::new(0),
            new_handshakes: AtomicU64::new(0),
            reconnects: AtomicU64::new(0),
        }
    }
}

impl SshSessionPool {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn set_jump_resolver(&self, resolver: Arc<dyn JumpResolver>) {
        if let Ok(mut guard) = self.jump_resolver.write() {
            *guard = Some(resolver);
        }
    }

    fn jump_resolver(&self) -> Option<Arc<dyn JumpResolver>> {
        self.jump_resolver.read().ok().and_then(|g| g.clone())
    }

    pub fn set_kbi_broker(&self, broker: Arc<KbiChallengeBroker>) {
        if let Ok(mut guard) = self.kbi_broker.write() {
            *guard = Some(broker);
        }
    }

    pub fn kbi_broker(&self) -> Option<Arc<KbiChallengeBroker>> {
        self.kbi_broker.read().ok().and_then(|g| g.clone())
    }

    /// Selects the best reachable endpoint for `host`, transparently probing through
    /// `host.proxy_jump` via `direct-tcpip` when a jump chain is configured.
    pub async fn select_endpoint(&self, host: &Host, timeout: Option<Duration>) -> EndpointSelection {
        if !host_has_proxy_jump(host) {
            return select_endpoint_direct(host, timeout).await;
        }
        let eff_timeout = timeout.unwrap_or(Duration::from_millis(2500));
        let Some(resolver) = self.jump_resolver() else {
            return select_endpoint_direct(host, timeout).await;
        };
        let (ka_interval, ka_max, idle_secs) = self.keepalive_settings();
        match resolver.resolve_hops(host, eff_timeout).await {
            Ok(hops) if !hops.is_empty() => match probe_endpoints_via_jumps(
                host,
                &hops,
                eff_timeout,
                ka_interval,
                ka_max,
                idle_secs,
            )
            .await
            {
                Ok(sel) => sel,
                Err(err) => failed_jump_selection(host, err.to_string()),
            },
            Ok(_) => select_endpoint_direct(host, timeout).await,
            Err(err) => failed_jump_selection(host, err.to_string()),
        }
    }

    /// Opens an unauthenticated SSH transport handshake to `(address, port)` for `host`,
    /// tunneling over `host.proxy_jump` whenever configured.
    #[allow(clippy::too_many_arguments)]
    pub async fn open_handshake_for_host(
        &self,
        host: &Host,
        address: &str,
        port: u16,
        expected_fingerprint: Option<String>,
        trust_new_fingerprint: bool,
        timeout: Duration,
    ) -> CoreResult<(
        Handle<PorticoClientHandler>,
        Arc<std::sync::Mutex<Option<String>>>,
    )> {
        let (ka_interval, ka_max, idle_secs) = self.keepalive_settings();
        if host_has_proxy_jump(host) {
            if let Some(resolver) = self.jump_resolver() {
                let hops = resolver.resolve_hops(host, timeout).await?;
                if !hops.is_empty() {
                    let stream = open_jump_stream(
                        &hops,
                        address,
                        port,
                        timeout,
                        ka_interval,
                        ka_max,
                        idle_secs,
                    )
                    .await?;
                    return open_ssh_handshake_on_stream(
                        &host.name,
                        expected_fingerprint,
                        trust_new_fingerprint,
                        stream,
                        timeout,
                        ka_interval,
                        ka_max,
                        idle_secs,
                    )
                    .await;
                }
            }
        }
        open_ssh_handshake(
            &host.name,
            address,
            port,
            expected_fingerprint,
            trust_new_fingerprint,
            timeout,
            ka_interval,
            ka_max,
            idle_secs,
        )
        .await
    }

    /// Opens and authenticates a dedicated SSH session with a custom `russh::client::Handler`
    /// (used e.g. for remote port forwarding `-R`), transparently honoring `host.proxy_jump`.
    #[allow(clippy::too_many_arguments)]
    pub async fn connect_custom_handler_for_host<H>(
        &self,
        host: &Host,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        handler: H,
        timeout: Duration,
    ) -> CoreResult<Handle<H>>
    where
        H: client::Handler<Error = russh::Error> + Send + 'static,
    {
        let (ka_interval, ka_max, idle_secs) = self.keepalive_settings();
        let config = build_client_config(ka_interval, ka_max, idle_secs);
        let mut handle = if host_has_proxy_jump(host) {
            if let Some(resolver) = self.jump_resolver() {
                let hops = resolver.resolve_hops(host, timeout).await?;
                if !hops.is_empty() {
                    let stream = open_jump_stream(
                        &hops,
                        address,
                        port,
                        timeout,
                        ka_interval,
                        ka_max,
                        idle_secs,
                    )
                    .await?;
                    tokio::time::timeout(timeout, client::connect_stream(config, stream, handler))
                        .await
                        .map_err(|_| CoreError::Ssh("SSH handshake timed out".into()))?
                        .map_err(|e| CoreError::Ssh(format!("SSH connection failed: {e}")))?
                } else {
                    let addr = format_host_port(address, port);
                    tokio::time::timeout(timeout, client::connect(config, addr, handler))
                        .await
                        .map_err(|_| CoreError::Ssh("SSH handshake timed out".into()))?
                        .map_err(|e| CoreError::Ssh(format!("SSH connection failed: {e}")))?
                }
            } else {
                let addr = format_host_port(address, port);
                tokio::time::timeout(timeout, client::connect(config, addr, handler))
                    .await
                    .map_err(|_| CoreError::Ssh("SSH handshake timed out".into()))?
                    .map_err(|e| CoreError::Ssh(format!("SSH connection failed: {e}")))?
            }
        } else {
            let addr = format_host_port(address, port);
            tokio::time::timeout(timeout, client::connect(config, addr, handler))
                .await
                .map_err(|_| CoreError::Ssh("SSH handshake timed out".into()))?
                .map_err(|e| CoreError::Ssh(format!("SSH connection failed: {e}")))?
        };

        authenticate_generic_handle(&mut handle, &host.name, &host.username, auth, timeout).await?;
        Ok(handle)
    }

    /// One-shot authenticated command execution honoring `host.proxy_jump`.
    #[allow(clippy::too_many_arguments)]
    pub async fn connect_and_exec_for_host(
        &self,
        host: &Host,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        expected_fingerprint: Option<String>,
        trust_new_fingerprint: bool,
        command: &str,
        timeout: Duration,
    ) -> CoreResult<(ExecOutput, String)> {
        let (mut handle, observed) = self
            .open_handshake_for_host(
                host,
                address,
                port,
                expected_fingerprint,
                trust_new_fingerprint,
                timeout,
            )
            .await?;
        let kbi_broker = self.kbi_broker();
        authenticate_handle_with_kbi(
            &mut handle,
            &host.name,
            address,
            port,
            &host.username,
            auth,
            timeout,
            kbi_broker.as_deref(),
            None,
        )
        .await?;
        let fp = observed
            .lock()
            .ok()
            .and_then(|g| g.clone())
            .unwrap_or_default();
        let output = run_exec_on_handle(&handle, command, timeout).await?;
        let _ = handle
            .disconnect(russh::Disconnect::ByApplication, "", "en")
            .await;
        Ok((output, fp))
    }

    pub fn set_keepalive(&self, interval_secs: u64, count_max: u32) {
        if let Ok(mut guard) = self.keepalive.write() {
            *guard = (interval_secs.min(300), count_max.clamp(1, 10));
        }
    }

    pub fn set_idle_timeout_secs(&self, secs: u64) {
        self.idle_timeout_secs
            .store(secs.clamp(30, 3600), std::sync::atomic::Ordering::Relaxed);
    }

    pub fn idle_timeout_secs(&self) -> u64 {
        self.idle_timeout_secs
            .load(std::sync::atomic::Ordering::Relaxed)
    }

    pub async fn stats(&self) -> SshPoolStats {
        let reuse_hits = self.reuse_hits.load(Ordering::Relaxed);
        let new_handshakes = self.new_handshakes.load(Ordering::Relaxed);
        let reconnects = self.reconnects.load(Ordering::Relaxed);
        let active_sessions =
            self.sessions.lock().await.len() + self.bastion_shells.lock().await.len();
        let total = reuse_hits + new_handshakes;
        let hit_rate_pct = if total == 0 {
            0.0
        } else {
            ((reuse_hits as f64 / total as f64) * 1000.0).round() as f32 / 10.0
        };
        SshPoolStats {
            reuse_hits,
            new_handshakes,
            reconnects,
            active_sessions,
            hit_rate_pct,
        }
    }

    async fn get_or_connect(
        &self,
        host: &Host,
        endpoint_id: Uuid,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        timeout: Duration,
    ) -> CoreResult<Arc<PooledSession>> {
        if let Some(pooled) = self.get_cached(host.id, endpoint_id).await {
            return Ok(pooled);
        }
        let (mut handle, observed) = self
            .open_handshake_for_host(host, address, port, host.fingerprint.clone(), true, timeout)
            .await?;
        let kbi_broker = self.kbi_broker();
        authenticate_handle_with_kbi(
            &mut handle,
            &host.name,
            address,
            port,
            &host.username,
            auth,
            timeout,
            kbi_broker.as_deref(),
            None,
        )
        .await?;
        let fingerprint = observed
            .lock()
            .ok()
            .and_then(|g| g.clone())
            .unwrap_or_default();

        let pooled = Arc::new(PooledSession {
            endpoint_id,
            fingerprint,
            handle: Arc::new(handle),
        });
        self.new_handshakes.fetch_add(1, Ordering::Relaxed);
        self.sessions
            .lock()
            .await
            .insert(host.id, Arc::clone(&pooled));
        Ok(pooled)
    }

    /// Opens a `direct-tcpip` forwarding channel on the host's pooled SSH session,
    /// silently reconnecting once if the cached transport has expired.
    #[allow(clippy::too_many_arguments)]
    pub async fn open_direct_tcpip(
        &self,
        host: &Host,
        endpoint_id: Uuid,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        remote_host: &str,
        remote_port: u16,
        timeout: Duration,
    ) -> CoreResult<russh::Channel<russh::client::Msg>> {
        if let Some(pooled) = self.get_cached(host.id, endpoint_id).await {
            let attempt = tokio::time::timeout(
                timeout,
                pooled.handle.channel_open_direct_tcpip(
                    remote_host,
                    u32::from(remote_port),
                    "127.0.0.1",
                    0,
                ),
            )
            .await;
            if let Ok(Ok(ch)) = attempt {
                self.reuse_hits.fetch_add(1, Ordering::Relaxed);
                return Ok(ch);
            }
            self.reconnects.fetch_add(1, Ordering::Relaxed);
            self.evict_if_same(host.id, &pooled).await;
        }

        let pooled = self
            .get_or_connect(host, endpoint_id, address, port, auth, timeout)
            .await?;
        tokio::time::timeout(
            timeout,
            pooled.handle.channel_open_direct_tcpip(
                remote_host,
                u32::from(remote_port),
                "127.0.0.1",
                0,
            ),
        )
        .await
        .map_err(|_| CoreError::Ssh("direct-tcpip channel open timed out".into()))?
        .map_err(|e| CoreError::Ssh(format!("direct-tcpip failed: {e}")))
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
        if let TransportMode::BastionShell {
            ref steps,
            ref ready_prompt,
        } = host.transport_mode
        {
            return self
                .exec_on_bastion(
                    host,
                    endpoint_id,
                    address,
                    port,
                    auth,
                    steps,
                    ready_prompt.as_deref(),
                    command,
                    timeout,
                    false,
                )
                .await;
        }
        // First attempt: multiplex concurrently over cached SSH connection without holding a session mutex.
        if let Some(pooled) = self.get_cached(host.id, endpoint_id).await {
            let attempt = run_exec_on_handle(&pooled.handle, command, timeout).await;
            match attempt {
                Ok(output) => {
                    self.reuse_hits.fetch_add(1, Ordering::Relaxed);
                    return Ok((output, pooled.fingerprint.clone()));
                }
                Err(err) if err.to_string().contains("remote command timed out") => {
                    // Never silently re-execute a remote command that already ran and timed out.
                    return Err(err);
                }
                Err(_) => {
                    self.reconnects.fetch_add(1, Ordering::Relaxed);
                    self.evict_if_same(host.id, &pooled).await;
                }
            }
        }

        let pooled = self
            .get_or_connect(host, endpoint_id, address, port, auth, timeout)
            .await?;
        let output = run_exec_on_handle(&pooled.handle, command, timeout).await?;
        Ok((output, pooled.fingerprint.clone()))
    }

    /// Executes a remote command on a pooled SSH session, preserving any partial stdout/stderr
    /// captured before the deadline if the command times out (`ExecOutput.timed_out == true`).
    #[allow(clippy::too_many_arguments)]
    pub async fn exec_on_host_partial_timeout(
        &self,
        host: &Host,
        endpoint_id: Uuid,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        command: &str,
        timeout: Duration,
    ) -> CoreResult<(ExecOutput, String)> {
        if let TransportMode::BastionShell {
            ref steps,
            ref ready_prompt,
        } = host.transport_mode
        {
            return self
                .exec_on_bastion(
                    host,
                    endpoint_id,
                    address,
                    port,
                    auth,
                    steps,
                    ready_prompt.as_deref(),
                    command,
                    timeout,
                    true,
                )
                .await;
        }
        if let Some(pooled) = self.get_cached(host.id, endpoint_id).await {
            let attempt = run_exec_on_handle_partial(&pooled.handle, command, timeout).await;
            if let Ok(output) = attempt {
                self.reuse_hits.fetch_add(1, Ordering::Relaxed);
                return Ok((output, pooled.fingerprint.clone()));
            }
            self.reconnects.fetch_add(1, Ordering::Relaxed);
            self.evict_if_same(host.id, &pooled).await;
        }

        let pooled = self
            .get_or_connect(host, endpoint_id, address, port, auth, timeout)
            .await?;
        let output = run_exec_on_handle_partial_with_stdin(&pooled.handle, command, None, timeout).await?;
        Ok((output, pooled.fingerprint.clone()))
    }

    /// Same as [`exec_on_host`], additionally writing `stdin_payload` into the SSH channel stdin
    /// (chunked at 16 KiB) followed by EOF. Used for long Windows scripts (>4 KB) and atomic writes.
    #[allow(clippy::too_many_arguments)]
    pub async fn exec_on_host_with_stdin(
        &self,
        host: &Host,
        endpoint_id: Uuid,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        command: &str,
        stdin_payload: Option<&[u8]>,
        timeout: Duration,
    ) -> CoreResult<(ExecOutput, String)> {
        if stdin_payload.is_none() {
            return self
                .exec_on_host(host, endpoint_id, address, port, auth, command, timeout)
                .await;
        }
        let (out, fp) = self
            .exec_on_host_partial_timeout_with_stdin(
                host,
                endpoint_id,
                address,
                port,
                auth,
                command,
                stdin_payload,
                timeout,
            )
            .await?;
        if out.timed_out {
            return Err(CoreError::Ssh(format!(
                "remote command timed out after {}ms",
                timeout.as_millis()
            )));
        }
        Ok((out, fp))
    }

    /// Same as [`exec_on_host_partial_timeout`], additionally writing optional `stdin_payload`.
    #[allow(clippy::too_many_arguments)]
    pub async fn exec_on_host_partial_timeout_with_stdin(
        &self,
        host: &Host,
        endpoint_id: Uuid,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        command: &str,
        stdin_payload: Option<&[u8]>,
        timeout: Duration,
    ) -> CoreResult<(ExecOutput, String)> {
        if stdin_payload.is_none() {
            return self
                .exec_on_host_partial_timeout(
                    host,
                    endpoint_id,
                    address,
                    port,
                    auth,
                    command,
                    timeout,
                )
                .await;
        }
        if matches!(host.transport_mode, TransportMode::BastionShell { .. }) {
            return Err(CoreError::InvalidInput(
                "stdin-piped remote exec is not supported on BastionShell hosts".into(),
            ));
        }
        if let Some(pooled) = self.get_cached(host.id, endpoint_id).await {
            let attempt = run_exec_on_handle_partial_with_stdin(
                &pooled.handle,
                command,
                stdin_payload,
                timeout,
            )
            .await;
            if let Ok(output) = attempt {
                self.reuse_hits.fetch_add(1, Ordering::Relaxed);
                return Ok((output, pooled.fingerprint.clone()));
            }
            self.reconnects.fetch_add(1, Ordering::Relaxed);
            self.evict_if_same(host.id, &pooled).await;
        }

        let pooled = self
            .get_or_connect(host, endpoint_id, address, port, auth, timeout)
            .await?;
        let output =
            run_exec_on_handle_partial_with_stdin(&pooled.handle, command, stdin_payload, timeout)
                .await?;
        Ok((output, pooled.fingerprint.clone()))
    }

    #[allow(clippy::too_many_arguments)]
    async fn exec_on_bastion(
        &self,
        host: &Host,
        endpoint_id: Uuid,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        steps: &[BastionStep],
        ready_prompt: Option<&str>,
        command: &str,
        timeout: Duration,
        allow_partial_timeout: bool,
    ) -> CoreResult<(ExecOutput, String)> {
        validate_bastion_steps(steps)?;

        if let Some(cached) = { self.bastion_shells.lock().await.get(&host.id).cloned() } {
            let attempt = {
                let mut shell = cached.lock().await;
                if shell.matches(endpoint_id, steps, ready_prompt) {
                    let fp = shell.fingerprint().to_string();
                    Some((shell.exec_partial(command, timeout).await, fp))
                } else {
                    None
                }
            };
            match attempt {
                Some((Ok(out), fp)) => {
                    if out.timed_out {
                        self.evict_bastion_if_same(host.id, &cached).await;
                        if !allow_partial_timeout {
                            return Err(CoreError::Ssh(format!(
                                "remote command timed out after {}ms",
                                timeout.as_millis()
                            )));
                        }
                        return Ok((out, fp));
                    }
                    self.reuse_hits.fetch_add(1, Ordering::Relaxed);
                    return Ok((out, fp));
                }
                Some((Err(_), _)) => {
                    self.reconnects.fetch_add(1, Ordering::Relaxed);
                    self.evict_bastion_if_same(host.id, &cached).await;
                }
                None => {
                    self.evict_bastion_if_same(host.id, &cached).await;
                }
            }
        }

        let (mut handle, observed) = self
            .open_handshake_for_host(host, address, port, host.fingerprint.clone(), true, timeout)
            .await?;
        let kbi_broker = self.kbi_broker();
        authenticate_handle_with_kbi(
            &mut handle,
            &host.name,
            address,
            port,
            &host.username,
            auth,
            timeout,
            kbi_broker.as_deref(),
            None,
        )
        .await?;
        let fingerprint = observed
            .lock()
            .ok()
            .and_then(|g| g.clone())
            .unwrap_or_default();

        let mut shell = BastionShell::open_on_handle(
            Arc::new(handle),
            endpoint_id,
            fingerprint.clone(),
            steps,
            ready_prompt,
            timeout,
        )
        .await?;
        self.new_handshakes.fetch_add(1, Ordering::Relaxed);

        let out = shell.exec_partial(command, timeout).await?;
        if out.timed_out {
            shell.close().await;
            if !allow_partial_timeout {
                return Err(CoreError::Ssh(format!(
                    "remote command timed out after {}ms",
                    timeout.as_millis()
                )));
            }
            return Ok((out, fingerprint));
        }

        if !shell.is_closed() {
            let prev = self
                .bastion_shells
                .lock()
                .await
                .insert(host.id, Arc::new(Mutex::new(shell)));
            if let Some(old) = prev {
                old.lock().await.close().await;
            }
        }

        Ok((out, fingerprint))
    }

    async fn evict_bastion_if_same(&self, host_id: HostId, expected: &Arc<Mutex<BastionShell>>) {
        let removed = {
            let mut guard = self.bastion_shells.lock().await;
            if guard
                .get(&host_id)
                .map(|cur| Arc::ptr_eq(cur, expected))
                .unwrap_or(false)
            {
                guard.remove(&host_id)
            } else {
                None
            }
        };
        if let Some(shell) = removed {
            shell.lock().await.close().await;
        }
    }

    pub fn keepalive_settings(&self) -> (u64, u32, u64) {
        let (ka_interval, ka_max) = self
            .keepalive
            .read()
            .map(|g| *g)
            .unwrap_or((20, 3));
        (ka_interval, ka_max, self.idle_timeout_secs())
    }

    pub async fn insert_authenticated_session(
        &self,
        host_id: HostId,
        endpoint_id: Uuid,
        fingerprint: String,
        handle: Handle<PorticoClientHandler>,
    ) {
        let pooled = Arc::new(PooledSession {
            endpoint_id,
            fingerprint,
            handle: Arc::new(handle),
        });
        self.new_handshakes.fetch_add(1, Ordering::Relaxed);
        self.sessions.lock().await.insert(host_id, pooled);
    }

    pub async fn try_exec_cached(
        &self,
        host_id: HostId,
        endpoint_id: Uuid,
        command: &str,
        timeout: Duration,
    ) -> Option<(ExecOutput, String)> {
        let pooled = self.get_cached(host_id, endpoint_id).await?;
        let attempt = run_exec_on_handle(&pooled.handle, command, timeout).await;
        if let Ok(output) = attempt {
            self.reuse_hits.fetch_add(1, Ordering::Relaxed);
            return Some((output, pooled.fingerprint.clone()));
        }
        self.reconnects.fetch_add(1, Ordering::Relaxed);
        self.evict_if_same(host_id, &pooled).await;
        None
    }

    pub async fn open_session_channel(
        &self,
        host: &Host,
        endpoint_id: Uuid,
        address: &str,
        port: u16,
        auth: &ResolvedAuth,
        timeout: Duration,
    ) -> CoreResult<(russh::Channel<client::Msg>, String)> {
        // First attempt: multiplex a new channel over the cached SSH connection.
        if let Some(pooled) = self.get_cached(host.id, endpoint_id).await {
            let open_res = tokio::time::timeout(timeout, pooled.handle.channel_open_session()).await;
            if let Ok(Ok(channel)) = open_res {
                return Ok((channel, pooled.fingerprint.clone()));
            }
            self.evict_if_same(host.id, &pooled).await;
        }

        let pooled = self
            .get_or_connect(host, endpoint_id, address, port, auth, timeout)
            .await?;
        let channel = tokio::time::timeout(timeout, pooled.handle.channel_open_session())
            .await
            .map_err(|_| CoreError::Ssh("opening SSH session channel timed out".into()))?
            .map_err(|e| CoreError::Ssh(format!("channel open failed: {e}")))?;
        Ok((channel, pooled.fingerprint.clone()))
    }

    /// Zero-probe fast path: if an authenticated SSH session is already warm for `host_id`,
    /// multiplex a new session channel immediately without re-running `select_endpoint`.
    pub async fn try_open_cached_session_channel(
        &self,
        host_id: HostId,
        timeout: Duration,
    ) -> Option<russh::Channel<client::Msg>> {
        let pooled = { self.sessions.lock().await.get(&host_id).cloned() }?;
        let open_res = tokio::time::timeout(timeout, pooled.handle.channel_open_session()).await;
        if let Ok(Ok(channel)) = open_res {
            return Some(channel);
        }
        self.evict_if_same(host_id, &pooled).await;
        None
    }

    /// Zero-probe fast path for remote shell commands (`du`, `find`, `tar`, `zip`) on any warm session.
    pub async fn try_exec_cached_any_endpoint(
        &self,
        host_id: HostId,
        command: &str,
        timeout: Duration,
    ) -> Option<ExecOutput> {
        let pooled = { self.sessions.lock().await.get(&host_id).cloned() }?;
        let attempt = run_exec_on_handle(&pooled.handle, command, timeout).await;
        if let Ok(out) = attempt {
            return Some(out);
        }
        self.evict_if_same(host_id, &pooled).await;
        None
    }

    /// Returns the per-host warm SFTP channel slot so repeated directory listings reuse a single
    /// initialized SFTP subsystem channel (zero TCP probes, zero channel/subsystem setup RTTs).
    pub async fn sftp_slot(
        &self,
        host_id: HostId,
    ) -> Arc<Mutex<Option<crate::sftp::client::SftpClient>>> {
        let mut guard = self.sftp_slots.lock().await;
        guard
            .entry(host_id)
            .or_insert_with(|| Arc::new(Mutex::new(None)))
            .clone()
    }

    pub async fn sftp_transport_mode(&self, host_id: HostId) -> Option<SftpTransportMode> {
        self.sftp_modes.lock().await.get(&host_id).copied()
    }

    pub async fn set_sftp_transport_mode(&self, host_id: HostId, mode: SftpTransportMode) {
        self.sftp_modes.lock().await.insert(host_id, mode);
        if mode == SftpTransportMode::ShellFallback {
            self.sftp_slots.lock().await.remove(&host_id);
        }
    }

    pub async fn reset_sftp_transport(&self, host_id: HostId) {
        self.sftp_modes.lock().await.remove(&host_id);
        self.sftp_slots.lock().await.remove(&host_id);
    }

    pub async fn is_sftp_unsupported(&self, host_id: HostId) -> bool {
        self.sftp_modes.lock().await.get(&host_id) == Some(&SftpTransportMode::ShellFallback)
    }

    pub async fn mark_sftp_unsupported(&self, host_id: HostId) {
        self.set_sftp_transport_mode(host_id, SftpTransportMode::ShellFallback)
            .await;
    }

    pub async fn evict(&self, host_id: HostId) {
        self.sessions.lock().await.remove(&host_id);
        let removed_bastion = self.bastion_shells.lock().await.remove(&host_id);
        if let Some(shell) = removed_bastion {
            shell.lock().await.close().await;
        }
        self.sftp_slots.lock().await.remove(&host_id);
        self.sftp_modes.lock().await.remove(&host_id);
    }

    async fn evict_if_same(&self, host_id: HostId, expected: &Arc<PooledSession>) {
        let should_evict_sftp = {
            let mut guard = self.sessions.lock().await;
            if guard
                .get(&host_id)
                .map(|cur| Arc::ptr_eq(cur, expected))
                .unwrap_or(false)
            {
                guard.remove(&host_id);
                true
            } else {
                false
            }
        };
        if should_evict_sftp {
            self.sftp_slots.lock().await.remove(&host_id);
            self.sftp_modes.lock().await.remove(&host_id);
        }
    }

    pub async fn evict_all(&self) {
        self.sessions.lock().await.clear();
        let removed_bastions: Vec<Arc<Mutex<BastionShell>>> = self
            .bastion_shells
            .lock()
            .await
            .drain()
            .map(|(_, s)| s)
            .collect();
        for shell in removed_bastions {
            shell.lock().await.close().await;
        }
        self.sftp_slots.lock().await.clear();
        self.sftp_modes.lock().await.clear();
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
        20,
        3,
        300,
    )
    .await?;
    let output = run_exec_on_handle(&handle, command, timeout).await?;
    let _ = handle
        .disconnect(russh::Disconnect::ByApplication, "", "en")
        .await;
    Ok((output, fp))
}

fn failed_jump_selection(host: &Host, err: String) -> EndpointSelection {
    let candidates = host
        .endpoints
        .iter()
        .map(|ep| EndpointProbeResult {
            endpoint_id: ep.id,
            label: ep.label.clone(),
            address: ep.address.clone(),
            port: ep.port,
            priority: ep.priority,
            locked: ep.locked,
            reachable: false,
            rtt_ms: None,
            ssh_banner: None,
            error: Some(err.clone()),
        })
        .collect();
    EndpointSelection {
        host_id: host.id,
        host_name: host.name.clone(),
        selected: None,
        candidates,
    }
}

pub(crate) async fn run_exec_on_handle(
    handle: &Handle<PorticoClientHandler>,
    command: &str,
    timeout: Duration,
) -> CoreResult<ExecOutput> {
    let out = run_exec_on_handle_partial(handle, command, timeout).await?;
    if out.timed_out {
        return Err(CoreError::Ssh(format!(
            "remote command timed out after {}ms",
            timeout.as_millis()
        )));
    }
    Ok(out)
}

pub(crate) async fn run_exec_on_handle_partial(
    handle: &Handle<PorticoClientHandler>,
    command: &str,
    timeout: Duration,
) -> CoreResult<ExecOutput> {
    run_exec_on_handle_partial_with_stdin(handle, command, None, timeout).await
}

pub(crate) async fn run_exec_on_handle_partial_with_stdin(
    handle: &Handle<PorticoClientHandler>,
    command: &str,
    stdin_payload: Option<&[u8]>,
    timeout: Duration,
) -> CoreResult<ExecOutput> {
    let mut channel = tokio::time::timeout(timeout, handle.channel_open_session())
        .await
        .map_err(|_| CoreError::Ssh(format!("channel open timed out after {}ms", timeout.as_millis())))?
        .map_err(|e| CoreError::Ssh(format!("channel open failed: {e}")))?;

    tokio::time::timeout(timeout, channel.exec(true, command))
        .await
        .map_err(|_| CoreError::Ssh(format!("exec dispatch timed out after {}ms", timeout.as_millis())))?
        .map_err(|e| CoreError::Ssh(format!("exec failed: {e}")))?;

    if let Some(payload) = stdin_payload {
        for chunk in payload.chunks(16 * 1024) {
            tokio::time::timeout(timeout, channel.data(chunk))
                .await
                .map_err(|_| CoreError::Ssh("stdin write timed out".into()))?
                .map_err(|e| CoreError::Ssh(format!("stdin write failed: {e}")))?;
        }
        let _ = channel.eof().await;
    }

    let mut stdout = Vec::new();
    let mut stderr = Vec::new();
    let mut exit_code = None;

    let timed_out = tokio::time::timeout(timeout, async {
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
    })
    .await
    .is_err();

    if timed_out {
        let _ = channel.close().await;
    }

    Ok(ExecOutput {
        stdout: String::from_utf8_lossy(&stdout).into_owned(),
        stderr: String::from_utf8_lossy(&stderr).into_owned(),
        exit_code,
        timed_out,
    })
}
