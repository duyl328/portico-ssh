use std::time::{Duration, Instant};

use portico_protocol::{Endpoint, EndpointProbeResult, EndpointSelection, Host};
use tokio::io::AsyncReadExt;
use tokio::net::TcpStream;

const DEFAULT_PROBE_TIMEOUT: Duration = Duration::from_millis(1200);
/// Once a lower-priority endpoint connects, wait at most this long for any higher-priority
/// endpoint (e.g., offline LAN IP) before returning immediately (Happy Eyeballs style).
const HAPPY_EYEBALLS_GRACE: Duration = Duration::from_millis(180);

/// Concurrently probes all endpoints of a host and selects the best reachable route.
/// Uses Happy Eyeballs fast-path: if a route succeeds and higher-priority routes do not
/// respond within `HAPPY_EYEBALLS_GRACE` (180ms), connects immediately instead of stalling
/// for the full timeout on an unreachable LAN IP.
pub async fn select_endpoint(host: &Host, timeout: Option<Duration>) -> EndpointSelection {
    let timeout = timeout.unwrap_or(DEFAULT_PROBE_TIMEOUT);
    let total = host.endpoints.len();
    let has_locked = host.endpoints.iter().any(|e| e.locked);
    let best_priority = host.endpoints.iter().map(|e| e.priority).min().unwrap_or(0);

    let (tx, mut rx) = tokio::sync::mpsc::unbounded_channel();
    let mut handles = Vec::with_capacity(total);

    for ep in &host.endpoints {
        let ep_cloned = ep.clone();
        let tx_cloned = tx.clone();
        handles.push(tokio::spawn(async move {
            let res = probe_endpoint(&ep_cloned, timeout).await;
            let _ = tx_cloned.send(res);
        }));
    }
    drop(tx);

    let mut candidates = Vec::with_capacity(total);
    let mut grace_deadline: Option<tokio::time::Instant> = None;

    while candidates.len() < total {
        let next_item = if let Some(deadline) = grace_deadline {
            match tokio::time::timeout_at(deadline, rx.recv()).await {
                Ok(Some(item)) => Some(item),
                Ok(None) | Err(_) => None,
            }
        } else {
            rx.recv().await
        };

        let Some(res) = next_item else {
            break;
        };

        let is_locked_hit = res.locked && res.reachable;
        let is_best_hit = !has_locked && res.reachable && res.priority == best_priority;
        let is_any_hit = !has_locked && res.reachable;
        candidates.push(res);

        if is_locked_hit || is_best_hit {
            break;
        }
        if is_any_hit && grace_deadline.is_none() {
            grace_deadline = Some(tokio::time::Instant::now() + HAPPY_EYEBALLS_GRACE);
        }
    }

    for h in handles {
        h.abort();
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

    EndpointSelection {
        host_id: host.id,
        host_name: host.name.clone(),
        selected,
        candidates,
    }
}

/// Performs a lightweight TCP connect + SSH banner read to confirm the endpoint
/// is actually speaking SSH and measure round-trip latency.
pub async fn probe_endpoint(ep: &Endpoint, timeout: Duration) -> EndpointProbeResult {
    let addr = format_host_port(&ep.address, ep.port);
    let start = Instant::now();

    let connect_res = tokio::time::timeout(timeout, TcpStream::connect(&addr)).await;
    match connect_res {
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
            error: Some(format!("timeout after {}ms", timeout.as_millis())),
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
            error: Some(diagnose_io_error(&err, &ep.address)),
        },
        Ok(Ok(mut stream)) => {
            let rtt_ms = start.elapsed().as_millis().min(u32::MAX as u128) as u32;
            let mut banner_buf = [0u8; 256];
            // Windows OpenSSH sshd.exe can take >800ms on first spawn to emit its banner.
            let banner_timeout = Duration::from_millis(1500);
            let banner = match tokio::time::timeout(banner_timeout, stream.read(&mut banner_buf)).await {
                Ok(Ok(n)) if n > 0 => {
                    let text = String::from_utf8_lossy(&banner_buf[..n]);
                    let ssh_line = text
                        .lines()
                        .map(str::trim)
                        .find(|line| line.starts_with("SSH-"))
                        .map(str::to_string);
                    if let Some(found) = ssh_line {
                        Some(found)
                    } else {
                        let first_line = text.lines().next().unwrap_or("").trim().to_string();
                        return EndpointProbeResult {
                            endpoint_id: ep.id,
                            label: ep.label.clone(),
                            address: ep.address.clone(),
                            port: ep.port,
                            priority: ep.priority,
                            locked: ep.locked,
                            reachable: false,
                            rtt_ms: Some(rtt_ms),
                            ssh_banner: Some(first_line),
                            error: Some("port open but did not return an SSH banner".into()),
                        };
                    }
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
    }
}

pub fn format_host_port(address: &str, port: u16) -> String {
    if address.contains(':') && !address.starts_with('[') {
        format!("[{address}]:{port}")
    } else {
        format!("{address}:{port}")
    }
}

fn diagnose_io_error(err: &std::io::Error, address: &str) -> String {
    use std::io::ErrorKind;
    match err.kind() {
        ErrorKind::ConnectionRefused => "connection refused (SSH port closed or sshd stopped)".into(),
        ErrorKind::TimedOut => "connection timed out (host unreachable or firewall drop)".into(),
        ErrorKind::HostUnreachable | ErrorKind::NetworkUnreachable => {
            if cfg!(target_os = "macos") && is_private_lan_address(address) {
                "local network blocked or host unreachable (check macOS System Settings → Privacy & Security → Local Network → Portico)".into()
            } else {
                "network or host unreachable (check LAN/VPN route)".into()
            }
        }
        _ => err.to_string(),
    }
}

fn is_private_lan_address(address: &str) -> bool {
    if address.ends_with(".local") {
        return true;
    }
    if let Ok(std::net::IpAddr::V4(v4)) = address.parse::<std::net::IpAddr>() {
        let [a, b, _, _] = v4.octets();
        return a == 10 || (a == 192 && b == 168) || (a == 172 && (16..=31).contains(&b));
    }
    false
}
