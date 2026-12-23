use std::path::PathBuf;
use std::sync::Arc;
use std::time::Duration;

use portico_core::CoreError;
use portico_core::ssh::{
    AuthCascadeOptions, CascadeOutcome, MatchedCredential, ResolvedAuth, SshAuthDirective,
    apply_auth_directive, build_auth_candidate_plan, build_ssh_args_full,
    connect_ssh_with_cascade_in_pool, resolve_host_auth, sanitize_tmux_session_name,
};
use portico_protocol::{AuthRecommendedAction, AuthRef, ConnectPlan};

use crate::dispatch::lookup_host;
use crate::state::DaemonState;

/// Expands a leading `~/` path prefix against the current user's home directory.
fn expand_tilde_path(path: &str) -> PathBuf {
    if let Some(rest) = path.strip_prefix("~/") {
        if let Some(home) = std::env::var_os("HOME").or_else(|| std::env::var_os("USERPROFILE")) {
            return PathBuf::from(home).join(rest);
        }
    }
    PathBuf::from(path)
}

/// Builds a deterministic `ConnectPlan` for terminal & tunnel launches.
///
/// Portico owns the authentication choice end-to-end:
/// 1. When a host has an explicit binding (`VaultSecret` / `ExternalKeyFile`), force that exact
///    single credential first via OpenSSH `-o` overrides (beating `~/.ssh/config` `Host *`).
/// 2. If unbound (`AgentOrDefault`) or the bound credential is unavailable, run Portico's own
///    ordered cascade (Vault keys -> local `~/.ssh` keys -> system agent -> 1Password silent probe
///    -> password-only) and lock OpenSSH strictly to the single winning channel.
pub(crate) async fn build_connect_plan(
    state: &Arc<DaemonState>,
    host_query: &str,
    working_dir: Option<&str>,
    remote_command: Option<&str>,
) -> Result<ConnectPlan, CoreError> {
    build_connect_plan_with_session(state, host_query, working_dir, remote_command, None).await
}

pub(crate) async fn build_connect_plan_with_session(
    state: &Arc<DaemonState>,
    host_query: &str,
    working_dir: Option<&str>,
    remote_command: Option<&str>,
    requested_tmux_session: Option<&str>,
) -> Result<ConnectPlan, CoreError> {
    let mut host = lookup_host(state, host_query).await?;
    let policy = *state.network_policy.read().await;
    let probe_ms = policy.probe_timeout_ms.max(2000);
    let selection = state
        .ssh_pool
        .select_endpoint(&host, Some(Duration::from_millis(probe_ms)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let mut agent_socket = None;
    let mut askpass_token = None;
    let mut identity_file = None;
    let mut auth_directive = SshAuthDirective::Unrestricted;

    let mut needs_cascade = matches!(host.auth, AuthRef::AgentOrDefault);
    match &host.auth {
        AuthRef::VaultSecret { .. } => {
            let resolved = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)
            };
            match resolved {
                Ok(ResolvedAuth::PrivateKey(key)) => {
                    let slot = format!("{}", host.id);
                    let sock = state.agents.ensure_key_agent(&slot, &key).await?;
                    auth_directive = SshAuthDirective::PorticoAgent {
                        socket_path: sock.clone(),
                    };
                    agent_socket = Some(sock);
                }
                Ok(ResolvedAuth::Password(pw)) => {
                    let token = state.askpass.issue(pw).await;
                    auth_directive = SshAuthDirective::PasswordOnly;
                    askpass_token = Some(token);
                }
                Err(_) => {
                    needs_cascade = true;
                }
            }
        }
        AuthRef::ExternalKeyFile { path } => {
            if expand_tilde_path(path).is_file() {
                auth_directive = SshAuthDirective::ExplicitKeyFile { path: path.clone() };
                identity_file = Some(path.clone());
            } else {
                needs_cascade = true;
            }
        }
        AuthRef::AgentOrDefault => {}
    }

    if needs_cascade {
        let plan = {
            let vault = state.vault.read().await;
            build_auth_candidate_plan(&host, &vault)
        };
        let has_any_tier = !plan.vault_keys.is_empty()
            || !plan.local_keys.is_empty()
            || plan.system_agent_socket.is_some()
            || plan.one_password_agent_socket.is_some();
        if has_any_tier {
            let (ka_interval, ka_max, idle_secs) = state.ssh_pool.keepalive_settings();
            let cascade_opts = AuthCascadeOptions {
                allow_interactive_agent: false,
                probe_one_password_silently: true,
                max_handshakes: 3,
                timeout: Duration::from_secs(policy.connect_timeout_secs.clamp(3, 15)),
                trust_new_fingerprint: true,
            };
            match connect_ssh_with_cascade_in_pool(
                Some(&state.ssh_pool),
                &host,
                &endpoint.address,
                endpoint.port,
                &plan,
                cascade_opts,
                ka_interval,
                ka_max,
                idle_secs,
            )
            .await
            {
                CascadeOutcome::Authenticated(authed) => {
                    let fp_opt = if host.fingerprint.is_none() && !authed.fingerprint.is_empty() {
                        Some(authed.fingerprint.clone())
                    } else {
                        None
                    };
                    if let Some(auth_ref) = authed.should_auto_bind.clone() {
                        let mut hosts = state.hosts.write().await;
                        let _ = hosts.update_auth_and_fingerprint(
                            host.id,
                            Some(auth_ref.clone()),
                            fp_opt,
                        );
                        host.auth = auth_ref;
                    }
                    state
                        .ssh_pool
                        .insert_authenticated_session(
                            host.id,
                            endpoint.endpoint_id,
                            authed.fingerprint,
                            authed.handle,
                        )
                        .await;

                    match authed.matched {
                        MatchedCredential::VaultSecret { .. } | MatchedCredential::Explicit { .. } => {
                            let resolved = {
                                let vault = state.vault.read().await;
                                resolve_host_auth(&host, &vault)
                            };
                            match resolved {
                                Ok(ResolvedAuth::PrivateKey(key)) => {
                                    let slot = format!("{}", host.id);
                                    let sock = state.agents.ensure_key_agent(&slot, &key).await?;
                                    auth_directive = SshAuthDirective::PorticoAgent {
                                        socket_path: sock.clone(),
                                    };
                                    agent_socket = Some(sock);
                                }
                                Ok(ResolvedAuth::Password(pw)) => {
                                    let token = state.askpass.issue(pw).await;
                                    auth_directive = SshAuthDirective::PasswordOnly;
                                    askpass_token = Some(token);
                                }
                                Err(_) => {}
                            }
                        }
                        MatchedCredential::LocalKeyFile { path } => {
                            auth_directive = SshAuthDirective::ExplicitKeyFile {
                                path: path.clone(),
                            };
                            identity_file = Some(path);
                        }
                        MatchedCredential::SystemAgent { .. } => {
                            if let Some(sock) = plan.system_agent_socket.clone() {
                                auth_directive = SshAuthDirective::ExternalAgent {
                                    socket_path: sock.clone(),
                                };
                                agent_socket = Some(sock);
                            }
                        }
                        MatchedCredential::OnePasswordAgent { .. } => {
                            if let Some(sock) = plan.one_password_agent_socket.clone() {
                                auth_directive = SshAuthDirective::ExternalAgent {
                                    socket_path: sock.clone(),
                                };
                                agent_socket = Some(sock);
                            }
                        }
                    }
                }
                CascadeOutcome::Failed(failure) => {
                    if failure.guidance.recommended_action
                        == AuthRecommendedAction::AuthorizeOnePassword
                    {
                        if let Some(sock) = plan.one_password_agent_socket.clone() {
                            auth_directive = SshAuthDirective::ExternalAgent {
                                socket_path: sock.clone(),
                            };
                            agent_socket = Some(sock);
                        }
                    } else if failure.guidance.remote_allows_password {
                        auth_directive = SshAuthDirective::PasswordOnly;
                    }
                }
            }
        }
    }

    let shares_endpoint = state
        .hosts
        .read()
        .await
        .shares_endpoint_with_other(host.id, &endpoint.address, endpoint.port);

    // Enable persistent `tmux` session ONLY when explicitly enabled in NetworkPolicy (default OFF),
    // targeting an interactive shell (no one-shot remote_command), and target host is NOT Windows.
    let is_windows_host = host
        .profile
        .os_hint
        .as_deref()
        .map(|s| s.to_ascii_lowercase().contains("windows"))
        .unwrap_or(false)
        || endpoint
            .ssh_banner
            .as_deref()
            .map(|b| b.to_ascii_lowercase().contains("windows"))
            .unwrap_or(false)
        || state
            .snapshots
            .read()
            .await
            .get(&host.id)
            .and_then(|s| s.system_info.as_ref())
            .and_then(|i| i.os_name.as_deref())
            .map(|o| o.to_ascii_lowercase().contains("windows"))
            .unwrap_or(false);

    let tmux_session = if policy.persistent_terminal_tmux
        && remote_command.is_none()
        && !is_windows_host
    {
        let raw_name = requested_tmux_session
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string)
            .unwrap_or_else(|| {
                let short_id = host.id.simple().to_string();
                format!("portico-{}", &short_id[..8])
            });
        Some(sanitize_tmux_session_name(&raw_name))
    } else {
        None
    };

    let mut ssh_args = build_ssh_args_full(
        &host,
        &endpoint,
        identity_file.as_deref(),
        working_dir,
        remote_command,
        policy,
        shares_endpoint,
        tmux_session.as_deref(),
    );
    apply_auth_directive(&mut ssh_args, &auth_directive);

    Ok(ConnectPlan {
        host_id: host.id,
        host_name: host.name,
        username: host.username,
        endpoint,
        host_key_alias: format!("portico-{}", host.id),
        agent_socket,
        askpass_token,
        identity_file,
        proxy_jump: host.proxy_jump,
        ssh_args,
        tmux_session,
    })
}
