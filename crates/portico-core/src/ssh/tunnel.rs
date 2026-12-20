use std::collections::HashMap;
use std::net::SocketAddr;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::Duration;

use chrono::{DateTime, Utc};
use portico_protocol::{AiTunnelInfo, Host};
use tokio::io::copy_bidirectional;
use tokio::net::TcpListener;
use tokio::sync::{Mutex, watch};
use uuid::Uuid;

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

/// Daemon-managed local-to-remote SSH TCP forwarding (`direct-tcpip`) strictly bound to `127.0.0.1`
/// with automatic TTL expiration and clean shutdown on daemon exit or vault lock.
#[derive(Default)]
pub struct TunnelManager {
    tunnels: Arc<Mutex<HashMap<String, ActiveTunnel>>>,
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
    }
}
