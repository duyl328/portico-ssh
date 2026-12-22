use std::sync::Arc;
use std::time::Duration;

use portico_protocol::{BastionStep, TransportMode};
use russh::ChannelMsg;
use russh::client::{self, Handle};
use tokio::time::Instant;
use uuid::Uuid;

use crate::ai::strip_ansi;
use crate::ssh::client::ExecOutput;
use crate::ssh::client_auth::PorticoClientHandler;
use crate::ssh::terminal::shell_quote;
use crate::{CoreError, CoreResult};

/// Maximum number of expect/send menu navigation steps allowed for a single bastion host.
pub const MAX_BASTION_STEPS: usize = 20;

/// Default per-step expect timeout in milliseconds when a step specifies `0`.
pub const DEFAULT_BASTION_STEP_TIMEOUT_MS: u64 = 10_000;

/// Minimum clamped per-step timeout in milliseconds.
const MIN_BASTION_STEP_TIMEOUT_MS: u64 = 50;

/// Maximum clamped per-step timeout in milliseconds.
const MAX_BASTION_STEP_TIMEOUT_MS: u64 = 300_000;

/// Upper bound on retained bootstrap transcript bytes to avoid unbounded growth on noisy MOTDs.
const MAX_BOOTSTRAP_BUFFER_BYTES: usize = 512 * 1024;

/// Sentinel prefix emitted before each command executed inside an isolated `BastionShell`.
pub const SENTINEL_BEGIN_PREFIX: &str = "__PORTICO_BEGIN_";

/// Sentinel prefix emitted after each command together with its numeric exit status.
pub const SENTINEL_END_PREFIX: &str = "__PORTICO_END_";

/// Extracted pure output and exit status from a sentinel-framed bastion command execution.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SentinelFrame {
    pub stdout: String,
    pub exit_code: u32,
}

/// Validates a host's `TransportMode` configuration statically before opening any connection.
pub fn validate_transport_mode(mode: &TransportMode) -> CoreResult<()> {
    match mode {
        TransportMode::Exec => Ok(()),
        TransportMode::BastionShell { steps, .. } => validate_bastion_steps(steps),
    }
}

/// Statically validates bastion menu expect/send steps:
/// - enforces `steps.len() <= MAX_BASTION_STEPS` (20)
/// - rejects NUL bytes
/// - rejects obvious plaintext password / passphrase / OTP / 2FA keywords in `send` and `expect`
///   without echoing sensitive values back in error messages.
pub fn validate_bastion_steps(steps: &[BastionStep]) -> CoreResult<()> {
    if steps.len() > MAX_BASTION_STEPS {
        return Err(CoreError::InvalidInput(format!(
            "bastion menu exceeds maximum of {MAX_BASTION_STEPS} steps (got {})",
            steps.len()
        )));
    }

    for (idx, step) in steps.iter().enumerate() {
        let step_num = idx + 1;
        if step.send.contains('\0') || step.expect.contains('\0') {
            return Err(CoreError::InvalidInput(format!(
                "bastion step #{step_num} contains invalid NUL byte"
            )));
        }
        if contains_secret_keyword(&step.send) || contains_secret_prompt_keyword(&step.expect) {
            return Err(CoreError::InvalidInput(format!(
                "bastion step #{step_num} rejected: plaintext passwords, passphrases, or OTP/2FA \
                 credentials must never be stored in bastion menu steps; use Vault credentials \
                 and interactive KBI 2FA instead"
            )));
        }
    }

    Ok(())
}

fn contains_secret_keyword(text: &str) -> bool {
    let lower = text.to_ascii_lowercase();

    const FORBIDDEN_SUBSTRINGS: &[&str] = &[
        "password",
        "passwd",
        "passphrase",
        "passcode",
        "sshpass",
        "verification code",
        "verification_code",
        "authenticator",
        "auth_code",
        "authcode",
        "pin_code",
        "pincode",
        "secret_key",
        "api_key",
        "apikey",
        "bearer ",
        "otp=",
        "otp:",
        "totp=",
        "totp:",
        "2fa=",
        "2fa:",
        "mfa=",
        "mfa:",
        "token=",
        "token:",
        "secret=",
        "secret:",
        "pin=",
        "pin:",
    ];
    if FORBIDDEN_SUBSTRINGS.iter().any(|kw| lower.contains(kw)) {
        return true;
    }

    const FORBIDDEN_TOKENS: &[&str] = &["otp", "totp", "hotp", "2fa", "mfa", "secret", "token"];
    for token in lower.split(|c: char| !c.is_ascii_alphanumeric()) {
        if FORBIDDEN_TOKENS.contains(&token) {
            return true;
        }
    }

    false
}

fn contains_secret_prompt_keyword(expect: &str) -> bool {
    let lower = expect.to_ascii_lowercase();

    const FORBIDDEN_PROMPT_SUBSTRINGS: &[&str] = &[
        "password",
        "passwd",
        "passphrase",
        "passcode",
        "verification code",
        "verification_code",
        "authenticator",
        "auth code",
        "enter pin",
        "pin code",
        "otp:",
        "otp ",
        "2fa:",
        "2fa ",
        "mfa:",
        "mfa ",
    ];
    if FORBIDDEN_PROMPT_SUBSTRINGS
        .iter()
        .any(|kw| lower.contains(kw))
    {
        return true;
    }

    const FORBIDDEN_PROMPT_TOKENS: &[&str] = &["otp", "totp", "hotp", "2fa", "mfa"];
    for token in lower.split(|c: char| !c.is_ascii_alphanumeric()) {
        if FORBIDDEN_PROMPT_TOKENS.contains(&token) {
            return true;
        }
    }

    false
}

/// Generates a fresh 16-hex-character random nonce for sentinel command framing.
pub fn generate_sentinel_nonce() -> String {
    let simple = Uuid::new_v4().simple().to_string();
    simple[..16].to_string()
}

/// Wraps a POSIX command with split-literal boundary sentinels so PTY command-line echo
/// can never falsely match `__PORTICO_BEGIN_<nonce>__` or `__PORTICO_END_<nonce>_$?__`.
///
/// The user command is executed inside `sh -c ...` so `exit N`, `cd ... || exit 1`, or
/// shell option changes never terminate or corrupt the persistent bastion shell.
pub fn build_sentinel_command(command: &str, nonce: &str) -> String {
    let exec_expr = if !command.contains('\n') && !command.contains('\r') {
        format!("sh -c {}", shell_quote(command))
    } else {
        let escaped = escape_for_posix_printf(command);
        format!("sh -c \"$(printf '{escaped}')\"")
    };

    format!(
        "printf '\\n%s%s\\n' '{SENTINEL_BEGIN_PREFIX}' '{nonce}__'; \
         {exec_expr}; \
         __portico_rc=$?; \
         printf '\\n%s%s_%d__\\n' '{SENTINEL_END_PREFIX}' '{nonce}' \"$__portico_rc\"\n"
    )
}

fn escape_for_posix_printf(input: &str) -> String {
    let mut out = String::with_capacity(input.len() + 16);
    for ch in input.chars() {
        match ch {
            '\\' => out.push_str("\\\\"),
            '%' => out.push_str("%%"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\'' => out.push_str("'\\''"),
            other => out.push(other),
        }
    }
    out
}

/// Parses a completed sentinel-framed output block from a raw PTY stream.
/// Returns `None` if the end sentinel line has not yet been completely received.
pub fn parse_sentinel_output(raw_pty_output: &str, nonce: &str) -> Option<SentinelFrame> {
    let cleaned = strip_ansi(raw_pty_output);
    let begin_marker = format!("{SENTINEL_BEGIN_PREFIX}{nonce}__");
    let end_prefix = format!("{SENTINEL_END_PREFIX}{nonce}_");

    let body_start = find_begin_body_offset(&cleaned, &begin_marker)?;
    let rest = &cleaned[body_start..];

    for (line_start, line, has_newline) in iter_lines_with_offsets(rest) {
        if !has_newline {
            // Wait until the end sentinel line is newline-terminated so partial chunks never race.
            continue;
        }
        if let Some(exit_code) = parse_end_sentinel_line(line, &end_prefix) {
            // `printf '\n%s%s_%d__\n'` emits a single leading '\n' right before the end sentinel
            // so commands without a trailing newline remain cleanly separated. Strip exactly that one '\n'.
            let stdout = if line_start > 0 && rest.as_bytes()[line_start - 1] == b'\n' {
                rest[..line_start - 1].to_string()
            } else {
                rest[..line_start].to_string()
            };
            return Some(SentinelFrame { stdout, exit_code });
        }
    }

    None
}

/// Extracts any partial stdout already emitted after `__PORTICO_BEGIN_<nonce>__` before a timeout.
pub fn extract_partial_sentinel_output(raw_pty_output: &str, nonce: &str) -> String {
    let cleaned = strip_ansi(raw_pty_output);
    let begin_marker = format!("{SENTINEL_BEGIN_PREFIX}{nonce}__");
    let Some(body_start) = find_begin_body_offset(&cleaned, &begin_marker) else {
        return String::new();
    };
    cleaned[body_start..].to_string()
}

fn find_begin_body_offset(cleaned: &str, begin_marker: &str) -> Option<usize> {
    for (line_start, line, has_newline) in iter_lines_with_offsets(cleaned) {
        if has_newline && line == begin_marker {
            return Some(line_start + line.len() + 1);
        }
    }
    None
}

fn parse_end_sentinel_line(line: &str, end_prefix: &str) -> Option<u32> {
    let rest = line.strip_prefix(end_prefix)?;
    let digits = rest.strip_suffix("__")?;
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    digits.parse::<u32>().ok()
}

/// Yields `(line_start_byte_offset, line_without_lf, terminated_by_lf)` over `s`.
fn iter_lines_with_offsets(s: &str) -> impl Iterator<Item = (usize, &str, bool)> {
    let mut cursor = 0usize;
    let bytes = s.as_bytes();
    std::iter::from_fn(move || {
        if cursor >= bytes.len() {
            return None;
        }
        let start = cursor;
        match s[cursor..].find('\n') {
            Some(rel_nl) => {
                let end = cursor + rel_nl;
                cursor = end + 1;
                Some((start, &s[start..end], true))
            }
            None => {
                cursor = bytes.len();
                Some((start, &s[start..], false))
            }
        }
    })
}

fn effective_step_timeout(timeout_ms: u64) -> Duration {
    let ms = if timeout_ms == 0 {
        DEFAULT_BASTION_STEP_TIMEOUT_MS
    } else {
        timeout_ms.clamp(MIN_BASTION_STEP_TIMEOUT_MS, MAX_BASTION_STEP_TIMEOUT_MS)
    };
    Duration::from_millis(ms)
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct BastionConfigKey {
    steps: Vec<BastionStep>,
    ready_prompt: Option<String>,
}

/// Isolated persistent interactive PTY shell routed through a menu-driven bastion host.
///
/// Kept completely separate from standard `TransportMode::Exec` pooled SSH sessions so normal
/// hosts incur zero behavioral or performance overhead.
pub struct BastionShell {
    handle: Arc<Handle<PorticoClientHandler>>,
    channel: russh::Channel<client::Msg>,
    endpoint_id: Uuid,
    fingerprint: String,
    config_key: BastionConfigKey,
    closed: bool,
}

impl BastionShell {
    /// Opens an interactive PTY shell on an authenticated SSH handle and drives the configured
    /// expect/send bastion menu state machine until the target shell is ready.
    pub async fn open_on_handle(
        handle: Arc<Handle<PorticoClientHandler>>,
        endpoint_id: Uuid,
        fingerprint: String,
        steps: &[BastionStep],
        ready_prompt: Option<&str>,
        connect_timeout: Duration,
    ) -> CoreResult<Self> {
        validate_bastion_steps(steps)?;

        let mut channel = tokio::time::timeout(connect_timeout, handle.channel_open_session())
            .await
            .map_err(|_| {
                CoreError::Ssh(format!(
                    "bastion channel open timed out after {}ms",
                    connect_timeout.as_millis()
                ))
            })?
            .map_err(|e| CoreError::Ssh(format!("bastion channel open failed: {e}")))?;

        tokio::time::timeout(
            connect_timeout,
            channel.request_pty(true, "xterm", 240, 48, 0, 0, &[]),
        )
        .await
        .map_err(|_| {
            CoreError::Ssh(format!(
                "bastion PTY request timed out after {}ms",
                connect_timeout.as_millis()
            ))
        })?
        .map_err(|e| CoreError::Ssh(format!("bastion PTY request failed: {e}")))?;

        tokio::time::timeout(connect_timeout, channel.request_shell(true))
            .await
            .map_err(|_| {
                CoreError::Ssh(format!(
                    "bastion shell request timed out after {}ms",
                    connect_timeout.as_millis()
                ))
            })?
            .map_err(|e| CoreError::Ssh(format!("bastion shell request failed: {e}")))?;

        let mut raw_buf: Vec<u8> = Vec::with_capacity(4096);
        let mut clean_cursor: usize = 0;

        for (idx, step) in steps.iter().enumerate() {
            let step_timeout = effective_step_timeout(step.timeout_ms);
            let label = format!("menu step #{}", idx + 1);
            if !step.expect.is_empty() {
                wait_for_expect_pattern(
                    &mut channel,
                    &mut raw_buf,
                    &mut clean_cursor,
                    &step.expect,
                    step_timeout,
                    &label,
                )
                .await?;
            }

            let mut payload = step.send.as_bytes().to_vec();
            if step.send_newline {
                payload.push(b'\n');
            }
            tokio::time::timeout(step_timeout, channel.data_bytes(payload))
                .await
                .map_err(|_| {
                    CoreError::Ssh(format!(
                        "bastion {label} send timed out after {}ms",
                        step_timeout.as_millis()
                    ))
                })?
                .map_err(|e| CoreError::Ssh(format!("bastion {label} send failed: {e}")))?;
        }

        let normalized_ready = ready_prompt
            .map(|p| p.to_string())
            .filter(|p| !p.is_empty());
        if let Some(ref prompt) = normalized_ready {
            wait_for_expect_pattern(
                &mut channel,
                &mut raw_buf,
                &mut clean_cursor,
                prompt,
                connect_timeout,
                "ready_prompt",
            )
            .await?;
        }

        Ok(Self {
            handle,
            channel,
            endpoint_id,
            fingerprint,
            config_key: BastionConfigKey {
                steps: steps.to_vec(),
                ready_prompt: normalized_ready,
            },
            closed: false,
        })
    }

    pub fn fingerprint(&self) -> &str {
        &self.fingerprint
    }

    pub fn is_closed(&self) -> bool {
        self.closed
    }

    pub fn matches(
        &self,
        endpoint_id: Uuid,
        steps: &[BastionStep],
        ready_prompt: Option<&str>,
    ) -> bool {
        let normalized_ready = ready_prompt
            .map(|p| p.to_string())
            .filter(|p| !p.is_empty());
        !self.closed
            && self.endpoint_id == endpoint_id
            && self.config_key.steps == steps
            && self.config_key.ready_prompt == normalized_ready
    }

    /// Executes a command on this persistent bastion shell, returning an error on timeout.
    pub async fn exec(&mut self, command: &str, timeout: Duration) -> CoreResult<ExecOutput> {
        let out = self.exec_partial(command, timeout).await?;
        if out.timed_out {
            return Err(CoreError::Ssh(format!(
                "remote command timed out after {}ms",
                timeout.as_millis()
            )));
        }
        Ok(out)
    }

    /// Executes a command on this persistent bastion shell using random boundary sentinels,
    /// preserving any partial stdout already captured if the deadline expires.
    ///
    /// On timeout or channel closure, the shell is marked closed so subsequent calls open a clean
    /// bastion session rather than reading stale output from an interrupted command.
    pub async fn exec_partial(
        &mut self,
        command: &str,
        timeout: Duration,
    ) -> CoreResult<ExecOutput> {
        if self.closed {
            return Err(CoreError::Ssh("bastion shell session is closed".into()));
        }

        let nonce = generate_sentinel_nonce();
        let wire_cmd = build_sentinel_command(command, &nonce);

        let send_res =
            tokio::time::timeout(timeout, self.channel.data_bytes(wire_cmd.into_bytes())).await;
        match send_res {
            Ok(Ok(())) => {}
            Ok(Err(e)) => {
                self.closed = true;
                return Err(CoreError::Ssh(format!(
                    "failed to write command to bastion shell: {e}"
                )));
            }
            Err(_) => {
                self.closed = true;
                return Err(CoreError::Ssh(format!(
                    "writing command to bastion shell timed out after {}ms",
                    timeout.as_millis()
                )));
            }
        }

        let deadline = Instant::now() + timeout;
        let mut raw_buf: Vec<u8> = Vec::with_capacity(4096);

        loop {
            match tokio::time::timeout_at(deadline, self.channel.wait()).await {
                Ok(Some(msg)) => match msg {
                    ChannelMsg::Data { data } | ChannelMsg::ExtendedData { data, .. } => {
                        raw_buf.extend_from_slice(&data);
                        let text = String::from_utf8_lossy(&raw_buf);
                        if let Some(frame) = parse_sentinel_output(&text, &nonce) {
                            return Ok(ExecOutput {
                                stdout: frame.stdout,
                                stderr: String::new(),
                                exit_code: Some(frame.exit_code),
                                timed_out: false,
                            });
                        }
                    }
                    ChannelMsg::Eof | ChannelMsg::Close => {
                        self.closed = true;
                        let text = String::from_utf8_lossy(&raw_buf);
                        if let Some(frame) = parse_sentinel_output(&text, &nonce) {
                            return Ok(ExecOutput {
                                stdout: frame.stdout,
                                stderr: String::new(),
                                exit_code: Some(frame.exit_code),
                                timed_out: false,
                            });
                        }
                        return Err(CoreError::Ssh(
                            "bastion shell closed before command finished".into(),
                        ));
                    }
                    _ => {}
                },
                Ok(None) => {
                    self.closed = true;
                    let text = String::from_utf8_lossy(&raw_buf);
                    if let Some(frame) = parse_sentinel_output(&text, &nonce) {
                        return Ok(ExecOutput {
                            stdout: frame.stdout,
                            stderr: String::new(),
                            exit_code: Some(frame.exit_code),
                            timed_out: false,
                        });
                    }
                    return Err(CoreError::Ssh(
                        "bastion shell stream ended before command finished".into(),
                    ));
                }
                Err(_) => {
                    self.closed = true;
                    // Best-effort interrupt and tear down dirty PTY channel.
                    let _ = self.channel.data_bytes(&b"\x03"[..]).await;
                    let _ = self.channel.close().await;
                    let partial =
                        extract_partial_sentinel_output(&String::from_utf8_lossy(&raw_buf), &nonce);
                    return Ok(ExecOutput {
                        stdout: partial,
                        stderr: String::new(),
                        exit_code: None,
                        timed_out: true,
                    });
                }
            }
        }
    }

    /// Gracefully closes the isolated bastion PTY channel and underlying SSH session.
    pub async fn close(&mut self) {
        self.closed = true;
        let _ = self.channel.close().await;
        let _ = self
            .handle
            .disconnect(russh::Disconnect::ByApplication, "", "en")
            .await;
    }
}

async fn wait_for_expect_pattern(
    channel: &mut russh::Channel<client::Msg>,
    raw_buf: &mut Vec<u8>,
    clean_cursor: &mut usize,
    pattern: &str,
    timeout: Duration,
    label: &str,
) -> CoreResult<()> {
    // Fast path: pattern may already be present in buffered output from the previous packet.
    if try_advance_pattern(raw_buf, clean_cursor, pattern) {
        return Ok(());
    }

    let deadline = Instant::now() + timeout;
    loop {
        match tokio::time::timeout_at(deadline, channel.wait()).await {
            Ok(Some(msg)) => match msg {
                ChannelMsg::Data { data } | ChannelMsg::ExtendedData { data, .. } => {
                    raw_buf.extend_from_slice(&data);
                    trim_bootstrap_buffer(raw_buf, clean_cursor);
                    if try_advance_pattern(raw_buf, clean_cursor, pattern) {
                        return Ok(());
                    }
                }
                ChannelMsg::Failure => {
                    return Err(CoreError::Ssh(format!(
                        "bastion server rejected PTY/shell request while waiting for {label}"
                    )));
                }
                ChannelMsg::Eof | ChannelMsg::Close => {
                    return Err(CoreError::Ssh(format!(
                        "bastion channel closed while waiting for {label} ({pattern:?})"
                    )));
                }
                _ => {}
            },
            Ok(None) => {
                return Err(CoreError::Ssh(format!(
                    "bastion channel ended while waiting for {label} ({pattern:?})"
                )));
            }
            Err(_) => {
                return Err(CoreError::Ssh(format!(
                    "bastion {label} timed out after {}ms waiting for {pattern:?}",
                    timeout.as_millis()
                )));
            }
        }
    }
}

fn try_advance_pattern(raw_buf: &[u8], clean_cursor: &mut usize, pattern: &str) -> bool {
    let clean = strip_ansi(&String::from_utf8_lossy(raw_buf));
    if *clean_cursor > clean.len() {
        *clean_cursor = clean.len();
    }
    if let Some(rel) = clean[*clean_cursor..].find(pattern) {
        *clean_cursor += rel + pattern.len();
        true
    } else {
        false
    }
}

fn trim_bootstrap_buffer(raw_buf: &mut Vec<u8>, clean_cursor: &mut usize) {
    if raw_buf.len() <= MAX_BOOTSTRAP_BUFFER_BYTES {
        return;
    }
    let clean = strip_ansi(&String::from_utf8_lossy(raw_buf));
    let tail_start = (*clean_cursor).min(clean.len());
    let tail = clean[tail_start..].as_bytes().to_vec();
    *raw_buf = tail;
    *clean_cursor = 0;
}

#[cfg(test)]
mod tests {
    use super::*;

    fn step(expect: &str, send: &str) -> BastionStep {
        BastionStep {
            expect: expect.into(),
            send: send.into(),
            send_newline: true,
            timeout_ms: 5_000,
        }
    }

    #[test]
    fn validate_bastion_steps_accepts_legitimate_menus_up_to_20_steps() {
        let valid = vec![
            step("Opt>", "1"),
            step("Select target:", "prod-api-01"),
            step("Region:", "footpath-node-01"),
            step("Destination:", "desktop-lab-01"),
            step("Host:", "top-gateway"),
            step("", ""),
        ];
        assert!(validate_bastion_steps(&valid).is_ok());

        let exact_20: Vec<BastionStep> = (0..MAX_BASTION_STEPS)
            .map(|i| step("Menu>", &format!("{i}")))
            .collect();
        assert!(validate_bastion_steps(&exact_20).is_ok());
    }

    #[test]
    fn validate_bastion_steps_rejects_over_20_steps() {
        let too_many: Vec<BastionStep> = (0..=MAX_BASTION_STEPS)
            .map(|i| step("Menu>", &format!("{i}")))
            .collect();
        let err = validate_bastion_steps(&too_many)
            .expect_err("21 steps must be rejected")
            .to_string();
        assert!(err.contains("20"));
    }

    #[test]
    fn validate_bastion_steps_rejects_plaintext_password_and_otp_without_leaking_values() {
        let bad_cases = [
            step("Select:", "my_password_123"),
            step("Select:", "passwd"),
            step("Select:", "passphrase"),
            step("Select:", "otp:482910"),
            step("Select:", "totp 654321"),
            step("Select:", "2fa-code"),
            step("Select:", "sshpass -p hunter2 ssh box"),
            step("Select:", "token=abc999"),
            step("Password: ", "SuperSecretValue999"),
            step("Enter Verification Code (OTP): ", "482910"),
        ];

        for bad in bad_cases {
            let err = validate_bastion_steps(&[bad.clone()])
                .expect_err(&format!("expected rejection for {:?}", bad.expect))
                .to_string();
            assert!(
                err.contains("must never be stored"),
                "unexpected error: {err}"
            );
            // Secret payload must never be echoed into error text.
            assert!(!err.contains("SuperSecretValue999"));
            assert!(!err.contains("482910"));
            assert!(!err.contains("hunter2"));
        }
    }

    #[test]
    fn sentinel_command_is_immune_to_pty_echo_and_parses_exact_output_and_exit_code() {
        let nonce = "a1b2c3d4e5f60708";
        let cmd = build_sentinel_command("echo hello && exit 7", nonce);

        // Echoed wire command itself must never contain the contiguous begin or end markers.
        assert!(!cmd.contains(&format!("__PORTICO_BEGIN_{nonce}__")));
        assert!(!cmd.contains(&format!("__PORTICO_END_{nonce}_")));

        // Simulated PTY output with ANSI colors, CRLF, echoed command line, and trailing prompt.
        let pty_stream = format!(
            "\x1b[32mops@prod:~$\x1b[0m {cmd}\r\n\
             \r\n\
             __PORTICO_BEGIN_{nonce}__\r\n\
             \x1b[33mhello\x1b[0m\r\n\
             \r\n\
             __PORTICO_END_{nonce}_7__\r\n\
             \x1b[32mops@prod:~$\x1b[0m "
        );

        let frame = parse_sentinel_output(&pty_stream, nonce).expect("sentinel frame must parse");
        assert_eq!(frame.stdout, "hello\n");
        assert_eq!(frame.exit_code, 7);
    }

    #[test]
    fn sentinel_parser_handles_no_trailing_newline_empty_output_and_partial_timeout() {
        let nonce = "0011223344556677";

        // 1. Command without trailing newline (`printf hello`).
        let no_nl = format!(
            "echoed line\r\n__PORTICO_BEGIN_{nonce}__\r\nhello\r\n__PORTICO_END_{nonce}_0__\r\n$ "
        );
        let frame = parse_sentinel_output(&no_nl, nonce).unwrap();
        assert_eq!(frame.stdout, "hello");
        assert_eq!(frame.exit_code, 0);

        // 2. Empty output with non-zero exit (`exit 42`).
        let empty = format!(
            "echoed line\r\n__PORTICO_BEGIN_{nonce}__\r\n\r\n__PORTICO_END_{nonce}_42__\r\n$ "
        );
        let frame = parse_sentinel_output(&empty, nonce).unwrap();
        assert_eq!(frame.stdout, "");
        assert_eq!(frame.exit_code, 42);

        // 3. Incomplete stream before end sentinel returns None for parse and preserves partial body.
        let partial = format!(
            "echoed line\r\n__PORTICO_BEGIN_{nonce}__\r\nline-1\r\nline-2\r\n"
        );
        assert!(parse_sentinel_output(&partial, nonce).is_none());
        assert_eq!(
            extract_partial_sentinel_output(&partial, nonce),
            "line-1\nline-2\n"
        );
    }

    #[test]
    fn multiline_command_is_framed_on_single_pty_line() {
        let nonce = "deadbeefcafebabe";
        let cmd = build_sentinel_command("echo 'a%b'\necho c", nonce);
        // Exactly one trailing newline so the PTY receives a single command line.
        assert_eq!(cmd.matches('\n').count(), 1);
        assert!(cmd.ends_with('\n'));
    }
}
