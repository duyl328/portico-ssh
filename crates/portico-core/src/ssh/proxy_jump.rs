use std::collections::HashSet;
use std::future::Future;
use std::pin::Pin;
use std::task::{Context, Poll};
use std::time::{Duration, Instant};

use portico_protocol::{Endpoint, EndpointProbeResult, EndpointSelection, Host, HostId};
use russh::ChannelStream;
use russh::client::Handle;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, ReadBuf};

use crate::ssh::client::{
    PorticoClientHandler, ResolvedAuth, connect_ssh, connect_ssh_over_stream,
    resolve_default_local_key_auth, resolve_host_auth,
};
use crate::ssh::endpoint::select_endpoint;
use crate::{CoreError, CoreResult, VaultManager};

const MAX_PROXY_JUMP_DEPTH: usize = 8;

pub type BoxFuture<'a, T> = Pin<Box<dyn Future<Output = T> + Send + 'a>>;

/// Parsed single hop from an OpenSSH `ProxyJump` directive (`[user@]host[:port]`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProxyJumpSpec {
    pub user: Option<String>,
    pub host: String,
    pub port: Option<u16>,
}

/// Concrete resolved bastion hop ready for `russh` `direct-tcpip` chaining.
#[derive(Debug, Clone)]
pub struct JumpHop {
    pub name: String,
    pub host_id: Option<HostId>,
    pub address: String,
    pub port: u16,
    pub username: String,
    pub auth: ResolvedAuth,
    pub expected_fingerprint: Option<String>,
}

/// Async resolver injected into `SshSessionPool` by `porticod` so any pooled SSH
/// connection (`probe`, `docker`, `sftp`, `ai`, `tunnel`, `auth_cascade`) transparently
/// resolves `host.proxy_jump` chains against live `HostStore` + `VaultManager`.
pub trait JumpResolver: Send + Sync {
    fn resolve_hops<'a>(
        &'a self,
        host: &'a Host,
        timeout: Duration,
    ) -> BoxFuture<'a, CoreResult<Vec<JumpHop>>>;
}

/// Async stream backed by a `russh` `direct-tcpip` channel that retains ownership of all
/// intermediate bastion SSH session handles for the full lifetime of the tunneled connection.
pub struct JumpStream {
    inner: ChannelStream<russh::client::Msg>,
    _jump_handles: Vec<Handle<PorticoClientHandler>>,
}

impl JumpStream {
    pub fn new(
        inner: ChannelStream<russh::client::Msg>,
        jump_handles: Vec<Handle<PorticoClientHandler>>,
    ) -> Self {
        Self {
            inner,
            _jump_handles: jump_handles,
        }
    }
}

impl AsyncRead for JumpStream {
    fn poll_read(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.inner).poll_read(cx, buf)
    }
}

impl AsyncWrite for JumpStream {
    fn poll_write(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &[u8],
    ) -> Poll<std::io::Result<usize>> {
        Pin::new(&mut self.inner).poll_write(cx, buf)
    }

    fn poll_flush(mut self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.inner).poll_flush(cx)
    }

    fn poll_shutdown(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
    ) -> Poll<std::io::Result<()>> {
        Pin::new(&mut self.inner).poll_shutdown(cx)
    }
}

/// Returns `true` when `host.proxy_jump` specifies one or more active jump hops
/// (ignoring empty strings and OpenSSH's `ProxyJump none`).
pub fn host_has_proxy_jump(host: &Host) -> bool {
    host.proxy_jump
        .as_deref()
        .map(|s| !parse_proxy_jump_specs(s).is_empty())
        .unwrap_or(false)
}

/// Parses an OpenSSH `ProxyJump` directive (comma-separated `[user@]host[:port]` hops).
/// Returns an empty list for empty input or `none`.
pub fn parse_proxy_jump_specs(raw: &str) -> Vec<ProxyJumpSpec> {
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed.eq_ignore_ascii_case("none") {
        return Vec::new();
    }

    trimmed
        .split(',')
        .filter_map(|part| parse_single_hop(part.trim()))
        .collect()
}

fn parse_single_hop(raw: &str) -> Option<ProxyJumpSpec> {
    let raw = raw.trim().trim_start_matches("ssh://");
    if raw.is_empty() || raw.eq_ignore_ascii_case("none") {
        return None;
    }

    let (user, host_port) = match raw.rsplit_once('@') {
        Some((u, rest)) if !u.trim().is_empty() => (Some(u.trim().to_string()), rest.trim()),
        _ => (None, raw),
    };

    if host_port.is_empty() {
        return None;
    }

    // Handle bracketed IPv6 `[::1]:2222` or `[::1]`
    if let Some(after_open) = host_port.strip_prefix('[') {
        if let Some((addr, rest)) = after_open.split_once(']') {
            let port = rest
                .strip_prefix(':')
                .and_then(|p| p.parse::<u16>().ok());
            return Some(ProxyJumpSpec {
                user,
                host: addr.to_string(),
                port,
            });
        }
    }

    // Handle `host:port` (single colon, numeric port; bare IPv6 with >1 colons stays intact)
    if host_port.chars().filter(|&c| c == ':').count() == 1 {
        if let Some((h, p)) = host_port.split_once(':') {
            if let Ok(port_num) = p.parse::<u16>() {
                if !h.is_empty() {
                    return Some(ProxyJumpSpec {
                        user,
                        host: h.to_string(),
                        port: Some(port_num),
                    });
                }
            }
        }
    }

    Some(ProxyJumpSpec {
        user,
        host: host_port.to_string(),
        port: None,
    })
}

/// Resolves the full ordered list of `JumpHop`s for `host` (outermost bastion first)
/// using a snapshot of managed `hosts` and the `VaultManager`.
/// Supports:
/// - Managed Portico hosts referenced by name, alias, or UUID (including nested `proxy_jump` chains)
/// - Raw `[user@]address[:port]` jump hosts using local `~/.ssh` keys
/// - Cycle detection (`A -> B -> A`) and depth caps
pub async fn resolve_jump_chain_from_hosts(
    host: &Host,
    hosts: &[Host],
    vault: &VaultManager,
    timeout: Duration,
) -> CoreResult<Vec<JumpHop>> {
    let mut visited = HashSet::new();
    visited.insert(host.id.to_string());
    visited.insert(host.name.to_lowercase());
    if let Some(ref alias) = host.alias {
        visited.insert(alias.to_lowercase());
    }

    let mut out = Vec::new();
    resolve_recursive(host, hosts, vault, timeout, 0, &mut visited, &mut out).await?;
    Ok(out)
}

fn find_managed_host<'a>(hosts: &'a [Host], query: &str) -> Option<&'a Host> {
    let q = query.trim();
    if let Ok(id) = uuid::Uuid::parse_str(q) {
        if let Some(h) = hosts.iter().find(|h| h.id == id) {
            return Some(h);
        }
    }
    hosts.iter().find(|h| {
        h.name.eq_ignore_ascii_case(q)
            || h.alias
                .as_deref()
                .map(|a| a.eq_ignore_ascii_case(q))
                .unwrap_or(false)
    })
}

fn pick_preferred_endpoint(host: &Host) -> Option<&Endpoint> {
    host.endpoints
        .iter()
        .find(|e| e.locked)
        .or_else(|| host.endpoints.iter().min_by_key(|e| e.priority))
}

fn resolve_recursive<'a>(
    target: &'a Host,
    hosts: &'a [Host],
    vault: &'a VaultManager,
    timeout: Duration,
    depth: usize,
    visited: &'a mut HashSet<String>,
    out: &'a mut Vec<JumpHop>,
) -> BoxFuture<'a, CoreResult<()>> {
    Box::pin(async move {
        let Some(ref raw_pj) = target.proxy_jump else {
            return Ok(());
        };
        let specs = parse_proxy_jump_specs(raw_pj);
        if specs.is_empty() {
            return Ok(());
        }
        if depth >= MAX_PROXY_JUMP_DEPTH {
            return Err(CoreError::InvalidInput(format!(
                "proxy_jump chain exceeds max depth ({MAX_PROXY_JUMP_DEPTH}) for host '{}'",
                target.name
            )));
        }

        for spec in specs {
            if let Some(jump_host) = find_managed_host(hosts, &spec.host) {
                let id_key = jump_host.id.to_string();
                if !visited.insert(id_key) {
                    return Err(CoreError::InvalidInput(format!(
                        "proxy_jump cycle detected involving host '{}'",
                        jump_host.name
                    )));
                }

                // Resolve any upstream proxy_jump on the jump host first so `out` stays outermost-first.
                if host_has_proxy_jump(jump_host) {
                    resolve_recursive(jump_host, hosts, vault, timeout, depth + 1, visited, out)
                        .await?;
                }

                let (address, default_port) = if !host_has_proxy_jump(jump_host) && out.is_empty() {
                    // Outermost bastion: probe its candidate endpoints to pick the fastest live route.
                    let sel = select_endpoint(jump_host, Some(timeout.min(Duration::from_secs(3))))
                        .await;
                    if let Some(ep) = sel.selected {
                        (ep.address, ep.port)
                    } else if let Some(ep) = pick_preferred_endpoint(jump_host) {
                        (ep.address.clone(), ep.port)
                    } else {
                        return Err(CoreError::Unreachable(format!(
                            "jump host '{}' has no reachable endpoints",
                            jump_host.name
                        )));
                    }
                } else {
                    let ep = pick_preferred_endpoint(jump_host).ok_or_else(|| {
                        CoreError::InvalidInput(format!(
                            "jump host '{}' has no configured endpoints",
                            jump_host.name
                        ))
                    })?;
                    (ep.address.clone(), ep.port)
                };

                let auth = resolve_host_auth(jump_host, vault).map_err(|e| {
                    CoreError::Ssh(format!(
                        "failed to resolve credentials for jump host '{}': {e}",
                        jump_host.name
                    ))
                })?;

                out.push(JumpHop {
                    name: jump_host.name.clone(),
                    host_id: Some(jump_host.id),
                    address,
                    port: spec.port.unwrap_or(default_port),
                    username: spec.user.unwrap_or_else(|| jump_host.username.clone()),
                    auth,
                    expected_fingerprint: jump_host.fingerprint.clone(),
                });
            } else {
                // Unmanaged `[user@]address[:port]` jump host
                let key = format!("raw:{}", spec.host.to_lowercase());
                if !visited.insert(key) {
                    return Err(CoreError::InvalidInput(format!(
                        "proxy_jump cycle detected involving '{}'",
                        spec.host
                    )));
                }
                let username = spec.user.unwrap_or_else(|| {
                    if !target.username.trim().is_empty() {
                        target.username.clone()
                    } else {
                        std::env::var("USER")
                            .or_else(|_| std::env::var("USERNAME"))
                            .unwrap_or_else(|_| "root".into())
                    }
                });
                let auth = resolve_default_local_key_auth(&spec.host)?;
                out.push(JumpHop {
                    name: spec.host.clone(),
                    host_id: None,
                    address: spec.host,
                    port: spec.port.unwrap_or(22),
                    username,
                    auth,
                    expected_fingerprint: None,
                });
            }
        }
        Ok(())
    })
}

/// Connects sequentially through every hop in `hops` and returns the authenticated handles
/// (the last element is the final bastion directly adjacent to the target).
pub async fn establish_jump_chain(
    hops: &[JumpHop],
    timeout: Duration,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> CoreResult<Vec<Handle<PorticoClientHandler>>> {
    if hops.is_empty() {
        return Err(CoreError::InvalidInput("empty proxy_jump hop list".into()));
    }

    let mut handles: Vec<Handle<PorticoClientHandler>> = Vec::with_capacity(hops.len());

    // Hop 0: direct TCP SSH connection
    let first = &hops[0];
    let (first_handle, _fp) = connect_ssh(
        &first.name,
        &first.address,
        first.port,
        &first.username,
        &first.auth,
        first.expected_fingerprint.clone(),
        true,
        timeout,
        keepalive_interval_secs,
        keepalive_count_max,
        idle_timeout_secs,
    )
    .await
    .map_err(|e| {
        CoreError::Ssh(format!(
            "ProxyJump hop '{}' ({}:{}) failed: {e}",
            first.name, first.address, first.port
        ))
    })?;
    handles.push(first_handle);

    // Subsequent hops: tunnel each hop over the previous hop's `direct-tcpip` channel
    for hop in &hops[1..] {
        let prev = handles.last().expect("at least one hop connected");
        let channel = tokio::time::timeout(
            timeout,
            prev.channel_open_direct_tcpip(&hop.address, u32::from(hop.port), "127.0.0.1", 0),
        )
        .await
        .map_err(|_| {
            CoreError::Ssh(format!(
                "ProxyJump tunnel to '{}' ({}:{}) timed out",
                hop.name, hop.address, hop.port
            ))
        })?
        .map_err(|e| {
            CoreError::Ssh(format!(
                "ProxyJump tunnel to '{}' ({}:{}) refused: {e}",
                hop.name, hop.address, hop.port
            ))
        })?;

        let (next_handle, _fp) = connect_ssh_over_stream(
            &hop.name,
            &hop.address,
            hop.port,
            &hop.username,
            &hop.auth,
            hop.expected_fingerprint.clone(),
            true,
            channel.into_stream(),
            timeout,
            keepalive_interval_secs,
            keepalive_count_max,
            idle_timeout_secs,
        )
        .await
        .map_err(|e| {
            CoreError::Ssh(format!(
                "ProxyJump hop '{}' ({}:{}) handshake/auth failed: {e}",
                hop.name, hop.address, hop.port
            ))
        })?;
        handles.push(next_handle);
    }

    Ok(handles)
}

/// Opens a `JumpStream` tunneled through `hops` to `(target_address, target_port)`.
pub async fn open_jump_stream(
    hops: &[JumpHop],
    target_address: &str,
    target_port: u16,
    timeout: Duration,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> CoreResult<JumpStream> {
    let handles = establish_jump_chain(
        hops,
        timeout,
        keepalive_interval_secs,
        keepalive_count_max,
        idle_timeout_secs,
    )
    .await?;

    let last = handles.last().expect("jump chain non-empty");
    let channel = tokio::time::timeout(
        timeout,
        last.channel_open_direct_tcpip(target_address, u32::from(target_port), "127.0.0.1", 0),
    )
    .await
    .map_err(|_| {
        CoreError::Ssh(format!(
            "ProxyJump direct-tcpip to {target_address}:{target_port} timed out"
        ))
    })?
    .map_err(|e| {
        CoreError::Ssh(format!(
            "ProxyJump direct-tcpip to {target_address}:{target_port} failed: {e}"
        ))
    })?;

    Ok(JumpStream::new(channel.into_stream(), handles))
}

/// Probes all candidate endpoints of `host` through the resolved `hops` jump chain,
/// verifying real reachability, measuring end-to-end RTT, and reading the target SSH banner.
pub async fn probe_endpoints_via_jumps(
    host: &Host,
    hops: &[JumpHop],
    timeout: Duration,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> CoreResult<EndpointSelection> {
    let handles = establish_jump_chain(
        hops,
        timeout.max(Duration::from_secs(3)),
        keepalive_interval_secs,
        keepalive_count_max,
        idle_timeout_secs,
    )
    .await?;
    let last = handles.last().expect("jump chain non-empty");
    let has_locked = host.endpoints.iter().any(|e| e.locked);

    let mut candidates = Vec::with_capacity(host.endpoints.len());
    for ep in &host.endpoints {
        let start = Instant::now();
        let open_res = tokio::time::timeout(
            timeout,
            last.channel_open_direct_tcpip(&ep.address, u32::from(ep.port), "127.0.0.1", 0),
        )
        .await;

        let res = match open_res {
            Err(_) => EndpointProbeResult {
                endpoint_id: ep.id,
                label: ep.label.clone(),
                address: ep.address.clone(),
                port: ep.port,
                priority: ep.priority,
                locked: ep.locked,
                reachable: false,
                rtt_ms: None,
                ssh_banner: None,
                error: Some(format!("ProxyJump probe timed out after {}ms", timeout.as_millis())),
            },
            Ok(Err(err)) => EndpointProbeResult {
                endpoint_id: ep.id,
                label: ep.label.clone(),
                address: ep.address.clone(),
                port: ep.port,
                priority: ep.priority,
                locked: ep.locked,
                reachable: false,
                rtt_ms: None,
                ssh_banner: None,
                error: Some(format!("ProxyJump channel refused: {err}")),
            },
            Ok(Ok(channel)) => {
                let rtt_ms = start.elapsed().as_millis().min(u32::MAX as u128) as u32;
                let mut stream = channel.into_stream();
                let mut banner_buf = [0u8; 256];
                let banner = match tokio::time::timeout(
                    Duration::from_millis(1500),
                    stream.read(&mut banner_buf),
                )
                .await
                {
                    Ok(Ok(n)) if n > 0 => {
                        let text = String::from_utf8_lossy(&banner_buf[..n]);
                        text.lines()
                            .map(str::trim)
                            .find(|line| line.starts_with("SSH-"))
                            .map(str::to_string)
                    }
                    _ => None,
                };
                EndpointProbeResult {
                    endpoint_id: ep.id,
                    label: ep.label.clone(),
                    address: ep.address.clone(),
                    port: ep.port,
                    priority: ep.priority,
                    locked: ep.locked,
                    reachable: true,
                    rtt_ms: Some(rtt_ms),
                    ssh_banner: banner,
                    error: None,
                }
            }
        };
        candidates.push(res);
    }

    candidates.sort_by_key(|c| {
        (
            !c.locked,
            !c.reachable,
            c.priority,
            c.rtt_ms.unwrap_or(u32::MAX),
        )
    });

    let selected = candidates
        .iter()
        .find(|c| c.locked && c.reachable)
        .or_else(|| {
            if has_locked {
                None
            } else {
                candidates.iter().find(|c| c.reachable)
            }
        })
        .cloned();

    Ok(EndpointSelection {
        host_id: host.id,
        host_name: host.name.clone(),
        selected,
        candidates,
    })
}

#[cfg(test)]
mod tests {
    use chrono::Utc;
    use portico_protocol::{AuthRef, HostProfile, ProbePolicy};
    use uuid::Uuid;

    use super::*;

    fn sample_host(name: &str, addr: &str, proxy_jump: Option<&str>) -> Host {
        let now = Utc::now();
        Host {
            id: Uuid::new_v4(),
            name: name.into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: HostProfile::default(),
            endpoints: vec![Endpoint::new("LAN", addr, 22, 0)],
            username: "ops".into(),
            auth: AuthRef::AgentOrDefault,
            fingerprint: None,
            proxy_jump: proxy_jump.map(str::to_string),
            probe_policy: ProbePolicy::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
            created_at: now,
            updated_at: now,
        }
    }

    #[test]
    fn parses_single_multi_ipv6_and_none_proxy_jump() {
        assert!(parse_proxy_jump_specs("").is_empty());
        assert!(parse_proxy_jump_specs("none").is_empty());
        assert!(parse_proxy_jump_specs("NONE").is_empty());

        let hops = parse_proxy_jump_specs("bastion, ops@10.0.0.2:2222, admin@[::1]:2200");
        assert_eq!(hops.len(), 3);
        assert_eq!(
            hops[0],
            ProxyJumpSpec {
                user: None,
                host: "bastion".into(),
                port: None
            }
        );
        assert_eq!(
            hops[1],
            ProxyJumpSpec {
                user: Some("ops".into()),
                host: "10.0.0.2".into(),
                port: Some(2222)
            }
        );
        assert_eq!(
            hops[2],
            ProxyJumpSpec {
                user: Some("admin".into()),
                host: "::1".into(),
                port: Some(2200)
            }
        );
    }

    #[tokio::test]
    async fn detects_proxy_jump_cycles() {
        let mut a = sample_host("host-a", "10.0.0.1", Some("host-b"));
        let mut b = sample_host("host-b", "10.0.0.2", Some("host-a"));
        // Give dummy auth so we hit cycle detection before auth failure
        a.auth = AuthRef::ExternalKeyFile {
            path: "/nonexistent".into(),
        };
        b.auth = AuthRef::ExternalKeyFile {
            path: "/nonexistent".into(),
        };
        let vault = VaultManager::new(std::env::temp_dir().join("portico-test-cycle-vault.json"));
        let err = resolve_jump_chain_from_hosts(&a, &[a.clone(), b], &vault, Duration::from_secs(1))
            .await
            .unwrap_err();
        assert!(
            err.to_string().contains("cycle"),
            "expected cycle error, got: {err}"
        );
    }
}
