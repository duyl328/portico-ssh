use std::sync::Arc;
use std::time::Duration;

use portico_core::ssh::{
    AuthCascadeOptions, CascadeOutcome, MatchedCredential, ResolvedAuth, build_auth_candidate_plan,
    connect_ssh_with_cascade_in_pool_with_kbi, enroll_ed25519_key_on_handle_with_pool,
    enroll_ed25519_key_with_pool,
};
use portico_core::{CoreError, SecretPayload};
use portico_protocol::{
    AuthRef, AutoAuthInput, AutoAuthResult, ConnectWithPasswordInput, ConnectWithPasswordResult,
    EnrollKeyResult, PasswordSaveMode, UpgradeToDedicatedKeyInput,
};

use crate::DaemonState;

/// Handles `host.auto_auth`: executes the 4-tier SSH credential cascade
/// (Portico Vault -> local keys & system agent -> optional interactive 1Password Agent),
/// optionally auto-binding matched keys or enrolling a fresh per-host Ed25519 key.
pub(crate) async fn handle_auto_auth(
    state: &Arc<DaemonState>,
    input: AutoAuthInput,
) -> Result<AutoAuthResult, CoreError> {
    let host = {
        let hosts = state.hosts.read().await;
        hosts
            .find(&input.host)
            .cloned()
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", input.host)))?
    };

    let policy = *state.network_policy.read().await;
    let probe_ms = policy.probe_timeout_ms.max(2000);
    let selection = state
        .ssh_pool
        .select_endpoint(&host, Some(Duration::from_millis(probe_ms)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let plan = {
        let vault = state.vault.read().await;
        build_auth_candidate_plan(&host, &vault)
    };

    let (ka_interval, ka_max, idle_secs) = state.ssh_pool.keepalive_settings();
    let timeout = Duration::from_secs(policy.connect_timeout_secs.clamp(5, 60));
    let options = AuthCascadeOptions {
        allow_interactive_agent: input.allow_interactive_agent,
        probe_one_password_silently: true,
        max_handshakes: 4,
        timeout,
        trust_new_fingerprint: input.trust_new_fingerprint,
    };

    match connect_ssh_with_cascade_in_pool_with_kbi(
        Some(&state.ssh_pool),
        &host,
        &endpoint.address,
        endpoint.port,
        &plan,
        options,
        ka_interval,
        ka_max,
        idle_secs,
        Some(state.kbi_broker.as_ref()),
        None,
    )
    .await
    {
        CascadeOutcome::Authenticated(authed) => {
            let matched_source = authed.matched.source_kind().to_string();
            let matched_label = authed.matched.display_label();
            let mut bound_auth: Option<AuthRef> = None;
            let mut enrolled_secret_id = None;
            let mut enrolled_secret_name = None;
            let mut final_fp = authed.fingerprint.clone();

            let is_external_agent = matches!(
                authed.matched,
                MatchedCredential::OnePasswordAgent { .. } | MatchedCredential::SystemAgent { .. }
            );

            // When authenticated via an external agent (e.g. 1Password Touch ID) and user chose
            // dedicated key enrollment, deploy a per-host Ed25519 key over the live session.
            if input.enroll_dedicated_key && is_external_agent {
                {
                    let vault = state.vault.read().await;
                    if !vault.is_initialized() {
                        return Err(CoreError::VaultNotInitialized);
                    }
                    if !vault.is_unlocked() {
                        return Err(CoreError::VaultLocked);
                    }
                }

                let secret_name = input
                    .key_name
                    .filter(|s| !s.trim().is_empty())
                    .unwrap_or_else(|| {
                        format!("portico-{}", host.name.to_lowercase().replace(' ', "-"))
                    });
                let comment = format!("portico:{secret_name}");

                let (generated, verified_fp) = enroll_ed25519_key_on_handle_with_pool(
                    &state.ssh_pool,
                    &host,
                    &authed.handle,
                    &endpoint.address,
                    endpoint.port,
                    authed.fingerprint.clone(),
                    &comment,
                )
                .await?;

                let secret_meta = {
                    let mut vault = state.vault.write().await;
                    vault.put_secret(
                        &secret_name,
                        SecretPayload::SshPrivateKey {
                            private_key_pem: generated.private_key_pem,
                            passphrase: None,
                            public_key: Some(generated.public_key_openssh.clone()),
                        },
                        None,
                    )?
                };

                let new_auth = AuthRef::VaultSecret {
                    secret_id: secret_meta.id,
                };
                {
                    let mut hosts = state.hosts.write().await;
                    let fp_opt = if verified_fp.is_empty() {
                        None
                    } else {
                        Some(verified_fp.clone())
                    };
                    hosts.update_auth_and_fingerprint(host.id, Some(new_auth.clone()), fp_opt)?;
                }

                bound_auth = Some(new_auth);
                enrolled_secret_id = Some(secret_meta.id);
                enrolled_secret_name = Some(secret_meta.name);
                if !verified_fp.is_empty() {
                    final_fp = verified_fp;
                }
            } else if input.auto_bind {
                if let Some(auth_ref) = authed.should_auto_bind {
                    let fp_opt = if host.fingerprint.is_none() && !final_fp.is_empty() {
                        Some(final_fp.clone())
                    } else {
                        None
                    };
                    let mut hosts = state.hosts.write().await;
                    let _ = hosts.update_auth_and_fingerprint(
                        host.id,
                        Some(auth_ref.clone()),
                        fp_opt,
                    );
                    bound_auth = Some(auth_ref);
                } else if host.fingerprint.is_none() && !final_fp.is_empty() {
                    let mut hosts = state.hosts.write().await;
                    let _ = hosts.update_auth_and_fingerprint(host.id, None, Some(final_fp.clone()));
                }
            } else if host.fingerprint.is_none() && !final_fp.is_empty() {
                let mut hosts = state.hosts.write().await;
                let _ = hosts.update_auth_and_fingerprint(host.id, None, Some(final_fp.clone()));
            }

            // Pool the live authenticated session so the immediate follow-up probe/files/exec reuses it.
            state
                .ssh_pool
                .insert_authenticated_session(
                    host.id,
                    endpoint.endpoint_id,
                    final_fp.clone(),
                    authed.handle,
                )
                .await;

            Ok(AutoAuthResult {
                host_id: host.id,
                host_name: host.name,
                authenticated: true,
                matched_source: Some(matched_source),
                matched_label: Some(matched_label),
                bound_auth,
                enrolled_secret_id,
                enrolled_secret_name,
                host_fingerprint: if final_fp.is_empty() {
                    None
                } else {
                    Some(final_fp)
                },
                guidance: None,
                error: None,
            })
        }
        CascadeOutcome::Failed(failure) => Ok(AutoAuthResult {
            host_id: host.id,
            host_name: host.name,
            authenticated: false,
            matched_source: None,
            matched_label: None,
            bound_auth: None,
            enrolled_secret_id: None,
            enrolled_secret_name: None,
            host_fingerprint: None,
            guidance: Some(failure.guidance),
            error: Some(failure.error.to_string()),
        }),
    }
}

/// Handles `host.connect_with_password`: verifies a user-entered SSH password against the live
/// server first, then either deploys a dedicated Ed25519 key (`EnrollKey`) or stores the encrypted
/// password in Portico Vault (`SavePassword`), binds the host, and evicts stale pooled sessions.
pub(crate) async fn handle_connect_with_password(
    state: &Arc<DaemonState>,
    input: ConnectWithPasswordInput,
) -> Result<ConnectWithPasswordResult, CoreError> {
    if input.password.is_empty() {
        return Err(CoreError::InvalidInput("password cannot be empty".into()));
    }

    {
        let vault = state.vault.read().await;
        if !vault.is_initialized() {
            return Err(CoreError::VaultNotInitialized);
        }
        if !vault.is_unlocked() {
            return Err(CoreError::VaultLocked);
        }
    }

    let host = {
        let hosts = state.hosts.read().await;
        hosts
            .find(&input.host)
            .cloned()
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", input.host)))?
    };

    let policy = *state.network_policy.read().await;
    let probe_ms = policy.probe_timeout_ms.max(2000);
    let selection = state
        .ssh_pool
        .select_endpoint(&host, Some(Duration::from_millis(probe_ms)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let slug = host.name.to_lowercase().replace(' ', "-");
    let timeout = Duration::from_secs(policy.connect_timeout_secs.clamp(5, 60));

    let clean_password = input.password.trim_end_matches(['\r', '\n']).to_string();
    let banner_lower = endpoint
        .ssh_banner
        .as_deref()
        .map(|b| b.to_ascii_lowercase())
        .unwrap_or_default();
    let is_windows_banner = banner_lower.contains("windows");
    let is_dropbear_banner = banner_lower.contains("dropbear");
    let enrich_pw_err =
        |err: CoreError| -> CoreError { enrich_password_auth_error(err, is_windows_banner, is_dropbear_banner) };

    match input.save_mode {
        PasswordSaveMode::EnrollKey => {
            // Step 1: Verify the password works first (platform-neutral `echo`, fast failure on bad password).
            let (pw_out, pw_fp) = state
                .ssh_pool
                .connect_and_exec_for_host(
                    &host,
                    &endpoint.address,
                    endpoint.port,
                    &ResolvedAuth::Password(clean_password.clone()),
                    host.fingerprint.clone(),
                    input.trust_new_fingerprint,
                    "echo PORTICO_PW_OK",
                    timeout,
                )
                .await
                .map_err(enrich_pw_err)?;

            let secret_name = input
                .key_name
                .clone()
                .filter(|s| !s.trim().is_empty())
                .unwrap_or_else(|| format!("portico-{slug}"));
            let comment = format!("portico:{secret_name}");

            // Step 2: Try deploying a dedicated Ed25519 key (POSIX + Windows PowerShell).
            // If key deployment/verification is unsupported on this host (e.g. Windows Administrator
            // strict ACLs or read-only embedded shell), gracefully fall back to SavePassword so the
            // user's verified login still succeeds immediately!
            if let Ok((generated, fingerprint)) = enroll_ed25519_key_with_pool(
                &state.ssh_pool,
                &host,
                &endpoint.address,
                endpoint.port,
                &clean_password,
                if pw_fp.is_empty() {
                    host.fingerprint.clone()
                } else {
                    Some(pw_fp.clone())
                },
                input.trust_new_fingerprint,
                &comment,
            )
            .await
            {
                let secret_meta = {
                    let mut vault = state.vault.write().await;
                    vault.put_secret(
                        &secret_name,
                        SecretPayload::SshPrivateKey {
                            private_key_pem: generated.private_key_pem,
                            passphrase: None,
                            public_key: Some(generated.public_key_openssh.clone()),
                        },
                        None,
                    )?
                };

                {
                    let mut hosts = state.hosts.write().await;
                    hosts.update_auth_and_fingerprint(
                        host.id,
                        Some(AuthRef::VaultSecret {
                            secret_id: secret_meta.id,
                        }),
                        if fingerprint.is_empty() {
                            None
                        } else {
                            Some(fingerprint.clone())
                        },
                    )?;
                }

                state.ssh_pool.evict(host.id).await;
                state.agents.remove_slot(&host.id.to_string()).await;

                return Ok(ConnectWithPasswordResult {
                    host_id: host.id,
                    host_name: host.name,
                    save_mode: PasswordSaveMode::EnrollKey,
                    secret_id: secret_meta.id,
                    secret_name: secret_meta.name,
                    public_key: Some(generated.public_key_openssh),
                    host_fingerprint: fingerprint,
                    verified: true,
                });
            }

            // Graceful fallback to SavePassword using the already-verified password & fingerprint.
            let verified = pw_out.stdout.contains("PORTICO_PW_OK") || pw_out.exit_code == Some(0);
            let pw_secret_name = format!("pw-{slug}");
            let secret_meta = {
                let mut vault = state.vault.write().await;
                vault.put_secret(
                    &pw_secret_name,
                    SecretPayload::Password {
                        password: clean_password,
                    },
                    None,
                )?
            };
            {
                let mut hosts = state.hosts.write().await;
                hosts.update_auth_and_fingerprint(
                    host.id,
                    Some(AuthRef::VaultSecret {
                        secret_id: secret_meta.id,
                    }),
                    if pw_fp.is_empty() {
                        None
                    } else {
                        Some(pw_fp.clone())
                    },
                )?;
            }
            state.ssh_pool.evict(host.id).await;
            state.agents.remove_slot(&host.id.to_string()).await;

            Ok(ConnectWithPasswordResult {
                host_id: host.id,
                host_name: host.name,
                save_mode: PasswordSaveMode::SavePassword,
                secret_id: secret_meta.id,
                secret_name: secret_meta.name,
                public_key: None,
                host_fingerprint: pw_fp,
                verified,
            })
        }
        PasswordSaveMode::SavePassword => {
            let (out, fingerprint) = state
                .ssh_pool
                .connect_and_exec_for_host(
                    &host,
                    &endpoint.address,
                    endpoint.port,
                    &ResolvedAuth::Password(clean_password.clone()),
                    host.fingerprint.clone(),
                    input.trust_new_fingerprint,
                    "echo PORTICO_PW_OK",
                    timeout,
                )
                .await
                .map_err(enrich_pw_err)?;

            let verified = out.stdout.contains("PORTICO_PW_OK") || out.exit_code == Some(0);
            let secret_name = input
                .key_name
                .filter(|s| !s.trim().is_empty())
                .unwrap_or_else(|| format!("pw-{slug}"));

            let secret_meta = {
                let mut vault = state.vault.write().await;
                vault.put_secret(
                    &secret_name,
                    SecretPayload::Password {
                        password: clean_password,
                    },
                    None,
                )?
            };

            {
                let mut hosts = state.hosts.write().await;
                hosts.update_auth_and_fingerprint(
                    host.id,
                    Some(AuthRef::VaultSecret {
                        secret_id: secret_meta.id,
                    }),
                    if fingerprint.is_empty() {
                        None
                    } else {
                        Some(fingerprint.clone())
                    },
                )?;
            }

            state.ssh_pool.evict(host.id).await;
            state.agents.remove_slot(&host.id.to_string()).await;

            Ok(ConnectWithPasswordResult {
                host_id: host.id,
                host_name: host.name,
                save_mode: PasswordSaveMode::SavePassword,
                secret_id: secret_meta.id,
                secret_name: secret_meta.name,
                public_key: None,
                host_fingerprint: fingerprint,
                verified,
            })
        }
    }
}

/// Handles `host.upgrade_to_dedicated_key`: connects using the host's currently working credential
/// (external key file, imported/shared Vault key, Vault password, or SSH Agent), deploys a fresh
/// per-host Portico Ed25519 key into remote `~/.ssh/authorized_keys`, verifies passwordless auth,
/// encrypts it into Portico Vault, and binds the host (never removing the original credential).
pub(crate) async fn handle_upgrade_to_dedicated_key(
    state: &Arc<DaemonState>,
    input: UpgradeToDedicatedKeyInput,
) -> Result<EnrollKeyResult, CoreError> {
    {
        let vault = state.vault.read().await;
        if !vault.is_initialized() {
            return Err(CoreError::VaultNotInitialized);
        }
        if !vault.is_unlocked() {
            return Err(CoreError::VaultLocked);
        }
    }

    let host = {
        let hosts = state.hosts.read().await;
        hosts
            .find(&input.host)
            .cloned()
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", input.host)))?
    };

    let policy = *state.network_policy.read().await;
    let probe_ms = policy.probe_timeout_ms.max(2000);
    let selection = state
        .ssh_pool
        .select_endpoint(&host, Some(Duration::from_millis(probe_ms)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let plan = {
        let vault = state.vault.read().await;
        build_auth_candidate_plan(&host, &vault)
    };

    let (ka_interval, ka_max, idle_secs) = state.ssh_pool.keepalive_settings();
    let timeout = Duration::from_secs(policy.connect_timeout_secs.clamp(5, 60));
    let options = AuthCascadeOptions {
        allow_interactive_agent: input.allow_interactive_agent,
        probe_one_password_silently: true,
        max_handshakes: 4,
        timeout,
        trust_new_fingerprint: input.trust_new_fingerprint,
    };

    let authed = match connect_ssh_with_cascade_in_pool_with_kbi(
        Some(&state.ssh_pool),
        &host,
        &endpoint.address,
        endpoint.port,
        &plan,
        options,
        ka_interval,
        ka_max,
        idle_secs,
        Some(state.kbi_broker.as_ref()),
        None,
    )
    .await
    {
        CascadeOutcome::Authenticated(a) => a,
        CascadeOutcome::Failed(f) => return Err(f.error),
    };

    let slug = host.name.to_lowercase().replace(' ', "-");
    let secret_name = input
        .key_name
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| format!("portico-{slug}"));
    let comment = format!("portico:{secret_name}");

    let (generated, verified_fp) = enroll_ed25519_key_on_handle_with_pool(
        &state.ssh_pool,
        &host,
        &authed.handle,
        &endpoint.address,
        endpoint.port,
        authed.fingerprint.clone(),
        &comment,
    )
    .await?;

    drop(authed.handle);

    let secret_meta = {
        let mut vault = state.vault.write().await;
        vault.put_secret(
            &secret_name,
            SecretPayload::SshPrivateKey {
                private_key_pem: generated.private_key_pem,
                passphrase: None,
                public_key: Some(generated.public_key_openssh.clone()),
            },
            None,
        )?
    };

    let final_fp = if verified_fp.is_empty() {
        authed.fingerprint
    } else {
        verified_fp
    };

    {
        let mut hosts = state.hosts.write().await;
        hosts.update_auth_and_fingerprint(
            host.id,
            Some(AuthRef::VaultSecret {
                secret_id: secret_meta.id,
            }),
            if final_fp.is_empty() {
                None
            } else {
                Some(final_fp.clone())
            },
        )?;
    }

    state.ssh_pool.evict(host.id).await;
    state.agents.remove_slot(&host.id.to_string()).await;

    Ok(EnrollKeyResult {
        host_id: host.id,
        host_name: host.name,
        secret_id: secret_meta.id,
        secret_name: secret_meta.name,
        public_key: generated.public_key_openssh,
        host_fingerprint: final_fp,
        verified: true,
    })
}

fn enrich_password_auth_error(
    err: CoreError,
    is_windows_banner: bool,
    is_dropbear_banner: bool,
) -> CoreError {
    let raw = err.to_string();
    let msg = raw.strip_prefix("ssh error: ").unwrap_or(&raw);
    if msg.contains("用户名或密码被") {
        if is_windows_banner {
            return CoreError::Ssh(format!(
                "{msg}（Windows 请使用系统账户登录密码，非 PIN 码）"
            ));
        }
        if is_dropbear_banner {
            return CoreError::Ssh(format!(
                "{msg}（OpenWrt/Dropbear 请核对路由器管理/root 密码，或确认未禁用 root 密码登录）"
            ));
        }
    }
    err
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn enrich_password_auth_error_avoids_duplicate_ssh_error_prefix() {
        let base = CoreError::Ssh(
            "用户名或密码被 'mt6000-2'（root@192.168.8.1:22）拒绝".into(),
        );
        let enriched = enrich_password_auth_error(base, false, true).to_string();
        assert!(enriched.starts_with("ssh error: 用户名或密码被"));
        assert!(!enriched.contains("ssh error: ssh error:"));
        assert!(enriched.contains("OpenWrt/Dropbear"));
    }
}
