use std::collections::HashMap;
use std::fmt;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use chrono::{DateTime, Utc};
use portico_protocol::{KbiChallenge, KbiPrompt};
use russh::MethodSet;
use russh::client::{self, Handle, KeyboardInteractiveAuthResponse};
use tokio::sync::oneshot;
use uuid::Uuid;
use zeroize::Zeroize;

use crate::{CoreError, CoreResult};

/// Default TTL for pending `keyboard-interactive` 2FA/OTP challenges before automatic cleanup.
pub const DEFAULT_KBI_TIMEOUT: Duration = Duration::from_secs(120);

/// Maximum number of RFC 4256 `InfoRequest` rounds allowed in a single authentication exchange.
pub const MAX_KBI_ROUNDS: usize = 6;

/// Classification of an individual SSH `keyboard-interactive` prompt.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum KbiPromptKind {
    /// Regular login password prompt eligible for automatic Vault password fill (once per exchange).
    Password,
    /// Interactive 2FA/OTP/verification/unknown prompt that must wait for user input via `KbiChallenge`.
    Interactive,
}

/// Outcome of a `keyboard-interactive` authentication exchange.
#[derive(Debug, Clone)]
pub enum KeyboardInteractiveAuthOutcome {
    Success,
    Failure {
        remaining_methods: MethodSet,
        partial_success: bool,
    },
}

/// Configuration passed into [`drive_keyboard_interactive_auth`].
pub struct KbiAuthContext<'a> {
    pub host_name: &'a str,
    pub username: &'a str,
    /// Optional Vault login password for auto-filling regular password prompts (never logged or echoed).
    pub vault_password: Option<&'a str>,
    /// Optional broker used to publish interactive 2FA/OTP challenges and wait for user responses.
    pub broker: Option<&'a KbiChallengeBroker>,
    /// Timeout for individual SSH network roundtrips.
    pub network_timeout: Duration,
    /// Override timeout for waiting on user 2FA/OTP input (defaults to `broker.default_timeout()`).
    pub challenge_timeout: Option<Duration>,
}

enum KbiResolution {
    Responded(Vec<String>),
    Cancelled,
}

impl fmt::Debug for KbiResolution {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Responded(items) => f
                .debug_tuple("Responded")
                .field(&format!("<{} redacted>", items.len()))
                .finish(),
            Self::Cancelled => f.write_str("Cancelled"),
        }
    }
}

struct PendingChallenge {
    challenge: KbiChallenge,
    responder: oneshot::Sender<KbiResolution>,
}

/// In-memory broker coordinating pending multi-step SSH `keyboard-interactive` 2FA challenges.
///
/// Uses a synchronous `std::sync::Mutex` so dropped/aborted authentication tasks clean up their
/// pending challenges immediately via RAII without needing async drop.
#[derive(Clone)]
pub struct KbiChallengeBroker {
    inner: Arc<Mutex<HashMap<Uuid, PendingChallenge>>>,
    default_timeout: Duration,
}

impl Default for KbiChallengeBroker {
    fn default() -> Self {
        Self::new()
    }
}

impl KbiChallengeBroker {
    pub fn new() -> Self {
        Self::with_default_timeout(DEFAULT_KBI_TIMEOUT)
    }

    pub fn with_default_timeout(default_timeout: Duration) -> Self {
        Self {
            inner: Arc::new(Mutex::new(HashMap::new())),
            default_timeout: default_timeout.max(Duration::from_millis(50)),
        }
    }

    pub fn default_timeout(&self) -> Duration {
        self.default_timeout
    }

    /// Registers a new pending challenge and returns its public metadata alongside an awaitable waiter.
    pub fn register(
        &self,
        host_name: &str,
        username: &str,
        name: &str,
        instructions: &str,
        prompts: Vec<KbiPrompt>,
        timeout: Duration,
    ) -> (KbiChallenge, KbiChallengeWaiter) {
        let now = Utc::now();
        let ttl = chrono::Duration::from_std(timeout)
            .unwrap_or_else(|_| chrono::Duration::seconds(DEFAULT_KBI_TIMEOUT.as_secs() as i64));
        let challenge_id = Uuid::new_v4();
        let challenge = KbiChallenge {
            challenge_id,
            host_name: host_name.to_string(),
            username: username.to_string(),
            name: name.to_string(),
            instructions: instructions.to_string(),
            prompts,
            created_at: now,
            expires_at: now + ttl,
        };
        let (tx, rx) = oneshot::channel();
        if let Ok(mut map) = self.inner.lock() {
            prune_expired_locked(&mut map, now);
            map.insert(
                challenge_id,
                PendingChallenge {
                    challenge: challenge.clone(),
                    responder: tx,
                },
            );
        }
        let waiter = KbiChallengeWaiter {
            challenge_id,
            broker: self.clone(),
            rx: Some(rx),
            timeout,
        };
        (challenge, waiter)
    }

    /// Lists all active (non-expired) challenges ordered oldest-first, pruning expired entries.
    pub fn list(&self) -> Vec<KbiChallenge> {
        let now = Utc::now();
        let Ok(mut map) = self.inner.lock() else {
            return Vec::new();
        };
        prune_expired_locked(&mut map, now);
        let mut out: Vec<KbiChallenge> = map.values().map(|p| p.challenge.clone()).collect();
        out.sort_by_key(|c| (c.created_at, c.challenge_id));
        out
    }

    /// Fetches a single active challenge by ID, pruning expired entries first.
    pub fn get(&self, challenge_id: Uuid) -> Option<KbiChallenge> {
        let now = Utc::now();
        let mut map = self.inner.lock().ok()?;
        prune_expired_locked(&mut map, now);
        map.get(&challenge_id).map(|p| p.challenge.clone())
    }

    /// Resolves a pending challenge with user-supplied answers (never logged).
    ///
    /// On response-count mismatch the challenge remains pending so the user can retry.
    pub fn respond(&self, challenge_id: Uuid, mut responses: Vec<String>) -> CoreResult<()> {
        let now = Utc::now();
        let entry = {
            let mut map = self
                .inner
                .lock()
                .map_err(|_| CoreError::Ssh("kbi broker lock poisoned".into()))?;
            prune_expired_locked(&mut map, now);
            let Some(pending) = map.get(&challenge_id) else {
                zeroize_vec(&mut responses);
                return Err(CoreError::NotFound(format!(
                    "kbi challenge '{challenge_id}' (expired or already resolved)"
                )));
            };
            let expected = pending.challenge.prompts.len();
            if responses.len() != expected {
                let got = responses.len();
                zeroize_vec(&mut responses);
                return Err(CoreError::InvalidInput(format!(
                    "expected {expected} response(s) for kbi challenge '{challenge_id}', got {got}"
                )));
            }
            map.remove(&challenge_id)
        };
        let Some(entry) = entry else {
            zeroize_vec(&mut responses);
            return Err(CoreError::NotFound(format!(
                "kbi challenge '{challenge_id}'"
            )));
        };
        if let Err(resolution) = entry.responder.send(KbiResolution::Responded(responses)) {
            if let KbiResolution::Responded(mut unsent) = resolution {
                zeroize_vec(&mut unsent);
            }
            return Err(CoreError::NotFound(format!(
                "kbi challenge '{challenge_id}' waiter already closed"
            )));
        }
        Ok(())
    }

    /// Cancels a pending challenge and wakes the suspended SSH authentication task.
    pub fn cancel(&self, challenge_id: Uuid) -> CoreResult<()> {
        let now = Utc::now();
        let entry = {
            let mut map = self
                .inner
                .lock()
                .map_err(|_| CoreError::Ssh("kbi broker lock poisoned".into()))?;
            prune_expired_locked(&mut map, now);
            map.remove(&challenge_id)
        };
        let Some(entry) = entry else {
            return Err(CoreError::NotFound(format!(
                "kbi challenge '{challenge_id}'"
            )));
        };
        let _ = entry.responder.send(KbiResolution::Cancelled);
        Ok(())
    }

    /// Cancels all active challenges (used during graceful daemon shutdown).
    pub fn cancel_all(&self) -> usize {
        let Ok(mut map) = self.inner.lock() else {
            return 0;
        };
        let drained: Vec<PendingChallenge> = map.drain().map(|(_, v)| v).collect();
        let count = drained.len();
        for entry in drained {
            let _ = entry.responder.send(KbiResolution::Cancelled);
        }
        count
    }

    fn remove_silent(&self, challenge_id: Uuid) {
        if let Ok(mut map) = self.inner.lock() {
            map.remove(&challenge_id);
        }
    }
}

/// Waiter for a single pending `KbiChallenge`. Automatically removes the challenge if dropped.
pub struct KbiChallengeWaiter {
    challenge_id: Uuid,
    broker: KbiChallengeBroker,
    rx: Option<oneshot::Receiver<KbiResolution>>,
    timeout: Duration,
}

impl KbiChallengeWaiter {
    pub fn challenge_id(&self) -> Uuid {
        self.challenge_id
    }

    pub async fn wait(mut self) -> CoreResult<Vec<String>> {
        let Some(rx) = self.rx.take() else {
            return Err(CoreError::Ssh(
                "keyboard-interactive challenge waiter already consumed".into(),
            ));
        };
        let outcome = tokio::time::timeout(self.timeout, rx).await;
        self.broker.remove_silent(self.challenge_id);
        match outcome {
            Ok(Ok(KbiResolution::Responded(answers))) => Ok(answers),
            Ok(Ok(KbiResolution::Cancelled)) => Err(CoreError::Ssh(
                "keyboard-interactive 2FA challenge cancelled by user".into(),
            )),
            Ok(Err(_)) => Err(CoreError::Ssh(
                "keyboard-interactive 2FA challenge closed before response".into(),
            )),
            Err(_) => Err(CoreError::Ssh(format!(
                "keyboard-interactive 2FA challenge timed out after {}ms",
                self.timeout.as_millis()
            ))),
        }
    }
}

impl Drop for KbiChallengeWaiter {
    fn drop(&mut self) {
        self.broker.remove_silent(self.challenge_id);
    }
}

fn prune_expired_locked(map: &mut HashMap<Uuid, PendingChallenge>, now: DateTime<Utc>) {
    map.retain(|_, pending| pending.challenge.expires_at > now);
}

fn zeroize_vec(items: &mut Vec<String>) {
    for item in items.iter_mut() {
        item.zeroize();
    }
    items.clear();
}

/// Classifies an RFC 4256 prompt as either a regular password prompt or an interactive 2FA/OTP prompt.
///
/// OTP/2FA keywords are always checked before generic password keywords so phrases like
/// `"One-time password (OTP):"` or `"MFA Password:"` are never auto-filled with the login password.
pub fn classify_kbi_prompt(prompt: &str, name: &str, instructions: &str) -> KbiPromptKind {
    let p = prompt.trim().to_ascii_lowercase();
    if contains_otp_keyword(&p) {
        return KbiPromptKind::Interactive;
    }
    if contains_password_keyword(&p) {
        return KbiPromptKind::Password;
    }
    // Ambiguous/empty prompt: check context only as a hint toward interactive, and always fail safe.
    let _ = (name, instructions);
    KbiPromptKind::Interactive
}

fn contains_otp_keyword(lower: &str) -> bool {
    const OTP_KEYWORDS: &[&str] = &[
        "otp",
        "totp",
        "hotp",
        "2fa",
        "mfa",
        "one-time",
        "one time",
        "onetime",
        "verification",
        "verify",
        "authenticator",
        "token",
        "passcode",
        "duo",
        "yubikey",
        "security code",
        "auth code",
        "access code",
        "challenge",
        "captcha",
        "code",
        "pin",
        "验证码",
        "动态码",
        "动态口令",
        "动态",
        "一次性",
        "口令码",
        "令牌",
        "二次验证",
        "双重验证",
        "校验码",
    ];
    OTP_KEYWORDS.iter().any(|kw| lower.contains(kw))
}

fn contains_password_keyword(lower: &str) -> bool {
    const PASSWORD_KEYWORDS: &[&str] = &["password", "passwd", "密码", "口令"];
    PASSWORD_KEYWORDS.iter().any(|kw| lower.contains(kw))
}

fn summarize_prompt_labels(prompts: &[KbiPrompt]) -> String {
    let labels: Vec<String> = prompts
        .iter()
        .map(|p| {
            let trimmed = p.prompt.trim();
            if trimmed.is_empty() {
                "<empty prompt>".to_string()
            } else {
                trimmed.to_string()
            }
        })
        .collect();
    labels.join(", ")
}

/// Drives a multi-step RFC 4256 SSH `keyboard-interactive` authentication exchange.
///
/// Regular password prompts are auto-filled from `ctx.vault_password` at most once per exchange.
/// OTP/2FA/verification (and any repeated or unrecognized) prompts suspend and publish a
/// [`KbiChallenge`] to `ctx.broker`, resuming as soon as `respond` or `cancel` arrives.
pub async fn drive_keyboard_interactive_auth<H>(
    handle: &mut Handle<H>,
    ctx: KbiAuthContext<'_>,
) -> CoreResult<KeyboardInteractiveAuthOutcome>
where
    H: client::Handler + Send + 'static,
{
    let mut resp = tokio::time::timeout(
        ctx.network_timeout,
        handle.authenticate_keyboard_interactive_start(ctx.username, None::<String>),
    )
    .await
    .map_err(|_| CoreError::Ssh("keyboard-interactive authentication timed out".into()))?
    .map_err(|e| CoreError::Ssh(format!("keyboard-interactive auth error: {e}")))?;

    let vault_pw = ctx.vault_password.map(|p| p.trim_end_matches(['\r', '\n']));
    let mut auto_password_used = false;

    for _round in 0..MAX_KBI_ROUNDS {
        match resp {
            KeyboardInteractiveAuthResponse::Success => {
                return Ok(KeyboardInteractiveAuthOutcome::Success);
            }
            KeyboardInteractiveAuthResponse::Failure {
                remaining_methods,
                partial_success,
            } => {
                return Ok(KeyboardInteractiveAuthOutcome::Failure {
                    remaining_methods,
                    partial_success,
                });
            }
            KeyboardInteractiveAuthResponse::InfoRequest {
                name,
                instructions,
                prompts,
            } => {
                let mut answers: Vec<Option<String>> = vec![None; prompts.len()];
                let mut interactive_indices = Vec::new();
                let mut interactive_prompts = Vec::new();
                let mut used_pw_this_round = false;

                for (idx, p) in prompts.iter().enumerate() {
                    let kind = classify_kbi_prompt(&p.prompt, &name, &instructions);
                    if kind == KbiPromptKind::Password && !auto_password_used {
                        if let Some(pw) = vault_pw {
                            answers[idx] = Some(pw.to_string());
                            used_pw_this_round = true;
                            continue;
                        }
                    }
                    interactive_indices.push(idx);
                    interactive_prompts.push(KbiPrompt {
                        prompt: p.prompt.clone(),
                        echo: p.echo,
                    });
                }

                if used_pw_this_round {
                    auto_password_used = true;
                }

                if !interactive_prompts.is_empty() {
                    let Some(broker) = ctx.broker else {
                        zeroize_opt_vec(&mut answers);
                        return Err(CoreError::Ssh(format!(
                            "远端主机 '{}' 需要交互式 2FA/OTP 验证（{}），当前连接未挂载 KBI 动态问答通道",
                            ctx.host_name,
                            summarize_prompt_labels(&interactive_prompts)
                        )));
                    };
                    let wait_timeout = ctx
                        .challenge_timeout
                        .unwrap_or_else(|| broker.default_timeout());
                    let (_challenge, waiter) = broker.register(
                        ctx.host_name,
                        ctx.username,
                        &name,
                        &instructions,
                        interactive_prompts,
                        wait_timeout,
                    );
                    let mut user_answers = match waiter.wait().await {
                        Ok(a) => a,
                        Err(err) => {
                            zeroize_opt_vec(&mut answers);
                            return Err(err);
                        }
                    };
                    if user_answers.len() != interactive_indices.len() {
                        zeroize_vec(&mut user_answers);
                        zeroize_opt_vec(&mut answers);
                        return Err(CoreError::Ssh(
                            "keyboard-interactive response count mismatch".into(),
                        ));
                    }
                    for (orig_idx, ans) in
                        interactive_indices.into_iter().zip(user_answers.iter_mut())
                    {
                        answers[orig_idx] = Some(std::mem::take(ans));
                    }
                    zeroize_vec(&mut user_answers);
                }

                let final_answers: Vec<String> =
                    answers.into_iter().map(Option::unwrap_or_default).collect();

                resp = tokio::time::timeout(
                    ctx.network_timeout,
                    handle.authenticate_keyboard_interactive_respond(final_answers),
                )
                .await
                .map_err(|_| CoreError::Ssh("keyboard-interactive response timed out".into()))?
                .map_err(|e| CoreError::Ssh(format!("keyboard-interactive auth error: {e}")))?;
            }
        }
    }

    Err(CoreError::Ssh(format!(
        "keyboard-interactive authentication exceeded {MAX_KBI_ROUNDS} rounds on '{}'",
        ctx.host_name
    )))
}

fn zeroize_opt_vec(items: &mut [Option<String>]) {
    for slot in items.iter_mut() {
        if let Some(s) = slot.as_mut() {
            s.zeroize();
        }
        *slot = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn classifies_password_and_otp_prompts_safely() {
        assert_eq!(
            classify_kbi_prompt("Password:", "", ""),
            KbiPromptKind::Password
        );
        assert_eq!(
            classify_kbi_prompt("ops@prod's password: ", "PAM", ""),
            KbiPromptKind::Password
        );
        assert_eq!(
            classify_kbi_prompt("请输入密码：", "", ""),
            KbiPromptKind::Password
        );

        // OTP phrases containing "password" must NEVER be auto-filled with Vault password.
        assert_eq!(
            classify_kbi_prompt("One-time password (OTP): ", "", ""),
            KbiPromptKind::Interactive
        );
        assert_eq!(
            classify_kbi_prompt("MFA Password:", "", ""),
            KbiPromptKind::Interactive
        );
        assert_eq!(
            classify_kbi_prompt("Verification code: ", "", ""),
            KbiPromptKind::Interactive
        );
        assert_eq!(
            classify_kbi_prompt("请输入6位动态验证码：", "", ""),
            KbiPromptKind::Interactive
        );
        assert_eq!(
            classify_kbi_prompt("Passcode: ", "", ""),
            KbiPromptKind::Interactive
        );
        // Unknown prompts fail safe to Interactive.
        assert_eq!(
            classify_kbi_prompt("Answer:", "", ""),
            KbiPromptKind::Interactive
        );
    }

    #[tokio::test]
    async fn broker_validates_count_handles_cancel_and_prunes_expired() {
        let broker = KbiChallengeBroker::with_default_timeout(Duration::from_millis(80));
        let (ch, waiter) = broker.register(
            "bastion",
            "ops",
            "MFA",
            "Enter OTP",
            vec![KbiPrompt {
                prompt: "OTP: ".into(),
                echo: false,
            }],
            Duration::from_secs(5),
        );
        assert_eq!(broker.list().len(), 1);
        assert!(broker.respond(ch.challenge_id, vec![]).is_err());
        // Still pending after mismatch so user can retry.
        assert_eq!(broker.list().len(), 1);
        broker.respond(ch.challenge_id, vec!["123456".into()]).unwrap();
        assert_eq!(waiter.wait().await.unwrap(), vec!["123456".to_string()]);
        assert!(broker.list().is_empty());

        let (ch_cancel, waiter_cancel) = broker.register(
            "bastion",
            "ops",
            "MFA",
            "",
            vec![KbiPrompt {
                prompt: "OTP: ".into(),
                echo: false,
            }],
            Duration::from_secs(5),
        );
        broker.cancel(ch_cancel.challenge_id).unwrap();
        assert!(waiter_cancel.wait().await.unwrap_err().to_string().contains("cancelled"));
        assert!(broker.list().is_empty());

        let (ch_exp, waiter_exp) = broker.register(
            "bastion",
            "ops",
            "MFA",
            "",
            vec![KbiPrompt {
                prompt: "OTP: ".into(),
                echo: false,
            }],
            Duration::from_millis(60),
        );
        assert!(waiter_exp.wait().await.unwrap_err().to_string().contains("timed out"));
        assert!(broker.get(ch_exp.challenge_id).is_none());
        assert!(broker.list().is_empty());
        assert!(broker.respond(ch_exp.challenge_id, vec!["000000".into()]).is_err());
    }

    #[tokio::test]
    async fn dropping_waiter_immediately_cleans_up_challenge() {
        let broker = KbiChallengeBroker::new();
        let (ch, waiter) = broker.register(
            "edge",
            "root",
            "2FA",
            "",
            vec![KbiPrompt {
                prompt: "Code: ".into(),
                echo: false,
            }],
            Duration::from_secs(30),
        );
        assert!(broker.get(ch.challenge_id).is_some());
        drop(waiter);
        assert!(broker.get(ch.challenge_id).is_none());
    }
}
