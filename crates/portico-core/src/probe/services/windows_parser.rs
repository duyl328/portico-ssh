use portico_protocol::{HostServiceEntry, ServiceAutoStartState, ServiceRuntimeState};

pub(super) fn parse_windows_services(raw: &str) -> Vec<HostServiceEntry> {
    let mut out = Vec::new();
    for line in raw.lines() {
        let parts: Vec<&str> = line.splitn(7, '|').collect();
        if parts.len() < 6 {
            continue;
        }
        let name = parts[0].trim();
        if name.is_empty() {
            continue;
        }
        let display_name = parts[1].trim();
        let raw_state = parts[2].trim();
        let start_mode = parts[3].trim();
        let delayed = parts[4].trim().eq_ignore_ascii_case("true");
        let pid = parts[5].trim().parse::<u32>().ok().filter(|p| *p > 0);
        let path_name = parts.get(6).map(|s| s.trim()).unwrap_or("");

        let state = match raw_state.to_ascii_lowercase().as_str() {
            "running" => ServiceRuntimeState::Running,
            "start pending" | "continue pending" => ServiceRuntimeState::Starting,
            "stop pending" | "pause pending" => ServiceRuntimeState::Stopping,
            "stopped" | "paused" => ServiceRuntimeState::Stopped,
            _ => ServiceRuntimeState::Unknown,
        };
        let (auto_start, auto_start_state) = match start_mode.to_ascii_lowercase().as_str() {
            "auto" | "automatic" => (true, ServiceAutoStartState::Enabled),
            "manual" => (false, ServiceAutoStartState::Manual),
            "disabled" => (false, ServiceAutoStartState::Disabled),
            _ => (false, ServiceAutoStartState::Unknown),
        };
        let raw_state_display = if delayed && auto_start {
            format!("{raw_state} (Delayed Auto)")
        } else {
            raw_state.to_string()
        };

        out.push(HostServiceEntry {
            name: name.to_string(),
            description: (!display_name.is_empty() && display_name != name)
                .then(|| display_name.to_string()),
            manager: "windows_service".into(),
            scope: "system".into(),
            state,
            raw_state: Some(raw_state_display),
            auto_start,
            auto_start_state,
            pid,
            command_or_path: (!path_name.is_empty()).then(|| path_name.to_string()),
            startup_duration_ms: None,
            is_system: is_windows_system_service(name, path_name),
        });
    }
    out
}

pub(super) fn parse_windows_startup(raw: &str) -> Vec<HostServiceEntry> {
    let mut out = Vec::new();
    for line in raw.lines() {
        let parts: Vec<&str> = line.splitn(4, '|').collect();
        if parts.len() < 3 {
            continue;
        }
        let scope = parts[0].trim();
        let name = parts[1].trim();
        let cmd = parts[2].trim();
        let pid = parts
            .get(3)
            .and_then(|s| s.trim().parse::<u32>().ok())
            .filter(|p| *p > 0);
        if name.is_empty() {
            continue;
        }
        let (state, raw_state) = if pid.is_some() {
            (ServiceRuntimeState::Running, Some("running".into()))
        } else {
            (ServiceRuntimeState::Stopped, Some("startup-item".into()))
        };
        out.push(HostServiceEntry {
            name: name.to_string(),
            description: Some(if scope == "system" {
                "Windows 开机启动项 (HKLM / 公共启动目录)".into()
            } else {
                "Windows 登录启动项 (HKCU / 用户启动目录)".into()
            }),
            manager: "windows_startup".into(),
            scope: if scope == "system" { "system" } else { "user" }.into(),
            state,
            raw_state,
            auto_start: true,
            auto_start_state: ServiceAutoStartState::Enabled,
            pid,
            command_or_path: (!cmd.is_empty()).then(|| cmd.to_string()),
            startup_duration_ms: None,
            is_system: false,
        });
    }
    out
}

fn is_windows_system_service(name: &str, path_name: &str) -> bool {
    let n = name.to_ascii_lowercase();
    if matches!(
        n.as_str(),
        "sshd" | "ssh-agent" | "docker" | "com.docker.service" | "tailscale" | "zerotieroneservice"
    ) {
        return false;
    }
    let p = path_name.to_ascii_lowercase();
    p.contains("\\windows\\system32\\")
        || p.contains("\\windows\\syswow64\\")
        || p.contains("\\windows\\servicing\\")
        || p.contains("svchost.exe")
}
