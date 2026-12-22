use std::fmt;
use std::future::Future;

use portico_protocol::Host;
use tokio::io::{AsyncWrite, AsyncWriteExt};
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};

use crate::vault::SudoPassword;
use crate::{CoreError, CoreResult};

mod rewrite;
#[cfg(test)]
mod tests;

pub use rewrite::{
    SudoPreparedCommand, build_stdin_sudo_command, command_requires_sudo, generate_sudo_nonce,
    prepare_sudo_command, rewrite_sudo_command_with_nonce, strip_leading_sudo,
    validate_prompt_nonce,
};

/// How a `sudo` command may be elevated for a given host.
/// Invariant: Neither mode permits silent or countdown auto-approval.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SudoElevationMode {
    /// Require the user to take over in their own interactive SSH terminal.
    HandoverOnly,
    /// Allow Touch ID-gated elevation on macOS using Portico's secure stdin pipe (`sudo -S -p <nonce>`).
    TouchIdPipe,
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
    /// Armed with an in-memory password waiting for the exact random prompt nonce.
    Armed,
    /// Password has been emitted once and immediately zeroized from responder memory.
    InjectedOnce,
    /// A repeat prompt nonce arrived after injection and was blocked.
    BlockedRepeatPrompt,
    /// Explicitly disarmed before any injection; password memory has been zeroized.
    Disarmed,
}

/// Output of feeding one stdout/stderr chunk into [`SudoStdinResponder`].
///
/// `Debug` intentionally redacts `stdin_payload` so passwords can never appear in logs.
pub struct SudoChunkOutcome {
    /// Sanitized stream bytes with any prompt nonce stripped.
    pub cleaned_output: Vec<u8>,
    /// One-shot stdin write buffer (`<password>\n`), wrapped in `Zeroizing`.
    /// Guaranteed `Some` at most once across the lifetime of the responder.
    pub stdin_payload: Option<Zeroizing<Vec<u8>>>,
    /// True when one or more additional nonce prompts appeared after password consumption.
    pub repeat_prompt_blocked: bool,
    /// Total number of exact nonce prompt matches observed in this chunk.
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
///
/// Security invariants:
/// - Monitors both `stdout` and `stderr` across arbitrary chunk boundaries for exact `prompt_nonce`.
/// - Emits `<password>\n` AT MOST ONCE upon exact nonce match, then immediately zeroizes and drops
///   its in-memory password buffer.
/// - Blocks any second or subsequent prompt nonce without ever re-injecting.
/// - Strips prompt nonce fragments cleanly from streaming output chunks.
/// - Zeroizes any unused password on `disarm()` or `Drop`.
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
    /// Creates an armed streaming responder for `prompt_nonce` and `password`.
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

    /// Returns the current lifecycle state of this responder.
    pub fn state(&self) -> SudoResponderState {
        self.state
    }

    /// Returns true while the password is still resident in memory awaiting the first nonce prompt.
    pub fn has_secret_in_memory(&self) -> bool {
        self.secret.is_some()
    }

    /// Number of times the password payload was emitted (always 0 or 1).
    pub fn injection_count(&self) -> usize {
        self.injection_count
    }

    /// Number of repeat nonce prompts blocked after password consumption or disarm.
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

    /// Feeds one raw chunk from `stdout` or `stderr`, stripping prompt nonces and emitting the
    /// one-shot `Zeroizing<Vec<u8>>` stdin payload on the first exact nonce match.
    pub fn feed_chunk(&mut self, stream: SudoStreamKind, chunk: &[u8]) -> SudoChunkOutcome {
        let cleaner = match stream {
            SudoStreamKind::Stdout => &mut self.stdout_cleaner,
            SudoStreamKind::Stderr => &mut self.stderr_cleaner,
        };
        let (cleaned_output, prompts_matched) = cleaner.process_chunk(chunk, &self.prompt_nonce);

        let mut stdin_payload = None;
        let mut repeat_prompt_blocked = false;

        for _ in 0..prompts_matched {
            if self.state == SudoResponderState::Armed {
                if let Some(secret) = self.secret.take() {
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

    /// Flushes any non-matching trailing prefix bytes buffered at EOF for `(stdout, stderr)`
    /// and guarantees any unused secret is zeroized immediately.
    pub fn finish(&mut self) -> (Vec<u8>, Vec<u8>) {
        self.disarm();
        let stdout_tail = self.stdout_cleaner.finish();
        let stderr_tail = self.stderr_cleaner.finish();
        (stdout_tail, stderr_tail)
    }

    /// Finishes both streams (flushing non-matching EOF tails and zeroizing any unused secret)
    /// and produces a secret-free [`SudoSanitizedOutput`] from accumulated cleaned buffers.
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

/// Writes a one-shot stdin payload to an `AsyncWrite` sink, flushes it, and immediately zeroizes
/// the memory buffer regardless of whether the write succeeded or failed.
pub async fn write_stdin_payload_and_zeroize<W>(
    writer: &mut W,
    mut payload: Zeroizing<Vec<u8>>,
) -> CoreResult<()>
where
    W: AsyncWrite + Unpin,
{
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

/// Delivers a one-shot stdin payload via an async callback (such as `russh::Channel::data`),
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

/// Streaming prompt-nonce stripper that handles arbitrary chunk splits and standalone prompt lines.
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
                let mut hold = 0usize;
                for len in (1..=max_hold).rev() {
                    if rem[rem.len() - len..] == nonce[..len] {
                        hold = len;
                        break;
                    }
                }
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
    haystack
        .windows(needle.len())
        .position(|window| window == needle)
}
