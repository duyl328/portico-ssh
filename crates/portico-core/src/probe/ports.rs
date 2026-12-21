use std::collections::{BTreeMap, HashMap};
use std::time::Duration;

use portico_protocol::{Host, ListeningPort};

use crate::ssh::{ResolvedAuth, SshSessionPool, select_endpoint};
use crate::{CoreError, CoreResult};

pub fn build_listening_ports_script() -> String {
    let body = "\
PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin:$HOME/.orbstack/bin:$HOME/.docker/bin\"; \
echo '---PORTICO:PORTS---'; \
if command -v ss >/dev/null 2>&1; then \
  echo 'TOOL=ss'; ss -H -tlnp 2>/dev/null || ss -H -tln 2>/dev/null || true; \
elif [ \"$(uname -s)\" = \"Darwin\" ] && command -v lsof >/dev/null 2>&1; then \
  echo 'TOOL=lsof'; lsof -nP -iTCP -sTCP:LISTEN 2>/dev/null || true; \
elif command -v netstat >/dev/null 2>&1; then \
  echo 'TOOL=netstat'; netstat -tlnp 2>/dev/null || netstat -tln 2>/dev/null || true; \
fi; \
echo '---PORTICO:DOCKER_PORTS---'; \
if docker ps --format '{{.Names}}|{{.Ports}}' 2>/dev/null; then true; \
elif [ -S /var/run/docker.sock ] && DOCKER_HOST=unix:///var/run/docker.sock docker ps --format '{{.Names}}|{{.Ports}}' 2>/dev/null; then true; \
elif [ -S \"/run/user/$(id -u)/docker.sock\" ] && DOCKER_HOST=\"unix:///run/user/$(id -u)/docker.sock\" docker ps --format '{{.Names}}|{{.Ports}}' 2>/dev/null; then true; \
elif [ -S \"$HOME/.docker/desktop/docker.sock\" ] && DOCKER_HOST=\"unix://$HOME/.docker/desktop/docker.sock\" docker ps --format '{{.Names}}|{{.Ports}}' 2>/dev/null; then true; \
fi";
    let escaped = body.replace('\'', "'\\''");
    format!("sh -c '{escaped}'")
}

pub fn build_windows_listening_ports_script() -> String {
    let ps = "\
Write-Output '---PORTICO:PORTS---'; \
Write-Output 'TOOL=win_tcp'; \
$pm=@{}; Get-Process -ErrorAction SilentlyContinue | ForEach-Object { $pm[[string]$_.Id]=$_.ProcessName }; \
Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | ForEach-Object { \
  $pn=$pm[[string]$_.OwningProcess]; if(-not $pn){$pn=''}; \
  Write-Output ($_.LocalAddress+'|'+$_.LocalPort+'|'+$pn+'|'+$_.OwningProcess) \
}; \
Write-Output '---PORTICO:DOCKER_PORTS---'; \
if(Get-Command docker -ErrorAction SilentlyContinue){ \
  docker ps --format '{{.Names}}|{{.Ports}}' 2>$null \
}";
    crate::ai::remote_dev_win::encode_powershell(ps)
}

pub async fn probe_listening_ports_with_auth(
    host: &Host,
    pool: &SshSessionPool,
    resolved_auth: Result<ResolvedAuth, CoreError>,
    probe_timeout_ms: u64,
    connect_timeout_secs: u64,
) -> CoreResult<Vec<ListeningPort>> {
    let auth = resolved_auth?;
    let ep_timeout = Duration::from_millis(probe_timeout_ms.clamp(400, 10_000));
    let selection = select_endpoint(host, Some(ep_timeout)).await;
    let ep = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let is_windows = ep
        .ssh_banner
        .as_deref()
        .map(|b| b.to_ascii_lowercase().contains("windows"))
        .unwrap_or(false)
        || host
            .profile
            .os_hint
            .as_deref()
            .map(|o| o.to_ascii_lowercase().contains("windows"))
            .unwrap_or(false);
    let script = if is_windows {
        build_windows_listening_ports_script()
    } else {
        build_listening_ports_script()
    };
    let exec_timeout = Duration::from_secs(connect_timeout_secs.clamp(3, 60));
    let (out, _) = pool
        .exec_on_host(
            host,
            ep.endpoint_id,
            &ep.address,
            ep.port,
            &auth,
            &script,
            exec_timeout,
        )
        .await?;

    Ok(parse_listening_ports_output(&out.stdout))
}

#[derive(Debug, Default)]
struct PortAccum {
    port: u16,
    bind_addresses: Vec<String>,
    has_non_loopback: bool,
    process_name: Option<String>,
    pid: Option<u32>,
    container_name: Option<String>,
}

pub fn parse_listening_ports_output(stdout: &str) -> Vec<ListeningPort> {
    let mut section = "";
    let mut tool = "";
    let mut ports_map: BTreeMap<u16, PortAccum> = BTreeMap::new();
    let mut docker_port_to_container: HashMap<u16, (String, String)> = HashMap::new();

    for raw_line in stdout.lines() {
        let line = raw_line.trim();
        if line.is_empty() {
            continue;
        }
        if line == "---PORTICO:PORTS---" {
            section = "PORTS";
            continue;
        }
        if line == "---PORTICO:DOCKER_PORTS---" {
            section = "DOCKER_PORTS";
            continue;
        }

        match section {
            "PORTS" => {
                if let Some(t) = line.strip_prefix("TOOL=") {
                    tool = t.trim();
                    continue;
                }
                let parsed = match tool {
                    "ss" => parse_ss_line(line),
                    "lsof" => parse_lsof_line(line),
                    "netstat" => parse_netstat_line(line),
                    "win_tcp" => parse_win_tcp_line(line),
                    _ => None,
                };
                if let Some((bind_addr, port, proc_name, pid)) = parsed {
                    insert_port(&mut ports_map, port, bind_addr, proc_name, pid);
                }
            }
            "DOCKER_PORTS" => {
                if let Some((name, ports_str)) = line.split_once('|') {
                    let cname = name.trim().to_string();
                    if cname.is_empty() {
                        continue;
                    }
                    for segment in ports_str.split(',') {
                        if let Some((host_ip, host_port)) = parse_docker_published_port(segment.trim()) {
                            docker_port_to_container
                                .entry(host_port)
                                .or_insert_with(|| (cname.clone(), host_ip));
                        }
                    }
                }
            }
            _ => {}
        }
    }

    // Merge Docker container metadata into discovered host ports (and add any Docker ports
    // not visible to non-root `ss`/`lsof`, e.g. OrbStack / Docker Desktop VM proxies).
    for (host_port, (cname, host_ip)) in docker_port_to_container {
        let entry = ports_map.entry(host_port).or_insert_with(|| PortAccum {
            port: host_port,
            ..Default::default()
        });
        if entry.container_name.is_none() {
            entry.container_name = Some(cname);
        }
        if entry.bind_addresses.is_empty() {
            let norm = normalize_bind_addr(&host_ip);
            if !is_loopback_bind(&norm) {
                entry.has_non_loopback = true;
            }
            entry.bind_addresses.push(norm);
        }
    }

    let mut result: Vec<ListeningPort> = ports_map
        .into_values()
        .map(|acc| {
            let bind_address = choose_display_bind(&acc.bind_addresses, acc.has_non_loopback);
            let local_only = !acc.has_non_loopback;
            let service_hint = infer_service_hint(
                acc.port,
                acc.process_name.as_deref(),
                acc.container_name.as_deref(),
            );
            ListeningPort {
                port: acc.port,
                bind_address,
                local_only,
                process_name: acc.process_name,
                pid: acc.pid,
                container_name: acc.container_name,
                service_hint,
            }
        })
        .collect();

    // Sort: user/app services first, system plumbing (SSH 22 / DNS 53 / CUPS 631 / mDNS 5353) last,
    // then ascending port number.
    result.sort_by_key(|p| {
        let is_system = is_system_daemon_port(p.port, p.process_name.as_deref());
        (is_system, p.port)
    });
    result
}

fn insert_port(
    map: &mut BTreeMap<u16, PortAccum>,
    port: u16,
    raw_bind: String,
    proc_name: Option<String>,
    pid: Option<u32>,
) {
    if port == 0 {
        return;
    }
    let bind = normalize_bind_addr(&raw_bind);
    let entry = map.entry(port).or_insert_with(|| PortAccum {
        port,
        ..Default::default()
    });
    if !is_loopback_bind(&bind) {
        entry.has_non_loopback = true;
    }
    if !entry.bind_addresses.contains(&bind) {
        entry.bind_addresses.push(bind);
    }
    if entry.process_name.is_none() && proc_name.is_some() {
        entry.process_name = proc_name;
    }
    if entry.pid.is_none() && pid.is_some() {
        entry.pid = pid;
    }
}

/// Parses a single `ss -H -tlnp` line:
/// `LISTEN 0 4096 127.0.0.1:8188 0.0.0.0:* users:(("python3",pid=4123,fd=12))`
fn parse_ss_line(line: &str) -> Option<(String, u16, Option<String>, Option<u32>)> {
    let cols: Vec<&str> = line.split_whitespace().collect();
    if cols.len() < 4 {
        return None;
    }
    let local_idx = if cols[0] == "LISTEN" { 3 } else { return None };
    let (bind, port) = split_host_port(cols.get(local_idx)?)?;
    let mut proc_name = None;
    let mut pid = None;
    if let Some(users_idx) = line.find("users:((") {
        let rest = &line[users_idx + 8..];
        if let Some(q1) = rest.find('"') {
            let after_q1 = &rest[q1 + 1..];
            if let Some(q2) = after_q1.find('"') {
                let name = after_q1[..q2].trim();
                if !name.is_empty() {
                    proc_name = Some(name.to_string());
                }
            }
        }
        if let Some(pid_pos) = rest.find("pid=") {
            let digits: String = rest[pid_pos + 4..]
                .chars()
                .take_while(|c| c.is_ascii_digit())
                .collect();
            pid = digits.parse::<u32>().ok();
        }
    }
    Some((bind, port, proc_name, pid))
}

/// Parses a single macOS `lsof -nP -iTCP -sTCP:LISTEN` line:
/// `ollama 1234 jimmy 3u IPv4 0xabc 0t0 TCP 127.0.0.1:11434 (LISTEN)`
fn parse_lsof_line(line: &str) -> Option<(String, u16, Option<String>, Option<u32>)> {
    if line.starts_with("COMMAND") || !line.contains("(LISTEN)") {
        return None;
    }
    let cols: Vec<&str> = line.split_whitespace().collect();
    if cols.len() < 9 {
        return None;
    }
    let proc_name = Some(cols[0].replace("\\x20", " "));
    let pid = cols[1].parse::<u32>().ok();
    // Token right before `(LISTEN)` is `HOST:PORT`
    let addr_token = cols.get(cols.len().checked_sub(2)?)?;
    let (bind, port) = split_host_port(addr_token)?;
    Some((bind, port, proc_name, pid))
}

/// Parses `netstat -tlnp` / BusyBox `netstat -tln`:
/// `tcp 0 0 0.0.0.0:80 0.0.0.0:* LISTEN 1234/uhttpd`
fn parse_netstat_line(line: &str) -> Option<(String, u16, Option<String>, Option<u32>)> {
    if !line.starts_with("tcp") {
        return None;
    }
    let cols: Vec<&str> = line.split_whitespace().collect();
    if cols.len() < 6 || cols[5] != "LISTEN" {
        return None;
    }
    let (bind, port) = split_host_port(cols[3])?;
    let mut proc_name = None;
    let mut pid = None;
    if let Some(prog) = cols.get(6) {
        if *prog != "-" {
            if let Some((pid_str, name)) = prog.split_once('/') {
                pid = pid_str.parse::<u32>().ok();
                let cleaned = name.trim().trim_end_matches(':');
                if !cleaned.is_empty() {
                    proc_name = Some(cleaned.to_string());
                }
            }
        }
    }
    Some((bind, port, proc_name, pid))
}

/// Parses a single Windows `Get-NetTCPConnection` line formatted as:
/// `LocalAddress|LocalPort|ProcessName|OwningProcess`
fn parse_win_tcp_line(line: &str) -> Option<(String, u16, Option<String>, Option<u32>)> {
    let mut parts = line.splitn(4, '|');
    let addr = parts.next()?.trim();
    let port = parts.next()?.trim().parse::<u16>().ok()?;
    let proc_raw = parts.next().unwrap_or("").trim();
    let pid = parts.next().and_then(|s| s.trim().parse::<u32>().ok());
    let proc_name = if proc_raw.is_empty() {
        None
    } else {
        Some(proc_raw.to_string())
    };
    Some((addr.to_string(), port, proc_name, pid))
}

/// Parses Docker `Ports` entry like `0.0.0.0:8822->8080/tcp` or `[::]:3000->3000/tcp`.
fn parse_docker_published_port(segment: &str) -> Option<(String, u16)> {
    let (host_part, _) = segment.split_once("->")?;
    split_host_port(host_part.trim())
}

fn split_host_port(raw: &str) -> Option<(String, u16)> {
    // Strip Linux VRF/interface suffix like `127.0.0.53%lo:53`
    let (addr_part, port_str) = raw.rsplit_once(':')?;
    let port = port_str.parse::<u16>().ok()?;
    let cleaned_addr = addr_part
        .trim_start_matches('[')
        .trim_end_matches(']')
        .split('%')
        .next()
        .unwrap_or(addr_part)
        .to_string();
    Some((cleaned_addr, port))
}

fn normalize_bind_addr(addr: &str) -> String {
    match addr.trim() {
        "" | "*" | "::" | "0.0.0.0" => "0.0.0.0".to_string(),
        "::1" | "localhost" => "127.0.0.1".to_string(),
        other => other.to_string(),
    }
}

fn is_loopback_bind(addr: &str) -> bool {
    addr == "127.0.0.1" || addr.starts_with("127.") || addr == "::1"
}

fn choose_display_bind(addrs: &[String], has_non_loopback: bool) -> String {
    if has_non_loopback {
        addrs
            .iter()
            .find(|a| !is_loopback_bind(a))
            .cloned()
            .unwrap_or_else(|| "0.0.0.0".into())
    } else {
        addrs
            .first()
            .cloned()
            .unwrap_or_else(|| "127.0.0.1".into())
    }
}

fn is_system_daemon_port(port: u16, proc_name: Option<&str>) -> bool {
    if matches!(port, 22 | 53 | 631 | 5353 | 5000 if proc_name == Some("ControlCe")) {
        return true;
    }
    if matches!(port, 22 | 53 | 135 | 139 | 445 | 631 | 5353) {
        return true;
    }
    if let Some(p) = proc_name {
        let lower = p.to_ascii_lowercase();
        if matches!(
            lower.as_str(),
            "sshd"
                | "systemd-resolve"
                | "cupsd"
                | "rpcbind"
                | "dnsmasq"
                | "rapportd"
                | "controlce"
                | "system"
                | "svchost"
                | "lsass"
                | "wininit"
                | "services"
                | "spoolsv"
        ) {
            return true;
        }
    }
    false
}

fn infer_service_hint(
    port: u16,
    proc_name: Option<&str>,
    container_name: Option<&str>,
) -> Option<String> {
    if let Some(c) = container_name {
        return Some(format!("Docker · {c}"));
    }
    if let Some(p) = proc_name {
        let lower = p.to_ascii_lowercase();
        if lower.contains("ollama") {
            return Some("Ollama LLM".into());
        }
        if lower.contains("jupyter") {
            return Some("Jupyter".into());
        }
        if lower.contains("tensorboard") {
            return Some("TensorBoard".into());
        }
        if lower.contains("sshd") {
            return Some("SSH".into());
        }
        if lower.contains("nginx") || lower.contains("caddy") || lower.contains("uhttpd") {
            return Some("Web / Reverse Proxy".into());
        }
        if lower.contains("postgres") {
            return Some("PostgreSQL".into());
        }
        if lower.contains("redis") {
            return Some("Redis".into());
        }
    }
    match port {
        22 => Some("SSH".into()),
        80 => Some("HTTP".into()),
        443 => Some("HTTPS".into()),
        3000 => Some("Web UI / Dev Server".into()),
        3306 => Some("MySQL".into()),
        5432 => Some("PostgreSQL".into()),
        6006 => Some("TensorBoard".into()),
        6379 => Some("Redis".into()),
        7860 => Some("Gradio / WebUI".into()),
        8000 => Some("API / vLLM".into()),
        8080 => Some("HTTP Service".into()),
        8188 => Some("ComfyUI".into()),
        8888 => Some("Jupyter".into()),
        9090 => Some("Prometheus / Cockpit".into()),
        11434 => Some("Ollama".into()),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_linux_ss_and_correlates_docker_containers() {
        let sample = "\
---PORTICO:PORTS---
TOOL=ss
LISTEN 0 4096 127.0.0.1:8188 0.0.0.0:* users:((\"python3\",pid=4123,fd=12))
LISTEN 0 4096 0.0.0.0:3000 0.0.0.0:* users:((\"docker-proxy\",pid=991,fd=4))
LISTEN 0 4096 [::]:3000 [::]:* users:((\"docker-proxy\",pid=998,fd=4))
LISTEN 0 128 0.0.0.0:22 0.0.0.0:* users:((\"sshd\",pid=512,fd=3))
LISTEN 0 511 127.0.0.53%lo:53 0.0.0.0:* users:((\"systemd-resolve\",pid=401,fd=14))
---PORTICO:DOCKER_PORTS---
open-webui|0.0.0.0:3000->8080/tcp, [::]:3000->8080/tcp
";
        let ports = parse_listening_ports_output(sample);
        assert_eq!(ports.len(), 4);
        // App ports appear before system ports (22, 53)
        assert_eq!(ports[0].port, 3000);
        assert_eq!(ports[0].container_name.as_deref(), Some("open-webui"));
        assert!(!ports[0].local_only);

        assert_eq!(ports[1].port, 8188);
        assert!(ports[1].local_only);
        assert_eq!(ports[1].process_name.as_deref(), Some("python3"));
        assert_eq!(ports[1].service_hint.as_deref(), Some("ComfyUI"));

        // System ports pushed to the end
        assert_eq!(ports[2].port, 22);
        assert_eq!(ports[3].port, 53);
    }

    #[test]
    fn parses_macos_lsof_and_openwrt_netstat() {
        let mac_sample = "\
---PORTICO:PORTS---
TOOL=lsof
COMMAND   PID  USER   FD   TYPE DEVICE SIZE/OFF NODE NAME
ollama   1234  dev    3u  IPv4  0x123      0t0  TCP 127.0.0.1:11434 (LISTEN)
node     2345  dev   19u  IPv6  0x456      0t0  TCP *:5173 (LISTEN)
---PORTICO:DOCKER_PORTS---
termix|0.0.0.0:8822->8080/tcp
";
        let mac_ports = parse_listening_ports_output(mac_sample);
        assert_eq!(mac_ports.len(), 3);
        assert_eq!(mac_ports[0].port, 5173);
        assert!(!mac_ports[0].local_only);
        assert_eq!(mac_ports[1].port, 8822);
        assert_eq!(mac_ports[1].container_name.as_deref(), Some("termix"));
        assert_eq!(mac_ports[2].port, 11434);
        assert!(mac_ports[2].local_only);
        assert_eq!(mac_ports[2].service_hint.as_deref(), Some("Ollama LLM"));

        let openwrt_sample = "\
---PORTICO:PORTS---
TOOL=netstat
tcp        0      0 0.0.0.0:80              0.0.0.0:*               LISTEN      812/uhttpd
tcp        0      0 127.0.0.1:9090          0.0.0.0:*               LISTEN      -
";
        let wrt_ports = parse_listening_ports_output(openwrt_sample);
        assert_eq!(wrt_ports.len(), 2);
        assert_eq!(wrt_ports[0].port, 80);
        assert_eq!(wrt_ports[0].process_name.as_deref(), Some("uhttpd"));
        assert_eq!(wrt_ports[1].port, 9090);
        assert!(wrt_ports[1].local_only);
    }

    #[test]
    fn parses_windows_listening_ports_and_docker_correlation() {
        let win_sample = "\
---PORTICO:PORTS---
TOOL=win_tcp
0.0.0.0|135|svchost|912
0.0.0.0|445|System|4
0.0.0.0|22|sshd|4210
127.0.0.1|3000|com.docker.backend|8820
192.168.1.100|3000|com.docker.backend|8820
127.0.0.1|11434|ollama|7712
---PORTICO:DOCKER_PORTS---
aihot-web-1|127.0.0.1:3000->3000/tcp, 192.168.1.100:3000->3000/tcp
";
        let ports = parse_listening_ports_output(win_sample);
        assert_eq!(ports.len(), 5);
        // App ports (3000, 11434) sorted before Windows system daemons (22, 135, 445)
        assert_eq!(ports[0].port, 3000);
        assert_eq!(ports[0].container_name.as_deref(), Some("aihot-web-1"));
        assert!(!ports[0].local_only);
        assert_eq!(ports[0].bind_address, "192.168.1.100");

        assert_eq!(ports[1].port, 11434);
        assert!(ports[1].local_only);
        assert_eq!(ports[1].process_name.as_deref(), Some("ollama"));
        assert_eq!(ports[1].service_hint.as_deref(), Some("Ollama LLM"));

        assert_eq!(ports[2].port, 22);
        assert_eq!(ports[3].port, 135);
        assert_eq!(ports[4].port, 445);

        let script = build_windows_listening_ports_script();
        assert!(script.starts_with("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand "));
        assert!(script.is_ascii());
    }
}
