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
    build_ssh_args_with_options(
        host,
        endpoint,
        identity_file,
        working_dir,
        remote_command,
        policy,
        false,
    )
}

pub fn build_ssh_args_with_options(
    host: &Host,
    endpoint: &EndpointProbeResult,
    identity_file: Option<&str>,
    working_dir: Option<&str>,
    remote_command: Option<&str>,
    policy: NetworkPolicy,
    force_host_key_alias: bool,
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

    // Apply a logical per-host HostKeyAlias when a host has multiple endpoints OR when multiple
    // distinct devices share the same LAN IP:port (e.g. home & office routers both at 192.168.8.1)
    // so OpenSSH `~/.ssh/known_hosts` never collides between them.
    if host.endpoints.len() > 1 || force_host_key_alias {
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

    // Write a self-deleting 0700 `.command` script so complex nested quotes (`sudo`, handover banners,
    // `SSH_AUTH_SOCK`) never break AppleScript string escaping and never require macOS Automation TCC.
    let script_path = write_macos_launch_script(shell_cmd)?;

    let (app_label, status) = match chosen {
        TerminalApp::Ghostty => (
            "Ghostty",
            Command::new("open")
                .args(["-na", "Ghostty", "--args", "-e"])
                .arg(&script_path)
                .status()?,
        ),
        TerminalApp::ITerm2 => (
            "iTerm2",
            Command::new("open")
                .args(["-a", "iTerm"])
                .arg(&script_path)
                .status()?,
        ),
        TerminalApp::Kitty => (
            "Kitty",
            Command::new("open")
                .args(["-na", "kitty", "--args"])
                .arg(&script_path)
                .status()?,
        ),
        _ => (
            "Terminal.app",
            Command::new("open")
                .args(["-a", "Terminal"])
                .arg(&script_path)
                .status()?,
        ),
    };

    if !status.success() {
        let _ = std::fs::remove_file(&script_path);
        return Err(CoreError::Ssh(format!(
            "failed to launch macOS {app_label}"
        )));
    }
    Ok(app_label.into())
}

#[cfg(target_os = "macos")]
fn write_macos_launch_script(shell_cmd: &str) -> CoreResult<std::path::PathBuf> {
    use std::os::unix::fs::PermissionsExt;

    let script_path = std::env::temp_dir().join(format!(
        "portico-ssh-{}.command",
        uuid::Uuid::new_v4()
    ));
    let content = format!("#!/bin/sh\nrm -f \"$0\"\n{shell_cmd}\n");
    std::fs::write(&script_path, content)?;
    std::fs::set_permissions(&script_path, std::fs::Permissions::from_mode(0o700))?;
    Ok(script_path)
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
fn launch_linux_terminal(shell_cmd: &str, preferred: TerminalApp) -> CoreResult<String> {
    let mut candidates: Vec<(&str, Vec<&str>)> = Vec::new();
    match preferred {
        TerminalApp::Ghostty => {
            candidates.push(("ghostty", vec!["-e", "/bin/sh", "-c", shell_cmd]));
        }
        TerminalApp::Kitty => {
            candidates.push(("kitty", vec!["/bin/sh", "-c", shell_cmd]));
        }
        _ => {}
    }

    candidates.extend([
        ("ptyxis", vec!["--", "/bin/sh", "-c", shell_cmd]),
        ("kgx", vec!["--", "/bin/sh", "-c", shell_cmd]),
        ("ghostty", vec!["-e", "/bin/sh", "-c", shell_cmd]),
        ("kitty", vec!["/bin/sh", "-c", shell_cmd]),
        ("wezterm", vec!["start", "--", "/bin/sh", "-c", shell_cmd]),
        ("foot", vec!["/bin/sh", "-c", shell_cmd]),
        ("gnome-terminal", vec!["--", "/bin/sh", "-c", shell_cmd]),
        ("konsole", vec!["-e", "/bin/sh", "-c", shell_cmd]),
        ("xfce4-terminal", vec!["-x", "/bin/sh", "-c", shell_cmd]),
        ("alacritty", vec!["-e", "/bin/sh", "-c", shell_cmd]),
        ("x-terminal-emulator", vec!["-e", "/bin/sh", "-c", shell_cmd]),
        ("xterm", vec!["-e", "/bin/sh", "-c", shell_cmd]),
    ]);

    for (bin, args) in candidates {
        if Command::new(bin).args(&args).spawn().is_ok() {
            return Ok(bin.into());
        }
    }
    Err(CoreError::Ssh(
        "no supported Linux terminal emulator found (tried ptyxis, kgx, ghostty, kitty, wezterm, foot, gnome-terminal, konsole, xfce4-terminal, alacritty, x-terminal-emulator, xterm)".into(),
    ))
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
