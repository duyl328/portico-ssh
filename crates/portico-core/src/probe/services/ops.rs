use std::collections::BTreeSet;
use std::time::Duration;

use portico_protocol::{Host, ServiceAction, ServiceActionResult, ServiceInspectInfo};

use crate::ai::remote_dev_win::encode_powershell;
use crate::ssh::terminal::shell_quote;
use crate::ssh::{ResolvedAuth, SshSessionPool};
use crate::{CoreError, CoreResult};

use super::{parse_systemd_duration_ms, split_sections};

/// Strictly validates a service identifier before interpolating into any remote command.
pub fn validate_service_name(name: &str) -> CoreResult<&str> {
    let trimmed = name.trim();
    if trimmed.is_empty() || trimmed.len() > 200 {
        return Err(CoreError::InvalidInput(format!(
            "invalid service name length: '{name}'"
        )));
    }
    if trimmed.contains("..")
        || !trimmed.chars().all(|c| {
            c.is_ascii_alphanumeric()
                || matches!(c, '.' | '_' | '-' | '@' | ':' | '/' | ' ' | '+')
        })
    {
        return Err(CoreError::InvalidInput(format!(
            "unsupported characters in service name: '{name}'"
        )));
    }
    Ok(trimmed)
}

pub fn build_posix_service_inspect_script(
    service: &str,
    manager: &str,
    scope: &str,
) -> CoreResult<String> {
    let svc = validate_service_name(service)?;
    let q_svc = shell_quote(svc);
    let body = match manager {
        "systemd" | "systemd_user" => {
            let user_flag = if manager == "systemd_user" || scope == "user" {
                "--user"
            } else {
                ""
            };
            format!(
                "PATH=\"$PATH:/usr/local/bin:/usr/sbin:/sbin\"; \
echo '---PORTICO:INSPECT_SHOW---'; \
systemctl {user_flag} show {q_svc} --property=LoadState,ActiveState,SubState,ActiveEnterTimestamp,ExecStart,WorkingDirectory,FragmentPath,MainPID,MemoryCurrent,TasksCurrent,ExecMainStatus,ExecMainCode,Result --no-pager 2>/dev/null || true; \
echo '---PORTICO:INSPECT_BLAME---'; \
if command -v systemd-analyze >/dev/null 2>&1; then systemd-analyze blame --no-pager 2>/dev/null | grep -F {q_svc} | head -n 1 || true; fi; \
echo '---PORTICO:INSPECT_UNIT---'; \
systemctl {user_flag} cat {q_svc} --no-pager 2>/dev/null | head -n 80 || true; \
echo '---PORTICO:INSPECT_ERRORS---'; \
journalctl {user_flag} -u {q_svc} -p warning..emerg -n 12 --no-pager --output=short-iso 2>/dev/null || true; \
echo '---PORTICO:INSPECT_PORTS---'; \
MPID=$(systemctl {user_flag} show {q_svc} -p MainPID --value 2>/dev/null || true); \
if [ -n \"$MPID\" ] && [ \"$MPID\" != '0' ] && command -v ss >/dev/null 2>&1; then \
  ss -H -tlnp 2>/dev/null | grep -E \"pid=$MPID[,)]\" || true; \
fi"
            )
        }
        "brew" => format!(
            "PATH=\"$PATH:/opt/homebrew/bin:/usr/local/bin\"; \
echo '---PORTICO:INSPECT_SHOW---'; \
brew services info {q_svc} 2>/dev/null || true; \
echo '---PORTICO:INSPECT_UNIT---'; \
PF=$(brew services list 2>/dev/null | awk -v s={q_svc} '$1==s{{print $4; exit}}'); \
case \"$PF\" in '~/'*) PF=\"$HOME/${{PF#~/}}\";; esac; \
if [ -n \"$PF\" ] && [ -r \"$PF\" ]; then printf 'FragmentPath=%s\\n' \"$PF\"; plutil -p \"$PF\" 2>/dev/null | head -n 60 || head -n 60 \"$PF\"; fi; \
echo '---PORTICO:INSPECT_PORTS---'; \
LPID=$(launchctl list 2>/dev/null | awk -v l=\"homebrew.mxcl.\"\"$({q_svc_echo})\" '$3==l && $1 ~ /^[0-9]+$/{{print $1; exit}}'); \
if [ -n \"$LPID\" ] && command -v lsof >/dev/null 2>&1; then lsof -nP -a -p \"$LPID\" -iTCP -sTCP:LISTEN 2>/dev/null || true; fi",
            q_svc_echo = format!("printf %s {q_svc}")
        ),
        "launchd" => format!(
            "PATH=\"$PATH:/opt/homebrew/bin:/usr/local/bin\"; \
echo '---PORTICO:INSPECT_SHOW---'; \
UID_CUR=$(id -u); \
launchctl print \"gui/$UID_CUR/\"\"$(printf %s {q_svc})\" 2>/dev/null | head -n 45 || launchctl list {q_svc} 2>/dev/null | head -n 45 || true; \
echo '---PORTICO:INSPECT_UNIT---'; \
for d in \"$HOME/Library/LaunchAgents\" \"/Library/LaunchAgents\" \"/Library/LaunchDaemons\"; do \
  f=\"$d/$(printf %s {q_svc}).plist\"; \
  if [ -r \"$f\" ]; then printf 'FragmentPath=%s\\n' \"$f\"; plutil -p \"$f\" 2>/dev/null | head -n 60 || true; break; fi; \
done; \
echo '---PORTICO:INSPECT_PORTS---'; \
LPID=$(launchctl list 2>/dev/null | awk -v l={q_svc} '$3==l && $1 ~ /^[0-9]+$/{{print $1; exit}}'); \
if [ -n \"$LPID\" ] && command -v lsof >/dev/null 2>&1; then lsof -nP -a -p \"$LPID\" -iTCP -sTCP:LISTEN 2>/dev/null || true; fi"
        ),
        "openwrt" | "sysv" | "openrc" => format!(
            "echo '---PORTICO:INSPECT_SHOW---'; \
if command -v ubus >/dev/null 2>&1; then ubus call service list \"{{\\\"name\\\":\\\"$(printf %s {q_svc})\\\"}}\" 2>/dev/null || true; fi; \
echo '---PORTICO:INSPECT_UNIT---'; \
if [ -r \"/etc/init.d/$(printf %s {q_svc})\" ]; then printf 'FragmentPath=/etc/init.d/%s\\n' {q_svc}; head -n 60 \"/etc/init.d/$(printf %s {q_svc})\" 2>/dev/null || true; fi; \
echo '---PORTICO:INSPECT_PORTS---'; \
if command -v netstat >/dev/null 2>&1; then netstat -tlnp 2>/dev/null | grep -iF {q_svc} || true; elif command -v ss >/dev/null 2>&1; then ss -H -tlnp 2>/dev/null | grep -iF {q_svc} || true; fi"
        ),
        _ => format!(
            "echo '---PORTICO:INSPECT_SHOW---'; printf 'Name=%s\\n' {q_svc}; \
echo '---PORTICO:INSPECT_PORTS---'; true"
        ),
    };
    let escaped = body.replace('\'', "'\\''");
    Ok(format!("sh -c '{escaped}'"))
}

pub fn build_windows_service_inspect_script(service: &str) -> CoreResult<String> {
    let svc = validate_service_name(service)?;
    let ps_svc = svc.replace('\'', "''");
    let ps = format!(
        "$n='{ps_svc}'; \
$s=Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | Where-Object {{ $_.Name -eq $n }} | Select-Object -First 1; \
Write-Output '---PORTICO:INSPECT_SHOW---'; \
if($s){{ \
  Write-Output ('ActiveState='+$s.State); \
  Write-Output ('SubState='+$s.StartMode); \
  Write-Output ('MainPID='+$s.ProcessId); \
  Write-Output ('ExecStart='+([string]$s.PathName -replace '[\\r\\n]+',' ')); \
  Write-Output ('ExitCode='+$s.ExitCode); \
  if($s.ProcessId -gt 0){{ \
    $p=Get-Process -Id $s.ProcessId -ErrorAction SilentlyContinue; \
    if($p){{ \
      Write-Output ('MemoryCurrent='+$p.WorkingSet64); \
      Write-Output ('TasksCurrent='+$p.Threads.Count); \
      if($p.StartTime){{ Write-Output ('ActiveEnterTimestamp='+$p.StartTime.ToString('s')) }} \
    }} \
  }} \
}}; \
Write-Output '---PORTICO:INSPECT_ERRORS---'; \
Get-EventLog -LogName System,Application -EntryType Error,Warning -Newest 200 -ErrorAction SilentlyContinue | Where-Object {{ $_.Source -like ('*'+$n+'*') -or $_.Message -like ('*'+$n+'*') }} | Select-Object -First 10 | ForEach-Object {{ Write-Output ($_.TimeGenerated.ToString('s')+' '+$_.EntryType+' '+($_.Message -replace '[\\r\\n]+',' ')) }}; \
Write-Output '---PORTICO:INSPECT_PORTS---'; \
if($s -and $s.ProcessId -gt 0){{ Get-NetTCPConnection -State Listen -OwningProcess $s.ProcessId -ErrorAction SilentlyContinue | ForEach-Object {{ Write-Output ('PORT='+$_.LocalPort) }} }}"
    );
    Ok(encode_powershell(&ps))
}

pub fn parse_service_inspect_output(
    name: &str,
    manager: &str,
    scope: &str,
    raw: &str,
) -> ServiceInspectInfo {
    let sections = split_sections(raw);
    let mut info = ServiceInspectInfo {
        name: name.to_string(),
        manager: manager.to_string(),
        scope: scope.to_string(),
        ..Default::default()
    };

    let mut exec_status: Option<String> = None;
    let mut exec_code: Option<String> = None;
    let mut result_str: Option<String> = None;

    if let Some(show) = sections.get("INSPECT_SHOW") {
        for line in show.lines() {
            let t = line.trim();
            if t.is_empty() {
                continue;
            }
            if let Some((k, v)) = t.split_once('=') {
                let val = v.trim();
                if val.is_empty() || val == "[not set]" {
                    continue;
                }
                match k.trim() {
                    "LoadState" => info.load_state = Some(val.to_string()),
                    "ActiveState" => info.active_state = Some(val.to_string()),
                    "SubState" => info.sub_state = Some(val.to_string()),
                    "ActiveEnterTimestamp" => info.active_enter_timestamp = Some(val.to_string()),
                    "ExecStart" => info.exec_start = Some(clean_systemd_exec_start(val)),
                    "WorkingDirectory" => info.working_dir = Some(val.to_string()),
                    "FragmentPath" => info.unit_file_path = Some(val.to_string()),
                    "MainPID" => info.main_pid = val.parse::<u32>().ok().filter(|p| *p > 0),
                    "MemoryCurrent" => {
                        info.memory_bytes = val.parse::<u64>().ok().filter(|b| *b < u64::MAX / 2);
                    }
                    "TasksCurrent" => {
                        info.tasks_current = val.parse::<u64>().ok().filter(|t| *t < u64::MAX / 2);
                    }
                    "ExecMainStatus" => exec_status = Some(val.to_string()),
                    "ExecMainCode" => exec_code = Some(val.to_string()),
                    "Result" => result_str = Some(val.to_string()),
                    "ExitCode" => info.exit_code = Some(format!("exit={val}")),
                    "pid" => info.main_pid = val.parse::<u32>().ok().filter(|p| *p > 0),
                    "state" if info.active_state.is_none() => info.active_state = Some(val.to_string()),
                    "program" if info.exec_start.is_none() => info.exec_start = Some(val.to_string()),
                    "working directory" if info.working_dir.is_none() => info.working_dir = Some(val.to_string()),
                    "path" if info.unit_file_path.is_none() => info.unit_file_path = Some(val.to_string()),
                    _ => {}
                }
            } else if let Some((k, v)) = t.split_once(':') {
                let val = v.trim();
                if val.is_empty() {
                    continue;
                }
                match k.trim().to_ascii_lowercase().as_str() {
                    "running" if info.active_state.is_none() => info.active_state = Some(val.to_string()),
                    "pid" if info.main_pid.is_none() => info.main_pid = val.parse::<u32>().ok().filter(|p| *p > 0),
                    "file" if info.unit_file_path.is_none() => info.unit_file_path = Some(val.to_string()),
                    "command" if info.exec_start.is_none() => info.exec_start = Some(val.to_string()),
                    _ => {}
                }
            }
        }
    }

    if info.exit_code.is_none() {
        let mut parts = Vec::new();
        if let Some(r) = result_str.filter(|r| r != "success") {
            parts.push(r);
        }
        if let Some(c) = exec_code.filter(|c| c != "0") {
            parts.push(format!("code={c}"));
        }
        if let Some(s) = exec_status.filter(|s| s != "0" || !parts.is_empty()) {
            parts.push(format!("status={s}"));
        }
        if !parts.is_empty() {
            info.exit_code = Some(parts.join(" · "));
        }
    }

    if let Some(blame) = sections.get("INSPECT_BLAME") {
        for line in blame.lines() {
            let trimmed = line.trim();
            if trimmed.is_empty() {
                continue;
            }
            if let Some((dur_part, _unit)) = trimmed.rsplit_once(char::is_whitespace) {
                if let Some(ms) = parse_systemd_duration_ms(dur_part.trim()) {
                    info.startup_duration_ms = Some(ms);
                    break;
                }
            }
        }
    }

    if let Some(unit_raw) = sections.get("INSPECT_UNIT") {
        let mut lines = Vec::new();
        for line in unit_raw.lines() {
            if let Some(fp) = line.trim().strip_prefix("FragmentPath=") {
                if info.unit_file_path.is_none() && !fp.trim().is_empty() {
                    info.unit_file_path = Some(fp.trim().to_string());
                }
                continue;
            }
            lines.push(line);
        }
        let content = lines.join("\n").trim().to_string();
        if !content.is_empty() {
            info.unit_file_content = Some(content);
        }
    }

    if let Some(err_raw) = sections.get("INSPECT_ERRORS") {
        info.recent_errors = err_raw
            .lines()
            .map(str::trim)
            .filter(|l| !l.is_empty() && !l.starts_with("-- No entries --"))
            .take(12)
            .map(|l| l.chars().take(240).collect())
            .collect();
    }

    if let Some(ports_raw) = sections.get("INSPECT_PORTS") {
        let mut ports: BTreeSet<u16> = BTreeSet::new();
        for line in ports_raw.lines() {
            let t = line.trim();
            if let Some(p) = t.strip_prefix("PORT=").and_then(|s| s.trim().parse::<u16>().ok()) {
                if p > 0 {
                    ports.insert(p);
                }
                continue;
            }
            // Extract `HOST:PORT` tokens from `ss`, `lsof`, or `netstat` lines
            for token in t.split_whitespace() {
                if token.contains("->") || token.starts_with("0.0.0.0:*") || token.starts_with("[::]:*") {
                    continue;
                }
                if let Some((addr, port_str)) = token.rsplit_once(':') {
                    if (addr.contains('.') || addr.contains('[') || addr == "*" || addr.contains(':'))
                        && !addr.starts_with("pid=")
                    {
                        if let Ok(port) = port_str.parse::<u16>() {
                            if port > 0 {
                                ports.insert(port);
                            }
                        }
                    }
                }
            }
        }
        info.listening_ports = ports.into_iter().collect();
    }

    info
}

fn clean_systemd_exec_start(raw: &str) -> String {
    // systemd `ExecStart={ path=/usr/sbin/nginx ; argv[]=/usr/sbin/nginx -g daemon on; ... }`
    if let Some(argv_pos) = raw.find("argv[]=") {
        let after = &raw[argv_pos + 7..];
        let end = after.find(" ; ").unwrap_or(after.len());
        let cleaned = after[..end].trim().trim_end_matches('}').trim();
        if !cleaned.is_empty() {
            return cleaned.to_string();
        }
    }
    raw.to_string()
}

/// Builds the direct non-interactive command plus the human-runnable privileged fallback command.
pub fn build_service_action_command(
    service: &str,
    manager: &str,
    scope: &str,
    action: ServiceAction,
) -> CoreResult<(String, Option<String>)> {
    let svc = validate_service_name(service)?;
    let q_svc = shell_quote(svc);

    match manager {
        "systemd" | "systemd_user" => {
            let is_user = manager == "systemd_user" || scope == "user";
            let verb = match action {
                ServiceAction::Start => "start",
                ServiceAction::Stop => "stop",
                ServiceAction::Restart => "restart",
                ServiceAction::Reload => "reload",
                ServiceAction::Enable => "enable",
                ServiceAction::Disable => "disable",
                ServiceAction::ResetFailed => "reset-failed",
            };
            let user_flag = if is_user { "--user " } else { "" };
            let body = format!(
                "if systemctl {user_flag}--no-ask-password {verb} {q_svc} 2>&1; then echo 'PORTICO_SVC_OK'; fi"
            );
            let escaped = body.replace('\'', "'\\''");
            let suggested = if is_user {
                Some(format!("systemctl --user {verb} {q_svc}"))
            } else {
                Some(format!("sudo systemctl {verb} {q_svc}"))
            };
            Ok((format!("sh -c '{escaped}'"), suggested))
        }
        "brew" => {
            let verb = match action {
                ServiceAction::Start | ServiceAction::Enable => "start",
                ServiceAction::Stop | ServiceAction::Disable => "stop",
                ServiceAction::Restart | ServiceAction::Reload | ServiceAction::ResetFailed => "restart",
            };
            let body = format!(
                "PATH=\"$PATH:/opt/homebrew/bin:/usr/local/bin\"; if brew services {verb} {q_svc} 2>&1; then echo 'PORTICO_SVC_OK'; fi"
            );
            let escaped = body.replace('\'', "'\\''");
            Ok((
                format!("sh -c '{escaped}'"),
                Some(format!("brew services {verb} {q_svc}")),
            ))
        }
        "launchd" => {
            let is_sys = scope == "system";
            let domain = if is_sys {
                "system".to_string()
            } else {
                "gui/$(id -u)".to_string()
            };
            let cmd = match action {
                ServiceAction::Start | ServiceAction::Restart | ServiceAction::Reload => {
                    format!("launchctl kickstart -k \"{domain}/\"\"$(printf %s {q_svc})\"")
                }
                ServiceAction::Stop => {
                    format!("launchctl kill SIGTERM \"{domain}/\"\"$(printf %s {q_svc})\"")
                }
                ServiceAction::Enable => {
                    format!("launchctl enable \"{domain}/\"\"$(printf %s {q_svc})\"")
                }
                ServiceAction::Disable => {
                    format!("launchctl disable \"{domain}/\"\"$(printf %s {q_svc})\"")
                }
                ServiceAction::ResetFailed => {
                    format!("launchctl kickstart -k \"{domain}/\"\"$(printf %s {q_svc})\"")
                }
            };
            let body = format!("if {cmd} 2>&1; then echo 'PORTICO_SVC_OK'; fi");
            let escaped = body.replace('\'', "'\\''");
            let suggested = if is_sys {
                Some(format!("sudo {cmd}"))
            } else {
                Some(cmd)
            };
            Ok((format!("sh -c '{escaped}'"), suggested))
        }
        "openwrt" | "sysv" => {
            let verb = match action {
                ServiceAction::Start => "start",
                ServiceAction::Stop => "stop",
                ServiceAction::Restart | ServiceAction::ResetFailed => "restart",
                ServiceAction::Reload => "reload",
                ServiceAction::Enable => "enable",
                ServiceAction::Disable => "disable",
            };
            let body = format!(
                "if /etc/init.d/\"$(printf %s {q_svc})\" {verb} 2>&1; then echo 'PORTICO_SVC_OK'; fi"
            );
            let escaped = body.replace('\'', "'\\''");
            Ok((
                format!("sh -c '{escaped}'"),
                Some(format!("sudo /etc/init.d/{svc} {verb}")),
            ))
        }
        "openrc" => {
            let cmd = match action {
                ServiceAction::Enable => format!("rc-update add {q_svc} default"),
                ServiceAction::Disable => format!("rc-update del {q_svc} default"),
                ServiceAction::Start => format!("rc-service {q_svc} start"),
                ServiceAction::Stop => format!("rc-service {q_svc} stop"),
                ServiceAction::Restart | ServiceAction::ResetFailed => {
                    format!("rc-service {q_svc} restart")
                }
                ServiceAction::Reload => format!("rc-service {q_svc} reload"),
            };
            let body = format!("if {cmd} 2>&1; then echo 'PORTICO_SVC_OK'; fi");
            let escaped = body.replace('\'', "'\\''");
            Ok((format!("sh -c '{escaped}'"), Some(format!("sudo {cmd}"))))
        }
        "windows_service" => {
            let ps_svc = svc.replace('\'', "''");
            let ps_cmd = match action {
                ServiceAction::Start => format!("Start-Service -Name '{ps_svc}' -ErrorAction Stop"),
                ServiceAction::Stop => format!("Stop-Service -Name '{ps_svc}' -ErrorAction Stop"),
                ServiceAction::Restart | ServiceAction::Reload | ServiceAction::ResetFailed => {
                    format!("Restart-Service -Name '{ps_svc}' -ErrorAction Stop")
                }
                ServiceAction::Enable => {
                    format!("Set-Service -Name '{ps_svc}' -StartupType Automatic -ErrorAction Stop")
                }
                ServiceAction::Disable => {
                    format!("Set-Service -Name '{ps_svc}' -StartupType Manual -ErrorAction Stop")
                }
            };
            let script = encode_powershell(&format!(
                "try {{ {ps_cmd}; Write-Output 'PORTICO_SVC_OK' }} catch {{ Write-Output $_.Exception.Message }}"
            ));
            Ok((script, Some(ps_cmd)))
        }
        other => Err(CoreError::InvalidInput(format!(
            "service manager '{other}' does not support direct remote actions"
        ))),
    }
}

pub fn parse_service_action_result(
    service: &str,
    manager: &str,
    action: ServiceAction,
    stdout: &str,
    stderr: &str,
    suggested_terminal_command: Option<String>,
) -> ServiceActionResult {
    if stdout.contains("PORTICO_SVC_OK") {
        return ServiceActionResult {
            ok: true,
            service: service.to_string(),
            manager: manager.to_string(),
            action,
            requires_privilege: false,
            suggested_terminal_command: None,
            message: format!("已对 {service} 执行 {}", action.as_str()),
        };
    }

    let combined = [stdout.trim(), stderr.trim()]
        .into_iter()
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join(" ");
    let lower = combined.to_ascii_lowercase();
    let requires_privilege = lower.contains("interactive authentication required")
        || lower.contains("access denied")
        || lower.contains("permission denied")
        || lower.contains("not permitted")
        || lower.contains("cannot open")
        || lower.contains("must be root")
        || lower.contains("privilege")
        || lower.contains("unauthorized");

    let message = if requires_privilege {
        "远端服务操作需要管理员权限（sudo / 管理员终端），可点击下方按钮在终端中执行。".to_string()
    } else if combined.is_empty() {
        format!("执行 {} 失败（无返回输出）", action.as_str())
    } else {
        combined.chars().take(240).collect()
    };

    ServiceActionResult {
        ok: false,
        service: service.to_string(),
        manager: manager.to_string(),
        action,
        requires_privilege,
        suggested_terminal_command: if requires_privilege {
            suggested_terminal_command
        } else {
            None
        },
        message,
    }
}

pub async fn inspect_host_service_with_auth(
    host: &Host,
    service: &str,
    manager: &str,
    scope: &str,
    pool: &SshSessionPool,
    resolved_auth: Result<ResolvedAuth, CoreError>,
    probe_timeout_ms: u64,
    connect_timeout_secs: u64,
) -> CoreResult<ServiceInspectInfo> {
    let auth = resolved_auth?;
    let ep_timeout = Duration::from_millis(probe_timeout_ms.clamp(400, 10_000));
    let selection = pool.select_endpoint(host, Some(ep_timeout)).await;
    let ep = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let is_windows = manager == "windows_service"
        || manager == "windows_startup"
        || ep
            .ssh_banner
            .as_deref()
            .map(|b| b.to_ascii_lowercase().contains("windows"))
            .unwrap_or(false);

    let script = if is_windows {
        build_windows_service_inspect_script(service)?
    } else {
        build_posix_service_inspect_script(service, manager, scope)?
    };
    let exec_timeout = Duration::from_secs(connect_timeout_secs.clamp(5, 60));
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

    Ok(parse_service_inspect_output(service, manager, scope, &out.stdout))
}

pub async fn run_host_service_action_with_auth(
    host: &Host,
    service: &str,
    manager: &str,
    scope: &str,
    action: ServiceAction,
    pool: &SshSessionPool,
    resolved_auth: Result<ResolvedAuth, CoreError>,
    probe_timeout_ms: u64,
    connect_timeout_secs: u64,
) -> CoreResult<ServiceActionResult> {
    let auth = resolved_auth?;
    let ep_timeout = Duration::from_millis(probe_timeout_ms.clamp(400, 10_000));
    let selection = pool.select_endpoint(host, Some(ep_timeout)).await;
    let ep = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let (script, suggested) = build_service_action_command(service, manager, scope, action)?;
    let exec_timeout = Duration::from_secs(connect_timeout_secs.clamp(8, 60));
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

    Ok(parse_service_action_result(
        service,
        manager,
        action,
        &out.stdout,
        &out.stderr,
        suggested,
    ))
}
