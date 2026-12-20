use std::process::Command;

use portico_protocol::{ConnectPlan, EndpointProbeResult, Host, NetworkPolicy, TerminalApp};

use crate::{CoreError, CoreResult};

pub fn build_ssh_args(
    host: &Host,
    endpoint: &EndpointProbeResult,
    identity_file: Option<&str>,
    working_dir: Option<&str>,
    remote_command: Option<&str>,
) -> Vec<String> {
    build_ssh_args_with_policy(
        host,
        endpoint,
        identity_file,
        working_dir,
        remote_command,
        NetworkPolicy::default(),
    )
}

pub fn build_ssh_args_with_policy(
    host: &Host,
    endpoint: &EndpointProbeResult,
    identity_file: Option<&str>,
    working_dir: Option<&str>,
    remote_command: Option<&str>,
    policy: NetworkPolicy,
) -> Vec<String> {
    let policy = policy.clamped();
    let mut args = vec![
        "-o".into(),
        format!("ConnectTimeout={}", policy.connect_timeout_secs),
    ];

    if policy.keepalive_interval_secs > 0 {
        args.push("-o".into());
        args.push(format!(
            "ServerAliveInterval={}",
            policy.keepalive_interval_secs
        ));
        args.push("-o".into());
        args.push(format!("ServerAliveCountMax={}", policy.keepalive_count_max));
    }

    // Restrict to the explicit identity file when one is provided; when relying on an SSH
    // agent (either Portico's isolated single-key agent or the user's 1Password / system agent),
    // omitting `IdentitiesOnly=yes` allows OpenSSH to offer keys from `SSH_AUTH_SOCK`/`IdentityAgent`.
    if identity_file.is_some() {
        args.push("-o".into());
        args.push("IdentitiesOnly=yes".into());
    }

    // Only apply a shared logical HostKeyAlias when a host has multiple distinct endpoints
    // (e.g. LAN + VPN switching) so single-endpoint hosts reuse existing ~/.ssh/known_hosts cleanly.
    if host.endpoints.len() > 1 {
        args.push("-o".into());
        args.push(format!("HostKeyAlias=portico-{}", host.id));
    }

    if endpoint.port != 22 {
        args.push("-p".into());
        args.push(endpoint.port.to_string());
    }

    if let Some(id_file) = identity_file {
        args.push("-i".into());
        args.push(id_file.to_string());
    }

    if let Some(ref pj) = host.proxy_jump {
        args.push("-J".into());
        args.push(pj.clone());
    }

    args.push(format!("{}@{}", host.username, endpoint.address));

    let path_bootstrap =
        "PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin:$HOME/.orbstack/bin:$HOME/.docker/bin\"";
    let effective_cmd = match (working_dir, remote_command) {
        (Some(dir), Some(cmd)) => Some(format!(
            "sh -c {}",
            shell_quote(&format!(
                "{path_bootstrap}; cd {} && {cmd}",
                shell_quote(dir)
            ))
        )),
        (Some(dir), None) => Some(format!(
            "cd {} && exec ${{SHELL:-/bin/sh}} -l",
            shell_quote(dir)
        )),
        (None, Some(cmd)) => Some(format!(
            "sh -c {}",
            shell_quote(&format!("{path_bootstrap}; {cmd}"))
        )),
        (None, None) => None,
    };

    if let Some(cmd) = effective_cmd {
        args.insert(0, "-t".into());
        args.push(cmd);
    }

    args
}

/// Launches an external OS terminal running `ssh` with zero-disk credential injection.
pub fn launch_external_terminal(
    plan: &ConnectPlan,
    preferred: TerminalApp,
    portico_bin: &str,
    data_dir: &str,
    socket_path: &str,
) -> CoreResult<String> {
    let shell_cmd = compose_shell_invocation(plan, portico_bin, data_dir, socket_path);

    #[cfg(target_os = "macos")]
    {
        launch_macos_terminal(&shell_cmd, preferred)
    }

    #[cfg(target_os = "windows")]
    {
        let _ = (shell_cmd, preferred);
        launch_windows_terminal(plan)
    }

    #[cfg(all(unix, not(target_os = "macos")))]
    {
        launch_linux_terminal(&shell_cmd, preferred)
    }
}

fn compose_shell_invocation(
    plan: &ConnectPlan,
    portico_bin: &str,
    data_dir: &str,
    socket_path: &str,
) -> String {
    let mut parts = Vec::new();
    if let Some(ref sock) = plan.agent_socket {
        parts.push(format!("SSH_AUTH_SOCK={}", shell_quote(sock)));
    }
    if let Some(ref token) = plan.askpass_token {
        parts.push(format!("PORTICO_ASKPASS_TOKEN={}", shell_quote(token)));
        parts.push(format!("PORTICO_DATA_DIR={}", shell_quote(data_dir)));
        parts.push(format!("PORTICO_SOCKET={}", shell_quote(socket_path)));
        parts.push(format!("SSH_ASKPASS={}", shell_quote(portico_bin)));
        parts.push("SSH_ASKPASS_REQUIRE=force".into());
        parts.push("DISPLAY=portico:0".into());
    }
    parts.push("ssh".into());
    for arg in &plan.ssh_args {
        parts.push(shell_quote(arg));
    }
    parts.join(" ")
}

#[cfg(target_os = "macos")]
fn launch_macos_terminal(shell_cmd: &str, preferred: TerminalApp) -> CoreResult<String> {
    let chosen = match preferred {
        TerminalApp::Auto => detect_macos_terminal(),
        other => other,
    };

    match chosen {
        TerminalApp::Ghostty => {
            Command::new("open")
                .args(["-na", "Ghostty", "--args", "-e", "/bin/sh", "-c", shell_cmd])
                .spawn()?;
            Ok("Ghostty".into())
        }
        TerminalApp::ITerm2 => {
            let escaped = applescript_escape(shell_cmd);
            let script = format!(
                r#"tell application "iTerm"
    activate
    create window with default profile command "/bin/sh -c '{escaped}'"
end tell"#
            );
            Command::new("osascript").args(["-e", &script]).spawn()?;
            Ok("iTerm2".into())
        }
        TerminalApp::Kitty => {
            Command::new("open")
                .args(["-na", "kitty", "--args", "/bin/sh", "-c", shell_cmd])
                .spawn()?;
            Ok("Kitty".into())
        }
        _ => {
            let escaped = applescript_escape(shell_cmd);
            let script = format!(
                r#"tell application "Terminal"
    activate
    do script "{escaped}"
end tell"#
            );
            let status = Command::new("osascript").args(["-e", &script]).status()?;
            if !status.success() {
                return Err(CoreError::Ssh("failed to launch macOS Terminal.app".into()));
            }
            Ok("Terminal.app".into())
        }
    }
}

#[cfg(target_os = "macos")]
fn detect_macos_terminal() -> TerminalApp {
    if std::path::Path::new("/Applications/Ghostty.app").exists() {
        TerminalApp::Ghostty
    } else if std::path::Path::new("/Applications/iTerm.app").exists() {
        TerminalApp::ITerm2
    } else {
        TerminalApp::SystemDefault
    }
}

#[cfg(target_os = "windows")]
fn launch_windows_terminal(plan: &ConnectPlan) -> CoreResult<String> {
    let mut cmd = Command::new("wt.exe");
    cmd.arg("new-tab").arg("--").arg("ssh");
    for arg in &plan.ssh_args {
        cmd.arg(arg);
    }
    if cmd.spawn().is_ok() {
        return Ok("Windows Terminal".into());
    }
    Command::new("cmd")
        .args(["/C", "start", "ssh"])
        .args(&plan.ssh_args)
        .spawn()?;
    Ok("cmd.exe".into())
}

#[cfg(all(unix, not(target_os = "macos")))]
fn launch_linux_terminal(shell_cmd: &str, _preferred: TerminalApp) -> CoreResult<String> {
    for (bin, args) in [
        ("x-terminal-emulator", vec!["-e", "/bin/sh", "-c", shell_cmd]),
        ("gnome-terminal", vec!["--", "/bin/sh", "-c", shell_cmd]),
        ("konsole", vec!["-e", "/bin/sh", "-c", shell_cmd]),
        ("alacritty", vec!["-e", "/bin/sh", "-c", shell_cmd]),
    ] {
        if Command::new(bin).args(&args).spawn().is_ok() {
            return Ok(bin.into());
        }
    }
    Err(CoreError::Ssh("no supported Linux terminal emulator found".into()))
}

pub fn shell_quote(s: &str) -> String {
    if s.is_empty() {
        return "''".into();
    }
    if s.bytes()
        .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'@' | b'%' | b'+' | b'=' | b':' | b',' | b'.' | b'/' | b'-' | b'_'))
    {
        return s.to_string();
    }
    format!("'{}'", s.replace('\'', "'\\''"))
}

#[cfg(target_os = "macos")]
fn applescript_escape(s: &str) -> String {
    s.replace('\\', "\\\\").replace('"', "\\\"")
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::Utc;
    use portico_protocol::{AuthRef, Endpoint, HostProfile, ProbePolicy};
    use uuid::Uuid;

    #[test]
    fn build_ssh_args_bootstraps_macos_tool_paths_for_remote_commands() {
        let ep = Endpoint::new("LAN", "192.168.1.50", 22, 0);
        let ep_id = ep.id;
        let now = Utc::now();
        let host = Host {
            id: Uuid::new_v4(),
            name: "workstation".into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: HostProfile::default(),
            endpoints: vec![ep],
            username: "dev".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            fingerprint: None,
            probe_policy: ProbePolicy::default(),
            created_at: now,
            updated_at: now,
        };
        let probe = EndpointProbeResult {
            endpoint_id: ep_id,
            label: "LAN".into(),
            address: "192.168.1.50".into(),
            port: 22,
            priority: 0,
            locked: false,
            reachable: true,
            rtt_ms: Some(3),
            ssh_banner: None,
            error: None,
        };

        let args = build_ssh_args(
            &host,
            &probe,
            None,
            None,
            Some("docker logs --tail 100 -f termix"),
        );
        assert_eq!(args.first().map(String::as_str), Some("-t"));
        // Without an explicit identity file, allow system / 1Password SSH agents to authenticate.
        assert!(!args.iter().any(|a| a == "IdentitiesOnly=yes"));
        let args_with_key = build_ssh_args(
            &host,
            &probe,
            Some("/tmp/id_ed25519"),
            None,
            None,
        );
        assert!(args_with_key.iter().any(|a| a == "IdentitiesOnly=yes"));
        let remote = args.last().expect("remote command");
        assert!(remote.starts_with("sh -c "));
        assert!(remote.contains("/opt/homebrew/bin"));
        assert!(remote.contains("$HOME/.orbstack/bin"));
        assert!(remote.contains("docker logs --tail 100 -f termix"));
    }

    #[test]
    fn build_ssh_args_respects_custom_network_policy() {
        let ep = Endpoint::new("LAN", "192.168.1.50", 22, 0);
        let ep_id = ep.id;
        let now = Utc::now();
        let host = Host {
            id: Uuid::new_v4(),
            name: "workstation".into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: HostProfile::default(),
            endpoints: vec![ep],
            username: "dev".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            fingerprint: None,
            probe_policy: ProbePolicy::default(),
            created_at: now,
            updated_at: now,
        };
        let probe = EndpointProbeResult {
            endpoint_id: ep_id,
            label: "LAN".into(),
            address: "192.168.1.50".into(),
            port: 22,
            priority: 0,
            locked: false,
            reachable: true,
            rtt_ms: Some(3),
            ssh_banner: None,
            error: None,
        };

        let disabled_ka = build_ssh_args_with_policy(
            &host,
            &probe,
            None,
            None,
            None,
            NetworkPolicy {
                probe_timeout_ms: 2500,
                connect_timeout_secs: 15,
                keepalive_interval_secs: 0,
                keepalive_count_max: 5,
            },
        );
        assert!(disabled_ka.iter().any(|a| a == "ConnectTimeout=15"));
        assert!(!disabled_ka.iter().any(|a| a.starts_with("ServerAliveInterval=")));

        let custom_ka = build_ssh_args_with_policy(
            &host,
            &probe,
            None,
            None,
            None,
            NetworkPolicy {
                probe_timeout_ms: 1200,
                connect_timeout_secs: 7,
                keepalive_interval_secs: 45,
                keepalive_count_max: 4,
            },
        );
        assert!(custom_ka.iter().any(|a| a == "ConnectTimeout=7"));
        assert!(custom_ka.iter().any(|a| a == "ServerAliveInterval=45"));
        assert!(custom_ka.iter().any(|a| a == "ServerAliveCountMax=4"));
    }
}
