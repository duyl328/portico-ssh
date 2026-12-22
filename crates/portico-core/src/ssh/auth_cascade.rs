use std::collections::HashSet;
use std::sync::Arc;
use std::time::Duration;

use portico_protocol::{AuthFailureGuidance, AuthRecommendedAction, AuthRef, Host};
use russh::MethodKind;
use russh::client::{AuthResult, Handle};
use russh::keys::{HashAlg, PrivateKey, PrivateKeyWithHashAlg};

use crate::CoreError;
use crate::ssh::auth_discovery::{
    AuthCandidatePlan, AuthCascadeOptions, MatchedCredential, score_key_relevance,
};
use crate::ssh::client::{
    PorticoClientHandler, ResolvedAuth, SshSessionPool, open_ssh_handshake,
};
use crate::ssh::kbi_challenge::{
    KbiAuthContext, KbiChallengeBroker, KeyboardInteractiveAuthOutcome,
    drive_keyboard_interactive_auth,
};

pub struct AuthenticatedCascade {
    pub handle: Handle<PorticoClientHandler>,
    pub fingerprint: String,
    pub matched: MatchedCredential,
    /// When the host was in `AgentOrDefault` ("auto") mode and a deterministic key succeeded,
    /// callers can persist this binding so subsequent connects succeed in 1 attempt.
    pub should_auto_bind: Option<AuthRef>,
}

pub struct CascadeFailure {
    pub error: CoreError,
    pub guidance: AuthFailureGuidance,
}

pub enum CascadeOutcome {
    Authenticated(AuthenticatedCascade),
    Failed(CascadeFailure),
}

/// Runs the full 4-tier SSH authentication cascade against `(address, port)`.
#[allow(clippy::too_many_arguments)]
pub async fn connect_ssh_with_cascade(
    host: &Host,
    address: &str,
    port: u16,
    plan: &AuthCandidatePlan,
    options: AuthCascadeOptions,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> CascadeOutcome {
    connect_ssh_with_cascade_in_pool(
        None,
        host,
        address,
        port,
        plan,
        options,
        keepalive_interval_secs,
        keepalive_count_max,
        idle_timeout_secs,
    )
    .await
}

/// Runs the full 4-tier SSH authentication cascade against `(address, port)`, honoring
/// `host.proxy_jump` whenever `pool` is provided.
#[allow(clippy::too_many_arguments)]
pub async fn connect_ssh_with_cascade_in_pool(
    pool: Option<&SshSessionPool>,
    host: &Host,
    address: &str,
    port: u16,
    plan: &AuthCandidatePlan,
    options: AuthCascadeOptions,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
) -> CascadeOutcome {
    connect_ssh_with_cascade_in_pool_with_kbi(
        pool,
        host,
        address,
        port,
        plan,
        options,
        keepalive_interval_secs,
        keepalive_count_max,
        idle_timeout_secs,
        None,
        None,
    )
    .await
}

/// Runs the 4-tier SSH authentication cascade with optional dynamic `keyboard-interactive` 2FA/OTP support.
#[allow(clippy::too_many_arguments)]
pub async fn connect_ssh_with_cascade_in_pool_with_kbi(
    pool: Option<&SshSessionPool>,
    host: &Host,
    address: &str,
    port: u16,
    plan: &AuthCandidatePlan,
    options: AuthCascadeOptions,
    keepalive_interval_secs: u64,
    keepalive_count_max: u32,
    idle_timeout_secs: u64,
    kbi_broker: Option<&KbiChallengeBroker>,
    kbi_challenge_timeout: Option<Duration>,
) -> CascadeOutcome {
    let mut handshakes_used = 0usize;
    let max_handshakes = options.max_handshakes.max(1);

    let open_fresh = || async {
        if let Some(p) = pool {
            p.open_handshake_for_host(
                host,
                address,
                port,
                host.fingerprint.clone(),
                options.trust_new_fingerprint,
                options.timeout,
            )
            .await
        } else {
            open_ssh_handshake(
                &host.name,
                address,
                port,
                host.fingerprint.clone(),
                options.trust_new_fingerprint,
                options.timeout,
                keepalive_interval_secs,
                keepalive_count_max,
                idle_timeout_secs,
            )
            .await
        }
    };

    let (mut handle, mut observed) = match open_fresh().await {
        Ok(pair) => {
            handshakes_used += 1;
            pair
        }
        Err(err) => {
            return CascadeOutcome::Failed(CascadeFailure {
                guidance: build_guidance(plan, Vec::new(), false, false),
                error: err,
            });
        }
    };

    let mut tried_sources: Vec<String> = Vec::new();
    let mut tried_fps: HashSet<String> = HashSet::new();
    let mut remote_allows_password = false;
    let mut saw_methods = false;
    #[cfg_attr(not(unix), allow(unused_mut))]
    let mut one_password_key_matched = false;

    // --- Explicit Auth Binding (VaultSecret or ExternalKeyFile) ---
    if !plan.host_is_auto {
        let label = plan
            .explicit_label
            .clone()
            .unwrap_or_else(|| "已绑定凭证".into());
        match &plan.explicit_auth {
            Some(Ok(auth)) => {
                tried_sources.push(format!("已绑定凭证（{label}）"));
                match try_resolved_auth(
                    &mut handle,
                    &host.name,
                    &host.username,
                    auth,
                    options.timeout,
                    kbi_broker,
                    kbi_challenge_timeout,
                )
                .await
                {
                    ExplicitAuthOutcome::Success => {
                        return CascadeOutcome::Authenticated(AuthenticatedCascade {
                            handle,
                            fingerprint: read_observed_fp(&observed),
                            matched: MatchedCredential::Explicit { label },
                            should_auto_bind: None,
                        });
                    }
                    ExplicitAuthOutcome::Failure { remaining_methods } => {
                        saw_methods = true;
                        remote_allows_password |= methods_allow_password(&remaining_methods);
                    }
                    ExplicitAuthOutcome::KbiAborted(err) => {
                        let _ = handle
                            .disconnect(russh::Disconnect::ByApplication, "", "en")
                            .await;
                        let guidance = build_guidance(
                            plan,
                            tried_sources,
                            remote_allows_password,
                            one_password_key_matched,
                        );
                        return CascadeOutcome::Failed(CascadeFailure {
                            error: err,
                            guidance,
                        });
                    }
                    ExplicitAuthOutcome::TransportError => {}
                }
            }
            Some(Err(reason)) => {
                tried_sources.push(format!("已绑定凭证不可用（{reason}）"));
            }
            None => {}
        }

        if let Some(ref sock) = plan.one_password_agent_socket {
            if options.allow_interactive_agent {
                tried_sources.push("1Password SSH Agent".into());
                let mut op_seen = tried_fps.clone();
                match try_ssh_agent(
                    host,
                    &mut handle,
                    &mut observed,
                    &mut handshakes_used,
                    max_handshakes,
                    &open_fresh,
                    sock,
                    true,
                    &mut op_seen,
                    &mut saw_methods,
                    &mut remote_allows_password,
                    options.timeout,
                )
                .await
                {
                    AgentTryOutcome::Authenticated(comment) => {
                        return CascadeOutcome::Authenticated(AuthenticatedCascade {
                            handle,
                            fingerprint: read_observed_fp(&observed),
                            matched: MatchedCredential::OnePasswordAgent { comment },
                            should_auto_bind: None,
                        });
                    }
                    AgentTryOutcome::ProbeMatched => {
                        one_password_key_matched = true;
                    }
                    AgentTryOutcome::NoMatch => {}
                }
            } else if options.probe_one_password_silently {
                let mut op_seen = tried_fps.clone();
                if matches!(
                    try_ssh_agent(
                        host,
                        &mut handle,
                        &mut observed,
                        &mut handshakes_used,
                        max_handshakes,
                        &open_fresh,
                        sock,
                        false,
                        &mut op_seen,
                        &mut saw_methods,
                        &mut remote_allows_password,
                        options.timeout,
                    )
                    .await,
                    AgentTryOutcome::ProbeMatched
                ) {
                    one_password_key_matched = true;
                }
            }
        }

        if !saw_methods {
            if let Ok(Ok(AuthResult::Failure {
                remaining_methods, ..
            })) = tokio::time::timeout(options.timeout, handle.authenticate_none(&host.username))
                .await
            {
                remote_allows_password |= methods_allow_password(&remaining_methods);
            }
        }

        let _ = handle
            .disconnect(russh::Disconnect::ByApplication, "", "en")
            .await;
        let guidance = build_guidance(
            plan,
            tried_sources,
            remote_allows_password,
            one_password_key_matched,
        );
        return CascadeOutcome::Failed(CascadeFailure {
            error: CoreError::Ssh(guidance.summary.clone()),
            guidance,
        });
    }

    // --- Tier 1: Portico Vault SSH Keys ---
    if !plan.vault_keys.is_empty() {
        tried_sources.push(format!("Portico 密钥库（{} 把）", plan.vault_keys.len()));
        for candidate in &plan.vault_keys {
            tried_fps.insert(candidate.fingerprint.clone());
            if try_key_with_rotation(
                &host.username,
                &candidate.key,
                &mut handle,
                &mut observed,
                &mut handshakes_used,
                max_handshakes,
                &open_fresh,
                &mut saw_methods,
                &mut remote_allows_password,
                options.timeout,
            )
            .await
            {
                return CascadeOutcome::Authenticated(AuthenticatedCascade {
                    handle,
                    fingerprint: read_observed_fp(&observed),
                    matched: MatchedCredential::VaultSecret {
                        secret_id: candidate.secret_id,
                        name: candidate.name.clone(),
                    },
                    should_auto_bind: Some(AuthRef::VaultSecret {
                        secret_id: candidate.secret_id,
                    }),
                });
            }
        }
    } else if plan.vault_locked {
        tried_sources.push("Portico 密钥库（当前已锁定）".into());
    }

    // --- Tier 2a: Local ~/.ssh Private Key Files ---
    if !plan.local_keys.is_empty() {
        tried_sources.push(format!("本机 ~/.ssh 密钥（{} 把）", plan.local_keys.len()));
        for candidate in &plan.local_keys {
            tried_fps.insert(candidate.fingerprint.clone());
            if try_key_with_rotation(
                &host.username,
                &candidate.key,
                &mut handle,
                &mut observed,
                &mut handshakes_used,
                max_handshakes,
                &open_fresh,
                &mut saw_methods,
                &mut remote_allows_password,
                options.timeout,
            )
            .await
            {
                return CascadeOutcome::Authenticated(AuthenticatedCascade {
                    handle,
                    fingerprint: read_observed_fp(&observed),
                    matched: MatchedCredential::LocalKeyFile {
                        path: candidate.path.clone(),
                    },
                    should_auto_bind: Some(AuthRef::ExternalKeyFile {
                        path: candidate.path.clone(),
                    }),
                });
            }
        }
    }

    // --- Tier 2b: Silent System SSH Agent (non-1Password) ---
    if let Some(ref sock) = plan.system_agent_socket {
        tried_sources.push("系统 SSH Agent".into());
        if let AgentTryOutcome::Authenticated(comment) = try_ssh_agent(
            host,
            &mut handle,
            &mut observed,
            &mut handshakes_used,
            max_handshakes,
            &open_fresh,
            sock,
            true,
            &mut tried_fps,
            &mut saw_methods,
            &mut remote_allows_password,
            options.timeout,
        )
        .await
        {
            return CascadeOutcome::Authenticated(AuthenticatedCascade {
                handle,
                fingerprint: read_observed_fp(&observed),
                matched: MatchedCredential::SystemAgent { comment },
                should_auto_bind: None,
            });
        }
    }

    // --- Tier 3: 1Password SSH Agent (Unix socket on macOS/Linux, Named Pipe on Windows) ---
    if let Some(ref sock) = plan.one_password_agent_socket {
        if options.allow_interactive_agent {
            tried_sources.push("1Password SSH Agent".into());
            let mut op_seen = tried_fps.clone();
            match try_ssh_agent(
                host,
                &mut handle,
                &mut observed,
                &mut handshakes_used,
                max_handshakes,
                &open_fresh,
                sock,
                true,
                &mut op_seen,
                &mut saw_methods,
                &mut remote_allows_password,
                options.timeout,
            )
            .await
            {
                AgentTryOutcome::Authenticated(comment) => {
                    return CascadeOutcome::Authenticated(AuthenticatedCascade {
                        handle,
                        fingerprint: read_observed_fp(&observed),
                        matched: MatchedCredential::OnePasswordAgent { comment },
                        should_auto_bind: None,
                    });
                }
                AgentTryOutcome::ProbeMatched => {
                    one_password_key_matched = true;
                }
                AgentTryOutcome::NoMatch => {}
            }
        } else if options.probe_one_password_silently {
            let mut op_seen = tried_fps.clone();
            if matches!(
                try_ssh_agent(
                    host,
                    &mut handle,
                    &mut observed,
                    &mut handshakes_used,
                    max_handshakes,
                    &open_fresh,
                    sock,
                    false,
                    &mut op_seen,
                    &mut saw_methods,
                    &mut remote_allows_password,
                    options.timeout,
                )
                .await,
                AgentTryOutcome::ProbeMatched
            ) {
                one_password_key_matched = true;
            }
        }
    }

    // If no keys were tried at all, issue a lightweight `none` auth probe to detect whether
    // the remote server accepts password authentication.
    if !saw_methods {
        if let Ok(Ok(AuthResult::Failure {
            remaining_methods, ..
        })) = tokio::time::timeout(options.timeout, handle.authenticate_none(&host.username)).await
        {
            remote_allows_password |= methods_allow_password(&remaining_methods);
        }
    }

    let _ = handle
        .disconnect(russh::Disconnect::ByApplication, "", "en")
        .await;

    let guidance = build_guidance(
        plan,
        tried_sources,
        remote_allows_password,
        one_password_key_matched,
    );
    CascadeOutcome::Failed(CascadeFailure {
        error: CoreError::Ssh(guidance.summary.clone()),
        guidance,
    })
}

#[allow(clippy::too_many_arguments)]
async fn try_key_with_rotation<F, Fut>(
    username: &str,
    key: &Arc<PrivateKey>,
    handle: &mut Handle<PorticoClientHandler>,
    observed: &mut Arc<std::sync::Mutex<Option<String>>>,
    handshakes_used: &mut usize,
    max_handshakes: usize,
    open_fresh: &F,
    saw_methods: &mut bool,
    remote_allows_password: &mut bool,
    timeout: Duration,
) -> bool
where
    F: Fn() -> Fut,
    Fut: std::future::Future<
        Output = Result<
            (
                Handle<PorticoClientHandler>,
                Arc<std::sync::Mutex<Option<String>>>,
            ),
            CoreError,
        >,
    >,
{
    match try_private_key(handle, username, key, timeout).await {
        Ok(AuthResult::Success) => true,
        Ok(AuthResult::Failure {
            remaining_methods, ..
        }) => {
            *saw_methods = true;
            *remote_allows_password |= methods_allow_password(&remaining_methods);
            false
        }
        Err(_) => {
            if *handshakes_used >= max_handshakes {
                return false;
            }
            let Ok((new_h, new_obs)) = open_fresh().await else {
                return false;
            };
            *handshakes_used += 1;
            *handle = new_h;
            *observed = new_obs;
            matches!(
                try_private_key(handle, username, key, timeout).await,
                Ok(AuthResult::Success)
            )
        }
    }
}

fn read_observed_fp(observed: &Arc<std::sync::Mutex<Option<String>>>) -> String {
    observed
        .lock()
        .ok()
        .and_then(|g| g.clone())
        .unwrap_or_default()
}

fn methods_allow_password(methods: &russh::MethodSet) -> bool {
    methods.contains(&MethodKind::Password) || methods.contains(&MethodKind::KeyboardInteractive)
}

enum ExplicitAuthOutcome {
    Success,
    Failure { remaining_methods: russh::MethodSet },
    KbiAborted(CoreError),
    TransportError,
}

#[allow(clippy::too_many_arguments)]
async fn try_resolved_auth(
    handle: &mut Handle<PorticoClientHandler>,
    host_name: &str,
    username: &str,
    auth: &ResolvedAuth,
    timeout: Duration,
    kbi_broker: Option<&KbiChallengeBroker>,
    kbi_challenge_timeout: Option<Duration>,
) -> ExplicitAuthOutcome {
    match auth {
        ResolvedAuth::Password(pw) => {
            let Ok(Ok(first)) =
                tokio::time::timeout(timeout, handle.authenticate_password(username, pw)).await
            else {
                return ExplicitAuthOutcome::TransportError;
            };
            if first.success() {
                return ExplicitAuthOutcome::Success;
            }
            if let AuthResult::Failure {
                ref remaining_methods,
                partial_success,
            } = first
            {
                if remaining_methods.contains(&MethodKind::KeyboardInteractive) {
                    let kbi_res = drive_keyboard_interactive_auth(
                        handle,
                        KbiAuthContext {
                            host_name,
                            username,
                            vault_password: if partial_success {
                                None
                            } else {
                                Some(pw.as_str())
                            },
                            broker: kbi_broker,
                            network_timeout: timeout,
                            challenge_timeout: kbi_challenge_timeout,
                        },
                    )
                    .await;
                    match kbi_res {
                        Ok(KeyboardInteractiveAuthOutcome::Success) => {
                            return ExplicitAuthOutcome::Success;
                        }
                        Ok(KeyboardInteractiveAuthOutcome::Failure {
                            remaining_methods: kbi_remaining,
                            ..
                        }) => {
                            return ExplicitAuthOutcome::Failure {
                                remaining_methods: kbi_remaining,
                            };
                        }
                        Err(err) if kbi_broker.is_some() => {
                            return ExplicitAuthOutcome::KbiAborted(err);
                        }
                        Err(_) => {}
                    }
                }
            }
            match first {
                AuthResult::Success => ExplicitAuthOutcome::Success,
                AuthResult::Failure {
                    remaining_methods, ..
                } => ExplicitAuthOutcome::Failure { remaining_methods },
            }
        }
        ResolvedAuth::PrivateKey(key) => match try_private_key(handle, username, key, timeout).await
        {
            Ok(AuthResult::Success) => ExplicitAuthOutcome::Success,
            Ok(AuthResult::Failure {
                remaining_methods,
                partial_success,
            }) => {
                if partial_success && remaining_methods.contains(&MethodKind::KeyboardInteractive) {
                    let kbi_res = drive_keyboard_interactive_auth(
                        handle,
                        KbiAuthContext {
                            host_name,
                            username,
                            vault_password: None,
                            broker: kbi_broker,
                            network_timeout: timeout,
                            challenge_timeout: kbi_challenge_timeout,
                        },
                    )
                    .await;
                    match kbi_res {
                        Ok(KeyboardInteractiveAuthOutcome::Success) => {
                            return ExplicitAuthOutcome::Success;
                        }
                        Ok(KeyboardInteractiveAuthOutcome::Failure {
                            remaining_methods: kbi_remaining,
                            ..
                        }) => {
                            return ExplicitAuthOutcome::Failure {
                                remaining_methods: kbi_remaining,
                            };
                        }
                        Err(err) if kbi_broker.is_some() => {
                            return ExplicitAuthOutcome::KbiAborted(err);
                        }
                        Err(_) => {}
                    }
                }
                ExplicitAuthOutcome::Failure { remaining_methods }
            }
            Err(_) => ExplicitAuthOutcome::TransportError,
        },
    }
}

async fn try_private_key(
    handle: &mut Handle<PorticoClientHandler>,
    username: &str,
    key: &Arc<PrivateKey>,
    timeout: Duration,
) -> Result<AuthResult, russh::Error> {
    let hash_alg = match key.algorithm() {
        russh::keys::Algorithm::Rsa { .. } => handle
            .best_supported_rsa_hash()
            .await
            .ok()
            .flatten()
            .flatten(),
        _ => None,
    };
    let key_with_alg = PrivateKeyWithHashAlg::new(Arc::clone(key), hash_alg);
    tokio::time::timeout(timeout, handle.authenticate_publickey(username, key_with_alg))
        .await
        .map_err(|_| russh::Error::Disconnect)?
}

enum AgentTryOutcome {
    Authenticated(String),
    ProbeMatched,
    NoMatch,
}

#[derive(Debug)]
struct ProbeAborted;

impl From<russh::SendError> for ProbeAborted {
    fn from(_: russh::SendError) -> Self {
        Self
    }
}

struct ProbeOnlySigner {
    matched: bool,
}

impl russh::Signer for ProbeOnlySigner {
    type Error = ProbeAborted;

    fn auth_sign(
        &mut self,
        _key: &russh::keys::agent::AgentIdentity,
        _hash_alg: Option<HashAlg>,
        _to_sign: Vec<u8>,
    ) -> impl std::future::Future<Output = Result<Vec<u8>, Self::Error>> + Send {
        self.matched = true;
        std::future::ready(Err(ProbeAborted))
    }
}

#[allow(clippy::too_many_arguments)]
async fn try_ssh_agent<F, Fut>(
    host: &Host,
    handle: &mut Handle<PorticoClientHandler>,
    observed: &mut Arc<std::sync::Mutex<Option<String>>>,
    handshakes_used: &mut usize,
    max_handshakes: usize,
    open_fresh: &F,
    socket_path: &str,
    allow_sign: bool,
    tried_fps: &mut HashSet<String>,
    saw_methods: &mut bool,
    remote_allows_password: &mut bool,
    timeout: Duration,
) -> AgentTryOutcome
where
    F: Fn() -> Fut,
    Fut: std::future::Future<
        Output = Result<
            (
                Handle<PorticoClientHandler>,
                Arc<std::sync::Mutex<Option<String>>>,
            ),
            CoreError,
        >,
    >,
{
    let connect_timeout = if allow_sign {
        timeout.min(Duration::from_secs(5))
    } else {
        Duration::from_millis(1200)
    };
    #[cfg(unix)]
    let connect_fut = russh::keys::agent::client::AgentClient::connect_uds(socket_path);
    #[cfg(windows)]
    let connect_fut = russh::keys::agent::client::AgentClient::connect_named_pipe(socket_path);

    let Ok(Ok(mut agent)) = tokio::time::timeout(connect_timeout, connect_fut).await else {
        return AgentTryOutcome::NoMatch;
    };
    let Ok(Ok(identities)) = tokio::time::timeout(connect_timeout, agent.request_identities()).await
    else {
        return AgentTryOutcome::NoMatch;
    };

    let mut ranked: Vec<(u32, russh::keys::PublicKey, String, String)> = identities
        .into_iter()
        .filter_map(|id| match id {
            russh::keys::agent::AgentIdentity::PublicKey { key, comment } => {
                let fp = key.fingerprint(HashAlg::Sha256).to_string();
                let score = score_key_relevance(&comment, host);
                Some((score, key, comment, fp))
            }
            _ => None,
        })
        .collect();
    ranked.sort_by(|a, b| b.0.cmp(&a.0));

    for (_, pubkey, comment, fp) in ranked {
        if !tried_fps.insert(fp) {
            continue;
        }
        let hash_alg = match pubkey.algorithm() {
            russh::keys::Algorithm::Rsa { .. } => handle
                .best_supported_rsa_hash()
                .await
                .ok()
                .flatten()
                .flatten(),
            _ => None,
        };

        if allow_sign {
            let sign_timeout = timeout.max(Duration::from_secs(45));
            let res = tokio::time::timeout(
                sign_timeout,
                handle.authenticate_publickey_with(
                    &host.username,
                    pubkey.clone(),
                    hash_alg,
                    &mut agent,
                ),
            )
            .await;
            match res {
                Ok(Ok(AuthResult::Success)) => return AgentTryOutcome::Authenticated(comment),
                Ok(Ok(AuthResult::Failure {
                    remaining_methods, ..
                })) => {
                    *saw_methods = true;
                    *remote_allows_password |= methods_allow_password(&remaining_methods);
                }
                Ok(Err(_)) | Err(_) => {
                    if *handshakes_used < max_handshakes {
                        if let Ok((new_h, new_obs)) = open_fresh().await {
                            *handshakes_used += 1;
                            *handle = new_h;
                            *observed = new_obs;
                        }
                    }
                }
            }
        } else {
            let mut probe_signer = ProbeOnlySigner { matched: false };
            let res = tokio::time::timeout(
                timeout.min(Duration::from_secs(3)),
                handle.authenticate_publickey_with(
                    &host.username,
                    pubkey,
                    hash_alg,
                    &mut probe_signer,
                ),
            )
            .await;
            if probe_signer.matched {
                return AgentTryOutcome::ProbeMatched;
            }
            match res {
                Ok(Ok(AuthResult::Failure {
                    remaining_methods, ..
                })) => {
                    *saw_methods = true;
                    *remote_allows_password |= methods_allow_password(&remaining_methods);
                }
                Ok(Err(_)) | Err(_) => {
                    if *handshakes_used < max_handshakes {
                        if let Ok((new_h, new_obs)) = open_fresh().await {
                            *handshakes_used += 1;
                            *handle = new_h;
                            *observed = new_obs;
                        }
                    }
                }
                _ => {}
            }
        }
    }

    AgentTryOutcome::NoMatch
}

fn build_guidance(
    plan: &AuthCandidatePlan,
    tried_sources: Vec<String>,
    remote_allows_password: bool,
    one_password_key_matched: bool,
) -> AuthFailureGuidance {
    let one_password_agent_available = plan.one_password_agent_socket.is_some();
    let system_agent_available = plan.system_agent_socket.is_some();

    let recommended_action = if plan.vault_locked {
        AuthRecommendedAction::UnlockVault
    } else if one_password_key_matched {
        AuthRecommendedAction::AuthorizeOnePassword
    } else if one_password_agent_available && !remote_allows_password {
        AuthRecommendedAction::AuthorizeOnePassword
    } else if remote_allows_password {
        AuthRecommendedAction::EnterPassword
    } else if one_password_agent_available {
        AuthRecommendedAction::AuthorizeOnePassword
    } else {
        AuthRecommendedAction::BindKey
    };

    let explicit_label = plan.explicit_label.as_deref().unwrap_or("已绑定凭证");
    let summary = match recommended_action {
        AuthRecommendedAction::UnlockVault => {
            "Portico 密钥库当前已锁定，解锁后即可自动匹配已托管密钥并连接。".into()
        }
        AuthRecommendedAction::AuthorizeOnePassword if one_password_key_matched => {
            "检测到 1Password 中有可登录该主机的 SSH 密钥，点击即可授权连接（并可自动生成专属免密密钥）。"
                .into()
        }
        AuthRecommendedAction::AuthorizeOnePassword if !plan.host_is_auto => {
            format!("已绑定凭证（{explicit_label}）未匹配该主机，可尝试通过 1Password 授权连接、输入密码或更换绑定密钥。")
        }
        AuthRecommendedAction::AuthorizeOnePassword => {
            "本地密钥未匹配该主机，可尝试通过 1Password 授权连接，或直接输入密码登录。".into()
        }
        AuthRecommendedAction::EnterPassword if !plan.host_is_auto => {
            format!("已绑定凭证（{explicit_label}）被远端拒绝；请输入登录密码重新验证（可顺便自动生成免密密钥），或更换绑定密钥。")
        }
        AuthRecommendedAction::EnterPassword => {
            "已自动尝试密钥库与本机密钥，暂未匹配该主机；请输入登录密码完成连接（可顺便自动生成免密密钥）。"
                .into()
        }
        AuthRecommendedAction::BindKey if !plan.host_is_auto => {
            format!("已绑定凭证（{explicit_label}）被远端拒绝，请更换或重新绑定正确的私钥。")
        }
        AuthRecommendedAction::BindKey => {
            "已自动尝试可用密钥但均被远端拒绝，请绑定正确的私钥或导入对应凭证。".into()
        }
    };

    AuthFailureGuidance {
        tried_sources,
        vault_locked: plan.vault_locked,
        vault_key_count: plan.vault_keys.len(),
        local_key_count: plan.local_keys.len(),
        system_agent_available,
        one_password_agent_available,
        one_password_key_matched,
        remote_allows_password,
        recommended_action,
        summary,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn explicit_auth_failure_summary_names_bound_credential() {
        let plan = AuthCandidatePlan {
            host_is_auto: false,
            vault_locked: false,
            explicit_auth: None,
            explicit_label: Some("/Users/test/.ssh/id_ed25519_mt6000".into()),
            vault_keys: Vec::new(),
            local_keys: Vec::new(),
            system_agent_socket: None,
            one_password_agent_socket: Some("/tmp/1p.sock".into()),
        };

        let guidance = build_guidance(
            &plan,
            vec!["已绑定凭证（/Users/test/.ssh/id_ed25519_mt6000）".into()],
            true,
            false,
        );
        assert_eq!(guidance.recommended_action, AuthRecommendedAction::EnterPassword);
        assert!(guidance.summary.contains("/Users/test/.ssh/id_ed25519_mt6000"));
        assert!(!guidance.summary.contains("已自动尝试密钥库与本机密钥"));
    }
}
