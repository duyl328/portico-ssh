use std::collections::HashMap;
use std::net::SocketAddr;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::Duration;

use chrono::{DateTime, Utc};
use portico_protocol::{AiTunnelInfo, Host, PortForwardKind, PortForwardRule, PortForwardRuleStatus};
use russh::client::{self, ChannelOpenHandle, Msg, Session};
use russh::keys::{HashAlg, PublicKeyOrCertificate};
use russh::Channel;
use tokio::io::copy_bidirectional;
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::{Mutex, watch};
use uuid::Uuid;

use crate::ssh::socks5::serve_socks5_connection;
use crate::ssh::{ResolvedAuth, SshSessionPool};
use crate::{CoreError, CoreResult};

const DEFAULT_TUNNEL_TTL_SECS: u64 = 1_800; // 30 minutes
const MIN_TUNNEL_TTL_SECS: u64 = 60;
const MAX_TUNNEL_TTL_SECS: u64 = 14_400; // 4 hours

struct ActiveTunnel {
    info: AiTunnelInfo,
    active_conns: Arc<AtomicU64>,
    stop_tx: watch::Sender<bool>,
}

struct ActiveRuleTunnel {
    rule: PortForwardRule,
    active_conns: Arc<AtomicU64>,
    stop_tx: watch::Sender<bool>,
    last_error: Arc<std::sync::Mutex<Option<String>>>,
}

struct RemoteForwardHandler {
    expected_fingerprint: Option<String>,
    local_target_host: String,
    local_target_port: u16,
    active_conns: Arc<AtomicU64>,
}

impl client::Handler for RemoteForwardHandler {
    type Error = russh::Error;

    async fn check_server_key(
        &mut self,
        server_public_key: &PublicKeyOrCertificate,
    ) -> Result<bool, Self::Error> {
        let fp = server_public_key
            .public_key()
            .fingerprint(HashAlg::Sha256)
            .to_string();
        match &self.expected_fingerprint {
            Some(expected) => Ok(expected == &fp),
            None => Ok(true),
        }
    }

    async fn server_channel_open_forwarded_tcpip(
        &mut self,
        channel: Channel<Msg>,
        _connected_address: &str,
        _connected_port: u32,
        _originator_address: &str,
        _originator_port: u32,
        reply: ChannelOpenHandle,
        _session: &mut Session,
    ) -> Result<(), Self::Error> {
        let target = format!("{}:{}", self.local_target_host, self.local_target_port);
        match TcpStream::connect(&target).await {
            Ok(mut local_tcp) => {
                reply.accept().await;
                let conns = Arc::clone(&self.active_conns);
                tokio::spawn(async move {
                    conns.fetch_add(1, Ordering::Relaxed);
                    let mut ssh_stream = channel.into_stream();
                    let _ = copy_bidirectional(&mut ssh_stream, &mut local_tcp).await;
                    conns.fetch_sub(1, Ordering::Relaxed);
                });
            }
            Err(_) => {
                reply
                    .reject(russh::ChannelOpenFailure::ConnectFailed)
                    .await;
            }
        }
        Ok(())
    }
}

/// Daemon-managed SSH port forwarding engine supporting:
/// 1. Ephemeral loopback AI tunnels (`ai.tunnel_open` with TTL)
/// 2. Persistent user rules (`-L` Local, `-R` Remote, `-D` Dynamic SOCKS5) managed by `porticod`
#[derive(Default)]
pub struct TunnelManager {
    tunnels: Arc<Mutex<HashMap<String, ActiveTunnel>>>,
    rule_tunnels: Arc<Mutex<HashMap<Uuid, ActiveRuleTunnel>>>,
}

impl TunnelManager {
    pub fn new() -> Self {
        Self::default()
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn open_local_forward(
        &self,
        pool: Arc<SshSessionPool>,
        host: Host,
        endpoint_id: Uuid,
        endpoint_addr: String,
        endpoint_port: u16,
        auth: ResolvedAuth,
        remote_host: String,
        remote_port: u16,
        requested_local_port: Option<u16>,
        ttl_secs: Option<u64>,
        label: Option<String>,
    ) -> CoreResult<AiTunnelInfo> {
        let remote_host = if remote_host.trim().is_empty() {
            "127.0.0.1".to_string()
        } else {
            remote_host.trim().to_string()
        };
        if remote_port == 0 {
            return Err(CoreError::InvalidInput("remote_port must be > 0".into()));
        }

        // Security invariant: AI-managed tunnels always bind loopback `127.0.0.1` only.
        let bind_port = requested_local_port.unwrap_or(0);
        let listener = TcpListener::bind(("127.0.0.1", bind_port))
            .await
            .map_err(|e| {
                CoreError::Io(std::io::Error::new(
                    e.kind(),
                    format!("failed to bind 127.0.0.1:{bind_port}: {e}"),
                ))
            })?;
        let local_sock: SocketAddr = listener.local_addr()?;
        let local_port = local_sock.port();

        // Warm up / verify the SSH session immediately so errors surface synchronously on open.
        let probe_ch = pool
            .open_direct_tcpip(
                &host,
                endpoint_id,
                &endpoint_addr,
                endpoint_port,
                &auth,
                &remote_host,
                remote_port,
                Duration::from_secs(8),
            )
            .await?;
        drop(probe_ch);

        let id = format!("tun_{}", &Uuid::new_v4().simple().to_string()[..8]);
        let ttl = ttl_secs
            .unwrap_or(DEFAULT_TUNNEL_TTL_SECS)
            .clamp(MIN_TUNNEL_TTL_SECS, MAX_TUNNEL_TTL_SECS);
        let now = Utc::now();
        let expires_at: DateTime<Utc> = now + chrono::Duration::seconds(ttl as i64);

        let info = AiTunnelInfo {
            id: id.clone(),
            host: host.name.clone(),
            local_addr: format!("127.0.0.1:{local_port}"),
            local_port,
            remote_host: remote_host.clone(),
            remote_port,
            label,
            created_at: now,
            expires_at,
            active_connections: 0,
        };

        let active_conns = Arc::new(AtomicU64::new(0));
        let (stop_tx, mut stop_rx) = watch::channel(false);

        self.tunnels.lock().await.insert(
            id.clone(),
            ActiveTunnel {
                info: info.clone(),
                active_conns: Arc::clone(&active_conns),
                stop_tx,
            },
        );

        let tunnels_ref = Arc::clone(&self.tunnels);
        let id_task = id.clone();
        let expiry_sleep = tokio::time::sleep(Duration::from_secs(ttl));

        tokio::spawn(async move {
            tokio::pin!(expiry_sleep);
            loop {
                tokio::select! {
                    _ = &mut expiry_sleep => {
                        break;
                    }
                    changed = stop_rx.changed() => {
                        if changed.is_err() || *stop_rx.borrow() {
                            break;
                        }
                    }
                    accepted = listener.accept() => {
                        let Ok((mut tcp, _peer)) = accepted else {
                            break;
                        };
                        let pool_c = Arc::clone(&pool);
                        let host_c = host.clone();
                        let ep_addr_c = endpoint_addr.clone();
                        let auth_c = auth.clone();
                        let rhost_c = remote_host.clone();
                        let conns_c = Arc::clone(&active_conns);

                        tokio::spawn(async move {
                            conns_c.fetch_add(1, Ordering::Relaxed);
                            if let Ok(channel) = pool_c
                                .open_direct_tcpip(
                                    &host_c,
                                    endpoint_id,
                                    &ep_addr_c,
                                    endpoint_port,
                                    &auth_c,
                                    &rhost_c,
                                    remote_port,
                                    Duration::from_secs(10),
                                )
                                .await
                            {
                                let mut ssh_stream = channel.into_stream();
                                let _ = copy_bidirectional(&mut tcp, &mut ssh_stream).await;
                            }
                            conns_c.fetch_sub(1, Ordering::Relaxed);
                        });
                    }
                }
            }
            tunnels_ref.lock().await.remove(&id_task);
        });

        Ok(info)
    }

    /// Starts a persisted port-forwarding rule (`Local -L`, `Remote -R`, or `DynamicSocks5 -D`)
    /// without TTL expiry until explicitly stopped or daemon shutdown.
    #[allow(clippy::too_many_arguments)]
    pub async fn start_rule(
        &self,
        rule: PortForwardRule,
        pool: Arc<SshSessionPool>,
        host: Host,
        endpoint_id: Uuid,
        endpoint_addr: String,
        endpoint_port: u16,
        auth: ResolvedAuth,
    ) -> CoreResult<PortForwardRuleStatus> {
        // Stop any existing instance of the same rule before starting fresh.
        self.stop_rule(rule.id).await;

        let active_conns = Arc::new(AtomicU64::new(0));
        let last_error: Arc<std::sync::Mutex<Option<String>>> = Arc::new(std::sync::Mutex::new(None));
        let (stop_tx, mut stop_rx) = watch::channel(false);

        match rule.kind {
            PortForwardKind::Local => {
                let bind = format!("{}:{}", rule.bind_address, rule.local_port);
                let listener = TcpListener::bind(&bind).await.map_err(|e| {
                    CoreError::Io(std::io::Error::new(
                        e.kind(),
                        format!("failed to bind {bind}: {e}"),
                    ))
                })?;

                // Verify SSH session & target reachability up-front.
                let probe_ch = pool
                    .open_direct_tcpip(
                        &host,
                        endpoint_id,
                        &endpoint_addr,
                        endpoint_port,
                        &auth,
                        &rule.remote_host,
                        rule.remote_port,
                        Duration::from_secs(10),
                    )
                    .await?;
                drop(probe_ch);

                let rules_ref = Arc::clone(&self.rule_tunnels);
                let rule_id = rule.id;
                let rhost = rule.remote_host.clone();
                let rport = rule.remote_port;
                let conns = Arc::clone(&active_conns);

                tokio::spawn(async move {
                    loop {
                        tokio::select! {
                            changed = stop_rx.changed() => {
                                if changed.is_err() || *stop_rx.borrow() {
                                    break;
                                }
                            }
                            accepted = listener.accept() => {
                                let Ok((mut tcp, _)) = accepted else {
                                    break;
                                };
                                let pool_c = Arc::clone(&pool);
                                let host_c = host.clone();
                                let ep_addr_c = endpoint_addr.clone();
                                let auth_c = auth.clone();
                                let rhost_c = rhost.clone();
                                let conns_c = Arc::clone(&conns);
                                tokio::spawn(async move {
                                    conns_c.fetch_add(1, Ordering::Relaxed);
                                    if let Ok(ch) = pool_c
                                        .open_direct_tcpip(
                                            &host_c,
                                            endpoint_id,
                                            &ep_addr_c,
                                            endpoint_port,
                                            &auth_c,
                                            &rhost_c,
                                            rport,
                                            Duration::from_secs(10),
                                        )
                                        .await
                                    {
                                        let mut ssh_stream = ch.into_stream();
                                        let _ = copy_bidirectional(&mut tcp, &mut ssh_stream).await;
                                    }
                                    conns_c.fetch_sub(1, Ordering::Relaxed);
                                });
                            }
                        }
                    }
                    rules_ref.lock().await.remove(&rule_id);
                });
            }
            PortForwardKind::DynamicSocks5 => {
                let bind = format!("{}:{}", rule.bind_address, rule.local_port);
                let listener = TcpListener::bind(&bind).await.map_err(|e| {
                    CoreError::Io(std::io::Error::new(
                        e.kind(),
                        format!("failed to bind SOCKS5 listener on {bind}: {e}"),
                    ))
                })?;

                // Warm up the SSH session so auth/reachability errors surface immediately.
                let (ch, _) = pool
                    .open_session_channel(
                        &host,
                        endpoint_id,
                        &endpoint_addr,
                        endpoint_port,
                        &auth,
                        Duration::from_secs(10),
                    )
                    .await?;
                drop(ch);

                let rules_ref = Arc::clone(&self.rule_tunnels);
                let rule_id = rule.id;
                let conns = Arc::clone(&active_conns);

                tokio::spawn(async move {
                    loop {
                        tokio::select! {
                            changed = stop_rx.changed() => {
                                if changed.is_err() || *stop_rx.borrow() {
                                    break;
                                }
                            }
                            accepted = listener.accept() => {
                                let Ok((tcp, _)) = accepted else {
                                    break;
                                };
                                let pool_c = Arc::clone(&pool);
                                let host_c = host.clone();
                                let ep_addr_c = endpoint_addr.clone();
                                let auth_c = auth.clone();
                                let conns_c = Arc::clone(&conns);
                                tokio::spawn(async move {
                                    conns_c.fetch_add(1, Ordering::Relaxed);
                                    serve_socks5_connection(
                                        tcp,
                                        pool_c,
                                        host_c,
                                        endpoint_id,
                                        ep_addr_c,
                                        endpoint_port,
                                        auth_c,
                                    )
                                    .await;
                                    conns_c.fetch_sub(1, Ordering::Relaxed);
                                });
                            }
                        }
                    }
                    rules_ref.lock().await.remove(&rule_id);
                });
            }
            PortForwardKind::Remote => {
                let handler = RemoteForwardHandler {
                    expected_fingerprint: host.fingerprint.clone(),
                    local_target_host: rule.remote_host.clone(),
                    local_target_port: rule.local_port,
                    active_conns: Arc::clone(&active_conns),
                };
                let handle = pool
                    .connect_custom_handler_for_host(
                        &host,
                        &endpoint_addr,
                        endpoint_port,
                        &auth,
                        handler,
                        Duration::from_secs(12),
                    )
                    .await?;
                let remote_bind = rule.bind_address.clone();
                let remote_port = rule.remote_port;
                tokio::time::timeout(
                    Duration::from_secs(10),
                    handle.tcpip_forward(&remote_bind, u32::from(remote_port)),
                )
                .await
                .map_err(|_| CoreError::Ssh("remote tcpip_forward request timed out".into()))?
                .map_err(|e| {
                    CoreError::Ssh(format!(
                        "remote port forward (-R {remote_bind}:{remote_port}) rejected by server: {e}"
                    ))
                })?;

                let rules_ref = Arc::clone(&self.rule_tunnels);
                let rule_id = rule.id;
                let err_slot = Arc::clone(&last_error);

                tokio::spawn(async move {
                    let _ = stop_rx.changed().await;
                    if let Err(e) = handle
                        .cancel_tcpip_forward(remote_bind, u32::from(remote_port))
                        .await
                    {
                        if let Ok(mut g) = err_slot.lock() {
                            *g = Some(e.to_string());
                        }
                    }
                    let _ = handle
                        .disconnect(russh::Disconnect::ByApplication, "", "en")
                        .await;
                    rules_ref.lock().await.remove(&rule_id);
                });
            }
        }

        let access_url = rule.access_url();
        self.rule_tunnels.lock().await.insert(
            rule.id,
            ActiveRuleTunnel {
                rule: rule.clone(),
                active_conns: Arc::clone(&active_conns),
                stop_tx,
                last_error: Arc::clone(&last_error),
            },
        );

        Ok(PortForwardRuleStatus {
            rule,
            active: true,
            active_connections: 0,
            access_url,
            last_error: None,
        })
    }

    pub async fn stop_rule(&self, rule_id: Uuid) -> bool {
        if let Some(removed) = self.rule_tunnels.lock().await.remove(&rule_id) {
            let _ = removed.stop_tx.send(true);
            true
        } else {
            false
        }
    }

    pub async fn active_rule_ids(&self) -> Vec<Uuid> {
        self.rule_tunnels.lock().await.keys().copied().collect()
    }

    pub async fn rule_status(&self, rule: &PortForwardRule) -> PortForwardRuleStatus {
        let guard = self.rule_tunnels.lock().await;
        if let Some(active) = guard.get(&rule.id) {
            let err = active.last_error.lock().ok().and_then(|g| g.clone());
            PortForwardRuleStatus {
                rule: active.rule.clone(),
                active: true,
                active_connections: active.active_conns.load(Ordering::Relaxed),
                access_url: active.rule.access_url(),
                last_error: err,
            }
        } else {
            PortForwardRuleStatus {
                rule: rule.clone(),
                active: false,
                active_connections: 0,
                access_url: rule.access_url(),
                last_error: None,
            }
        }
    }

    pub async fn list(&self) -> Vec<AiTunnelInfo> {
        let guard = self.tunnels.lock().await;
        let mut out: Vec<AiTunnelInfo> = guard
            .values()
            .map(|t| {
                let mut info = t.info.clone();
                info.active_connections = t.active_conns.load(Ordering::Relaxed);
                info
            })
            .collect();
        out.sort_by_key(|t| t.created_at);
        out
    }

    pub async fn close(&self, id: &str) -> CoreResult<AiTunnelInfo> {
        let removed = self
            .tunnels
            .lock()
            .await
            .remove(id)
            .ok_or_else(|| CoreError::NotFound(format!("tunnel '{id}'")))?;
        let _ = removed.stop_tx.send(true);
        Ok(removed.info)
    }

    pub async fn close_all(&self) {
        let mut guard = self.tunnels.lock().await;
        for (_, tun) in guard.drain() {
            let _ = tun.stop_tx.send(true);
        }
        drop(guard);

        let mut rules = self.rule_tunnels.lock().await;
        for (_, tun) in rules.drain() {
            let _ = tun.stop_tx.send(true);
        }
    }
}
