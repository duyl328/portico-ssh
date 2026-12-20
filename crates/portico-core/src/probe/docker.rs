use std::collections::HashSet;
use std::time::Duration;

use portico_protocol::{
    ContainerInspectInfo, ContainerMount, ContainerNetworkEndpoint, ContainerPortBinding, Host,
};
use serde::{Deserialize, Serialize};

use crate::ssh::{ResolvedAuth, SshSessionPool, select_endpoint};
use crate::{CoreError, CoreResult};

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum DockerAction {
    Start,
    Stop,
    Restart,
}

impl DockerAction {
    pub fn as_cli_verb(self) -> &'static str {
        match self {
            DockerAction::Start => "start",
            DockerAction::Stop => "stop",
            DockerAction::Restart => "restart",
        }
    }
}

pub fn validate_container_id(id: &str) -> CoreResult<&str> {
    let trimmed = id.trim();
    if trimmed.is_empty()
        || trimmed.len() > 128
        || !trimmed
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '_' | '-' | '.'))
    {
        return Err(CoreError::InvalidInput(format!(
            "invalid container identifier: {id}"
        )));
    }
    Ok(trimmed)
}

const DOCKER_PATH_AND_RUNNER: &str = "\
PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin:$HOME/.orbstack/bin:$HOME/.docker/bin\"; \
run_docker() { \
  if docker \"$@\" 2>/dev/null; then return 0; fi; \
  if [ -S /var/run/docker.sock ] && DOCKER_HOST=unix:///var/run/docker.sock docker \"$@\" 2>/dev/null; then return 0; fi; \
  if [ -S \"/run/user/$(id -u)/docker.sock\" ] && DOCKER_HOST=\"unix:///run/user/$(id -u)/docker.sock\" docker \"$@\" 2>/dev/null; then return 0; fi; \
  if [ -S \"$HOME/.docker/desktop/docker.sock\" ] && DOCKER_HOST=\"unix://$HOME/.docker/desktop/docker.sock\" docker \"$@\" 2>/dev/null; then return 0; fi; \
  return 1; \
}";

pub fn build_docker_inspect_script(container_id: &str) -> CoreResult<String> {
    let cid = validate_container_id(container_id)?;
    let body = format!(
        "{DOCKER_PATH_AND_RUNNER}; \
echo '---PORTICO:SIZE---'; \
run_docker ps -a -s --filter \"id={cid}\" --format '{{{{.Size}}}}' || true; \
echo '---PORTICO:META---'; \
run_docker inspect --format 'FULL_ID={{{{.Id}}}}
IMAGE={{{{.Config.Image}}}}
WORKDIR={{{{.Config.WorkingDir}}}}
CMD={{{{join .Config.Entrypoint \" \"}}}} {{{{join .Config.Cmd \" \"}}}}
COMPOSE_PROJECT={{{{index .Config.Labels \"com.docker.compose.project\"}}}}
COMPOSE_DIR={{{{index .Config.Labels \"com.docker.compose.project.working_dir\"}}}}
RESTART={{{{.HostConfig.RestartPolicy.Name}}}}
STARTED={{{{.State.StartedAt}}}}
NETS={{{{range $k, $v := .NetworkSettings.Networks}}}}{{{{$k}}}},{{{{end}}}}' '{cid}' || true; \
echo '---PORTICO:NET_ENDPOINTS---'; \
run_docker inspect --format '{{{{range $k, $v := .NetworkSettings.Networks}}}}{{{{$k}}}}|{{{{$v.IPAddress}}}}|{{{{$v.Gateway}}}}
{{{{end}}}}' '{cid}' || true; \
echo '---PORTICO:MOUNTS---'; \
run_docker inspect --format '{{{{range .Mounts}}}}{{{{.Type}}}}|{{{{.Source}}}}|{{{{.Destination}}}}|{{{{.RW}}}}
{{{{end}}}}' '{cid}' || true; \
echo '---PORTICO:PORTS---'; \
run_docker inspect --format '{{{{range $p, $conf := .NetworkSettings.Ports}}}}{{{{if $conf}}}}{{{{range $conf}}}}{{{{.HostIp}}}}|{{{{.HostPort}}}}|{{{{$p}}}}
{{{{end}}}}{{{{end}}}}{{{{end}}}}' '{cid}' || true; \
echo '---PORTICO:GPU_PIDS---'; \
if command -v nvidia-smi >/dev/null 2>&1; then \
  run_docker top '{cid}' -eo pid 2>/dev/null | tail -n +2 | tr -d ' ' | sed 's/^/CPID=/' || true; \
  nvidia-smi --query-compute-apps=pid,used_memory --format=csv,noheader,nounits 2>/dev/null | sed 's/^/GPUMEM=/' || true; \
fi"
    );
    let escaped = body.replace('\'', "'\\''");
    Ok(format!("sh -c '{escaped}'"))
}

pub fn build_docker_action_script(container_id: &str, action: DockerAction) -> CoreResult<String> {
    let cid = validate_container_id(container_id)?;
    let verb = action.as_cli_verb();
    let body = format!(
        "{DOCKER_PATH_AND_RUNNER}; \
if run_docker {verb} '{cid}'; then echo 'PORTICO_DOCKER_OK'; else docker {verb} '{cid}' 2>&1; fi"
    );
    let escaped = body.replace('\'', "'\\''");
    Ok(format!("sh -c '{escaped}'"))
}

pub fn parse_container_inspect(container_id: &str, raw: &str) -> ContainerInspectInfo {
    let mut info = ContainerInspectInfo {
        container_id: container_id.to_string(),
        ..Default::default()
    };

    let mut current: Option<&str> = None;
    let mut cpids: HashSet<u32> = HashSet::new();
    let mut gpu_entries: Vec<(u32, u64)> = Vec::new();
    let mut seen_ports: HashSet<(String, u16, String)> = HashSet::new();

    for line in raw.lines() {
        let trimmed = line.trim();
        if let Some(rest) = trimmed.strip_prefix("---PORTICO:") {
            if let Some(name) = rest.strip_suffix("---") {
                current = Some(name);
                continue;
            }
        }
        if trimmed.is_empty() {
            continue;
        }
        match current {
            Some("SIZE") => {
                if info.size_display.is_none() {
                    info.size_display = Some(trimmed.to_string());
                }
            }
            Some("META") => {
                if let Some(v) = trimmed.strip_prefix("FULL_ID=") {
                    let v = v.trim();
                    if !v.is_empty() {
                        info.full_id = Some(v.to_string());
                    }
                } else if let Some(v) = trimmed.strip_prefix("IMAGE=") {
                    let v = v.trim();
                    if !v.is_empty() {
                        info.image = Some(v.to_string());
                    }
                } else if let Some(v) = trimmed.strip_prefix("WORKDIR=") {
                    let v = v.trim();
                    if !v.is_empty() {
                        info.working_dir = Some(v.to_string());
                    }
                } else if let Some(v) = trimmed.strip_prefix("CMD=") {
                    let cleaned = v.split_whitespace().collect::<Vec<_>>().join(" ");
                    if !cleaned.is_empty() && cleaned != "<no value>" {
                        info.command = Some(cleaned);
                    }
                } else if let Some(v) = trimmed.strip_prefix("COMPOSE_PROJECT=") {
                    let v = v.trim();
                    if !v.is_empty() && v != "<no value>" {
                        info.compose_project = Some(v.to_string());
                    }
                } else if let Some(v) = trimmed.strip_prefix("COMPOSE_DIR=") {
                    let v = v.trim();
                    if !v.is_empty() && v != "<no value>" {
                        info.compose_dir = Some(v.to_string());
                    }
                } else if let Some(v) = trimmed.strip_prefix("RESTART=") {
                    let v = v.trim();
                    if !v.is_empty() && v != "no" {
                        info.restart_policy = Some(v.to_string());
                    }
                } else if let Some(v) = trimmed.strip_prefix("STARTED=") {
                    let v = v.trim();
                    if !v.is_empty() && !v.starts_with("0001-01-01") {
                        info.started_at = Some(v.to_string());
                    }
                } else if let Some(v) = trimmed.strip_prefix("NETS=") {
                    info.networks = v
                        .split(',')
                        .map(str::trim)
                        .filter(|s| !s.is_empty())
                        .map(String::from)
                        .collect();
                }
            }
            Some("NET_ENDPOINTS") => {
                let cols: Vec<&str> = trimmed.split('|').collect();
                if cols.len() >= 2 {
                    let net = cols[0].trim();
                    let ip = cols[1].trim();
                    let gw = cols.get(2).map(|s| s.trim()).filter(|s| !s.is_empty());
                    if !net.is_empty() && !ip.is_empty() {
                        info.network_endpoints.push(ContainerNetworkEndpoint {
                            network: net.to_string(),
                            ip_address: ip.to_string(),
                            gateway: gw.map(String::from),
                        });
                    }
                }
            }
            Some("MOUNTS") => {
                let cols: Vec<&str> = trimmed.split('|').collect();
                if cols.len() >= 4 {
                    info.mounts.push(ContainerMount {
                        mount_type: cols[0].trim().to_string(),
                        source: cols[1].trim().to_string(),
                        destination: cols[2].trim().to_string(),
                        read_write: cols[3].trim().eq_ignore_ascii_case("true"),
                    });
                }
            }
            Some("PORTS") => {
                let cols: Vec<&str> = trimmed.split('|').collect();
                if cols.len() >= 3 {
                    let host_ip = cols[0].trim().to_string();
                    if let Ok(host_port) = cols[1].trim().parse::<u16>() {
                        let cport = cols[2].trim().to_string();
                        if seen_ports.insert((host_ip.clone(), host_port, cport.clone())) {
                            info.port_bindings.push(ContainerPortBinding {
                                host_ip,
                                host_port,
                                container_port: cport,
                            });
                        }
                    }
                }
            }
            Some("GPU_PIDS") => {
                if let Some(pid_str) = trimmed.strip_prefix("CPID=") {
                    if let Ok(pid) = pid_str.trim().parse::<u32>() {
                        cpids.insert(pid);
                    }
                } else if let Some(gpu_line) = trimmed.strip_prefix("GPUMEM=") {
                    let mut parts = gpu_line.split(',');
                    if let (Some(pid_s), Some(mb_s)) = (parts.next(), parts.next()) {
                        if let (Ok(pid), Ok(mb)) =
                            (pid_s.trim().parse::<u32>(), mb_s.trim().parse::<u64>())
                        {
                            gpu_entries.push((pid, mb));
                        }
                    }
                }
            }
            _ => {}
        }
    }

    if !cpids.is_empty() && !gpu_entries.is_empty() {
        let total_mb: u64 = gpu_entries
            .into_iter()
            .filter(|(pid, _)| cpids.contains(pid))
            .map(|(_, mb)| mb)
            .sum();
        if total_mb > 0 {
            info.gpu_memory_mb = Some(total_mb);
        }
    }

    info
}

pub async fn inspect_container_with_auth(
    host: &Host,
    container_id: &str,
    pool: &SshSessionPool,
    resolved_auth: Result<ResolvedAuth, CoreError>,
) -> CoreResult<ContainerInspectInfo> {
    let cid = validate_container_id(container_id)?;
    let auth = resolved_auth?;
    let selection = select_endpoint(host, Some(Duration::from_millis(1800))).await;
    let ep = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let script = build_docker_inspect_script(cid)?;
    let (out, _fp) = pool
        .exec_on_host(
            host,
            ep.endpoint_id,
            &ep.address,
            ep.port,
            &auth,
            &script,
            Duration::from_secs(10),
        )
        .await?;
    Ok(parse_container_inspect(cid, &out.stdout))
}

pub async fn run_docker_action_with_auth(
    host: &Host,
    container_id: &str,
    action: DockerAction,
    pool: &SshSessionPool,
    resolved_auth: Result<ResolvedAuth, CoreError>,
) -> CoreResult<String> {
    let cid = validate_container_id(container_id)?;
    let auth = resolved_auth?;
    let selection = select_endpoint(host, Some(Duration::from_millis(1800))).await;
    let ep = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let script = build_docker_action_script(cid, action)?;
    let (out, _fp) = pool
        .exec_on_host(
            host,
            ep.endpoint_id,
            &ep.address,
            ep.port,
            &auth,
            &script,
            Duration::from_secs(20),
        )
        .await?;

    if out.stdout.contains("PORTICO_DOCKER_OK") {
        Ok(action.as_cli_verb().to_string())
    } else {
        let msg = [out.stderr.trim(), out.stdout.trim()]
            .into_iter()
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join(" ");
        Err(CoreError::Ssh(if msg.is_empty() {
            format!(
                "docker {} failed (exit {})",
                action.as_cli_verb(),
                out.exit_code
                    .map(|c| c.to_string())
                    .unwrap_or_else(|| "-".into())
            )
        } else {
            msg
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validates_container_ids_strictly() {
        assert!(validate_container_id("abc123def456").is_ok());
        assert!(validate_container_id("immich-personal_server.1").is_ok());
        assert!(validate_container_id("bad; rm -rf /").is_err());
        assert!(validate_container_id("").is_err());
    }

    #[test]
    fn parses_container_inspect_mounts_ports_size_and_gpu_vram() {
        let sample = "\
---PORTICO:SIZE---
18.4MB (virtual 612MB)
---PORTICO:META---
FULL_ID=abc123def4567890
IMAGE=ghcr.io/example/app:latest
WORKDIR=/app
CMD=/bin/sh -c npm start
COMPOSE_PROJECT=media-stack
COMPOSE_DIR=/opt/stacks/media
RESTART=unless-stopped
STARTED=2026-12-10T08:15:00Z
NETS=bridge,app_net,
---PORTICO:NET_ENDPOINTS---
bridge|172.17.0.3|172.17.0.1
app_net|172.20.0.5|172.20.0.1
---PORTICO:MOUNTS---
bind|/data/photos|/usr/src/app/upload|true
volume|pg_data|/var/lib/postgresql/data|true
---PORTICO:PORTS---
0.0.0.0|3000|3000/tcp
::|3000|3000/tcp
127.0.0.1|5432|5432/tcp
---PORTICO:GPU_PIDS---
CPID=1042
CPID=1088
GPUMEM=1042, 4096
GPUMEM=9999, 8192
GPUMEM=1088, 2048
";
        let info = parse_container_inspect("abc123", sample);
        assert_eq!(info.full_id.as_deref(), Some("abc123def4567890"));
        assert_eq!(info.working_dir.as_deref(), Some("/app"));
        assert_eq!(info.compose_project.as_deref(), Some("media-stack"));
        assert_eq!(info.compose_dir.as_deref(), Some("/opt/stacks/media"));
        assert_eq!(info.network_endpoints.len(), 2);
        assert_eq!(info.network_endpoints[1].ip_address, "172.20.0.5");
        assert_eq!(info.size_display.as_deref(), Some("18.4MB (virtual 612MB)"));
        assert_eq!(info.restart_policy.as_deref(), Some("unless-stopped"));
        assert_eq!(info.networks, vec!["bridge", "app_net"]);
        assert_eq!(info.mounts.len(), 2);
        assert_eq!(info.mounts[0].source, "/data/photos");
        assert!(info.mounts[0].read_write);
        assert_eq!(info.port_bindings.len(), 3);
        assert_eq!(info.port_bindings[0].host_port, 3000);
        // Only PIDs 1042 (4096 MB) + 1088 (2048 MB) belong to this container.
        assert_eq!(info.gpu_memory_mb, Some(6144));
    }
}
