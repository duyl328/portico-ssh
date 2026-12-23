use std::process::Command;

use portico_protocol::{ConnectPlan, EndpointProbeResult, Host, NetworkPolicy, TerminalApp};

use crate::{CoreError, CoreResult};

/// Deterministic OpenSSH authentication lock chosen by Portico's control plane.
///
/// Every variant translates into explicit `-o ...` command-line flags (which take precedence over
/// `~/.ssh/config`, including `Host * IdentityAgent <1password>`) so OpenSSH strictly tries ONLY
/// the credential Portico selected instead of spraying 10+ unrelated keys and hitting `MaxAuthTries`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SshAuthDirective {
    /// Force OpenSSH to authenticate ONLY via Portico's isolated single-key SSH agent socket.
    PorticoAgent { socket_path: String },
    /// Force OpenSSH to authenticate ONLY via a specific local private key file (no agent fallback).
    ExplicitKeyFile { path: String },
    /// Force OpenSSH to authenticate ONLY via password/keyboard-interactive (no pubkey or agent attempts).
    PasswordOnly,
    /// Force OpenSSH to authenticate ONLY via a specific external SSH agent explicitly chosen by
    /// Portico's ordered fallback cascade (e.g., system agent or 1Password after Portico keys failed).
    ExternalAgent { socket_path: String },
    /// Leave authentication method selection unlocked (only used when no deterministic tier matched).
    Unrestricted,
}

/// Formats a filesystem/socket path for OpenSSH `-o Key=Value` options.
/// OpenSSH parses `-o` values using config-file token rules, so paths containing whitespace
/// (such as macOS `~/Library/Application Support/...`) MUST be double-quoted inside the option string.
pub fn format_ssh_option_path(path: &str) -> String {
    if path.chars().any(char::is_whitespace) {
        let escaped = path.replace('\\', "\\\\").replace('"', "\\\"");
        format!("\"{escaped}\"")
    } else {
        path.to_string()
    }
}

/// Prepends deterministic OpenSSH `-o` authentication lock flags onto `args` (preserving a leading
/// `-t` flag when present). Because command-line `-o` options win over `~/.ssh/config` (first-match
/// semantics), this prevents `Host * IdentityAgent` or default `~/.ssh/id_*` files from hijacking
/// Portico's chosen credential.
pub fn apply_auth_directive(args: &mut Vec<String>, directive: &SshAuthDirective) {
    let insert_at = usize::from(args.first().map(String::as_str) == Some("-t"));
    let prefix: Vec<String> = match directive {
        SshAuthDirective::PorticoAgent { socket_path }
        | SshAuthDirective::ExternalAgent { socket_path } => vec![
            "-o".into(),
            format!("IdentityAgent={}", format_ssh_option_path(socket_path)),
            "-o".into(),
            "IdentityFile=none".into(),
            "-o".into(),
            "IdentitiesOnly=no".into(),
            "-o".into(),
            "PreferredAuthentications=publickey".into(),
        ],
        SshAuthDirective::ExplicitKeyFile { .. } => {
            let mut flags = vec!["-o".into(), "IdentityAgent=none".into()];
            if !args.iter().any(|a| a == "IdentitiesOnly=yes") {
                flags.push("-o".into());
                flags.push("IdentitiesOnly=yes".into());
            }
            flags.push("-o".into());
            flags.push("PreferredAuthentications=publickey".into());
            flags
        }
        SshAuthDirective::PasswordOnly => vec![
            "-o".into(),
            "IdentityAgent=none".into(),
            "-o".into(),
            "PubkeyAuthentication=no".into(),
            "-o".into(),
            "PreferredAuthentications=password,keyboard-interactive".into(),
        ],
        SshAuthDirective::Unrestricted => Vec::new(),
    };
    if !prefix.is_empty() {
        args.splice(insert_at..insert_at, prefix);
    }
}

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

/// Sanitizes a logical `tmux` session name to safe `[A-Za-z0-9_-]` characters.
pub fn sanitize_tmux_session_name(raw: &str) -> String {
    let cleaned: String = raw
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '-' || *c == '_')
        .take(40)
        .collect();
    if cleaned.is_empty() {
        "portico-main".to_string()
    } else {
        cleaned
    }
}

/// Builds a self-healing POSIX interactive shell wrapper backed by `tmux`:
/// - Re-attaches to `session_name` if already running (surviving public-network drops & laptop sleep).
/// - Configures mouse scroll, 50k history, and `xterm-256color`.
/// - When `idle_ttl_mins > 0`, sweeps expired detached `portico-*` sessions AND installs a
///   `client-detached` idle reaper hook so forgotten detached sessions auto-destroy after `idle_ttl_mins`
///   of inactivity (zero remote cron or helper binary required).
/// - Gracefully falls back to a normal login shell when `tmux` is not installed on the target host.
pub fn build_tmux_persistent_command(
    session_name: &str,
    working_dir: Option<&str>,
    idle_ttl_mins: u64,
) -> String {
    let safe_name = sanitize_tmux_session_name(session_name);
    let ttl_secs = idle_ttl_mins.saturating_mul(60);
    let cd_flag = working_dir
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|d| format!(" -c {}", shell_quote(d)))
        .unwrap_or_default();
    let fallback = match working_dir.map(str::trim).filter(|s| !s.is_empty()) {
        Some(d) => format!("cd {} 2>/dev/null || true; exec \"${{SHELL:-/bin/sh}}\" -l", shell_quote(d)),
        None => "exec \"${SHELL:-/bin/sh}\" -l".to_string(),
    };

    let sweep_and_hook = if ttl_secs > 0 {
        // 1) Sweep any detached portico-* sessions already past idle TTL.
        // 2) Install a client-detached hook that sleeps TTL seconds and kills this session
        //    ONLY if it is still detached (attached==0) AND idle >= TTL seconds.
        format!(
            "NOW=$(date +%s); \
             tmux list-sessions -F '#{{session_name}} #{{session_attached}} #{{session_activity}}' 2>/dev/null | \
             while read -r SN ATT ACT; do \
               case \"$SN\" in portico-*) \
                 if [ \"$ATT\" = \"0\" ] && [ $((NOW - ACT)) -ge {ttl_secs} ]; then \
                   tmux kill-session -t \"$SN\" 2>/dev/null || true; \
                 fi ;; \
               esac; \
             done; \
             tmux has-session -t \"{safe_name}\" 2>/dev/null || tmux new-session -d -s \"{safe_name}\"{cd_flag}; \
             tmux set-option -t \"{safe_name}\" mouse on >/dev/null 2>&1 || true; \
             tmux set-option -t \"{safe_name}\" history-limit 50000 >/dev/null 2>&1 || true; \
             tmux set-option -t \"{safe_name}\" default-terminal xterm-256color >/dev/null 2>&1 || true; \
             tmux set-hook -t \"{safe_name}\" client-detached \"run-shell -b 'sleep {ttl_secs}; INFO=\\$(tmux display-message -p -t {safe_name} \\\"#{{session_attached}} #{{session_activity}}\\\" 2>/dev/null || exit 0); ATT=\\${{INFO%% *}}; ACT=\\${{INFO#* }}; NOW=\\$(date +%s); if [ \\\"\\$ATT\\\" = \\\"0\\\" ] && [ \\$((NOW - ACT)) -ge {ttl_secs} ]; then tmux kill-session -t {safe_name} 2>/dev/null || true; fi'\" >/dev/null 2>&1 || true; \
             exec tmux attach-session -t \"{safe_name}\""
        )
    } else {
        format!(
            "tmux has-session -t \"{safe_name}\" 2>/dev/null || tmux new-session -d -s \"{safe_name}\"{cd_flag}; \
             tmux set-option -t \"{safe_name}\" mouse on >/dev/null 2>&1 || true; \
             tmux set-option -t \"{safe_name}\" history-limit 50000 >/dev/null 2>&1 || true; \
             tmux set-option -t \"{safe_name}\" default-terminal xterm-256color >/dev/null 2>&1 || true; \
             tmux set-hook -u -t \"{safe_name}\" client-detached >/dev/null 2>&1 || true; \
             exec tmux attach-session -t \"{safe_name}\""
        )
    };

    let body = format!(
        "PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin:$HOME/.local/bin\"; export PATH; \
         if command -v tmux >/dev/null 2>&1; then \
           {sweep_and_hook}; \
         else \
           {fallback}; \
         fi"
    );
    format!("sh -c {}", shell_quote(&body))
}

#[allow(clippy::too_many_arguments)]
pub fn build_ssh_args_with_options(
    host: &Host,
    endpoint: &EndpointProbeResult,
    identity_file: Option<&str>,
    working_dir: Option<&str>,
    remote_command: Option<&str>,
    policy: NetworkPolicy,
    force_host_key_alias: bool,
) -> Vec<String> {
    build_ssh_args_full(
        host,
        endpoint,
        identity_file,
        working_dir,
        remote_command,
        policy,
        force_host_key_alias,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn build_ssh_args_full(
    host: &Host,
    endpoint: &EndpointProbeResult,
    identity_file: Option<&str>,
    working_dir: Option<&str>,
    remote_command: Option<&str>,
    policy: NetworkPolicy,
    force_host_key_alias: bool,
    tmux_session: Option<&str>,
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
    // so OpenSSH `~/.ssh/known_hosts` never collides between them. Also disable `CheckHostIP` so
    // an existing raw-IP entry in `~/.ssh/known_hosts` does not trigger a false conflict, and use
    // `accept-new` when Portico has already pinned the device's SSH fingerprint.
    if host.endpoints.len() > 1 || force_host_key_alias {
        args.push("-o".into());
        args.push(format!("HostKeyAlias=portico-{}", host.id));
        args.push("-o".into());
        args.push("CheckHostIP=no".into());
        if host.fingerprint.is_some() {
            args.push("-o".into());
            args.push("StrictHostKeyChecking=accept-new".into());
        }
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
    let effective_cmd = if let (Some(sess), None) = (tmux_session, remote_command) {
        Some(build_tmux_persistent_command(
            sess,
            working_dir,
            policy.tmux_idle_ttl_mins,
        ))
    } else {
        match (working_dir, remote_command) {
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
        }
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
        let _ = shell_cmd;
        launch_windows_terminal(plan, preferred, portico_bin, data_dir, socket_path)
    }

    #[cfg(all(unix, not(target_os = "macos")))]
    {
        launch_linux_terminal(&shell_cmd, preferred)
    }
}

/// Launches an external OS terminal for tracked AI handover: as soon as the remote command exits,
/// reports its exit code (or cancellation if the window is closed early) back to `porticod` via
/// `portico approval complete-handover`, allowing the waiting MCP/RPC tool call to resume cleanly.
pub fn launch_external_terminal_for_handover(
    plan: &ConnectPlan,
    preferred: TerminalApp,
    portico_bin: &str,
    data_dir: &str,
    socket_path: &str,
    approval_id: &str,
) -> CoreResult<String> {
    let ssh_cmd = compose_shell_invocation(plan, portico_bin, data_dir, socket_path);
    let wrapped = compose_handover_shell_wrapper(
        &ssh_cmd,
        portico_bin,
        data_dir,
        socket_path,
        approval_id,
    );

    #[cfg(target_os = "macos")]
    {
        launch_macos_terminal(&wrapped, preferred)
    }

    #[cfg(target_os = "windows")]
    {
        let _ = wrapped;
        launch_windows_terminal(plan, preferred, portico_bin, data_dir, socket_path)
    }

    #[cfg(all(unix, not(target_os = "macos")))]
    {
        launch_linux_terminal(&wrapped, preferred)
    }
}

/// Composes the POSIX shell wrapper used inside macOS/Linux external terminals for tracked handover.
/// Reports exit code immediately upon SSH command completion (or `--cancelled` on early window close),
/// then pauses on `/dev/tty` so the user can inspect terminal output before closing the window.
pub fn compose_handover_shell_wrapper(
    ssh_cmd: &str,
    portico_bin: &str,
    data_dir: &str,
    socket_path: &str,
    approval_id: &str,
) -> String {
    let bin_q = shell_quote(portico_bin);
    let dir_q = shell_quote(data_dir);
    let sock_q = shell_quote(socket_path);
    let id_q = shell_quote(approval_id);
    format!(
        "_portico_reported=0\n\
         _portico_report() {{\n\
           [ \"$_portico_reported\" = \"1\" ] && return\n\
           _portico_reported=1\n\
           PORTICO_DATA_DIR={dir_q} PORTICO_SOCKET={sock_q} {bin_q} approval complete-handover {id_q} \"$@\" >/dev/null 2>&1 || true\n\
         }}\n\
         trap '_portico_report --cancelled; exit 130' HUP INT TERM\n\
         {ssh_cmd}\n\
         _handover_rc=$?\n\
         _portico_report --exit-code \"$_handover_rc\"\n\
         printf '\\n✓ 已将执行结果 (exit=%s) 交还给 AI，Agent 已自动继续。\\n  按回车关闭此窗口，或直接切回对话… ' \"$_handover_rc\"\n\
         read -r _ </dev/tty 2>/dev/null || true"
    )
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

/// Builds a self-deleting Windows `.cmd` launcher script that injects zero-disk SSH agent
/// and askpass environment variables even when Windows Terminal (`wt.exe`) opens a tab inside
/// an already-running process.
pub fn compose_windows_cmd_script(
    plan: &ConnectPlan,
    portico_bin: &str,
    data_dir: &str,
    socket_path: &str,
) -> String {
    let mut lines = vec!["@echo off".to_string(), "setlocal".to_string()];
    if let Some(ref sock) = plan.agent_socket {
        lines.push(format!("set \"SSH_AUTH_SOCK={}\"", escape_cmd_value(sock)));
    }
    if let Some(ref token) = plan.askpass_token {
        lines.push(format!(
            "set \"PORTICO_ASKPASS_TOKEN={}\"",
            escape_cmd_value(token)
        ));
        lines.push(format!(
            "set \"PORTICO_DATA_DIR={}\"",
            escape_cmd_value(data_dir)
        ));
        lines.push(format!(
            "set \"PORTICO_SOCKET={}\"",
            escape_cmd_value(socket_path)
        ));
        lines.push(format!(
            "set \"SSH_ASKPASS={}\"",
            escape_cmd_value(portico_bin)
        ));
        lines.push("set \"SSH_ASKPASS_REQUIRE=force\"".to_string());
        lines.push("set \"DISPLAY=portico:0\"".to_string());
    }
    let mut ssh_parts = vec!["ssh".to_string()];
    for arg in &plan.ssh_args {
        ssh_parts.push(cmd_quote(arg));
    }
    lines.push(ssh_parts.join(" "));
    lines.push("set \"_RC=%ERRORLEVEL%\"".to_string());
    lines.push("endlocal & del /q \"%~f0\" >nul 2>&1 & exit /b %_RC%".to_string());
    lines.join("\r\n") + "\r\n"
}

fn escape_cmd_value(s: &str) -> String {
    s.replace('%', "%%").replace('"', "\"\"")
}

fn cmd_quote(s: &str) -> String {
    if s.is_empty() {
        return "\"\"".into();
    }
    if s.bytes().all(|b| {
        b.is_ascii_alphanumeric()
            || matches!(
                b,
                b'@' | b'+' | b'=' | b':' | b',' | b'.' | b'/' | b'\\' | b'-' | b'_'
            )
    }) {
        return s.to_string();
    }
    format!("\"{}\"", s.replace('"', "\\\""))
}

#[cfg(target_os = "windows")]
fn resolve_windows_terminal_exe() -> Option<std::path::PathBuf> {
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        let candidate = std::path::PathBuf::from(local)
            .join("Microsoft")
            .join("WindowsApps")
            .join("wt.exe");
        if candidate.is_file() {
            return Some(candidate);
        }
    }
    Some(std::path::PathBuf::from("wt.exe"))
}

#[cfg(target_os = "windows")]
fn launch_windows_terminal(
    plan: &ConnectPlan,
    preferred: TerminalApp,
    portico_bin: &str,
    data_dir: &str,
    socket_path: &str,
) -> CoreResult<String> {
    let script_path = std::env::temp_dir().join(format!(
        "portico-ssh-{}.cmd",
        uuid::Uuid::new_v4()
    ));
    let content = compose_windows_cmd_script(plan, portico_bin, data_dir, socket_path);
    std::fs::write(&script_path, content)?;
    let script_str = script_path.to_string_lossy().to_string();
    let tab_title = format!("Portico - {}", plan.host_name);

    let try_wt = || -> Option<String> {
        let wt_exe = resolve_windows_terminal_exe()?;
        let spawned = Command::new(&wt_exe)
            .args(["new-tab", "--title", &tab_title, "cmd.exe", "/c", &script_str])
            .spawn();
        if spawned.is_ok() {
            Some("Windows Terminal".into())
        } else {
            None
        }
    };

    if matches!(preferred, TerminalApp::Auto | TerminalApp::WindowsTerminal) {
        if let Some(used) = try_wt() {
            return Ok(used);
        }
    }

    // Try modern cross-platform terminals if installed on Windows
    let extra_candidates: &[(&str, Vec<&str>)] = &[
        ("wezterm", vec!["start", "--", "cmd.exe", "/c", &script_str]),
        ("alacritty", vec!["-e", "cmd.exe", "/c", &script_str]),
    ];
    for (bin, args) in extra_candidates {
        if Command::new(bin).args(args).spawn().is_ok() {
            return Ok((*bin).into());
        }
    }

    if !matches!(preferred, TerminalApp::Auto | TerminalApp::WindowsTerminal) {
        if let Some(used) = try_wt() {
            return Ok(used);
        }
    }

    if Command::new("cmd.exe")
        .args(["/c", "start", &tab_title, "cmd.exe", "/c", &script_str])
        .spawn()
        .is_ok()
    {
        return Ok("cmd.exe".into());
    }

    let _ = std::fs::remove_file(&script_path);
    Err(CoreError::Ssh(
        "failed to launch Windows Terminal or cmd.exe".into(),
    ))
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
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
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
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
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
                ..NetworkPolicy::default()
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
                ..NetworkPolicy::default()
            },
        );
        assert!(custom_ka.iter().any(|a| a == "ConnectTimeout=7"));
        assert!(custom_ka.iter().any(|a| a == "ServerAliveInterval=45"));
        assert!(custom_ka.iter().any(|a| a == "ServerAliveCountMax=4"));
    }

    #[test]
    fn compose_windows_cmd_script_injects_agent_and_askpass_env() {
        let ep = Endpoint::new("LAN", "10.0.0.5", 22, 0);
        let plan = ConnectPlan {
            host_id: Uuid::new_v4(),
            host_name: "prod-box".into(),
            username: "dev".into(),
            endpoint: EndpointProbeResult {
                endpoint_id: ep.id,
                label: "LAN".into(),
                address: "10.0.0.5".into(),
                port: 22,
                priority: 0,
                locked: false,
                reachable: true,
                rtt_ms: Some(4),
                ssh_banner: None,
                error: None,
            },
            host_key_alias: "portico-test".into(),
            identity_file: None,
            proxy_jump: None,
            ssh_args: vec![
                "-o".into(),
                "ConnectTimeout=10".into(),
                "dev@10.0.0.5".into(),
            ],
            agent_socket: Some(r"\\.\pipe\portico-ag-123".into()),
            askpass_token: Some("tok_abc".into()),
            tmux_session: None,
        };

        let script = compose_windows_cmd_script(
            &plan,
            r"C:\Program Files\Portico\portico.exe",
            r"C:\Users\dev\AppData\Local\portico\portico\data",
            r"\\.\pipe\portico-daemon-1234",
        );
        assert!(script.contains(r#"set "SSH_AUTH_SOCK=\\.\pipe\portico-ag-123""#));
        assert!(script.contains(r#"set "PORTICO_ASKPASS_TOKEN=tok_abc""#));
        assert!(script.contains(r#"set "SSH_ASKPASS=C:\Program Files\Portico\portico.exe""#));
        assert!(script.contains(r#"set "SSH_ASKPASS_REQUIRE=force""#));
        assert!(script.contains("ssh -o ConnectTimeout=10 dev@10.0.0.5"));
        assert!(script.contains(r#"del /q "%~f0""#));
    }

    #[test]
    fn build_ssh_args_isolates_known_hosts_for_shared_ip_devices() {
        let ep = Endpoint::new("LAN", "192.168.8.1", 22, 0);
        let ep_id = ep.id;
        let now = Utc::now();
        let host = Host {
            id: Uuid::new_v4(),
            name: "mt6000-2".into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: HostProfile::default(),
            endpoints: vec![ep],
            username: "root".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            fingerprint: Some("SHA256:wWi7W4SJS8mmb3ttlo2ITnA7YjgCzSldsvsZlLq4d00".into()),
            probe_policy: ProbePolicy::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
            created_at: now,
            updated_at: now,
        };
        let probe = EndpointProbeResult {
            endpoint_id: ep_id,
            label: "LAN".into(),
            address: "192.168.8.1".into(),
            port: 22,
            priority: 0,
            locked: false,
            reachable: true,
            rtt_ms: Some(3),
            ssh_banner: Some("SSH-2.0-dropbear".into()),
            error: None,
        };

        let args = build_ssh_args_with_options(
            &host,
            &probe,
            None,
            None,
            None,
            NetworkPolicy::default(),
            true,
        );
        assert!(args.iter().any(|a| a == &format!("HostKeyAlias=portico-{}", host.id)));
        assert!(args.iter().any(|a| a == "CheckHostIP=no"));
        assert!(args.iter().any(|a| a == "StrictHostKeyChecking=accept-new"));
    }

    #[test]
    fn apply_auth_directive_locks_single_channel_and_quotes_spaces() {
        let ep = Endpoint::new("Public", "14.137.229.75", 22, 0);
        let ep_id = ep.id;
        let now = Utc::now();
        let host = Host {
            id: Uuid::new_v4(),
            name: "gomami-jp".into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: HostProfile::default(),
            endpoints: vec![ep],
            username: "root".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            fingerprint: None,
            probe_policy: ProbePolicy::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
            created_at: now,
            updated_at: now,
        };
        let probe = EndpointProbeResult {
            endpoint_id: ep_id,
            label: "Public".into(),
            address: "14.137.229.75".into(),
            port: 22,
            priority: 0,
            locked: false,
            reachable: true,
            rtt_ms: Some(2),
            ssh_banner: None,
            error: None,
        };

        // 1. Portico isolated single-key agent with `Application Support` space in path
        let mut vault_args = build_ssh_args(&host, &probe, None, None, Some("uptime"));
        let mac_sock = "/tmp/Application Support/io.portico.portico/agents/sample.sock";
        apply_auth_directive(
            &mut vault_args,
            &SshAuthDirective::PorticoAgent {
                socket_path: mac_sock.into(),
            },
        );
        assert_eq!(vault_args.first().map(String::as_str), Some("-t"));
        assert!(vault_args.iter().any(|a| a == &format!("IdentityAgent=\"{mac_sock}\"")));
        assert!(vault_args.iter().any(|a| a == "IdentityFile=none"));
        assert!(vault_args.iter().any(|a| a == "IdentitiesOnly=no"));
        assert!(vault_args.iter().any(|a| a == "PreferredAuthentications=publickey"));

        // 2. Explicit local key file disables all agents (including 1Password)
        let mut key_args = build_ssh_args(&host, &probe, Some("/tmp/id_ed25519"), None, None);
        apply_auth_directive(
            &mut key_args,
            &SshAuthDirective::ExplicitKeyFile {
                path: "/tmp/id_ed25519".into(),
            },
        );
        assert!(key_args.iter().any(|a| a == "IdentityAgent=none"));
        assert_eq!(key_args.iter().filter(|a| a.as_str() == "IdentitiesOnly=yes").count(), 1);
        assert!(key_args.iter().any(|a| a == "PreferredAuthentications=publickey"));

        // 3. Password-only disables agents and pubkey completely
        let mut pw_args = build_ssh_args(&host, &probe, None, None, None);
        apply_auth_directive(&mut pw_args, &SshAuthDirective::PasswordOnly);
        assert!(pw_args.iter().any(|a| a == "IdentityAgent=none"));
        assert!(pw_args.iter().any(|a| a == "PubkeyAuthentication=no"));
        assert!(pw_args.iter().any(|a| a == "PreferredAuthentications=password,keyboard-interactive"));
    }

    #[test]
    fn composes_handover_shell_wrapper_with_completion_and_cancel_trap() {
        let script = compose_handover_shell_wrapper(
            "ssh root@10.0.0.2 'sudo uptime'",
            "/usr/local/bin/portico",
            "/tmp/portico data",
            "/tmp/portico data/porticod.sock",
            "11111111-2222-3333-4444-555555555555",
        );
        assert!(script.contains("trap '_portico_report --cancelled; exit 130' HUP INT TERM"));
        assert!(script.contains("ssh root@10.0.0.2 'sudo uptime'"));
        assert!(script.contains("approval complete-handover"));
        assert!(script.contains("11111111-2222-3333-4444-555555555555"));
        assert!(script.contains("--exit-code \"$_handover_rc\""));
        assert!(script.contains("PORTICO_DATA_DIR='/tmp/portico data'"));
        assert!(script.contains("PORTICO_SOCKET='/tmp/portico data/porticod.sock'"));
    }

    #[test]
    fn tmux_persistent_mode_defaults_off_and_builds_idle_ttl_reaper_and_fallback() {
        let default_policy = NetworkPolicy::default();
        assert!(!default_policy.persistent_terminal_tmux, "tmux mode must default OFF");
        assert_eq!(default_policy.tmux_idle_ttl_mins, 480);

        let with_ttl = build_tmux_persistent_command("portico-1234abcd;rm", Some("/srv/app"), 480);
        assert!(with_ttl.contains("portico-1234abcdrm"));
        assert!(!with_ttl.contains(";rm"));
        assert!(with_ttl.contains("command -v tmux"));
        assert!(with_ttl.contains("mouse on"));
        assert!(with_ttl.contains("client-detached"));
        assert!(with_ttl.contains("28800")); // 480 * 60 seconds
        assert!(with_ttl.contains("-c"));
        assert!(with_ttl.contains("exec \"${SHELL:-/bin/sh}\" -l"));

        let no_ttl = build_tmux_persistent_command("portico-keep", None, 0);
        assert!(no_ttl.contains("set-hook -u -t \"portico-keep\" client-detached"));
        assert!(!no_ttl.contains("kill-session"));
    }
}
