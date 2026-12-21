use std::collections::HashMap;
use std::time::Duration;

use chrono::Utc;
use portico_protocol::{
    Host, HostId, HostServiceEntry, HostServicesFilter, HostServicesReport, HostServicesSummary,
    ServiceRuntimeState,
};

use crate::ssh::{ResolvedAuth, SshSessionPool};
use crate::{CoreError, CoreResult};

mod ops;
mod posix_parser;
mod windows_parser;

pub use ops::{
    build_posix_service_inspect_script, build_service_action_command,
    build_windows_service_inspect_script, inspect_host_service_with_auth,
    parse_service_action_result, parse_service_inspect_output, run_host_service_action_with_auth,
    validate_service_name,
};
pub use posix_parser::parse_systemd_duration_ms;

#[cfg(test)]
mod tests;

/// Builds a strictly read-only multi-OS POSIX script to inspect:
/// 1. Currently running / starting / failed services (systemd, systemd --user, launchd, brew, OpenWrt, OpenRC, SysV)
/// 2. Boot / login auto-start service lists (systemd unit-files, launchd plists, brew services, rc.d, cron @reboot, rc.local)
pub fn build_services_probe_script() -> String {
    let body = "\
PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin:/usr/sbin:/sbin:$HOME/.local/bin\"; \
OS=$(uname -s 2>/dev/null || echo unknown); \
echo '---PORTICO:SVC_META---'; \
printf 'OS=%s\\n' \"$OS\"; \
if [ -d /run/systemd/system ] && command -v systemctl >/dev/null 2>&1; then \
  echo 'MGR=systemd'; \
  echo '---PORTICO:SYSTEMD_UNITS---'; \
  systemctl list-units --type=service --all --no-pager --no-legend --plain 2>/dev/null || true; \
  echo '---PORTICO:SYSTEMD_FILES---'; \
  systemctl list-unit-files --type=service --no-pager --no-legend --plain 2>/dev/null || true; \
  echo '---PORTICO:SYSTEMD_USER_UNITS---'; \
  systemctl --user list-units --type=service --all --no-pager --no-legend --plain 2>/dev/null || true; \
  echo '---PORTICO:SYSTEMD_USER_FILES---'; \
  systemctl --user list-unit-files --type=service --no-pager --no-legend --plain 2>/dev/null || true; \
  echo '---PORTICO:SYSTEMD_BLAME---'; \
  if command -v systemd-analyze >/dev/null 2>&1; then systemd-analyze blame --no-pager 2>/dev/null | head -n 60 || true; fi; \
elif [ \"$OS\" = 'Darwin' ]; then \
  echo 'MGR=launchd'; \
  echo '---PORTICO:BREW_SERVICES---'; \
  if command -v brew >/dev/null 2>&1; then brew services list 2>/dev/null || true; fi; \
  echo '---PORTICO:LAUNCHCTL_LIST---'; \
  launchctl list 2>/dev/null || true; \
  echo '---PORTICO:LAUNCHD_PLISTS---'; \
  for pair in \"user:$HOME/Library/LaunchAgents\" \"system:/Library/LaunchAgents\" \"system:/Library/LaunchDaemons\"; do \
    SC=${pair%%:*}; DIR=${pair#*:}; \
    [ -d \"$DIR\" ] || continue; \
    for f in \"$DIR\"/*.plist; do \
      [ -r \"$f\" ] || continue; \
      plutil -p \"$f\" 2>/dev/null | awk -v sc=\"$SC\" -v fp=\"$f\" '\
        /\"Label\"[[:space:]]*=>/ { v=$0; sub(/^.*=>[[:space:]]*\"/, \"\", v); sub(/\".*$/, \"\", v); lbl=v } \
        /\"RunAtLoad\"[[:space:]]*=>/ { v=$0; sub(/^.*=>[[:space:]]*/, \"\", v); gsub(/[[:space:]]/, \"\", v); ral=v } \
        /\"KeepAlive\"[[:space:]]*=>/ { v=$0; sub(/^.*=>[[:space:]]*/, \"\", v); gsub(/[[:space:]]/, \"\", v); ka=v } \
        /\"Disabled\"[[:space:]]*=>/ { v=$0; sub(/^.*=>[[:space:]]*/, \"\", v); gsub(/[[:space:]]/, \"\", v); dis=v } \
        /\"Program\"[[:space:]]*=>/ { v=$0; sub(/^.*=>[[:space:]]*\"/, \"\", v); sub(/\".*$/, \"\", v); prog=v } \
        /\"ProgramArguments\"[[:space:]]*=>/ { in_pa=1; next } \
        in_pa && /0[[:space:]]*=>[[:space:]]*\"/ { v=$0; sub(/^.*=>[[:space:]]*\"/, \"\", v); sub(/\".*$/, \"\", v); if (prog==\"\") prog=v; in_pa=0 } \
        in_pa && /\\]/ { in_pa=0 } \
        END { if (lbl != \"\") printf \"%s|%s|%s|%s|%s|%s|%s\\n\", sc, fp, lbl, ral, ka, dis, prog }' || true; \
    done; \
  done; \
elif command -v rc-status >/dev/null 2>&1; then \
  echo 'MGR=openrc'; \
  echo '---PORTICO:OPENRC_STATUS---'; \
  rc-status -a 2>/dev/null || true; \
  echo '---PORTICO:OPENRC_UPDATE---'; \
  rc-update show 2>/dev/null || true; \
elif [ -d /etc/init.d ]; then \
  if [ -f /etc/openwrt_release ] || command -v ubus >/dev/null 2>&1; then \
    echo 'MGR=openwrt'; \
  else \
    echo 'MGR=sysv'; \
  fi; \
  echo '---PORTICO:INITD_LIST---'; \
  for f in /etc/init.d/*; do [ -f \"$f\" ] && [ -x \"$f\" ] && basename \"$f\"; done 2>/dev/null || true; \
  echo '---PORTICO:RCD_ENABLED---'; \
  ls -1 /etc/rc.d/S* /etc/rc2.d/S* /etc/rc3.d/S* /etc/rc5.d/S* 2>/dev/null || true; \
  echo '---PORTICO:OPENWRT_UBUS---'; \
  if command -v ubus >/dev/null 2>&1; then ubus call service list 2>/dev/null || true; fi; \
  echo '---PORTICO:SYSV_STATUS---'; \
  if command -v service >/dev/null 2>&1; then service --status-all 2>&1 || true; fi; \
fi; \
echo '---PORTICO:CRON_REBOOT---'; \
(crontab -l 2>/dev/null | grep -E '^[[:space:]]*@reboot[[:space:]]+' || true); \
echo '---PORTICO:RC_LOCAL---'; \
if [ -x /etc/rc.local ]; then grep -Ev '^[[:space:]]*(#|$|exit[[:space:]]+0)' /etc/rc.local 2>/dev/null | head -n 20 || true; fi";
    let escaped = body.replace('\'', "'\\''");
    format!("sh -c '{escaped}'")
}

/// Builds a strictly read-only UTF-8 PowerShell script to inspect Windows services (`Win32_Service`)
/// and user/machine startup items (Registry Run keys + Startup folders).
pub fn build_windows_services_probe_script() -> String {
    let ps = "\
Write-Output '---PORTICO:SVC_META---'; \
Write-Output 'OS=Windows'; \
Write-Output 'MGR=windows_service'; \
Write-Output '---PORTICO:WIN_SERVICES---'; \
Get-CimInstance Win32_Service -ErrorAction SilentlyContinue | ForEach-Object { \
  $dn=([string]$_.DisplayName -replace '[\\r\\n\\t|]+',' ').Trim(); \
  $pn=([string]$_.PathName -replace '[\\r\\n\\t|]+',' ').Trim(); \
  $del=if($_.DelayedAutoStart){'true'}else{'false'}; \
  Write-Output ($_.Name+'|'+$dn+'|'+$_.State+'|'+$_.StartMode+'|'+$del+'|'+$_.ProcessId+'|'+$pn) \
}; \
Write-Output '---PORTICO:WIN_STARTUP---'; \
$pm=@{}; Get-Process -ErrorAction SilentlyContinue | ForEach-Object { $k=$_.ProcessName.ToLower(); if(-not $pm.ContainsKey($k)){ $pm[$k]=$_.Id } }; \
$regKeys=@(@('system','HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run'),@('user','HKCU:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run')); \
foreach($rk in $regKeys){ \
  $sc=$rk[0]; $kp=$rk[1]; \
  if(Test-Path $kp){ \
    $item=Get-ItemProperty -Path $kp -ErrorAction SilentlyContinue; \
    if($item){ \
      $item.PSObject.Properties | Where-Object { $_.Name -notmatch '^PS(Path|ParentPath|ChildName|Drive|Provider)$' } | ForEach-Object { \
        $val=([string]$_.Value -replace '[\\r\\n\\t|]+',' ').Trim(); \
        $exe=$val; if($exe.StartsWith('\"')){ $exe=($exe -split '\"')[1] } else { $exe=($exe -split ' ')[0] }; \
        $bn=[IO.Path]::GetFileNameWithoutExtension($exe).ToLower(); \
        $rpid=if($bn -and $pm.ContainsKey($bn)){ [string]$pm[$bn] } else { '' }; \
        Write-Output ($sc+'|'+$_.Name+'|'+$val+'|'+$rpid) \
      } \
    } \
  } \
}; \
$dirs=@(@('system',\"$env:ProgramData\\Microsoft\\Windows\\Start Menu\\Programs\\Startup\"),@('user',\"$env:APPDATA\\Microsoft\\Windows\\Start Menu\\Programs\\Startup\")); \
foreach($dp in $dirs){ \
  $sc=$dp[0]; $dir=$dp[1]; \
  if(Test-Path $dir){ \
    Get-ChildItem -LiteralPath $dir -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne 'desktop.ini' } | ForEach-Object { \
      $bn=[IO.Path]::GetFileNameWithoutExtension($_.Name).ToLower(); \
      $rpid=if($bn -and $pm.ContainsKey($bn)){ [string]$pm[$bn] } else { '' }; \
      Write-Output ($sc+'|'+$_.Name+'|'+$_.FullName+'|'+$rpid) \
    } \
  } \
}";
    crate::ai::remote_dev_win::encode_powershell(ps)
}

/// Probes a host's running/starting services and boot/login auto-start service list over pooled SSH.
pub async fn probe_host_services_with_auth(
    host: &Host,
    pool: &SshSessionPool,
    resolved_auth: Result<ResolvedAuth, CoreError>,
    probe_timeout_ms: u64,
    connect_timeout_secs: u64,
) -> CoreResult<HostServicesReport> {
    let auth = resolved_auth?;
    let ep_timeout = Duration::from_millis(probe_timeout_ms.clamp(400, 10_000));
    let selection = pool.select_endpoint(host, Some(ep_timeout)).await;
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
        build_windows_services_probe_script()
    } else {
        build_services_probe_script()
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

    Ok(parse_services_probe_output(host.id, &host.name, &out.stdout))
}

/// Parses the multi-section output emitted by `build_services_probe_script` or
/// `build_windows_services_probe_script` into a normalized `HostServicesReport`.
pub fn parse_services_probe_output(
    host_id: HostId,
    host_name: &str,
    raw: &str,
) -> HostServicesReport {
    let sections = split_sections(raw);
    let mut managers: Vec<String> = Vec::new();
    let mut warnings: Vec<String> = Vec::new();
    let mut platform: Option<String> = None;

    if let Some(meta) = sections.get("SVC_META") {
        for line in meta.lines() {
            let t = line.trim();
            if let Some(os) = t.strip_prefix("OS=") {
                let lower = os.trim().to_ascii_lowercase();
                if !lower.is_empty() {
                    platform = Some(lower);
                }
            } else if let Some(mgr) = t.strip_prefix("MGR=") {
                let m = mgr.trim();
                if !m.is_empty() {
                    push_unique(&mut managers, m);
                }
            }
        }
    }

    let mut entries: Vec<HostServiceEntry> = Vec::new();

    if sections.contains_key("SYSTEMD_UNITS") || sections.contains_key("SYSTEMD_FILES") {
        push_unique(&mut managers, "systemd");
        entries.extend(posix_parser::parse_systemd_scope(
            sections.get("SYSTEMD_UNITS").map(String::as_str).unwrap_or(""),
            sections.get("SYSTEMD_FILES").map(String::as_str).unwrap_or(""),
            "systemd",
            "system",
        ));
        let user_entries = posix_parser::parse_systemd_scope(
            sections.get("SYSTEMD_USER_UNITS").map(String::as_str).unwrap_or(""),
            sections.get("SYSTEMD_USER_FILES").map(String::as_str).unwrap_or(""),
            "systemd_user",
            "user",
        );
        if !user_entries.is_empty() {
            push_unique(&mut managers, "systemd_user");
            entries.extend(user_entries);
        }
        if let Some(blame_raw) = sections.get("SYSTEMD_BLAME") {
            let blame_map = posix_parser::parse_systemd_blame(blame_raw);
            for e in &mut entries {
                if e.manager == "systemd" {
                    if let Some(&ms) = blame_map.get(&e.name) {
                        e.startup_duration_ms = Some(ms);
                    }
                }
            }
        }
    } else if sections.contains_key("LAUNCHCTL_LIST") || sections.contains_key("BREW_SERVICES") {
        push_unique(&mut managers, "launchd");
        let (mac_entries, has_brew) = posix_parser::parse_macos_services(
            sections.get("BREW_SERVICES").map(String::as_str).unwrap_or(""),
            sections.get("LAUNCHCTL_LIST").map(String::as_str).unwrap_or(""),
            sections.get("LAUNCHD_PLISTS").map(String::as_str).unwrap_or(""),
        );
        if has_brew {
            push_unique(&mut managers, "brew");
        }
        entries.extend(mac_entries);
    } else if sections.contains_key("OPENRC_STATUS") || sections.contains_key("OPENRC_UPDATE") {
        push_unique(&mut managers, "openrc");
        entries.extend(posix_parser::parse_openrc_services(
            sections.get("OPENRC_STATUS").map(String::as_str).unwrap_or(""),
            sections.get("OPENRC_UPDATE").map(String::as_str).unwrap_or(""),
        ));
    } else if sections.contains_key("INITD_LIST") {
        let is_openwrt = managers.iter().any(|m| m == "openwrt")
            || sections
                .get("OPENWRT_UBUS")
                .map(|s| !s.trim().is_empty())
                .unwrap_or(false);
        let mgr_name = if is_openwrt {
            platform = Some("openwrt".into());
            push_unique(&mut managers, "openwrt");
            "openwrt"
        } else {
            push_unique(&mut managers, "sysv");
            "sysv"
        };
        entries.extend(posix_parser::parse_initd_services(
            mgr_name,
            sections.get("INITD_LIST").map(String::as_str).unwrap_or(""),
            sections.get("RCD_ENABLED").map(String::as_str).unwrap_or(""),
            sections.get("OPENWRT_UBUS").map(String::as_str).unwrap_or(""),
            sections.get("SYSV_STATUS").map(String::as_str).unwrap_or(""),
        ));
    } else if sections.contains_key("WIN_SERVICES") || sections.contains_key("WIN_STARTUP") {
        platform = Some("windows".into());
        push_unique(&mut managers, "windows_service");
        entries.extend(windows_parser::parse_windows_services(
            sections.get("WIN_SERVICES").map(String::as_str).unwrap_or(""),
        ));
        let startup = windows_parser::parse_windows_startup(
            sections.get("WIN_STARTUP").map(String::as_str).unwrap_or(""),
        );
        if !startup.is_empty() {
            push_unique(&mut managers, "windows_startup");
            entries.extend(startup);
        }
    }

    if let Some(cron_raw) = sections.get("CRON_REBOOT") {
        let cron_entries = posix_parser::parse_cron_reboot(cron_raw);
        if !cron_entries.is_empty() {
            push_unique(&mut managers, "cron");
            entries.extend(cron_entries);
        }
    }
    if let Some(rc_raw) = sections.get("RC_LOCAL") {
        let rc_entries = posix_parser::parse_rc_local(rc_raw);
        if !rc_entries.is_empty() {
            push_unique(&mut managers, "rc_local");
            entries.extend(rc_entries);
        }
    }

    if entries.is_empty() && managers.is_empty() {
        warnings.push("未检测到受支持的服务管理器（systemd / launchd / OpenWrt / SysV / Windows）".into());
    }

    sort_services(&mut entries);
    let summary = HostServicesSummary::from_entries(&entries);

    HostServicesReport {
        host_id,
        host_name: host_name.to_string(),
        managers,
        platform,
        summary,
        services: entries,
        warnings,
        sampled_at: Utc::now(),
    }
}

/// Filters a list of `HostServiceEntry` items according to view mode, system-noise flag,
/// and optional case-insensitive substring query.
pub fn filter_services(
    entries: &[HostServiceEntry],
    filter: HostServicesFilter,
    include_system: bool,
    query: Option<&str>,
) -> Vec<HostServiceEntry> {
    let q = query
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|s| s.to_ascii_lowercase());

    entries
        .iter()
        .filter(|e| {
            // Always surface Starting / Failed services even when system noise is hidden.
            if !include_system && e.is_system && !e.state.is_starting_or_failed() {
                return false;
            }
            let mode_ok = match filter {
                HostServicesFilter::All => true,
                HostServicesFilter::Active => e.state.is_active_or_starting(),
                HostServicesFilter::Starting => matches!(
                    e.state,
                    ServiceRuntimeState::Starting
                        | ServiceRuntimeState::Failed
                        | ServiceRuntimeState::Stopping
                ),
                HostServicesFilter::Autostart => e.auto_start,
            };
            if !mode_ok {
                return false;
            }
            if let Some(ref needle) = q {
                e.name.to_ascii_lowercase().contains(needle)
                    || e.description
                        .as_deref()
                        .map(|d| d.to_ascii_lowercase().contains(needle))
                        .unwrap_or(false)
                    || e.manager.to_ascii_lowercase().contains(needle)
                    || e.command_or_path
                        .as_deref()
                        .map(|c| c.to_ascii_lowercase().contains(needle))
                        .unwrap_or(false)
            } else {
                true
            }
        })
        .cloned()
        .collect()
}

pub(super) fn split_sections(raw: &str) -> HashMap<String, String> {
    let mut map: HashMap<String, String> = HashMap::new();
    let mut current: Option<String> = None;
    for line in raw.lines() {
        let trimmed = line.trim();
        if let Some(rest) = trimmed.strip_prefix("---PORTICO:") {
            if let Some(name) = rest.strip_suffix("---") {
                current = Some(name.to_string());
                map.entry(name.to_string()).or_default();
                continue;
            }
        }
        if let Some(ref key) = current {
            if let Some(buf) = map.get_mut(key) {
                if !buf.is_empty() {
                    buf.push('\n');
                }
                buf.push_str(line);
            }
        }
    }
    map
}

fn push_unique(list: &mut Vec<String>, item: &str) {
    if !list.iter().any(|x| x == item) {
        list.push(item.to_string());
    }
}

fn sort_services(entries: &mut [HostServiceEntry]) {
    entries.sort_by(|a, b| {
        service_priority_key(a)
            .cmp(&service_priority_key(b))
            .then_with(|| a.name.to_ascii_lowercase().cmp(&b.name.to_ascii_lowercase()))
    });
}

fn service_priority_key(e: &HostServiceEntry) -> (u8, bool, u8, bool) {
    let alert_rank = match e.state {
        ServiceRuntimeState::Starting => 0,
        ServiceRuntimeState::Failed => 1,
        ServiceRuntimeState::Stopping => 2,
        _ => 3,
    };
    let run_rank = match e.state {
        ServiceRuntimeState::Running
        | ServiceRuntimeState::Starting
        | ServiceRuntimeState::Failed => 0,
        ServiceRuntimeState::Exited | ServiceRuntimeState::Stopping => 1,
        ServiceRuntimeState::Stopped => 2,
        ServiceRuntimeState::Unknown => 3,
    };
    (alert_rank, e.is_system, run_rank, !e.auto_start)
}
