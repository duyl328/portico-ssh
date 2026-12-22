use std::fmt;

use portico_protocol::{Host, HostId, VaultSecretMeta};
use zeroize::{Zeroize, ZeroizeOnDrop, Zeroizing};

use crate::vault::{SecretPayload, VaultManager};
use crate::{CoreError, CoreResult};

/// Internal namespace prefix for per-host sudo credentials inside the encrypted Portico vault.
/// Kept distinct from general SSH secrets so UI/AI listings can exclude sudo credentials cleanly.
pub const SUDO_SECRET_PREFIX: &str = "__portico_sudo_host__:";

/// Returns the deterministic encrypted vault secret name for a host's sudo password.
pub fn sudo_secret_name(host_id: HostId) -> String {
    format!("{SUDO_SECRET_PREFIX}{host_id}")
}

/// Returns true when a vault secret name belongs to Portico's managed per-host sudo credentials.
pub fn is_sudo_secret_name(name: &str) -> bool {
    name.starts_with(SUDO_SECRET_PREFIX)
}

/// Parses the owning `HostId` from a managed sudo secret name, if valid.
pub fn host_id_from_sudo_secret_name(name: &str) -> Option<HostId> {
    name.strip_prefix(SUDO_SECRET_PREFIX)
        .and_then(|raw| HostId::parse_str(raw).ok())
}

/// Validates a sudo password before storing or arming it for `sudo -S` stdin delivery.
/// Never includes the password value in error messages.
pub fn validate_sudo_password(password: &str) -> CoreResult<()> {
    if password.is_empty() {
        return Err(CoreError::InvalidInput(
            "sudo password cannot be empty".into(),
        ));
    }
    if password.bytes().any(|b| matches!(b, b'\n' | b'\r' | b'\0')) {
        return Err(CoreError::InvalidInput(
            "sudo password cannot contain newline, carriage return, or NUL bytes".into(),
        ));
    }
    Ok(())
}

/// Zeroize-on-drop wrapper around an in-memory sudo password.
///
/// Security invariants:
/// - Does NOT implement `Display`, `Serialize`, or `Deserialize`.
/// - `Debug` always prints `SudoPassword([REDACTED])` so accidental logging cannot leak secrets.
/// - Underlying heap buffer is zeroized immediately on drop or consumption.
#[derive(Clone, Zeroize, ZeroizeOnDrop)]
pub struct SudoPassword {
    secret: Zeroizing<String>,
}

impl SudoPassword {
    /// Constructs a validated `SudoPassword`. On validation failure, the input buffer is zeroized
    /// immediately before returning an error.
    pub fn new(raw: impl Into<String>) -> CoreResult<Self> {
        let mut secret = Zeroizing::new(raw.into());
        if let Err(err) = validate_sudo_password(secret.as_str()) {
            secret.zeroize();
            return Err(err);
        }
        Ok(Self { secret })
    }

    /// Exposes the secret string slice for tightly scoped cryptographic or stdin write operations.
    pub fn expose_secret(&self) -> &str {
        self.secret.as_str()
    }

    /// Returns the byte length of the password without exposing its content.
    pub fn len(&self) -> usize {
        self.secret.len()
    }

    /// Returns true when the inner buffer is empty (only possible after consumption).
    pub fn is_empty(&self) -> bool {
        self.secret.is_empty()
    }

    /// Moves the inner `Zeroizing<String>` out without making an extra plaintext copy.
    pub fn into_zeroizing(mut self) -> Zeroizing<String> {
        std::mem::take(&mut self.secret)
    }
}

impl fmt::Debug for SudoPassword {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("SudoPassword([REDACTED])")
    }
}

/// Safe, secret-free readiness snapshot for a host's Touch ID sudo credential.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct HostSudoCredentialStatus {
    pub host_id: HostId,
    pub touch_id_sudo_enabled: bool,
    pub has_stored_password: bool,
}

/// Encrypted per-host sudo password facade backed by [`VaultManager`].
///
/// Storing and retrieving sudo credentials is strictly opt-in and rejected unless the target host
/// explicitly enables `host.security_policy.touch_id_sudo_enabled`. Deletion always succeeds
/// regardless of the policy flag so disabling Touch ID sudo or removing a host can purge secrets.
pub struct HostSudoVault;

impl HostSudoVault {
    /// Stores or rotates a host's sudo password in the encrypted vault.
    /// Fails if `host.security_policy.touch_id_sudo_enabled` is `false` or the vault is locked.
    pub fn put_for_host(
        vault: &mut VaultManager,
        host: &Host,
        password: &str,
    ) -> CoreResult<VaultSecretMeta> {
        Self::put_for_host_id(
            vault,
            host.id,
            host.security_policy.touch_id_sudo_enabled,
            password,
        )
    }

    /// Stores or rotates a host's sudo password keyed by `host_id`, enforcing explicit opt-in.
    pub fn put_for_host_id(
        vault: &mut VaultManager,
        host_id: HostId,
        touch_id_sudo_enabled: bool,
        password: &str,
    ) -> CoreResult<VaultSecretMeta> {
        ensure_touch_id_sudo_enabled(host_id, touch_id_sudo_enabled)?;
        validate_sudo_password(password)?;
        let secret_name = sudo_secret_name(host_id);
        vault.put_secret(
            secret_name,
            SecretPayload::Password {
                password: password.to_string(),
            },
            None,
        )
    }

    /// Retrieves a host's sudo password wrapped in [`SudoPassword`] (zeroized on drop).
    /// Fails if `host.security_policy.touch_id_sudo_enabled` is `false`, the vault is locked,
    /// or no sudo password is stored for this host.
    pub fn get_for_host(vault: &VaultManager, host: &Host) -> CoreResult<SudoPassword> {
        Self::get_for_host_id(vault, host.id, host.security_policy.touch_id_sudo_enabled)
    }

    /// Retrieves a host's sudo password keyed by `host_id`, enforcing explicit opt-in.
    pub fn get_for_host_id(
        vault: &VaultManager,
        host_id: HostId,
        touch_id_sudo_enabled: bool,
    ) -> CoreResult<SudoPassword> {
        ensure_touch_id_sudo_enabled(host_id, touch_id_sudo_enabled)?;
        let secret_name = sudo_secret_name(host_id);
        let (_, mut payload) = vault.get_secret(&secret_name)?;
        match &mut payload {
            SecretPayload::Password { password } => {
                let taken = std::mem::take(password);
                SudoPassword::new(taken)
            }
            SecretPayload::SshPrivateKey { .. } => Err(CoreError::InvalidInput(format!(
                "stored sudo credential for host '{host_id}' has invalid secret kind"
            ))),
        }
    }

    /// Deletes a host's stored sudo password from the encrypted vault.
    ///
    /// Returns `Ok(true)` if a stored credential was removed, or `Ok(false)` if none existed.
    /// Intentionally allowed even when `touch_id_sudo_enabled` is `false` so cleanup always works.
    pub fn delete_for_host_id(vault: &mut VaultManager, host_id: HostId) -> CoreResult<bool> {
        let secret_name = sudo_secret_name(host_id);
        match vault.delete_secret(&secret_name) {
            Ok(_) => Ok(true),
            Err(CoreError::NotFound(_)) => Ok(false),
            Err(err) => Err(err),
        }
    }

    /// Returns whether the unlocked vault currently holds a sudo password for `host_id`,
    /// without decrypting or returning the secret value.
    pub fn has_for_host_id(vault: &VaultManager, host_id: HostId) -> CoreResult<bool> {
        let target = sudo_secret_name(host_id);
        let metas = vault.list_meta()?;
        Ok(metas
            .iter()
            .any(|meta| meta.name.eq_ignore_ascii_case(&target)))
    }

    /// Returns safe, secret-free Touch ID sudo credential readiness for a host.
    pub fn status_for_host(
        vault: &VaultManager,
        host: &Host,
    ) -> CoreResult<HostSudoCredentialStatus> {
        let has_stored_password = Self::has_for_host_id(vault, host.id)?;
        Ok(HostSudoCredentialStatus {
            host_id: host.id,
            touch_id_sudo_enabled: host.security_policy.touch_id_sudo_enabled,
            has_stored_password,
        })
    }

    /// Lists all `HostId`s that currently have a stored sudo password in the unlocked vault.
    pub fn list_configured_host_ids(vault: &VaultManager) -> CoreResult<Vec<HostId>> {
        let metas = vault.list_meta()?;
        Ok(metas
            .iter()
            .filter_map(|meta| host_id_from_sudo_secret_name(&meta.name))
            .collect())
    }
}

fn ensure_touch_id_sudo_enabled(host_id: HostId, enabled: bool) -> CoreResult<()> {
    if enabled {
        Ok(())
    } else {
        Err(CoreError::InvalidInput(format!(
            "touch_id_sudo_enabled is disabled for host '{host_id}'; enable it explicitly before storing or reading sudo credentials"
        )))
    }
}

#[cfg(test)]
mod tests {
    use chrono::Utc;
    use portico_protocol::{
        AuthRef, Endpoint, Host, HostProfile, HostSecurityPolicy, HostTier, ProbePolicy,
        TransportMode,
    };
    use tempfile::tempdir;
    use uuid::Uuid;

    use super::*;
    use crate::vault::crypto::KdfParams;

    fn fast_kdf() -> KdfParams {
        KdfParams {
            memory_kib: 8_192,
            iterations: 1,
            parallelism: 1,
        }
    }

    fn make_host(touch_id_sudo_enabled: bool) -> Host {
        let now = Utc::now();
        Host {
            id: Uuid::new_v4(),
            name: "ops-node-01".into(),
            alias: Some("ops01".into()),
            group: Some("infra".into()),
            tags: vec!["linux".into()],
            profile: HostProfile::default(),
            endpoints: vec![Endpoint::new("LAN", "10.0.0.12", 22, 0)],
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
    fn sudo_vault_enforces_opt_in_and_roundtrips_encrypted_per_host() {
        let dir = tempdir().unwrap();
        let vault_path = dir.path().join("vault.portico.json");
        let mut vault = VaultManager::new(vault_path.clone());
        vault.init_with_params("vault-master-key", fast_kdf()).unwrap();

        let disabled_host = make_host(false);
        assert!(matches!(
            HostSudoVault::put_for_host(&mut vault, &disabled_host, "s3cr3t!"),
            Err(CoreError::InvalidInput(_))
        ));
        assert!(matches!(
            HostSudoVault::get_for_host(&vault, &disabled_host),
            Err(CoreError::InvalidInput(_))
        ));
        assert!(!HostSudoVault::has_for_host_id(&vault, disabled_host.id).unwrap());

        let mut enabled_host = make_host(true);
        let meta = HostSudoVault::put_for_host(&mut vault, &enabled_host, "root-sudo-pass-42")
            .unwrap();
        assert!(is_sudo_secret_name(&meta.name));
        assert_eq!(
            host_id_from_sudo_secret_name(&meta.name),
            Some(enabled_host.id)
        );

        // Plaintext password must never appear on disk in the encrypted vault file.
        let disk_raw = std::fs::read_to_string(&vault_path).unwrap();
        assert!(!disk_raw.contains("root-sudo-pass-42"));

        // Re-lock and re-unlock to verify real persistence across reload.
        vault.lock();
        assert!(matches!(
            HostSudoVault::get_for_host(&vault, &enabled_host),
            Err(CoreError::VaultLocked)
        ));
        vault.unlock("vault-master-key").unwrap();

        let loaded = HostSudoVault::get_for_host(&vault, &enabled_host).unwrap();
        assert_eq!(loaded.expose_secret(), "root-sudo-pass-42");
        assert_eq!(format!("{loaded:?}"), "SudoPassword([REDACTED])");
        assert!(!format!("{loaded:?}").contains("root-sudo-pass-42"));

        let status = HostSudoVault::status_for_host(&vault, &enabled_host).unwrap();
        assert_eq!(
            status,
            HostSudoCredentialStatus {
                host_id: enabled_host.id,
                touch_id_sudo_enabled: true,
                has_stored_password: true,
            }
        );
        assert_eq!(
            HostSudoVault::list_configured_host_ids(&vault).unwrap(),
            vec![enabled_host.id]
        );

        // Rotating password overwrites in-place without duplicating entries.
        HostSudoVault::put_for_host(&mut vault, &enabled_host, "rotated-pass-99").unwrap();
        assert_eq!(
            HostSudoVault::list_configured_host_ids(&vault).unwrap().len(),
            1
        );
        assert_eq!(
            HostSudoVault::get_for_host(&vault, &enabled_host)
                .unwrap()
                .expose_secret(),
            "rotated-pass-99"
        );

        // Disabling touch_id_sudo_enabled immediately blocks reads, while deletion still works.
        enabled_host.security_policy.touch_id_sudo_enabled = false;
        assert!(matches!(
            HostSudoVault::get_for_host(&vault, &enabled_host),
            Err(CoreError::InvalidInput(_))
        ));
        assert!(HostSudoVault::delete_for_host_id(&mut vault, enabled_host.id).unwrap());
        // Deleting again is idempotent.
        assert!(!HostSudoVault::delete_for_host_id(&mut vault, enabled_host.id).unwrap());
        assert!(!HostSudoVault::has_for_host_id(&vault, enabled_host.id).unwrap());
    }

    #[test]
    fn sudo_vault_rejects_invalid_passwords_without_leaking_secret_in_error() {
        let dir = tempdir().unwrap();
        let mut vault = VaultManager::new(dir.path().join("vault.portico.json"));
        vault.init_with_params("vault-master-key", fast_kdf()).unwrap();
        let host = make_host(true);

        for bad in ["", "secret\nwhoami", "secret\rwhoami", "secret\0tail"] {
            let err = HostSudoVault::put_for_host(&mut vault, &host, bad).unwrap_err();
            let msg = err.to_string();
            assert!(!msg.contains("secret"));
            assert!(!msg.contains("whoami"));
        }
    }

    #[test]
    fn sudo_vault_isolates_credentials_per_host_id() {
        let dir = tempdir().unwrap();
        let mut vault = VaultManager::new(dir.path().join("vault.portico.json"));
        vault.init_with_params("vault-master-key", fast_kdf()).unwrap();

        let host_a = make_host(true);
        let host_b = make_host(true);

        HostSudoVault::put_for_host(&mut vault, &host_a, "alpha-pw").unwrap();
        HostSudoVault::put_for_host(&mut vault, &host_b, "beta-pw").unwrap();

        assert_eq!(
            HostSudoVault::get_for_host(&vault, &host_a)
                .unwrap()
                .expose_secret(),
            "alpha-pw"
        );
        assert_eq!(
            HostSudoVault::get_for_host(&vault, &host_b)
                .unwrap()
                .expose_secret(),
            "beta-pw"
        );

        assert!(HostSudoVault::delete_for_host_id(&mut vault, host_a.id).unwrap());
        assert!(matches!(
            HostSudoVault::get_for_host(&vault, &host_a),
            Err(CoreError::NotFound(_))
        ));
        assert_eq!(
            HostSudoVault::get_for_host(&vault, &host_b)
                .unwrap()
                .expose_secret(),
            "beta-pw"
        );
    }
}
