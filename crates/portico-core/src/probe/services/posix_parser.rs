use std::collections::{BTreeMap, HashMap, HashSet};

use portico_protocol::{HostServiceEntry, ServiceAutoStartState, ServiceRuntimeState};

pub(super) fn parse_systemd_scope(
    units_raw: &str,
    files_raw: &str,
    manager: &str,
    scope: &str,
) -> Vec<HostServiceEntry> {
    let mut by_name: BTreeMap<String, HostServiceEntry> = BTreeMap::new();

    for line in files_raw.lines() {
        let cols: Vec<&str> = line.split_whitespace().collect();
        if cols.len() < 2 {
            continue;
        }
        let unit = cols[0].trim();
        if !unit.ends_with(".service") {
            continue;
        }
        let auto_state = parse_systemd_enablement(cols[1]);
        if unit.contains("@.service") && !auto_state.is_auto_start() {
            continue;
        }
        let is_system = scope == "system" && is_linux_system_service(unit);
        by_name.insert(
            unit.to_string(),
            HostServiceEntry {
                name: unit.to_string(),
                description: None,
                manager: manager.to_string(),
                scope: scope.to_string(),
                state: ServiceRuntimeState::Stopped,
                raw_state: Some("inactive".into()),
                auto_start: auto_state.is_auto_start(),
                auto_start_state: auto_state,
                pid: None,
                command_or_path: None,
                startup_duration_ms: None,
                is_system,
            },
        );
    }

    for line in units_raw.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        let cleaned = trimmed
            .trim_start_matches('●')
            .trim_start_matches('*')
            .trim_start();
        let Some(unit) = cleaned
            .split_whitespace()
            .next()
            .filter(|s| s.ends_with(".service"))
        else {
            continue;
        };
        let rest_after_unit = cleaned[unit.len()..].trim_start();
        let tokens: Vec<&str> = rest_after_unit.split_whitespace().collect();
        if tokens.len() < 3 {
            continue;
        }
        let load = tokens[0];
        let active = tokens[1];
        let sub = tokens[2];
        if load == "not-found" && active == "inactive" {
            continue;
        }
        let desc = extract_fifth_column(cleaned);
        let state = map_systemd_runtime_state(active, sub);
        let raw_state = format!("{active}/{sub}");

        if let Some(existing) = by_name.get_mut(unit) {
            existing.state = state;
            existing.raw_state = Some(raw_state);
            if existing.description.is_none() && desc.is_some() {
                existing.description = desc;
            }
        } else {
            let is_system = scope == "system" && is_linux_system_service(unit);
            by_name.insert(
                unit.to_string(),
                HostServiceEntry {
                    name: unit.to_string(),
                    description: desc,
                    manager: manager.to_string(),
                    scope: scope.to_string(),
                    state,
                    raw_state: Some(raw_state),
                    auto_start: false,
                    auto_start_state: ServiceAutoStartState::Static,
                    pid: None,
                    command_or_path: None,
                    startup_duration_ms: None,
                    is_system,
                },
            );
        }
    }

    by_name.into_values().collect()
}

pub(super) fn parse_macos_services(
    brew_raw: &str,
    launchctl_raw: &str,
    plists_raw: &str,
) -> (Vec<HostServiceEntry>, bool) {
    let mut by_label: BTreeMap<String, HostServiceEntry> = BTreeMap::new();
    let mut brew_labels: HashSet<String> = HashSet::new();
    let mut has_brew = false;

    let mut launchctl_state: HashMap<String, (Option<u32>, i32)> = HashMap::new();
    for line in launchctl_raw.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with("PID") {
            continue;
        }
        let cols: Vec<&str> = trimmed.split_whitespace().collect();
        if cols.len() < 3 {
            continue;
        }
        let pid = cols[0].parse::<u32>().ok();
        let exit_code = cols[1].parse::<i32>().unwrap_or(0);
        let label = cols[2..].join(" ");
        launchctl_state.insert(label, (pid, exit_code));
    }

    for line in plists_raw.lines() {
        let parts: Vec<&str> = line.splitn(7, '|').collect();
        if parts.len() < 7 {
            continue;
        }
        let scope = parts[0].trim();
        let plist_path = parts[1].trim();
        let label = parts[2].trim();
        let run_at_load = is_plist_truthy(parts[3]);
        let keep_alive = is_plist_truthy(parts[4]);
        let disabled = is_plist_truthy(parts[5]);
        let prog = parts[6].trim();
        if label.is_empty() {
            continue;
        }
        let auto_start = !disabled && (run_at_load || keep_alive);
        let auto_state = if disabled {
            ServiceAutoStartState::Disabled
        } else if auto_start {
            ServiceAutoStartState::Enabled
        } else {
            ServiceAutoStartState::Manual
        };

        let (state, raw_state, pid) = if let Some(&(p, exit_code)) = launchctl_state.get(label) {
            if let Some(pid_num) = p {
                (ServiceRuntimeState::Running, Some("running".into()), Some(pid_num))
            } else if exit_code != 0 && exit_code != -15 {
                (ServiceRuntimeState::Failed, Some(format!("exit={exit_code}")), None)
            } else {
                (ServiceRuntimeState::Stopped, Some("loaded/idle".into()), None)
            }
        } else {
            (ServiceRuntimeState::Stopped, Some("unloaded".into()), None)
        };

        by_label.insert(
            label.to_string(),
            HostServiceEntry {
                name: label.to_string(),
                description: (!plist_path.is_empty()).then(|| plist_path.to_string()),
                manager: "launchd".into(),
                scope: if scope == "system" { "system" } else { "user" }.into(),
                state,
                raw_state,
                auto_start,
                auto_start_state: auto_state,
                pid,
                command_or_path: if !prog.is_empty() {
                    Some(prog.to_string())
                } else {
                    (!plist_path.is_empty()).then(|| plist_path.to_string())
                },
                startup_duration_ms: None,
                is_system: is_macos_system_service(label),
            },
        );
    }

    for line in brew_raw.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with("Name ") || trimmed.starts_with("Name\t") {
            continue;
        }
        let cols: Vec<&str> = trimmed.split_whitespace().collect();
        if cols.len() < 2 {
            continue;
        }
        let svc_name = cols[0];
        let status = cols[1].to_ascii_lowercase();
        let file = cols.get(3).copied().map(str::to_string);
        has_brew = true;

        let (state, auto_start, auto_state) = match status.as_str() {
            "started" | "scheduled" => (
                ServiceRuntimeState::Running,
                true,
                ServiceAutoStartState::Enabled,
            ),
            "starting" => (
                ServiceRuntimeState::Starting,
                true,
                ServiceAutoStartState::Enabled,
            ),
            "error" => (
                ServiceRuntimeState::Failed,
                true,
                ServiceAutoStartState::Enabled,
            ),
            "stopped" | "none" => (
                ServiceRuntimeState::Stopped,
                false,
                ServiceAutoStartState::Disabled,
            ),
            _ => (
                ServiceRuntimeState::Unknown,
                false,
                ServiceAutoStartState::Unknown,
            ),
        };

        let mxcl_label = format!("homebrew.mxcl.{svc_name}");
        brew_labels.insert(mxcl_label.clone());
        let pid = launchctl_state.get(&mxcl_label).and_then(|(p, _)| *p);
        by_label.remove(&mxcl_label);

        by_label.insert(
            format!("brew:{svc_name}"),
            HostServiceEntry {
                name: svc_name.to_string(),
                description: Some(format!("Homebrew service ({mxcl_label})")),
                manager: "brew".into(),
                scope: "user".into(),
                state,
                raw_state: Some(status),
                auto_start,
                auto_start_state: auto_state,
                pid,
                command_or_path: file,
                startup_duration_ms: None,
                is_system: false,
            },
        );
    }

    for (label, (pid, exit_code)) in launchctl_state {
        if by_label.contains_key(&label)
            || brew_labels.contains(&label)
            || label.starts_with("application.")
        {
            continue;
        }
        let (state, raw_state) = if pid.is_some() {
            (ServiceRuntimeState::Running, Some("running".into()))
        } else if exit_code != 0 && exit_code != -15 {
            (ServiceRuntimeState::Failed, Some(format!("exit={exit_code}")))
        } else {
            (ServiceRuntimeState::Stopped, Some("loaded/idle".into()))
        };
        let is_system = is_macos_system_service(&label);
        by_label.insert(
            label.clone(),
            HostServiceEntry {
                name: label,
                description: None,
                manager: "launchd".into(),
                scope: "user".into(),
                state,
                raw_state,
                auto_start: false,
                auto_start_state: ServiceAutoStartState::Unknown,
                pid,
                command_or_path: None,
                startup_duration_ms: None,
                is_system,
            },
        );
    }

    (by_label.into_values().collect(), has_brew)
}

pub(super) fn parse_openrc_services(status_raw: &str, update_raw: &str) -> Vec<HostServiceEntry> {
    let mut enabled: HashSet<String> = HashSet::new();
    for line in update_raw.lines() {
        if let Some((svc, runlevels)) = line.trim().split_once('|') {
            let name = svc.trim();
            if !name.is_empty() && !runlevels.trim().is_empty() {
                enabled.insert(name.to_string());
            }
        }
    }

    let mut by_name: BTreeMap<String, HostServiceEntry> = BTreeMap::new();
    for line in status_raw.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with("Runlevel:") {
            continue;
        }
        if let Some(lb) = trimmed.find('[') {
            let name = trimmed[..lb].trim();
            let rest = trimmed[lb + 1..].trim_end_matches(']').trim();
            if name.is_empty() {
                continue;
            }
            let state = match rest.to_ascii_lowercase().as_str() {
                "started" => ServiceRuntimeState::Running,
                "starting" => ServiceRuntimeState::Starting,
                "stopping" => ServiceRuntimeState::Stopping,
                "crashed" | "failed" => ServiceRuntimeState::Failed,
                "stopped" | "inactive" => ServiceRuntimeState::Stopped,
                _ => ServiceRuntimeState::Unknown,
            };
            let is_auto = enabled.contains(name);
            by_name.insert(
                name.to_string(),
                HostServiceEntry {
                    name: name.to_string(),
                    description: None,
                    manager: "openrc".into(),
                    scope: "system".into(),
                    state,
                    raw_state: Some(rest.to_string()),
                    auto_start: is_auto,
                    auto_start_state: if is_auto {
                        ServiceAutoStartState::Enabled
                    } else {
                        ServiceAutoStartState::Disabled
                    },
                    pid: None,
                    command_or_path: None,
                    startup_duration_ms: None,
                    is_system: is_linux_system_service(name),
                },
            );
        }
    }

    for name in enabled {
        by_name.entry(name.clone()).or_insert_with(|| HostServiceEntry {
            name: name.clone(),
            description: None,
            manager: "openrc".into(),
            scope: "system".into(),
            state: ServiceRuntimeState::Stopped,
            raw_state: Some("stopped".into()),
            auto_start: true,
            auto_start_state: ServiceAutoStartState::Enabled,
            pid: None,
            command_or_path: None,
            startup_duration_ms: None,
            is_system: is_linux_system_service(&name),
        });
    }

    by_name.into_values().collect()
}

pub(super) fn parse_initd_services(
    manager: &str,
    initd_raw: &str,
    rcd_raw: &str,
    ubus_raw: &str,
    sysv_status_raw: &str,
) -> Vec<HostServiceEntry> {
    let mut enabled: HashSet<String> = HashSet::new();
    for line in rcd_raw.lines() {
        let base = line.trim().rsplit('/').next().unwrap_or("");
        if let Some(rest) = base.strip_prefix('S') {
            let svc = rest.trim_start_matches(|c: char| c.is_ascii_digit());
            if !svc.is_empty() {
                enabled.insert(svc.to_string());
            }
        }
    }

    let mut running_map: HashMap<String, (ServiceRuntimeState, Option<u32>, Option<String>)> =
        HashMap::new();

    if let Ok(serde_json::Value::Object(map)) =
        serde_json::from_str::<serde_json::Value>(ubus_raw.trim())
    {
        for (svc_name, val) in map {
            let mut is_running = false;
            let mut pid = None;
            if let Some(instances) = val.get("instances").and_then(|v| v.as_object()) {
                for inst in instances.values() {
                    if inst.get("running").and_then(|v| v.as_bool()) == Some(true) {
                        is_running = true;
                        if pid.is_none() {
                            pid = inst
                                .get("pid")
                                .and_then(|v| v.as_u64())
                                .and_then(|p| u32::try_from(p).ok());
                        }
                    }
                }
            }
            let st = if is_running {
                ServiceRuntimeState::Running
            } else {
                ServiceRuntimeState::Stopped
            };
            running_map.insert(
                svc_name,
                (st, pid, Some(if is_running { "running" } else { "stopped" }.into())),
            );
        }
    }

    for line in sysv_status_raw.lines() {
        let t = line.trim();
        let (st, raw_st, rest) = if let Some(r) = t.strip_prefix("[ + ]") {
            (ServiceRuntimeState::Running, "running", r.trim())
        } else if let Some(r) = t.strip_prefix("[ - ]") {
            (ServiceRuntimeState::Stopped, "stopped", r.trim())
        } else if let Some(r) = t.strip_prefix("[ ? ]") {
            (ServiceRuntimeState::Unknown, "unknown", r.trim())
        } else {
            continue;
        };
        if !rest.is_empty() {
            running_map
                .entry(rest.to_string())
                .or_insert((st, None, Some(raw_st.into())));
        }
    }

    let mut names: HashSet<String> = HashSet::new();
    for line in initd_raw.lines() {
        let name = line.trim();
        if name.is_empty()
            || matches!(
                name,
                "README" | "rc" | "rcS" | "functions" | "skeleton" | "boot" | "done" | "umount"
            )
        {
            continue;
        }
        names.insert(name.to_string());
    }
    names.extend(enabled.iter().cloned());
    names.extend(running_map.keys().cloned());

    names
        .into_iter()
        .map(|name| {
            let is_auto = enabled.contains(&name);
            let (state, pid, raw_state) = running_map
                .get(&name)
                .cloned()
                .unwrap_or((ServiceRuntimeState::Stopped, None, Some("stopped".into())));
            let is_system = is_linux_system_service(&name);
            HostServiceEntry {
                name,
                description: None,
                manager: manager.to_string(),
                scope: "system".into(),
                state,
                raw_state,
                auto_start: is_auto,
                auto_start_state: if is_auto {
                    ServiceAutoStartState::Enabled
                } else {
                    ServiceAutoStartState::Disabled
                },
                pid,
                command_or_path: None,
                startup_duration_ms: None,
                is_system,
            }
        })
        .collect()
}

pub(super) fn parse_cron_reboot(raw: &str) -> Vec<HostServiceEntry> {
    let mut out = Vec::new();
    for (idx, line) in raw.lines().enumerate() {
        let Some(cmd) = line.trim().strip_prefix("@reboot").map(str::trim) else {
            continue;
        };
        if cmd.is_empty() {
            continue;
        }
        out.push(HostServiceEntry {
            name: format!("cron:@reboot#{}", idx + 1),
            description: Some(format!("Crontab @reboot: {cmd}")),
            manager: "cron".into(),
            scope: "user".into(),
            state: ServiceRuntimeState::Exited,
            raw_state: Some("@reboot".into()),
            auto_start: true,
            auto_start_state: ServiceAutoStartState::Enabled,
            pid: None,
            command_or_path: Some(cmd.to_string()),
            startup_duration_ms: None,
            is_system: false,
        });
    }
    out
}

pub(super) fn parse_rc_local(raw: &str) -> Vec<HostServiceEntry> {
    let lines: Vec<&str> = raw.lines().map(str::trim).filter(|l| !l.is_empty()).collect();
    if lines.is_empty() {
        return Vec::new();
    }
    vec![HostServiceEntry {
        name: "/etc/rc.local".into(),
        description: Some(format!("开机脚本（{} 条指令）", lines.len())),
        manager: "rc_local".into(),
        scope: "system".into(),
        state: ServiceRuntimeState::Exited,
        raw_state: Some("rc.local".into()),
        auto_start: true,
        auto_start_state: ServiceAutoStartState::Enabled,
        pid: None,
        command_or_path: Some(lines.join("; ")),
        startup_duration_ms: None,
        is_system: false,
    }]
}

fn extract_fifth_column(line: &str) -> Option<String> {
    let mut in_word = false;
    let mut words = 0usize;
    for (idx, ch) in line.char_indices() {
        if ch.is_whitespace() {
            in_word = false;
        } else if !in_word {
            in_word = true;
            words += 1;
            if words == 5 {
                let d = line[idx..].trim();
                return (!d.is_empty()).then(|| d.to_string());
            }
        }
    }
    None
}

fn parse_systemd_enablement(raw: &str) -> ServiceAutoStartState {
    match raw.trim().to_ascii_lowercase().as_str() {
        "enabled" | "alias" => ServiceAutoStartState::Enabled,
        "enabled-runtime" => ServiceAutoStartState::EnabledRuntime,
        "static" | "generated" => ServiceAutoStartState::Static,
        "disabled" => ServiceAutoStartState::Disabled,
        "masked" | "masked-runtime" => ServiceAutoStartState::Masked,
        "indirect" => ServiceAutoStartState::Indirect,
        _ => ServiceAutoStartState::Unknown,
    }
}

fn map_systemd_runtime_state(active: &str, sub: &str) -> ServiceRuntimeState {
    match (
        active.to_ascii_lowercase().as_str(),
        sub.to_ascii_lowercase().as_str(),
    ) {
        ("activating", _)
        | ("reloading", _)
        | (_, "auto-restart")
        | (_, "start")
        | (_, "start-pre")
        | (_, "start-post")
        | (_, "reload") => ServiceRuntimeState::Starting,
        ("deactivating", _) | (_, "stop") | (_, "stop-sigterm") | (_, "stop-sigkill") => {
            ServiceRuntimeState::Stopping
        }
        ("failed", _) | (_, "failed") => ServiceRuntimeState::Failed,
        ("active", "exited") => ServiceRuntimeState::Exited,
        ("active", _) => ServiceRuntimeState::Running,
        ("inactive", _) => ServiceRuntimeState::Stopped,
        _ => ServiceRuntimeState::Unknown,
    }
}

fn is_plist_truthy(val: &str) -> bool {
    let t = val.trim().to_ascii_lowercase();
    t == "1" || t == "true" || t == "yes" || t.starts_with('{')
}

fn is_linux_system_service(unit: &str) -> bool {
    let base = unit
        .strip_suffix(".service")
        .unwrap_or(unit)
        .to_ascii_lowercase();
    const PREFIXES: &[&str] = &[
        "systemd-", "getty@", "serial-getty@", "container-getty@", "console-getty",
        "user@", "user-runtime-dir@", "lvm2-", "dm-", "kmod", "apt-daily", "dpkg-",
        "e2scrub", "grub-", "plymouth", "polkit", "udisks2", "upower", "accounts-daemon",
        "avahi-", "bluetooth", "colord", "cups", "modemmanager", "networkmanager",
        "wpa_supplicant", "unattended-upgrades", "apparmor", "fwupd", "packagekit",
        "thermald", "irqbalance", "acpid", "console-setup", "keyboard-setup", "setvtrgb",
        "cryptsetup", "blk-availability", "finalrd", "hwclock", "initrd", "ldconfig",
        "man-db", "logrotate", "fstrim", "multipathd", "dbus", "rsyslog", "syslog",
        "udev", "ifup@", "networking", "motd-news", "ua-timer", "ubuntu-advantage",
        "sysstat", "snapd",
    ];
    PREFIXES.iter().any(|p| base.starts_with(p))
}

fn is_macos_system_service(label: &str) -> bool {
    let lower = label.to_ascii_lowercase();
    lower.starts_with("com.apple.") || lower.starts_with("system/com.apple.") || lower == "0x"
}

/// Parses `systemd-analyze blame` lines (`1.421s docker.service`, `2min 3.120s cloud-init.service`).
pub(super) fn parse_systemd_blame(raw: &str) -> HashMap<String, u64> {
    let mut map = HashMap::new();
    for line in raw.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        let Some((dur_part, unit)) = trimmed.rsplit_once(char::is_whitespace) else {
            continue;
        };
        let u = unit.trim();
        if !u.ends_with(".service") {
            continue;
        }
        if let Some(ms) = parse_systemd_duration_ms(dur_part.trim()) {
            map.insert(u.to_string(), ms);
        }
    }
    map
}

/// Parses systemd duration tokens like `1min 2.345s`, `1.421s`, `456ms`, `900us` into milliseconds.
pub fn parse_systemd_duration_ms(raw: &str) -> Option<u64> {
    let mut total_ms: f64 = 0.0;
    let mut matched = false;
    for tok in raw.split_whitespace() {
        if let Some(v) = tok.strip_suffix("min") {
            if let Ok(n) = v.parse::<f64>() {
                total_ms += n * 60_000.0;
                matched = true;
            }
        } else if let Some(v) = tok.strip_suffix("ms") {
            if let Ok(n) = v.parse::<f64>() {
                total_ms += n;
                matched = true;
            }
        } else if let Some(v) = tok.strip_suffix("us") {
            if let Ok(n) = v.parse::<f64>() {
                total_ms += n / 1000.0;
                matched = true;
            }
        } else if let Some(v) = tok.strip_suffix('s') {
            if let Ok(n) = v.parse::<f64>() {
                total_ms += n * 1000.0;
                matched = true;
            }
        }
    }
    matched.then(|| total_ms.round().max(0.0) as u64)
}
