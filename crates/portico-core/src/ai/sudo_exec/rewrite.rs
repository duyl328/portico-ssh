use rand::RngCore;

use crate::{CoreError, CoreResult};

/// Prefix used for generated single-use `sudo -p` prompt sentinels.
pub(crate) const SUDO_NONCE_PREFIX: &str = "__PORTICO_SUDO_PROMPT_";
/// Suffix used for generated single-use `sudo -p` prompt sentinels.
pub(crate) const SUDO_NONCE_SUFFIX: &str = "__:";
/// Entropy length in bytes for generated prompt nonces (128 bits = 32 hex chars).
const SUDO_NONCE_BYTES: usize = 16;

/// Result of safely rewriting a remote command to use `sudo -S -p '<random_nonce>'`.
/// Invariant: Never holds or embeds any password.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SudoPreparedCommand {
    /// Original remote command before rewriting.
    pub original_command: String,
    /// Rewritten command with `sudo -S -p '<prompt_nonce>'` injected.
    pub rewritten_command: String,
    /// Random single-use prompt sentinel passed to `-p`.
    pub prompt_nonce: String,
}

/// Generates a fresh cryptographically random 128-bit prompt sentinel for `sudo -S -p`.
pub fn generate_sudo_nonce() -> String {
    let mut bytes = [0u8; SUDO_NONCE_BYTES];
    rand::rngs::OsRng.fill_bytes(&mut bytes);
    let mut out = String::with_capacity(
        SUDO_NONCE_PREFIX.len() + SUDO_NONCE_BYTES * 2 + SUDO_NONCE_SUFFIX.len(),
    );
    out.push_str(SUDO_NONCE_PREFIX);
    for b in bytes {
        use std::fmt::Write;
        let _ = write!(&mut out, "{b:02x}");
    }
    out.push_str(SUDO_NONCE_SUFFIX);
    out
}

/// Validates that a prompt nonce is non-empty and safe to embed inside POSIX single quotes.
pub fn validate_prompt_nonce(nonce: &str) -> CoreResult<()> {
    if nonce.is_empty() || nonce.len() > 256 {
        return Err(CoreError::InvalidInput(
            "sudo prompt nonce must be between 1 and 256 bytes".into(),
        ));
    }
    if !nonce.bytes().all(|b| {
        (0x21..=0x7e).contains(&b) && !matches!(b, b'\'' | b'"' | b'\\' | b'`' | b'$')
    }) {
        return Err(CoreError::InvalidInput(
            "sudo prompt nonce contains unsafe characters".into(),
        ));
    }
    Ok(())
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
    if after.is_empty() { None } else { Some(after) }
}

/// Rewrites a leading `sudo ...` command to read its password strictly from stdin with an empty
/// prompt (`sudo -S -p '' ...`). Passwords must NEVER be embedded in command arguments or logs.
pub fn build_stdin_sudo_command(command: &str) -> String {
    match strip_leading_sudo(command) {
        Some(rest) => format!("sudo -S -p '' {rest}"),
        None => command.to_string(),
    }
}

/// Prepares a remote command for controlled `sudo -S -p '<random_nonce>'` execution with a
/// freshly generated cryptographically random nonce.
pub fn prepare_sudo_command(command: &str) -> CoreResult<SudoPreparedCommand> {
    let nonce = generate_sudo_nonce();
    rewrite_sudo_command_with_nonce(command, &nonce)
}

/// Rewrites `sudo` invocations in `command` to enforce `sudo -S -p '<nonce>'`, stripping any
/// conflicting `-S`/`--stdin`/`-p`/`--prompt` flags while preserving target command flags and quotes.
///
/// Rejects:
/// - Commands without a `sudo` invocation (including `su`, `doas`, `pkexec`)
/// - Piped `sudo` invocations (`... | sudo ...`) where stdin is already consumed by a pipe
/// - Bare `sudo` without a target command or sudo action flag
pub fn rewrite_sudo_command_with_nonce(
    command: &str,
    prompt_nonce: &str,
) -> CoreResult<SudoPreparedCommand> {
    validate_prompt_nonce(prompt_nonce)?;
    let segments = split_segments_with_spans(command);
    if segments.is_empty() {
        return Err(CoreError::InvalidInput("command cannot be empty".into()));
    }

    let mut rewritten = String::with_capacity(command.len() + prompt_nonce.len() + 16);
    let mut cursor = 0usize;
    let mut sudo_rewritten_count = 0usize;

    for seg in segments {
        rewritten.push_str(&command[cursor..seg.start]);
        let seg_slice = &command[seg.start..seg.end];
        if let Some(rewritten_seg) =
            rewrite_segment_if_sudo(seg_slice, seg.preceded_by_pipe, prompt_nonce)?
        {
            rewritten.push_str(&rewritten_seg);
            sudo_rewritten_count += 1;
        } else {
            rewritten.push_str(seg_slice);
        }
        cursor = seg.end;
    }
    rewritten.push_str(&command[cursor..]);

    if sudo_rewritten_count == 0 {
        return Err(CoreError::InvalidInput(
            "command does not contain a supported sudo invocation".into(),
        ));
    }

    Ok(SudoPreparedCommand {
        original_command: command.to_string(),
        rewritten_command: rewritten,
        prompt_nonce: prompt_nonce.to_string(),
    })
}

#[derive(Debug, Clone, Copy)]
struct SegmentSpan {
    start: usize,
    end: usize,
    preceded_by_pipe: bool,
}

#[derive(Debug, Clone, Copy)]
struct TokenSpan {
    start: usize,
    end: usize,
}

fn split_segments_with_spans(cmd: &str) -> Vec<SegmentSpan> {
    let bytes = cmd.as_bytes();
    let mut out = Vec::new();
    let mut seg_start = 0usize;
    let mut preceded_by_pipe = false;
    let mut in_single = false;
    let mut in_double = false;
    let mut escaped = false;
    let mut i = 0usize;

    while i < bytes.len() {
        let b = bytes[i];
        if escaped {
            escaped = false;
            i += 1;
            continue;
        }
        if b == b'\\' && !in_single {
            escaped = true;
            i += 1;
            continue;
        }
        if b == b'\'' && !in_double {
            in_single = !in_single;
            i += 1;
            continue;
        }
        if b == b'"' && !in_single {
            in_double = !in_double;
            i += 1;
            continue;
        }

        if !in_single && !in_double {
            let (sep_len, next_is_pipe) = match b {
                b'|' => {
                    if i + 1 < bytes.len() && bytes[i + 1] == b'|' {
                        (2, false)
                    } else {
                        (1, true)
                    }
                }
                b'&' => {
                    if i + 1 < bytes.len() && bytes[i + 1] == b'&' {
                        (2, false)
                    } else {
                        (1, false)
                    }
                }
                b';' | b'\n' => (1, false),
                _ => (0, false),
            };
            if sep_len > 0 {
                if !cmd[seg_start..i].trim().is_empty() {
                    out.push(SegmentSpan {
                        start: seg_start,
                        end: i,
                        preceded_by_pipe,
                    });
                }
                i += sep_len;
                seg_start = i;
                preceded_by_pipe = next_is_pipe;
                continue;
            }
        }
        i += 1;
    }

    if seg_start < cmd.len() && !cmd[seg_start..].trim().is_empty() {
        out.push(SegmentSpan {
            start: seg_start,
            end: cmd.len(),
            preceded_by_pipe,
        });
    }
    out
}

fn scan_shell_tokens(segment: &str) -> Vec<TokenSpan> {
    let bytes = segment.as_bytes();
    let mut tokens = Vec::new();
    let mut i = 0usize;

    while i < bytes.len() {
        while i < bytes.len() && bytes[i].is_ascii_whitespace() {
            i += 1;
        }
        if i >= bytes.len() {
            break;
        }
        let start = i;
        let mut in_single = false;
        let mut in_double = false;
        let mut escaped = false;

        while i < bytes.len() {
            let b = bytes[i];
            if escaped {
                escaped = false;
                i += 1;
                continue;
            }
            if b == b'\\' && !in_single {
                escaped = true;
                i += 1;
                continue;
            }
            if b == b'\'' && !in_double {
                in_single = !in_single;
                i += 1;
                continue;
            }
            if b == b'"' && !in_single {
                in_double = !in_double;
                i += 1;
                continue;
            }
            if !in_single && !in_double && b.is_ascii_whitespace() {
                break;
            }
            i += 1;
        }
        tokens.push(TokenSpan { start, end: i });
    }
    tokens
}

fn rewrite_segment_if_sudo(
    segment: &str,
    preceded_by_pipe: bool,
    prompt_nonce: &str,
) -> CoreResult<Option<String>> {
    let tokens = scan_shell_tokens(segment);
    if tokens.is_empty() {
        return Ok(None);
    }

    let Some(cmd_idx) = tokens
        .iter()
        .position(|tok| !is_env_assignment(&segment[tok.start..tok.end]))
    else {
        return Ok(None);
    };

    let cmd_tok = tokens[cmd_idx];
    let cmd_raw = &segment[cmd_tok.start..cmd_tok.end];
    let cmd_cleaned = cmd_raw.trim_matches(['\'', '"']);
    let cmd_base = cmd_cleaned.rsplit('/').next().unwrap_or(cmd_cleaned);
    if !cmd_base.eq_ignore_ascii_case("sudo") {
        return Ok(None);
    }

    if preceded_by_pipe {
        return Err(CoreError::InvalidInput(
            "cannot inject sudo -S password when sudo stdin is piped; use interactive handover"
                .into(),
        ));
    }

    let mut kept_sudo_flags: Vec<String> = Vec::new();
    let mut remainder_start: Option<usize> = None;
    let mut has_sudo_action_flag = false;
    let mut idx = cmd_idx + 1;

    while idx < tokens.len() {
        let tok_span = tokens[idx];
        let tok = &segment[tok_span.start..tok_span.end];

        if tok == "--" {
            remainder_start = Some(tok_span.start);
            break;
        }

        if is_env_assignment(tok) {
            kept_sudo_flags.push(tok.to_string());
            idx += 1;
            continue;
        }

        if !tok.starts_with('-') || tok == "-" {
            remainder_start = Some(tok_span.start);
            break;
        }

        if tok.starts_with("--") {
            if tok == "--stdin" || tok.starts_with("--prompt=") {
                idx += 1;
                continue;
            }
            if tok == "--prompt" {
                idx += 2;
                continue;
            }
            if matches!(tok, "--validate" | "--list" | "--shell" | "--login") {
                has_sudo_action_flag = true;
            }
            kept_sudo_flags.push(tok.to_string());
            if sudo_long_flag_takes_value(tok) && idx + 1 < tokens.len() {
                idx += 1;
                let val_span = tokens[idx];
                kept_sudo_flags.push(segment[val_span.start..val_span.end].to_string());
            }
            idx += 1;
            continue;
        }

        let flags_body = &tok[1..];
        let mut kept_cluster = String::new();
        let mut skip_next_token = false;
        let mut keep_next_value_token = false;

        for (char_pos, ch) in flags_body.char_indices() {
            match ch {
                'S' => {}
                'p' => {
                    if char_pos + ch.len_utf8() >= flags_body.len() {
                        skip_next_token = true;
                    }
                    break;
                }
                c if sudo_short_flag_takes_value(c) => {
                    kept_cluster.push(c);
                    let rest_start = char_pos + ch.len_utf8();
                    if rest_start < flags_body.len() {
                        kept_cluster.push_str(&flags_body[rest_start..]);
                    } else {
                        keep_next_value_token = true;
                    }
                    break;
                }
                c => {
                    if matches!(c, 'v' | 'l' | 's' | 'i') {
                        has_sudo_action_flag = true;
                    }
                    kept_cluster.push(c);
                }
            }
        }

        if !kept_cluster.is_empty() {
            kept_sudo_flags.push(format!("-{kept_cluster}"));
        }
        if keep_next_value_token && idx + 1 < tokens.len() {
            idx += 1;
            let val_span = tokens[idx];
            kept_sudo_flags.push(segment[val_span.start..val_span.end].to_string());
        } else if skip_next_token && idx + 1 < tokens.len() {
            idx += 1;
        }
        idx += 1;
    }

    if remainder_start.is_none() && !has_sudo_action_flag {
        return Err(CoreError::InvalidInput(
            "sudo command is missing a target command or action flag".into(),
        ));
    }

    let mut out = String::with_capacity(segment.len() + prompt_nonce.len() + 16);
    out.push_str(&segment[..cmd_tok.end]);
    out.push_str(" -S -p '");
    out.push_str(prompt_nonce);
    out.push('\'');
    for flag in &kept_sudo_flags {
        out.push(' ');
        out.push_str(flag);
    }
    if let Some(rem_start) = remainder_start {
        out.push(' ');
        out.push_str(&segment[rem_start..]);
    } else if let Some(last) = tokens.last()
        && last.end < segment.len()
    {
        out.push_str(&segment[last.end..]);
    }

    Ok(Some(out))
}

fn sudo_short_flag_takes_value(ch: char) -> bool {
    matches!(
        ch,
        'C' | 'D' | 'R' | 'T' | 'U' | 'a' | 'c' | 'g' | 'h' | 'r' | 't' | 'u'
    )
}

fn sudo_long_flag_takes_value(flag: &str) -> bool {
    matches!(
        flag,
        "--close-from"
            | "--chdir"
            | "--chroot"
            | "--command-timeout"
            | "--other-user"
            | "--login-class"
            | "--auth-type"
            | "--group"
            | "--host"
            | "--role"
            | "--type"
            | "--user"
    )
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
