use portico_protocol::Host;

/// How a `sudo` command may be elevated for a given host.
/// Invariant: Neither mode permits silent or countdown auto-approval.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SudoElevationMode {
    /// Require the user to take over in their own interactive SSH terminal.
    HandoverOnly,
    /// Allow Touch ID-gated elevation on macOS using Portico's secure stdin pipe (`sudo -S -p ''`).
    TouchIdPipe,
}

/// Returns true when any command segment invokes privilege escalation (`sudo`, `su`, `doas`, `pkexec`).
pub fn command_requires_sudo(command: &str) -> bool {
    for segment in split_segments_simple(command) {
        let first = segment
            .split_whitespace()
            .find(|tok| !is_env_assignment(tok))
            .unwrap_or("");
        let cleaned = first.trim_matches(['\'', '"']);
        let base = cleaned.rsplit('/').next().unwrap_or(cleaned);
        if matches!(
            base.to_ascii_lowercase().as_str(),
            "sudo" | "su" | "doas" | "pkexec"
        ) {
            return true;
        }
    }
    false
}

/// Returns the command following a leading `sudo` invocation (excluding flags like `-n`/`-E`), if any.
pub fn strip_leading_sudo(command: &str) -> Option<&str> {
    let trimmed = command.trim_start();
    let rest = trimmed
        .strip_prefix("sudo")
        .or_else(|| trimmed.strip_prefix("/usr/bin/sudo"))?;
    if !rest.is_empty() && !rest.starts_with(char::is_whitespace) {
        return None;
    }
    let after = rest.trim_start();
    if after.is_empty() {
        None
    } else {
        Some(after)
    }
}

/// Rewrites a leading `sudo ...` command to read its password strictly from stdin with an empty
/// prompt (`sudo -S -p '' ...`). Passwords must NEVER be embedded in command arguments or logs.
pub fn build_stdin_sudo_command(command: &str) -> String {
    match strip_leading_sudo(command) {
        Some(rest) => format!("sudo -S -p '' {rest}"),
        None => command.to_string(),
    }
}

/// Removes any accidental occurrence of a secret password from output/error strings before logging.
pub fn redact_sensitive_text(input: &str, secret: &str) -> String {
    if secret.is_empty() {
        return input.to_string();
    }
    input.replace(secret, "[REDACTED]")
}

/// Resolves whether a host may use Touch ID stdin-pipe elevation or must fall back to terminal handover.
pub fn resolve_sudo_elevation_mode(
    host: &Host,
    macos_touch_id_available: bool,
) -> SudoElevationMode {
    if macos_touch_id_available && host.security_policy.touch_id_sudo_enabled {
        SudoElevationMode::TouchIdPipe
    } else {
        SudoElevationMode::HandoverOnly
    }
}

fn split_segments_simple(cmd: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut in_single = false;
    let mut in_double = false;
    let mut escaped = false;

    for ch in cmd.chars() {
        if escaped {
            cur.push(ch);
            escaped = false;
            continue;
        }
        if ch == '\\' && !in_single {
            cur.push(ch);
            escaped = true;
            continue;
        }
        if ch == '\'' && !in_double {
            in_single = !in_single;
            cur.push(ch);
            continue;
        }
        if ch == '"' && !in_single {
            in_double = !in_double;
            cur.push(ch);
            continue;
        }
        if !in_single && !in_double && matches!(ch, ';' | '|' | '&' | '\n') {
            if !cur.trim().is_empty() {
                out.push(std::mem::take(&mut cur));
            } else {
                cur.clear();
            }
            continue;
        }
        cur.push(ch);
    }
    if !cur.trim().is_empty() {
        out.push(cur);
    }
    out
}

fn is_env_assignment(token: &str) -> bool {
    if let Some((k, _)) = token.split_once('=') {
        !k.is_empty() && k.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_')
    } else {
        false
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn detects_sudo_and_privilege_escalation_without_false_positives() {
        assert!(command_requires_sudo("sudo systemctl restart nginx"));
        assert!(command_requires_sudo("DEBIAN_FRONTEND=noninteractive /usr/bin/sudo apt update"));
        assert!(command_requires_sudo("ls -la && doas rcctl restart httpd"));
        assert!(command_requires_sudo("echo ok; su - root"));
        assert!(!command_requires_sudo("echo sudo_is_an_argument"));
        assert!(!command_requires_sudo("grep sudo /var/log/auth.log"));
    }

    #[test]
    fn rewrites_sudo_for_stdin_pipe_and_redacts_secret() {
        assert_eq!(
            build_stdin_sudo_command("sudo systemctl restart nginx"),
            "sudo -S -p '' systemctl restart nginx"
        );
        assert_eq!(
            redact_sensitive_text("sorry, super-secret-pw failed", "super-secret-pw"),
            "sorry, [REDACTED] failed"
        );
    }
}
