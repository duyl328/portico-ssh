use std::collections::BTreeMap;
use std::sync::Arc;
use std::time::Duration;

use portico_core::ai::remote_dev::wrap_command_with_env;
use portico_core::ai::sudo_exec::{
    SudoPreparedCommand, SudoStdinResponder, SudoStreamKind, prepare_sudo_command,
    sanitize_sudo_error,
};
use portico_core::sftp::open_exec_channel_for_host;
use portico_core::ssh::resolve_host_auth;
use portico_core::vault::{HostSudoVault, SudoPassword};
use portico_core::{CoreError, CoreResult};
use portico_protocol::Host;
use russh::ChannelMsg;

use crate::state::DaemonState;
use crate::state::policy_gate::EphemeralSudoSecret;

/// Validates single-host opt-in + stored sudo password and prepares a rewritten `sudo -S -p <nonce>`
/// command paired with an armed one-shot `SudoStdinResponder`.
///
/// Security invariants:
/// - Rejects unless `host.security_policy.touch_id_sudo_enabled` is explicitly `true`.
/// - Password is loaded from `HostSudoVault` into a `ZeroizeOnDrop` buffer and NEVER appears in
///   the rewritten command string, logs, or error messages.
pub async fn prepare_touch_id_sudo_execution(
    state: &Arc<DaemonState>,
    host: &Host,
    raw_command: &str,
) -> CoreResult<(SudoPreparedCommand, SudoStdinResponder)> {
    if !host.security_policy.touch_id_sudo_enabled {
        return Err(CoreError::InvalidInput(format!(
            "touch_id_sudo_enabled is disabled for host '{}'",
            host.name
        )));
    }
    let prepared = prepare_sudo_command(raw_command)?;
    let password = {
        let vault = state.vault.read().await;
        HostSudoVault::get_for_host(&vault, host)?
    };
    let responder = SudoStdinResponder::new(&prepared.prompt_nonce, password)?;
    Ok((prepared, responder))
}

/// Executes a Touch ID-authorized `sudo` command over an SSH exec channel using Portico's
/// in-memory `sudo -S -p '<random_nonce>'` responder.
///
/// Returns `(sanitized_stdout, sanitized_stderr, exit_code, timed_out)`.
/// Neither the prompt nonce nor the sudo password can leak into stdout, stderr, or errors.
pub async fn run_controlled_sudo_ssh(
    state: &Arc<DaemonState>,
    host: &Host,
    raw_command: &str,
    cwd: Option<&str>,
    env_bootstrap: Option<&str>,
    env: &BTreeMap<String, String>,
    timeout: Duration,
) -> CoreResult<(String, String, Option<u32>, bool)> {
    run_controlled_sudo_ssh_with_password(
        state,
        host,
        raw_command,
        cwd,
        env_bootstrap,
        env,
        timeout,
        None,
    )
    .await
}

/// Executes a controlled `sudo -S -p '<random_nonce>'` command using either a one-shot
/// user-entered password override (zeroized on drop) or the host's Vault-backed Touch ID secret.
pub async fn run_controlled_sudo_ssh_with_password(
    state: &Arc<DaemonState>,
    host: &Host,
    raw_command: &str,
    cwd: Option<&str>,
    env_bootstrap: Option<&str>,
    env: &BTreeMap<String, String>,
    timeout: Duration,
    password_override: Option<EphemeralSudoSecret>,
) -> CoreResult<(String, String, Option<u32>, bool)> {
    let (prepared, mut responder) = match password_override {
        Some(secret) => {
            let prepared = prepare_sudo_command(raw_command)?;
            let password = SudoPassword::new(secret.into_zeroizing().to_string())?;
            let responder = SudoStdinResponder::new(&prepared.prompt_nonce, password)?;
            (prepared, responder)
        }
        None => prepare_touch_id_sudo_execution(state, host, raw_command).await?,
    };
    let nonce = prepared.prompt_nonce.clone();
    let exec_cmd = wrap_command_with_env(&prepared.rewritten_command, cwd, env_bootstrap, env);

    let auth = {
        let vault = state.vault.read().await;
        resolve_host_auth(host, &vault)?
    };
    let mut channel = open_exec_channel_for_host(
        host,
        &state.ssh_pool,
        &auth,
        Duration::from_secs(15),
    )
    .await
    .map_err(|e| CoreError::Ssh(sanitize_sudo_error(&e.to_string(), &nonce, &[])))?;

    if let Err(err) = channel.exec(true, exec_cmd.as_bytes()).await {
        responder.disarm();
        return Err(CoreError::Ssh(sanitize_sudo_error(
            &format!("failed to start controlled sudo exec: {err}"),
            &nonce,
            &[],
        )));
    }

    let deadline = tokio::time::Instant::now() + timeout;
    let mut cleaned_stdout: Vec<u8> = Vec::new();
    let mut cleaned_stderr: Vec<u8> = Vec::new();
    let mut exit_code: Option<u32> = None;
    let mut timed_out = false;
    let mut repeat_prompt_aborted = false;

    loop {
        let msg = match tokio::time::timeout_at(deadline, channel.wait()).await {
            Ok(Some(m)) => m,
            Ok(None) => break,
            Err(_) => {
                timed_out = true;
                break;
            }
        };

        match msg {
            ChannelMsg::Data { data } => {
                let outcome = responder.feed_chunk(SudoStreamKind::Stdout, &data);
                cleaned_stdout.extend_from_slice(&outcome.cleaned_output);
                if let Some(payload) = outcome.stdin_payload {
                    let send_res = channel.data(payload.as_slice()).await;
                    drop(payload); // Zeroizing<Vec<u8>> zeroizes buffer immediately on drop
                    if let Err(err) = send_res {
                        responder.disarm();
                        let _ = channel.close().await;
                        return Err(CoreError::Ssh(sanitize_sudo_error(
                            &format!("failed to deliver sudo stdin payload: {err}"),
                            &nonce,
                            &[],
                        )));
                    }
                }
                if outcome.repeat_prompt_blocked {
                    repeat_prompt_aborted = true;
                    break;
                }
            }
            ChannelMsg::ExtendedData { data, ext } => {
                if ext == 1 {
                    let outcome = responder.feed_chunk(SudoStreamKind::Stderr, &data);
                    cleaned_stderr.extend_from_slice(&outcome.cleaned_output);
                    if let Some(payload) = outcome.stdin_payload {
                        let send_res = channel.data(payload.as_slice()).await;
                        drop(payload); // Zeroizing<Vec<u8>> zeroizes buffer immediately on drop
                        if let Err(err) = send_res {
                            responder.disarm();
                            let _ = channel.close().await;
                            return Err(CoreError::Ssh(sanitize_sudo_error(
                                &format!("failed to deliver sudo stdin payload: {err}"),
                                &nonce,
                                &[],
                            )));
                        }
                    }
                    if outcome.repeat_prompt_blocked {
                        repeat_prompt_aborted = true;
                        break;
                    }
                }
            }
            ChannelMsg::ExitStatus { exit_status } => {
                exit_code = Some(exit_status);
            }
            ChannelMsg::Eof => {}
            ChannelMsg::Close => break,
            _ => {}
        }
    }

    if timed_out || repeat_prompt_aborted {
        let _ = channel.close().await;
    }

    let sanitized = responder.finalize_output(cleaned_stdout, cleaned_stderr);
    if repeat_prompt_aborted || sanitized.repeat_prompt_blocked {
        return Err(CoreError::Ssh(
            "sudo rejected the stored password or requested authentication twice; aborted without retry (update stored sudo credential or use interactive terminal handover)".into(),
        ));
    }

    Ok((sanitized.stdout, sanitized.stderr, exit_code, timed_out))
}
