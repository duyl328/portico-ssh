use std::fmt;
use std::future::Future;

use portico_protocol::Host;
use rand::RngCore;
use tokio::io::{AsyncWrite, AsyncWriteExt};
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};

use crate::vault::SudoPassword;
use crate::{CoreError, CoreResult};

const SUDO_NONCE_PREFIX: &str = "__PORTICO_SUDO_PROMPT_";
const SUDO_NONCE_SUFFIX: &str = "__:";
const SUDO_NONCE_BYTES: usize = 16;

/// How a `sudo` command may be elevated for a given host.
/// Invariant: Neither mode permits silent or countdown auto-approval.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SudoElevationMode {
    /// Require the user to take over in their own interactive SSH terminal.
    HandoverOnly,
    /// Allow Touch ID-gated elevation on macOS using Portico's secure stdin pipe (`sudo -S -p <nonce>`).
    TouchIdPipe,
}

/// Result of safely rewriting a remote command to use `sudo -S -p '<random_nonce>'`.
/// Invariant: Never holds or embeds any password.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SudoPreparedCommand {
    pub original_command: String,
    pub rewritten_command: String,
    pub prompt_nonce: String,
}

/// Identifies which SSH output stream produced a chunk during `sudo -S` execution.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SudoStreamKind {
    Stdout,
    Stderr,
}

/// Lifecycle state of [`SudoStdinResponder`].
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SudoResponderState {
    Armed,
    InjectedOnce,
    BlockedRepeatPrompt,
    Disarmed,
}

/// Output of feeding one stdout/stderr chunk into [`SudoStdinResponder`].
/// `Debug` intentionally redacts `stdin_payload` so passwords can never appear in logs.
pub struct SudoChunkOutcome {
    pub cleaned_output: Vec<u8>,
    pub stdin_payload: Option<Zeroizing<Vec<u8>>>,
    pub repeat_prompt_blocked: bool,
    pub prompts_matched: usize,
}

impl fmt::Debug for SudoChunkOutcome {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("SudoChunkOutcome")
            .field("cleaned_output_len", &self.cleaned_output.len())
            .field("has_stdin_payload", &self.stdin_payload.is_some())
            .field("repeat_prompt_blocked", &self.repeat_prompt_blocked)
            .field("prompts_matched", &self.prompts_matched)
            .finish()
    }
}

/// Secret-free summary returned after completing a controlled `sudo -S` execution.
/// Invariant: Never contains raw passwords or prompt nonces.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SudoSanitizedOutput {
    pub stdout: String,
    pub stderr: String,
    pub password_injected: bool,
    pub repeat_prompt_blocked: bool,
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
    let safe = nonce
        .bytes()
        .all(|b| (0x21..=0x7e).contains(&b) && !matches!(b, b'\'' | b'"' | b'\\' | b'`' | b'$'));
    if !safe {
        return Err(CoreError::InvalidInput(
            "sudo prompt nonce contains unsafe characters".into(),
        ));
    }
    Ok(())
}

/// Returns true when any command segment invokes privilege escalation (`sudo`, `su`, `doas`, `pkexec`).
pub fn command_requires_sudo(command: &str) -> bool {
    for seg in split_segments_with_spans(command) {
        let slice = &command[seg.start..seg.end];
        let first = slice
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

/// Returns the command following a leading `sudo` invocation, if any.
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

/// Prepares a remote command for controlled `sudo -S -p '<random_nonce>'` execution.
pub fn prepare_sudo_command(command: &str) -> CoreResult<SudoPreparedCommand> {
    let nonce = generate_sudo_nonce();
    rewrite_sudo_command_with_nonce(command, &nonce)
}

/// Rewrites `sudo` invocations in `command` to enforce `sudo -S -p '<nonce>'`, stripping any
/// conflicting `-S`/`--stdin`/`-p`/`--prompt` flags while preserving target command flags and quotes.
/// Rejects commands without `sudo`, piped `... | sudo ...`, or bare `sudo` without target/action.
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

/// Removes any accidental occurrence of a secret password from output/error strings before logging.
pub fn redact_sensitive_text(input: &str, secret: &str) -> String {
    if secret.is_empty() {
        return input.to_string();
    }
    input.replace(secret, "[REDACTED]")
}

/// Strips the random `prompt_nonce` from captured `sudo` stdout/stderr output, removing standalone
/// prompt lines cleanly while preserving any output written on the same line after the prompt.
pub fn sanitize_sudo_output(raw: &str, prompt_nonce: &str) -> String {
    if prompt_nonce.is_empty() || raw.is_empty() {
        return raw.to_string();
    }
    let mut cleaner = StreamCleaner::new();
    let (mut cleaned, _) = cleaner.process_chunk(raw.as_bytes(), prompt_nonce.as_bytes());
    cleaned.extend_from_slice(&cleaner.finish());
    String::from_utf8_lossy(&cleaned).into_owned()
}

/// Strips `prompt_nonce` and redacts every non-empty secret in `secrets` from text/logs/errors.
pub fn sanitize_sudo_text(raw: &str, prompt_nonce: &str, secrets: &[&str]) -> String {
    let mut cleaned = sanitize_sudo_output(raw, prompt_nonce);
    for secret in secrets {
        if !secret.is_empty() {
            cleaned = redact_sensitive_text(&cleaned, secret);
        }
    }
    cleaned
}

/// Sanitizes error strings produced during a `sudo -S` execution so neither the prompt nonce nor
/// any secret value can leak into errors, logs, or AI tool responses.
pub fn sanitize_sudo_error(err: &str, prompt_nonce: &str, secrets: &[&str]) -> String {
    sanitize_sudo_text(err, prompt_nonce, secrets)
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

/// Returns true only when Touch ID sudo pipe elevation is enabled for the host, a sudo password
/// is stored in the vault, and the command can safely be rewritten for `sudo -S` stdin delivery.
pub fn can_use_touch_id_sudo_pipe(
    host: &Host,
    command: &str,
    macos_touch_id_available: bool,
    has_stored_sudo_password: bool,
) -> bool {
    resolve_sudo_elevation_mode(host, macos_touch_id_available) == SudoElevationMode::TouchIdPipe
        && has_stored_sudo_password
        && prepare_sudo_command(command).is_ok()
}

/// Streaming responder for controlled `sudo -S -p '<random_nonce>'` execution.
/// Monitors stdout/stderr across chunk boundaries, emits `<password>\n` at most once on exact nonce
/// match, immediately zeroizes its in-memory password buffer, and blocks repeat prompt injections.
#[derive(ZeroizeOnDrop)]
pub struct SudoStdinResponder {
    #[zeroize(skip)]
    prompt_nonce: Vec<u8>,
    secret: Option<SudoPassword>,
    #[zeroize(skip)]
    state: SudoResponderState,
    #[zeroize(skip)]
    injection_count: usize,
    #[zeroize(skip)]
    blocked_repeat_count: usize,
    #[zeroize(skip)]
    stdout_cleaner: StreamCleaner,
    #[zeroize(skip)]
    stderr_cleaner: StreamCleaner,
}

impl SudoStdinResponder {
    pub fn new(prompt_nonce: impl Into<String>, password: SudoPassword) -> CoreResult<Self> {
        let prompt_nonce = prompt_nonce.into();
        validate_prompt_nonce(&prompt_nonce)?;
        if password.is_empty() {
            return Err(CoreError::InvalidInput(
                "sudo password cannot be empty".into(),
            ));
        }
        Ok(Self {
            prompt_nonce: prompt_nonce.into_bytes(),
            secret: Some(password),
            state: SudoResponderState::Armed,
            injection_count: 0,
            blocked_repeat_count: 0,
            stdout_cleaner: StreamCleaner::new(),
            stderr_cleaner: StreamCleaner::new(),
        })
    }

    pub fn state(&self) -> SudoResponderState {
        self.state
    }

    pub fn has_secret_in_memory(&self) -> bool {
        self.secret.is_some()
    }

    pub fn injection_count(&self) -> usize {
        self.injection_count
    }

    pub fn blocked_repeat_count(&self) -> usize {
        self.blocked_repeat_count
    }

    /// Immediately zeroizes and discards any remaining in-memory password without injecting it.
    pub fn disarm(&mut self) {
        if let Some(mut secret) = self.secret.take() {
            secret.zeroize();
        }
        if self.state == SudoResponderState::Armed {
            self.state = SudoResponderState::Disarmed;
        }
    }

    /// Feeds one raw stdout/stderr chunk, stripping prompt nonces and emitting the one-shot
    /// `Zeroizing<Vec<u8>>` stdin payload on the first exact nonce match.
    pub fn feed_chunk(&mut self, stream: SudoStreamKind, chunk: &[u8]) -> SudoChunkOutcome {
        let cleaner = match stream {
            SudoStreamKind::Stdout => &mut self.stdout_cleaner,
            SudoStreamKind::Stderr => &mut self.stderr_cleaner,
        };
        let (cleaned_output, prompts_matched) = cleaner.process_chunk(chunk, &self.prompt_nonce);
        let mut stdin_payload = None;
        let mut repeat_prompt_blocked = false;

        for _ in 0..prompts_matched {
            if self.state == SudoResponderState::Armed
                && let Some(secret) = self.secret.take()
            {
                let mut raw_pw = secret.into_zeroizing();
                let mut payload = Zeroizing::new(Vec::with_capacity(raw_pw.len() + 1));
                payload.extend_from_slice(raw_pw.as_bytes());
                payload.push(b'\n');
                raw_pw.zeroize();
                drop(raw_pw);

                self.state = SudoResponderState::InjectedOnce;
                self.injection_count += 1;
                stdin_payload = Some(payload);
            } else {
                self.state = SudoResponderState::BlockedRepeatPrompt;
                self.blocked_repeat_count += 1;
                repeat_prompt_blocked = true;
            }
        }

        SudoChunkOutcome {
            cleaned_output,
            stdin_payload,
            repeat_prompt_blocked,
            prompts_matched,
        }
    }

    /// Flushes non-matching buffered tails at EOF for `(stdout, stderr)` and zeroizes any unused secret.
    pub fn finish(&mut self) -> (Vec<u8>, Vec<u8>) {
        self.disarm();
        (self.stdout_cleaner.finish(), self.stderr_cleaner.finish())
    }

    /// Finishes both streams and builds a secret-free [`SudoSanitizedOutput`].
    pub fn finalize_output(
        &mut self,
        mut cleaned_stdout: Vec<u8>,
        mut cleaned_stderr: Vec<u8>,
    ) -> SudoSanitizedOutput {
        let (stdout_tail, stderr_tail) = self.finish();
        cleaned_stdout.extend_from_slice(&stdout_tail);
        cleaned_stderr.extend_from_slice(&stderr_tail);
        SudoSanitizedOutput {
            stdout: String::from_utf8_lossy(&cleaned_stdout).into_owned(),
            stderr: String::from_utf8_lossy(&cleaned_stderr).into_owned(),
            password_injected: self.injection_count > 0,
            repeat_prompt_blocked: self.blocked_repeat_count > 0,
        }
    }
}

impl fmt::Debug for SudoStdinResponder {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("SudoStdinResponder")
            .field("state", &self.state)
            .field("has_secret_in_memory", &self.secret.is_some())
            .field("injection_count", &self.injection_count)
            .field("blocked_repeat_count", &self.blocked_repeat_count)
            .finish()
    }
}

/// Writes a one-shot stdin payload to an `AsyncWrite` sink, flushes, and zeroizes immediately.
pub async fn write_stdin_payload_and_zeroize<W: AsyncWrite + Unpin>(
    writer: &mut W,
    mut payload: Zeroizing<Vec<u8>>,
) -> CoreResult<()> {
    let write_res = writer.write_all(payload.as_slice()).await;
    let flush_res = if write_res.is_ok() {
        writer.flush().await
    } else {
        Ok(())
    };
    payload.zeroize();
    drop(payload);
    write_res?;
    flush_res?;
    Ok(())
}

/// Delivers a one-shot stdin payload via an async callback (e.g. `russh::Channel::data`),
/// immediately zeroizing the byte buffer on both success and failure paths.
pub async fn deliver_stdin_payload_and_zeroize<F, Fut, E>(
    mut payload: Zeroizing<Vec<u8>>,
    deliver: F,
) -> Result<(), E>
where
    F: FnOnce(&[u8]) -> Fut,
    Fut: Future<Output = Result<(), E>>,
{
    let res = deliver(payload.as_slice()).await;
    payload.zeroize();
    drop(payload);
    res
}

#[derive(Default)]
struct StreamCleaner {
    pending: Vec<u8>,
    at_line_start: bool,
    swallow_line_break_after_bol_nonce: bool,
    pending_cr_after_bol_nonce: bool,
}

impl StreamCleaner {
    fn new() -> Self {
        Self {
            pending: Vec::new(),
            at_line_start: true,
            swallow_line_break_after_bol_nonce: false,
            pending_cr_after_bol_nonce: false,
        }
    }

    fn process_chunk(&mut self, chunk: &[u8], nonce: &[u8]) -> (Vec<u8>, usize) {
        if nonce.is_empty() {
            return (chunk.to_vec(), 0);
        }
        let mut buf = std::mem::take(&mut self.pending);
        buf.extend_from_slice(chunk);

        let mut out = Vec::with_capacity(buf.len());
        let mut matches = 0usize;
        let mut i = 0usize;

        while i < buf.len() {
            if self.pending_cr_after_bol_nonce {
                self.pending_cr_after_bol_nonce = false;
                self.swallow_line_break_after_bol_nonce = false;
                if buf[i] == b'\n' {
                    i += 1;
                    self.at_line_start = true;
                    continue;
                }
                out.push(b'\r');
                self.at_line_start = false;
            }
            if self.swallow_line_break_after_bol_nonce {
                if buf[i] == b'\n' {
                    i += 1;
                    self.swallow_line_break_after_bol_nonce = false;
                    self.at_line_start = true;
                    continue;
                }
                if buf[i] == b'\r' {
                    if i + 1 < buf.len() {
                        if buf[i + 1] == b'\n' {
                            i += 2;
                            self.swallow_line_break_after_bol_nonce = false;
                            self.at_line_start = true;
                            continue;
                        }
                        self.swallow_line_break_after_bol_nonce = false;
                    } else {
                        self.pending_cr_after_bol_nonce = true;
                        break;
                    }
                } else {
                    self.swallow_line_break_after_bol_nonce = false;
                }
            }

            let rem = &buf[i..];
            if let Some(rel) = find_subslice(rem, nonce) {
                let prefix = &rem[..rel];
                if !prefix.is_empty() {
                    out.extend_from_slice(prefix);
                    self.at_line_start = *prefix.last().unwrap() == b'\n';
                }
                i += rel + nonce.len();
                matches += 1;
                if self.at_line_start {
                    self.swallow_line_break_after_bol_nonce = true;
                }
            } else {
                let max_hold = rem.len().min(nonce.len().saturating_sub(1));
                let hold = (1..=max_hold)
                    .rev()
                    .find(|&len| rem[rem.len() - len..] == nonce[..len])
                    .unwrap_or(0);
                let emit_end = rem.len() - hold;
                if emit_end > 0 {
                    let safe = &rem[..emit_end];
                    out.extend_from_slice(safe);
                    self.at_line_start = *safe.last().unwrap() == b'\n';
                }
                self.pending.extend_from_slice(&rem[emit_end..]);
                break;
            }
        }
        (out, matches)
    }

    fn finish(&mut self) -> Vec<u8> {
        let mut out = Vec::new();
        if self.pending_cr_after_bol_nonce {
            out.push(b'\r');
            self.pending_cr_after_bol_nonce = false;
        }
        self.swallow_line_break_after_bol_nonce = false;
        if !self.pending.is_empty() {
            out.extend_from_slice(&self.pending);
            self.pending.clear();
        }
        out
    }
}

fn find_subslice(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    if needle.is_empty() || needle.len() > haystack.len() {
        return None;
    }
    haystack.windows(needle.len()).position(|w| w == needle)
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
    let (mut seg_start, mut preceded_by_pipe) = (0usize, false);
    let (mut in_single, mut in_double, mut escaped) = (false, false, false);
    let mut i = 0usize;

    while i < bytes.len() {
        let b = bytes[i];
        if escaped {
            escaped = false;
        } else if b == b'\\' && !in_single {
            escaped = true;
        } else if b == b'\'' && !in_double {
            in_single = !in_single;
        } else if b == b'"' && !in_single {
            in_double = !in_double;
        } else if !in_single && !in_double {
            let (sep_len, next_pipe) = match b {
                b'|' if i + 1 < bytes.len() && bytes[i + 1] == b'|' => (2, false),
                b'|' => (1, true),
                b'&' if i + 1 < bytes.len() && bytes[i + 1] == b'&' => (2, false),
                b'&' | b';' | b'\n' => (1, false),
                _ => (0, false),
            };
            if sep_len > 0 {
                if !cmd[seg_start..i].trim().is_empty() {
                    out.push(SegmentSpan { start: seg_start, end: i, preceded_by_pipe });
                }
                i += sep_len;
                seg_start = i;
                preceded_by_pipe = next_pipe;
                continue;
            }
        }
        i += 1;
    }
    if seg_start < cmd.len() && !cmd[seg_start..].trim().is_empty() {
        out.push(SegmentSpan { start: seg_start, end: cmd.len(), preceded_by_pipe });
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
        let (mut in_single, mut in_double, mut escaped) = (false, false, false);
        while i < bytes.len() {
            let b = bytes[i];
            if escaped {
                escaped = false;
            } else if b == b'\\' && !in_single {
                escaped = true;
            } else if b == b'\'' && !in_double {
                in_single = !in_single;
            } else if b == b'"' && !in_single {
                in_double = !in_double;
            } else if !in_single && !in_double && b.is_ascii_whitespace() {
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
    let Some(cmd_idx) = tokens
        .iter()
        .position(|t| !is_env_assignment(&segment[t.start..t.end]))
    else {
        return Ok(None);
    };

    let cmd_tok = tokens[cmd_idx];
    let cmd_cleaned = segment[cmd_tok.start..cmd_tok.end].trim_matches(['\'', '"']);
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
        let span = tokens[idx];
        let tok = &segment[span.start..span.end];
        if tok == "--" || (!is_env_assignment(tok) && (!tok.starts_with('-') || tok == "-")) {
            remainder_start = Some(span.start);
            break;
        }
        if is_env_assignment(tok) {
            kept_sudo_flags.push(tok.to_string());
            idx += 1;
            continue;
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
                kept_sudo_flags.push(segment[tokens[idx].start..tokens[idx].end].to_string());
            }
            idx += 1;
            continue;
        }

        let flags_body = &tok[1..];
        let mut kept_cluster = String::new();
        let (mut skip_next, mut keep_next_val) = (false, false);
        for (pos, ch) in flags_body.char_indices() {
            match ch {
                'S' => {}
                'p' => {
                    if pos + ch.len_utf8() >= flags_body.len() {
                        skip_next = true;
                    }
                    break;
                }
                c if sudo_short_flag_takes_value(c) => {
                    kept_cluster.push(c);
                    let rest = pos + ch.len_utf8();
                    if rest < flags_body.len() {
                        kept_cluster.push_str(&flags_body[rest..]);
                    } else {
                        keep_next_val = true;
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
        if keep_next_val && idx + 1 < tokens.len() {
            idx += 1;
            kept_sudo_flags.push(segment[tokens[idx].start..tokens[idx].end].to_string());
        } else if skip_next && idx + 1 < tokens.len() {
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
    if let Some(rem) = remainder_start {
        out.push(' ');
        out.push_str(&segment[rem..]);
    } else if let Some(last) = tokens.last()
        && last.end < segment.len()
    {
        out.push_str(&segment[last.end..]);
    }
    Ok(Some(out))
}

fn sudo_short_flag_takes_value(ch: char) -> bool {
    matches!(ch, 'C' | 'D' | 'R' | 'T' | 'U' | 'a' | 'c' | 'g' | 'h' | 'r' | 't' | 'u')
}

fn sudo_long_flag_takes_value(flag: &str) -> bool {
    matches!(
        flag,
        "--close-from" | "--chdir" | "--chroot" | "--command-timeout" | "--other-user"
            | "--login-class" | "--auth-type" | "--group" | "--host" | "--role" | "--type"
            | "--user"
    )
}

fn is_env_assignment(token: &str) -> bool {
    token
        .split_once('=')
        .is_some_and(|(k, _)| !k.is_empty() && k.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_'))
}

#[cfg(test)]
mod tests {
    use chrono::Utc;
    use portico_protocol::{
        AuthRef, Endpoint, Host, HostProfile, HostSecurityPolicy, HostTier, ProbePolicy,
        TransportMode,
    };
    use uuid::Uuid;

    use super::*;

    fn sample_host(touch_id_sudo_enabled: bool) -> Host {
        let now = Utc::now();
        Host {
            id: Uuid::new_v4(),
            name: "prod-web".into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: HostProfile::default(),
            endpoints: vec![Endpoint::new("LAN", "10.0.0.5", 22, 0)],
            username: "ops".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            fingerprint: None,
            probe_policy: ProbePolicy::default(),
            tier: HostTier::Prod,
            transport_mode: TransportMode::Exec,
            security_policy: HostSecurityPolicy {
                touch_id_sudo_enabled,
                ..HostSecurityPolicy::default()
            },
            created_at: now,
            updated_at: now,
        }
    }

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

    #[test]
    fn rewrites_sudo_command_with_random_nonce_and_preserves_target_flags_and_quotes() {
        let nonce = "__PORTICO_SUDO_PROMPT_0123456789abcdef0123456789abcdef__:";

        let basic = rewrite_sudo_command_with_nonce("sudo systemctl restart nginx", nonce).unwrap();
        assert_eq!(basic.rewritten_command, format!("sudo -S -p '{nonce}' systemctl restart nginx"));

        let with_env = rewrite_sudo_command_with_nonce(
            "DEBIAN_FRONTEND=noninteractive /usr/bin/sudo -E mkdir -p /srv/app/logs",
            nonce,
        )
        .unwrap();
        assert_eq!(
            with_env.rewritten_command,
            format!("DEBIAN_FRONTEND=noninteractive /usr/bin/sudo -S -p '{nonce}' -E mkdir -p /srv/app/logs")
        );

        let strip_conflicts = rewrite_sudo_command_with_nonce(
            "sudo -SE -p 'Old Prompt:' --prompt=Evil: --stdin -u www-data sh -c 'echo \"hi\"'",
            nonce,
        )
        .unwrap();
        assert_eq!(
            strip_conflicts.rewritten_command,
            format!("sudo -S -p '{nonce}' -E -u www-data sh -c 'echo \"hi\"'")
        );

        let clustered_p = rewrite_sudo_command_with_nonce("sudo -Ep 'Custom:' id", nonce).unwrap();
        assert_eq!(clustered_p.rewritten_command, format!("sudo -S -p '{nonce}' -E id"));

        let chained =
            rewrite_sudo_command_with_nonce("cd /srv/app && sudo -u root -- ls -p /srv/app", nonce)
                .unwrap();
        assert_eq!(
            chained.rewritten_command,
            format!("cd /srv/app && sudo -S -p '{nonce}' -u root -- ls -p /srv/app")
        );

        let before_pipe =
            rewrite_sudo_command_with_nonce("sudo journalctl -u nginx -n 20 | grep error", nonce)
                .unwrap();
        assert_eq!(
            before_pipe.rewritten_command,
            format!("sudo -S -p '{nonce}' journalctl -u nginx -n 20 | grep error")
        );

        assert!(matches!(
            rewrite_sudo_command_with_nonce("echo data | sudo tee /srv/app/out", nonce),
            Err(CoreError::InvalidInput(_))
        ));
        assert!(matches!(
            rewrite_sudo_command_with_nonce("doas rcctl restart httpd", nonce),
            Err(CoreError::InvalidInput(_))
        ));
        assert!(matches!(
            rewrite_sudo_command_with_nonce("sudo", nonce),
            Err(CoreError::InvalidInput(_))
        ));

        let p1 = prepare_sudo_command("sudo id").unwrap();
        let p2 = prepare_sudo_command("sudo id").unwrap();
        assert_ne!(p1.prompt_nonce, p2.prompt_nonce);
        assert!(p1.prompt_nonce.starts_with(SUDO_NONCE_PREFIX));
        assert!(p1.prompt_nonce.ends_with(SUDO_NONCE_SUFFIX));
        assert!(p1.rewritten_command.contains(&p1.prompt_nonce));
    }

    #[test]
    fn responder_injects_once_on_exact_nonce_split_across_chunks_and_zeroizes_immediately() {
        let nonce = generate_sudo_nonce();
        let pw = SudoPassword::new("top-secret-sudo-pw!").unwrap();
        let mut responder = SudoStdinResponder::new(&nonce, pw).unwrap();

        assert_eq!(responder.state(), SudoResponderState::Armed);
        assert!(responder.has_secret_in_memory());
        assert!(!format!("{responder:?}").contains("top-secret-sudo-pw!"));

        let fake = responder.feed_chunk(
            SudoStreamKind::Stderr,
            b"[sudo] password for ops: \n__PORTICO_SUDO_PROMPT_wrong__:",
        );
        assert!(fake.stdin_payload.is_none());
        assert_eq!(fake.prompts_matched, 0);
        assert!(!fake.repeat_prompt_blocked);
        assert!(responder.has_secret_in_memory());

        let split_at = nonce.len() / 2;
        let part1 = responder.feed_chunk(SudoStreamKind::Stderr, nonce[..split_at].as_bytes());
        assert!(part1.stdin_payload.is_none());
        assert!(responder.has_secret_in_memory());

        let mut second_bytes = nonce[split_at..].as_bytes().to_vec();
        second_bytes.extend_from_slice(b"service restarted\n");
        let part2 = responder.feed_chunk(SudoStreamKind::Stderr, &second_bytes);

        assert_eq!(part2.prompts_matched, 1);
        assert!(!part2.repeat_prompt_blocked);
        assert!(!format!("{part2:?}").contains("top-secret-sudo-pw!"));
        assert_eq!(responder.state(), SudoResponderState::InjectedOnce);
        assert!(!responder.has_secret_in_memory());
        assert_eq!(responder.injection_count(), 1);
        assert_eq!(part2.stdin_payload.unwrap().as_slice(), b"top-secret-sudo-pw!\n");

        let cleaned = String::from_utf8(part2.cleaned_output).unwrap();
        assert!(!cleaned.contains(&nonce));
        assert_eq!(cleaned, "service restarted\n");
    }

    #[test]
    fn responder_blocks_repeat_injection_across_stderr_stdout_and_same_chunk() {
        let nonce = generate_sudo_nonce();
        let pw = SudoPassword::new("one-shot-only").unwrap();
        let mut responder = SudoStdinResponder::new(&nonce, pw).unwrap();

        let first = responder.feed_chunk(SudoStreamKind::Stdout, format!("{nonce}\r\n").as_bytes());
        assert!(first.stdin_payload.is_some());
        assert!(!first.repeat_prompt_blocked);
        assert!(first.cleaned_output.is_empty());
        assert!(!responder.has_secret_in_memory());

        let retry = format!("{nonce}Sorry, try again.\n{nonce}sudo: 1 incorrect password\n");
        let second = responder.feed_chunk(SudoStreamKind::Stderr, retry.as_bytes());
        assert!(second.stdin_payload.is_none());
        assert!(second.repeat_prompt_blocked);
        assert_eq!(second.prompts_matched, 2);
        assert_eq!(responder.state(), SudoResponderState::BlockedRepeatPrompt);
        assert_eq!(responder.injection_count(), 1);
        assert_eq!(responder.blocked_repeat_count(), 2);
        assert_eq!(
            String::from_utf8(second.cleaned_output).unwrap(),
            "Sorry, try again.\nsudo: 1 incorrect password\n"
        );

        let mut responder2 =
            SudoStdinResponder::new(&nonce, SudoPassword::new("burst-once").unwrap()).unwrap();
        let res = responder2.feed_chunk(SudoStreamKind::Stderr, format!("{nonce}{nonce}done\n").as_bytes());
        assert_eq!(res.prompts_matched, 2);
        assert!(res.stdin_payload.is_some());
        assert!(res.repeat_prompt_blocked);
        assert_eq!(responder2.injection_count(), 1);
        assert_eq!(responder2.blocked_repeat_count(), 1);
        assert_eq!(String::from_utf8(res.cleaned_output).unwrap(), "done\n");
    }

    #[test]
    fn output_sanitization_strips_nonce_lines_and_redacts_secrets_in_output_and_errors() {
        let nonce = "__PORTICO_SUDO_PROMPT_fedcba9876543210fedcba9876543210__:";

        assert_eq!(sanitize_sudo_output(&format!("before\n{nonce}\nafter\n"), nonce), "before\nafter\n");
        assert_eq!(sanitize_sudo_output(&format!("{nonce}\r\nok\r\n"), nonce), "ok\r\n");
        assert_eq!(
            sanitize_sudo_output(&format!("{nonce}nginx: configuration file ok\n"), nonce),
            "nginx: configuration file ok\n"
        );

        let clean_err = sanitize_sudo_error(
            &format!("ssh exec failed at {nonce} using my-ultra-secret-pw"),
            nonce,
            &["my-ultra-secret-pw"],
        );
        assert!(!clean_err.contains(nonce));
        assert!(!clean_err.contains("my-ultra-secret-pw"));
        assert!(clean_err.contains("[REDACTED]"));

        let mut responder =
            SudoStdinResponder::new(nonce, SudoPassword::new("unused-pw").unwrap()).unwrap();
        let out_chunk = responder.feed_chunk(SudoStreamKind::Stdout, b"ok\n");
        let mut collected_err = Vec::new();
        for b in format!("line1\n{nonce}\r\n__PORTICO_PARTIAL").bytes() {
            collected_err.extend_from_slice(&responder.feed_chunk(SudoStreamKind::Stderr, &[b]).cleaned_output);
        }
        let report = responder.finalize_output(out_chunk.cleaned_output, collected_err);
        assert_eq!(report.stdout, "ok\n");
        assert_eq!(report.stderr, "line1\n__PORTICO_PARTIAL");
        assert!(report.password_injected && !report.repeat_prompt_blocked);
        assert!(!responder.has_secret_in_memory());
        let report_debug = format!("{report:?}");
        assert!(!report_debug.contains("unused-pw") && !report_debug.contains(nonce));
    }

    #[tokio::test]
    async fn async_stdin_writer_delivers_once_and_zeroizes_on_both_success_and_error() {
        let nonce = generate_sudo_nonce();
        let mut r1 = SudoStdinResponder::new(&nonce, SudoPassword::new("async-sudo-pass").unwrap()).unwrap();
        let payload1 = r1.feed_chunk(SudoStreamKind::Stderr, nonce.as_bytes()).stdin_payload.unwrap();
        let mut sink = Vec::new();
        write_stdin_payload_and_zeroize(&mut sink, payload1).await.unwrap();
        assert_eq!(sink, b"async-sudo-pass\n");

        let mut r2 = SudoStdinResponder::new(&nonce, SudoPassword::new("callback-sudo-pass").unwrap()).unwrap();
        let payload2 = r2.feed_chunk(SudoStreamKind::Stderr, nonce.as_bytes()).stdin_payload.unwrap();
        let mut captured = Vec::new();
        deliver_stdin_payload_and_zeroize(payload2, |bytes| {
            captured.extend_from_slice(bytes);
            async { Ok::<(), std::io::Error>(()) }
        })
        .await
        .unwrap();
        assert_eq!(captured, b"callback-sudo-pass\n");

        let mut r3 = SudoStdinResponder::new(&nonce, SudoPassword::new("failing-sink-pass").unwrap()).unwrap();
        let payload3 = r3.feed_chunk(SudoStreamKind::Stderr, nonce.as_bytes()).stdin_payload.unwrap();
        let err = deliver_stdin_payload_and_zeroize(payload3, |_| async {
            Err::<(), std::io::Error>(std::io::Error::new(std::io::ErrorKind::BrokenPipe, "channel closed"))
        })
        .await
        .unwrap_err();
        assert_eq!(err.kind(), std::io::ErrorKind::BrokenPipe);
        assert!(!err.to_string().contains("failing-sink-pass"));
    }

    #[test]
    fn elevation_mode_requires_touch_id_flag_vault_password_and_rewritable_command() {
        let host_off = sample_host(false);
        let host_on = sample_host(true);
        assert_eq!(resolve_sudo_elevation_mode(&host_off, true), SudoElevationMode::HandoverOnly);
        assert_eq!(resolve_sudo_elevation_mode(&host_on, false), SudoElevationMode::HandoverOnly);
        assert_eq!(resolve_sudo_elevation_mode(&host_on, true), SudoElevationMode::TouchIdPipe);
        assert!(can_use_touch_id_sudo_pipe(&host_on, "sudo systemctl restart nginx", true, true));
        assert!(!can_use_touch_id_sudo_pipe(&host_on, "sudo systemctl restart nginx", true, false));
        assert!(!can_use_touch_id_sudo_pipe(&host_on, "echo hi | sudo tee /srv/app/out", true, true));
        assert!(!can_use_touch_id_sudo_pipe(&host_off, "sudo systemctl restart nginx", true, true));
    }
}
