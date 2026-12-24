use std::io::{self, Write};
use std::process::Command;

use portico_protocol::ApprovalRecord;

use crate::{CoreError, CoreResult};

/// Outcome chosen by the human user in a lightweight native OS popup or TTY prompt.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NativePromptDecision {
    /// Approve the AI agent to execute the command via Portico.
    Approve,
    /// Reject AI execution and hand over directly to an interactive SSH terminal (ideal for `sudo`/passwords).
    Handover,
    /// Reject the request outright.
    Reject,
    /// User dismissed/cancelled without deciding (keeps approval pending).
    Cancelled,
}

/// Returns true when a command is likely to prompt interactively for a password or privilege escalation.
pub fn command_likely_needs_password(command: &str) -> bool {
    let lower = command.to_ascii_lowercase();
    for seg in lower.split([';', '|', '&', '\n']) {
        let first = seg
            .split_whitespace()
            .find(|tok| !tok.contains('='))
            .unwrap_or("");
        let base = first.rsplit('/').next().unwrap_or(first);
        if matches!(base, "sudo" | "su" | "passwd" | "pkexec" | "doas") {
            return true;
        }
    }
    false
}

/// Wraps a pending command for interactive terminal handover so the human user sees the exact
/// command, enters any `sudo` password directly into the remote TTY, sees the exit code, and
/// remains in an interactive shell afterwards.
pub fn build_handover_remote_command(command: &str) -> String {
    let preview = command.replace('\n', " ");
    let quoted_preview = single_quote(&preview);
    format!(
        "printf '\\n=== [Portico 终端接管 / Terminal Handover] ===\\nCommand: %s\\n(密码仅在你的 SSH 终端内输入，不会经过 AI 或日志)\\n==============================================\\n\\n' {quoted_preview}; \
         {command}; \
         _rc=$?; \
         printf '\\n--- [Portico Handover 完成 | exit=%s] ---\\n' \"$_rc\"; \
         exec \"${{SHELL:-/bin/sh}}\" -l"
    )
}

/// Wraps a pending command for tracked interactive terminal handover where the remote command
/// preserves `cwd` (if any) and exits cleanly with `$_rc` so Portico's local terminal wrapper
/// can report completion immediately back to the waiting AI agent without interrupting its turn.
pub fn build_tracked_handover_remote_command(command: &str, cwd: Option<&str>) -> String {
    let preview = command.replace('\n', " ");
    let quoted_preview = single_quote(&preview);
    let clean_cwd = cwd.map(str::trim).filter(|s| !s.is_empty());
    let cwd_banner = match clean_cwd {
        Some(dir) => format!("Dir:     {}\\n", dir.replace('\n', " ").replace('%', "%%")),
        None => String::new(),
    };
    let exec_body = match clean_cwd {
        Some(dir) => format!("cd {} && {command}", single_quote(dir)),
        None => command.to_string(),
    };
    format!(
        "printf '\\n=== [Portico 终端接管 / Terminal Handover] ===\\n{cwd_banner}Command: %s\\n(密码仅在你的 SSH 终端内输入，不会经过 AI 或日志；跑完后自动交还 AI 继续)\\n==============================================\\n\\n' {quoted_preview}; \
         {exec_body}; \
         _rc=$?; \
         printf '\\n--- [Portico Handover 完成 | exit=%s] ---\\n' \"$_rc\"; \
         exit \"$_rc\""
    )
}

/// Formats a concise human-readable prompt body for native dialogs.
pub fn format_prompt_message(record: &ApprovalRecord) -> String {
    let source = record.source.as_deref().unwrap_or("AI Agent");
    let mut lines = vec![
        format!("来源：{source}"),
        format!("目标主机：{}", record.host_name),
        format!("触发原因：{}", record.reason),
        String::new(),
        format!("命令：{}", truncate_for_dialog(&record.command, 280)),
    ];
    if !record.host_cautions.is_empty() {
        lines.push(String::new());
        lines.push(format!("设备提醒：{}", record.host_cautions.join("；")));
    }
    lines.push(String::new());
    if command_likely_needs_password(&record.command) {
        lines.push("提示：该命令需要输入 sudo/交互密码，建议点「终端接管」亲自执行，密码绝不经过 AI。".into());
    } else {
        lines.push("提示：可选择「终端接管」在原生终端亲自执行，或直接批准/拒绝。".into());
    }
    lines.join("\n")
}

/// Prompts the user via a zero-install native OS dialog (macOS `osascript` / Linux `zenity` or
/// `kdialog`), falling back cleanly to an interactive terminal prompt when headless or `force_tty`.
pub fn prompt_approval_native(
    record: &ApprovalRecord,
    force_tty: bool,
) -> CoreResult<NativePromptDecision> {
    if !force_tty {
        #[cfg(target_os = "macos")]
        {
            if let Ok(decision) = prompt_macos_osascript(record) {
                return Ok(decision);
            }
        }

        #[cfg(all(unix, not(target_os = "macos")))]
        {
            let has_display = std::env::var_os("DISPLAY").is_some()
                || std::env::var_os("WAYLAND_DISPLAY").is_some();
            if has_display {
                if let Ok(decision) = prompt_linux_gui_dialog(record) {
                    return Ok(decision);
                }
            }
        }

        #[cfg(target_os = "windows")]
        {
            if std::env::var_os("SESSIONNAME").is_some() {
                if let Ok(decision) = prompt_windows_gui_dialog(record) {
                    return Ok(decision);
                }
            }
        }
    }

    prompt_tty(record)
}

#[cfg(target_os = "macos")]
fn prompt_macos_osascript(record: &ApprovalRecord) -> CoreResult<NativePromptDecision> {
    let title = format!("Portico 安全确认 · {:?}", record.risk);
    let body = format_prompt_message(record);
    let default_btn = if command_likely_needs_password(&record.command) {
        "终端接管"
    } else {
        "拒绝"
    };

    // Pass all untrusted strings via `argv` so shell/command quotes can never inject AppleScript.
    let script = r#"on run argv
    set dlgBody to item 1 of argv
    set dlgTitle to item 2 of argv
    set defBtn to item 3 of argv
    try
        set res to display dialog dlgBody with title dlgTitle buttons {"拒绝", "终端接管", "批准执行"} default button defBtn cancel button "拒绝" with icon caution
        return button returned of res
    on error number -128
        return "REJECT_OR_CANCEL"
    end try
end run"#;

    let output = Command::new("osascript")
        .arg("-e")
        .arg(script)
        .arg("--")
        .arg(&body)
        .arg(&title)
        .arg(default_btn)
        .output()?;

    if !output.status.success() {
        return Err(CoreError::InvalidInput(
            String::from_utf8_lossy(&output.stderr).trim().to_string(),
        ));
    }

    let choice = String::from_utf8_lossy(&output.stdout).trim().to_string();
    Ok(match choice.as_str() {
        "批准执行" => NativePromptDecision::Approve,
        "终端接管" => NativePromptDecision::Handover,
        "拒绝" | "REJECT_OR_CANCEL" => NativePromptDecision::Reject,
        _ => NativePromptDecision::Cancelled,
    })
}

#[cfg(all(unix, not(target_os = "macos")))]
fn prompt_linux_gui_dialog(record: &ApprovalRecord) -> CoreResult<NativePromptDecision> {
    let title = format!("Portico Security Approval ({:?})", record.risk);
    let body = format_prompt_message(record);

    if which_exists("zenity") {
        let output = Command::new("zenity")
            .args([
                "--question",
                "--title",
                &title,
                "--text",
                &body,
                "--ok-label",
                "Approve",
                "--cancel-label",
                "Reject",
                "--extra-button",
                "Terminal Handover",
                "--width",
                "460",
            ])
            .output()?;
        let stdout = String::from_utf8_lossy(&output.stdout).trim().to_string();
        if stdout == "Terminal Handover" {
            return Ok(NativePromptDecision::Handover);
        }
        return Ok(if output.status.success() {
            NativePromptDecision::Approve
        } else {
            NativePromptDecision::Reject
        });
    }

    if which_exists("kdialog") {
        let output = Command::new("kdialog")
            .args([
                "--title",
                &title,
                "--yesnocancel",
                &body,
                "--yes-label",
                "Terminal Handover",
                "--no-label",
                "Approve",
                "--cancel-label",
                "Reject",
            ])
            .output()?;
        return Ok(match output.status.code() {
            Some(0) => NativePromptDecision::Handover,
            Some(1) => NativePromptDecision::Approve,
            _ => NativePromptDecision::Reject,
        });
    }

    Err(CoreError::NotFound("neither zenity nor kdialog available".into()))
}

#[cfg(all(unix, not(target_os = "macos")))]
fn which_exists(bin: &str) -> bool {
    Command::new("sh")
        .args(["-c", &format!("command -v {bin} >/dev/null 2>&1")])
        .status()
        .map(|s| s.success())
        .unwrap_or(false)
}

#[cfg(any(target_os = "windows", test))]
fn build_windows_prompt_script(record: &ApprovalRecord) -> (String, &'static str) {
    let title = format!("Portico 安全确认 · {:?}", record.risk);
    let body = format_prompt_message(record);
    let ps_title = title.replace('\'', "''");
    let ps_body = body.replace('\'', "''").replace('\r', "");
    // Security default button: never default to Button1 (`Yes` = Approve AI).
    // For sudo/password commands, default to Button2 (`No` = Terminal Handover);
    // for all other commands, default to Button3 (`Cancel` = Reject).
    let default_button = if command_likely_needs_password(&record.command) {
        "Button2"
    } else {
        "Button3"
    };
    let footer = if command_likely_needs_password(&record.command) {
        "[是/Yes] 批准 AI 执行   [否/No] 终端接管(默认推荐)   [取消/Cancel] 拒绝"
    } else {
        "[是/Yes] 批准 AI 执行   [否/No] 终端接管   [取消/Cancel] 拒绝(默认)"
    };
    let script = format!(
        "Add-Type -AssemblyName System.Windows.Forms; \
         $res = [System.Windows.Forms.MessageBox]::Show('{ps_body}' + \"`r`n`r`n{footer}\", '{ps_title}', \
         [System.Windows.Forms.MessageBoxButtons]::YesNoCancel, \
         [System.Windows.Forms.MessageBoxIcon]::Warning, \
         [System.Windows.Forms.MessageBoxDefaultButton]::{default_button}); \
         Write-Output $res.ToString()"
    );
    (script, default_button)
}

#[cfg(target_os = "windows")]
fn prompt_windows_gui_dialog(record: &ApprovalRecord) -> CoreResult<NativePromptDecision> {
    use base64::Engine;
    use base64::engine::general_purpose::STANDARD as B64;
    use std::os::windows::process::CommandExt;

    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    let (script, _) = build_windows_prompt_script(record);
    let utf16: Vec<u8> = script.encode_utf16().flat_map(|u| u.to_le_bytes()).collect();
    let encoded = B64.encode(utf16);

    let output = Command::new("powershell")
        .args(["-NoProfile", "-STA", "-WindowStyle", "Hidden", "-EncodedCommand", &encoded])
        .creation_flags(CREATE_NO_WINDOW)
        .output()?;
    if !output.status.success() {
        return Err(CoreError::InvalidInput(
            String::from_utf8_lossy(&output.stderr).trim().to_string(),
        ));
    }
    let choice = String::from_utf8_lossy(&output.stdout).trim().to_string();
    Ok(match choice.as_str() {
        "Yes" => NativePromptDecision::Approve,
        "No" => NativePromptDecision::Handover,
        "Cancel" => NativePromptDecision::Reject,
        _ => NativePromptDecision::Cancelled,
    })
}

fn prompt_tty(record: &ApprovalRecord) -> CoreResult<NativePromptDecision> {
    let needs_pw = command_likely_needs_password(&record.command);
    let default_key = if needs_pw { "t" } else { "r" };

    println!();
    println!("=== [Portico Approval | {:?}] ===", record.risk);
    println!("  ID     : {}", record.id);
    println!("  Host   : {}", record.host_name);
    println!("  Source : {}", record.source.as_deref().unwrap_or("AI Agent"));
    println!("  Reason : {}", record.reason);
    println!("  Command: {}", record.command);
    if !record.host_cautions.is_empty() {
        println!("  Caution: {}", record.host_cautions.join(" | "));
    }
    if needs_pw {
        println!("  Note   : sudo/password detected -> choose [t] to run in your own SSH terminal.");
    }
    print!("Decision [t=Terminal handover / a=Approve AI / r=Reject / s=Skip] (default {default_key}): ");
    io::stdout().flush()?;

    let mut line = String::new();
    let n = io::stdin().read_line(&mut line)?;
    if n == 0 {
        return Ok(NativePromptDecision::Cancelled);
    }
    let choice = line.trim().to_ascii_lowercase();
    let effective = if choice.is_empty() {
        default_key
    } else {
        choice.as_str()
    };

    Ok(match effective {
        "t" | "handover" | "terminal" => NativePromptDecision::Handover,
        "a" | "approve" | "y" | "yes" => NativePromptDecision::Approve,
        "r" | "reject" | "n" | "no" => NativePromptDecision::Reject,
        _ => NativePromptDecision::Cancelled,
    })
}

fn truncate_for_dialog(s: &str, max_chars: usize) -> String {
    let clean = s.trim();
    if clean.chars().count() <= max_chars {
        return clean.to_string();
    }
    let mut out: String = clean.chars().take(max_chars).collect();
    out.push('…');
    out
}

fn single_quote(s: &str) -> String {
    format!("'{}'", s.replace('\'', "'\\''"))
}

#[cfg(test)]
mod tests {
    use chrono::Utc;
    use portico_protocol::{ApprovalState, RiskLevel};
    use uuid::Uuid;

    use super::*;

    #[test]
    fn detects_sudo_and_password_commands() {
        assert!(command_likely_needs_password(
            "sudo apt-get update && sudo apt-get install -y gir1.2-vte-3.91"
        ));
        assert!(command_likely_needs_password("DEBIAN_FRONTEND=noninteractive sudo apt upgrade"));
        assert!(command_likely_needs_password("echo hi && su - root"));
        assert!(!command_likely_needs_password("docker ps -a"));
        assert!(!command_likely_needs_password("echo sudo_is_just_an_arg"));
    }

    #[test]
    fn builds_safe_handover_command_preserving_shell() {
        let cmd = build_handover_remote_command("sudo apt-get install -y gir1.2-vte-3.91");
        assert!(cmd.contains("Portico 终端接管"));
        assert!(cmd.contains("sudo apt-get install -y gir1.2-vte-3.91"));
        assert!(cmd.contains("exec \"${SHELL:-/bin/sh}\" -l"));
    }

    #[test]
    fn builds_tracked_handover_command_preserving_cwd_and_exit_code() {
        let with_cwd = build_tracked_handover_remote_command(
            "sudo systemctl restart nginx",
            Some("/srv/my app"),
        );
        assert!(with_cwd.contains("Dir:     /srv/my app"));
        assert!(with_cwd.contains("cd '/srv/my app' && sudo systemctl restart nginx"));
        assert!(with_cwd.contains("exit \"$_rc\""));
        assert!(!with_cwd.contains("exec \"${SHELL:-/bin/sh}\" -l"));

        let no_cwd = build_tracked_handover_remote_command("sudo reboot", None);
        assert!(!no_cwd.contains("cd '"));
        assert!(no_cwd.contains("sudo reboot"));
        assert!(no_cwd.contains("exit \"$_rc\""));
    }

    #[test]
    fn formats_prompt_message_with_sudo_guidance() {
        let rec = ApprovalRecord {
            id: Uuid::new_v4(),
            host_name: "5090".into(),
            command: "sudo apt-get install -y gir1.2-vte-3.91".into(),
            risk: RiskLevel::HighRisk,
            reason: "privilege escalation".into(),
            host_cautions: vec!["GPU training host".into()],
            source: Some("antigravity".into()),
            task: None,
            session_id: None,
            agent_kind: None,
            session_label: None,
            caller_project: None,
            recent_context: Vec::new(),
            state: ApprovalState::Pending,
            created_at: Utc::now(),
            host_tier: Default::default(),
            effect: Default::default(),
            countdown_secs: None,
            matched_rule: None,
            requires_touch_id: false,
        };
        let msg = format_prompt_message(&rec);
        assert!(msg.contains("5090"));
        assert!(msg.contains("终端接管"));
        assert!(msg.contains("GPU training host"));
    }

    #[test]
    fn windows_prompt_never_defaults_to_approve() {
        let sudo_rec = ApprovalRecord {
            id: Uuid::new_v4(),
            host_name: "5090".into(),
            command: "sudo systemctl restart docker".into(),
            risk: RiskLevel::HighRisk,
            reason: "privilege escalation".into(),
            host_cautions: vec![],
            source: Some("mcp".into()),
            task: None,
            session_id: None,
            agent_kind: None,
            session_label: None,
            caller_project: None,
            recent_context: Vec::new(),
            state: ApprovalState::Pending,
            created_at: Utc::now(),
            host_tier: Default::default(),
            effect: Default::default(),
            countdown_secs: None,
            matched_rule: None,
            requires_touch_id: false,
        };
        let (sudo_script, sudo_default) = build_windows_prompt_script(&sudo_rec);
        assert_eq!(sudo_default, "Button2");
        assert!(sudo_script.contains("MessageBoxDefaultButton]::Button2"));

        let danger_rec = ApprovalRecord {
            command: "rm -rf /srv/data".into(),
            ..sudo_rec
        };
        let (danger_script, danger_default) = build_windows_prompt_script(&danger_rec);
        assert_eq!(danger_default, "Button3");
        assert!(danger_script.contains("MessageBoxDefaultButton]::Button3"));
    }
}
