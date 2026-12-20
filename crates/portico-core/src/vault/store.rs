use std::path::PathBuf;

use chrono::{DateTime, Utc};
use portico_protocol::{Host, SecretKind, VaultBackupExportResult, VaultSecretMeta, VaultStatus};
use serde::{Deserialize, Serialize};
use uuid::Uuid;
use zeroize::{Zeroize, ZeroizeOnDrop};

use crate::paths::atomic_write_file;
use crate::vault::crypto::{
    DerivedKey, EncryptedEnvelope, KdfParams, decode_salt, generate_salt,
};
use crate::{CoreError, CoreResult};

#[derive(Debug, Clone, Serialize, Deserialize, Zeroize, ZeroizeOnDrop)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum SecretPayload {
    Password {
        password: String,
    },
    SshPrivateKey {
        private_key_pem: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        passphrase: Option<String>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        public_key: Option<String>,
    },
}

impl SecretPayload {
    pub fn kind(&self) -> SecretKind {
        match self {
            SecretPayload::Password { .. } => SecretKind::Password,
            SecretPayload::SshPrivateKey { .. } => SecretKind::SshPrivateKey,
        }
    }

    pub fn public_key(&self) -> Option<String> {
        match self {
            SecretPayload::Password { .. } => None,
            SecretPayload::SshPrivateKey { public_key, .. } => public_key.clone(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct StoredSecret {
    id: Uuid,
    name: String,
    payload: SecretPayload,
    created_at: DateTime<Utc>,
    updated_at: DateTime<Utc>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    expires_at: Option<DateTime<Utc>>,
}

impl StoredSecret {
    fn to_meta(&self) -> VaultSecretMeta {
        VaultSecretMeta {
            id: self.id,
            name: self.name.clone(),
            kind: self.payload.kind(),
            public_key: self.payload.public_key(),
            created_at: self.created_at,
            updated_at: self.updated_at,
            expires_at: self.expires_at,
        }
    }
}

#[derive(Debug, Default, Clone, Serialize, Deserialize)]
struct VaultPlaintext {
    secrets: Vec<StoredSecret>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct BackupBundlePlaintext {
    version: u32,
    exported_at: DateTime<Utc>,
    #[serde(default)]
    secrets: Vec<StoredSecret>,
    #[serde(default)]
    hosts: Vec<Host>,
}

struct UnlockedState {
    key: DerivedKey,
    salt: Vec<u8>,
    kdf_params: KdfParams,
    data: VaultPlaintext,
}

pub struct VaultManager {
    path: PathBuf,
    unlocked: Option<UnlockedState>,
}

impl VaultManager {
    pub fn new(path: PathBuf) -> Self {
        Self {
            path,
            unlocked: None,
        }
    }

    pub fn is_initialized(&self) -> bool {
        self.path.exists()
    }

    pub fn is_unlocked(&self) -> bool {
        self.unlocked.is_some()
    }

    pub fn status(&self) -> VaultStatus {
        VaultStatus {
            initialized: self.is_initialized(),
            unlocked: self.is_unlocked(),
            secret_count: self
                .unlocked
                .as_ref()
                .map(|s| s.data.secrets.len())
                .unwrap_or(0),
            vault_path: self.path.to_string_lossy().to_string(),
        }
    }

    pub fn init(&mut self, passphrase: &str) -> CoreResult<VaultStatus> {
        self.init_with_params(passphrase, KdfParams::default())
    }

    pub fn init_with_params(
        &mut self,
        passphrase: &str,
        kdf_params: KdfParams,
    ) -> CoreResult<VaultStatus> {
        if self.is_initialized() {
            return Err(CoreError::VaultAlreadyInitialized);
        }
        if passphrase.is_empty() {
            return Err(CoreError::InvalidInput(
                "vault passphrase cannot be empty".into(),
            ));
        }

        let salt = generate_salt().to_vec();
        let key = DerivedKey::derive(passphrase, &salt, &kdf_params)?;
        self.unlocked = Some(UnlockedState {
            key,
            salt,
            kdf_params,
            data: VaultPlaintext::default(),
        });
        self.persist()?;
        Ok(self.status())
    }

    pub fn unlock(&mut self, passphrase: &str) -> CoreResult<VaultStatus> {
        if !self.is_initialized() {
            return Err(CoreError::VaultNotInitialized);
        }
        let raw = std::fs::read_to_string(&self.path)?;
        let envelope: EncryptedEnvelope = serde_json::from_str(&raw)?;
        let salt = decode_salt(&envelope)?;
        let key = DerivedKey::derive(passphrase, &salt, &envelope.kdf_params)?;
        let mut plaintext_bytes = key.decrypt_envelope(&envelope)?;
        let data: VaultPlaintext = serde_json::from_slice(&plaintext_bytes)?;
        plaintext_bytes.zeroize();

        self.unlocked = Some(UnlockedState {
            key,
            salt,
            kdf_params: envelope.kdf_params,
            data,
        });
        Ok(self.status())
    }

    pub fn lock(&mut self) -> VaultStatus {
        self.unlocked = None;
        self.status()
    }

    pub fn list_meta(&self) -> CoreResult<Vec<VaultSecretMeta>> {
        let state = self.require_unlocked()?;
        Ok(state.data.secrets.iter().map(StoredSecret::to_meta).collect())
    }

    /// Returns all decrypted SSH private key entries currently held in the unlocked vault.
    /// Returns an empty list if the vault is locked so callers can inspect `is_unlocked()`
    /// separately without failing.
    pub fn list_ssh_private_keys(&self) -> Vec<(VaultSecretMeta, String, Option<String>)> {
        let Some(state) = &self.unlocked else {
            return Vec::new();
        };
        state
            .data
            .secrets
            .iter()
            .filter_map(|s| match &s.payload {
                SecretPayload::SshPrivateKey {
                    private_key_pem,
                    passphrase,
                    ..
                } => Some((s.to_meta(), private_key_pem.clone(), passphrase.clone())),
                SecretPayload::Password { .. } => None,
            })
            .collect()
    }

    pub fn put_secret(
        &mut self,
        name: impl Into<String>,
        payload: SecretPayload,
        expires_at: Option<DateTime<Utc>>,
    ) -> CoreResult<VaultSecretMeta> {
        let name = name.into().trim().to_string();
        if name.is_empty() {
            return Err(CoreError::InvalidInput("secret name cannot be empty".into()));
        }

        let meta = {
            let state = self.require_unlocked_mut()?;
            let now = Utc::now();
            if let Some(existing) = state
                .data
                .secrets
                .iter_mut()
                .find(|s| s.name.eq_ignore_ascii_case(&name))
            {
                existing.payload = payload;
                existing.updated_at = now;
                existing.expires_at = expires_at;
                existing.to_meta()
            } else {
                let entry = StoredSecret {
                    id: Uuid::new_v4(),
                    name,
                    payload,
                    created_at: now,
                    updated_at: now,
                    expires_at,
                };
                let meta = entry.to_meta();
                state.data.secrets.push(entry);
                meta
            }
        };
        self.persist()?;
        Ok(meta)
    }

    pub fn get_secret(&self, query: &str) -> CoreResult<(VaultSecretMeta, SecretPayload)> {
        let state = self.require_unlocked()?;
        let trimmed = query.trim();
        let found = if let Ok(id) = Uuid::parse_str(trimmed) {
            state.data.secrets.iter().find(|s| s.id == id)
        } else {
            state
                .data
                .secrets
                .iter()
                .find(|s| s.name.eq_ignore_ascii_case(trimmed))
        };

        let entry = found.ok_or_else(|| CoreError::NotFound(format!("secret '{query}'")))?;
        Ok((entry.to_meta(), entry.payload.clone()))
    }

    pub fn delete_secret(&mut self, query: &str) -> CoreResult<VaultSecretMeta> {
        let removed = {
            let state = self.require_unlocked_mut()?;
            let trimmed = query.trim();
            let pos = if let Ok(id) = Uuid::parse_str(trimmed) {
                state.data.secrets.iter().position(|s| s.id == id)
            } else {
                state
                    .data
                    .secrets
                    .iter()
                    .position(|s| s.name.eq_ignore_ascii_case(trimmed))
            };
            let idx = pos.ok_or_else(|| CoreError::NotFound(format!("secret '{query}'")))?;
            state.data.secrets.remove(idx).to_meta()
        };
        self.persist()?;
        Ok(removed)
    }

    pub fn export_envelope_bytes(&self) -> CoreResult<Vec<u8>> {
        if !self.is_initialized() {
            return Err(CoreError::VaultNotInitialized);
        }
        Ok(std::fs::read(&self.path)?)
    }

    pub fn import_envelope_bytes(&mut self, bytes: &[u8], overwrite: bool) -> CoreResult<VaultStatus> {
        if self.is_initialized() && !overwrite {
            return Err(CoreError::VaultAlreadyInitialized);
        }
        // Validate JSON envelope schema before writing.
        let envelope: EncryptedEnvelope = serde_json::from_slice(bytes)?;
        let _ = decode_salt(&envelope)?;
        atomic_write_file(&self.path, bytes, true)?;
        self.unlocked = None;
        Ok(self.status())
    }

    /// Re-encrypts all unlocked secrets (plus optional host list) using a fresh user-provided
    /// migration passphrase so backups can safely move across devices without sharing `.device_key`.
    pub fn export_encrypted_backup(
        &self,
        backup_passphrase: &str,
        hosts: &[Host],
    ) -> CoreResult<VaultBackupExportResult> {
        self.export_encrypted_backup_with_params(backup_passphrase, hosts, KdfParams::default())
    }

    pub fn export_encrypted_backup_with_params(
        &self,
        backup_passphrase: &str,
        hosts: &[Host],
        kdf_params: KdfParams,
    ) -> CoreResult<VaultBackupExportResult> {
        if backup_passphrase.chars().count() < 6 {
            return Err(CoreError::InvalidInput(
                "备份加密口令至少需要 6 个字符".into(),
            ));
        }
        let state = self.require_unlocked()?;
        let bundle = BackupBundlePlaintext {
            version: 1,
            exported_at: Utc::now(),
            secrets: state.data.secrets.clone(),
            hosts: hosts.to_vec(),
        };
        let secret_count = bundle.secrets.len();
        let host_count = bundle.hosts.len();

        let salt = generate_salt().to_vec();
        let derived = DerivedKey::derive(backup_passphrase, &salt, &kdf_params)?;
        let mut plaintext = serde_json::to_vec(&bundle)?;
        let envelope = derived.encrypt_with_salt(&plaintext, &salt, &kdf_params)?;
        plaintext.zeroize();
        let envelope_json = serde_json::to_string_pretty(&envelope)?;

        Ok(VaultBackupExportResult {
            envelope_json,
            secret_count,
            host_count,
        })
    }

    /// Decrypts a portable migration backup (or legacy raw vault envelope) and merges/replaces
    /// secrets into the currently unlocked local vault while preserving secret UUIDs.
    /// Returns `(imported_secrets, skipped_secrets, bundled_hosts)`.
    pub fn import_encrypted_backup(
        &mut self,
        envelope_json: &str,
        backup_passphrase: &str,
        merge: bool,
    ) -> CoreResult<(usize, usize, Vec<Host>)> {
        if backup_passphrase.is_empty() {
            return Err(CoreError::InvalidInput("请输入备份解密口令".into()));
        }
        let envelope: EncryptedEnvelope = serde_json::from_str(envelope_json)
            .map_err(|_| CoreError::InvalidInput("备份文件格式无效（非 Portico 加密信封）".into()))?;
        let salt = decode_salt(&envelope)?;
        let derived = DerivedKey::derive(backup_passphrase, &salt, &envelope.kdf_params)?;
        let mut plaintext = derived.decrypt_envelope(&envelope)?;

        let (incoming_secrets, incoming_hosts) =
            if let Ok(bundle) = serde_json::from_slice::<BackupBundlePlaintext>(&plaintext) {
                (bundle.secrets, bundle.hosts)
            } else if let Ok(legacy) = serde_json::from_slice::<VaultPlaintext>(&plaintext) {
                (legacy.secrets, Vec::new())
            } else {
                plaintext.zeroize();
                return Err(CoreError::InvalidInput(
                    "无法解析备份内容，请确认文件来源".into(),
                ));
            };
        plaintext.zeroize();

        let (imported_secrets, skipped_secrets) = {
            let state = self.require_unlocked_mut()?;
            if !merge {
                let count = incoming_secrets.len();
                state.data.secrets = incoming_secrets;
                (count, 0)
            } else {
                let mut imported = 0usize;
                let mut skipped = 0usize;
                for item in incoming_secrets {
                    let exists = state
                        .data
                        .secrets
                        .iter()
                        .any(|s| s.id == item.id || s.name.eq_ignore_ascii_case(&item.name));
                    if exists {
                        skipped += 1;
                    } else {
                        state.data.secrets.push(item);
                        imported += 1;
                    }
                }
                (imported, skipped)
            }
        };

        self.persist()?;
        Ok((imported_secrets, skipped_secrets, incoming_hosts))
    }

    /// Re-encrypts the local vault file with a new passphrase while staying unlocked.
    pub fn change_passphrase(&mut self, new_passphrase: &str) -> CoreResult<VaultStatus> {
        if new_passphrase.is_empty() {
            return Err(CoreError::InvalidInput("新密码不能为空".into()));
        }
        {
            let state = self.require_unlocked_mut()?;
            let new_salt = generate_salt().to_vec();
            let new_key = DerivedKey::derive(new_passphrase, &new_salt, &state.kdf_params)?;
            state.salt = new_salt;
            state.key = new_key;
        }
        self.persist()?;
        Ok(self.status())
    }

    fn require_unlocked(&self) -> CoreResult<&UnlockedState> {
        if !self.is_initialized() {
            return Err(CoreError::VaultNotInitialized);
        }
        self.unlocked.as_ref().ok_or(CoreError::VaultLocked)
    }

    fn require_unlocked_mut(&mut self) -> CoreResult<&mut UnlockedState> {
        if !self.is_initialized() {
            return Err(CoreError::VaultNotInitialized);
        }
        self.unlocked.as_mut().ok_or(CoreError::VaultLocked)
    }

    fn persist(&self) -> CoreResult<()> {
        let state = self.unlocked.as_ref().ok_or(CoreError::VaultLocked)?;
        let mut plaintext = serde_json::to_vec(&state.data)?;
        let envelope = state
            .key
            .encrypt_with_salt(&plaintext, &state.salt, &state.kdf_params)?;
        plaintext.zeroize();
        let raw = serde_json::to_vec_pretty(&envelope)?;
        atomic_write_file(&self.path, &raw, true)
    }
}

#[cfg(test)]
mod tests {
    use tempfile::tempdir;

    use super::*;

    fn fast_params() -> KdfParams {
        KdfParams {
            memory_kib: 8_192,
            iterations: 1,
            parallelism: 1,
        }
    }

    #[test]
    fn vault_init_encrypt_unlock_and_export_import_roundtrip() {
        let dir = tempdir().unwrap();
        let vault_path = dir.path().join("vault.portico.json");
        let mut vault = VaultManager::new(vault_path.clone());

        let status = vault.init_with_params("super-secret-pass", fast_params()).unwrap();
        assert!(status.initialized && status.unlocked);

        let meta = vault
            .put_secret(
                "jp-vps-key",
                SecretPayload::SshPrivateKey {
                    private_key_pem: "-----BEGIN OPENSSH PRIVATE KEY-----\nTEST\n-----END OPENSSH PRIVATE KEY-----".into(),
                    passphrase: None,
                    public_key: Some("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITEST jp".into()),
                },
                None,
            )
            .unwrap();
        assert_eq!(meta.kind, SecretKind::SshPrivateKey);

        // Lock and verify operations fail while locked
        vault.lock();
        assert!(matches!(vault.list_meta(), Err(CoreError::VaultLocked)));

        // Wrong passphrase must fail
        assert!(matches!(
            vault.unlock("wrong-pass"),
            Err(CoreError::InvalidPassphrase)
        ));

        // Correct passphrase restores secret
        vault.unlock("super-secret-pass").unwrap();
        let (loaded_meta, loaded_payload) = vault.get_secret("jp-vps-key").unwrap();
        assert_eq!(loaded_meta.id, meta.id);
        match &loaded_payload {
            SecretPayload::SshPrivateKey { public_key, .. } => {
                assert!(public_key.as_deref().unwrap().starts_with("ssh-ed25519"));
            }
            _ => panic!("expected ssh key"),
        }

        // Export & import into a fresh vault path
        let exported = vault.export_envelope_bytes().unwrap();
        let raw_text = String::from_utf8(exported.clone()).unwrap();
        assert!(!raw_text.contains("OPENSSH PRIVATE KEY"));

        let imported_path = dir.path().join("imported.portico.json");
        let mut vault2 = VaultManager::new(imported_path);
        vault2.import_envelope_bytes(&exported, false).unwrap();
        vault2.unlock("super-secret-pass").unwrap();
        assert_eq!(vault2.list_meta().unwrap().len(), 1);
    }

    #[test]
    fn portable_backup_export_import_preserves_uuids_and_rejects_bad_passphrase() {
        let dir = tempdir().unwrap();
        let mut src = VaultManager::new(dir.path().join("src.portico.json"));
        src.init_with_params("device-key-A", fast_params()).unwrap();
        let key_meta = src
            .put_secret(
                "lab-node-key",
                SecretPayload::SshPrivateKey {
                    private_key_pem: "-----BEGIN OPENSSH PRIVATE KEY-----\nMOCK\n-----END OPENSSH PRIVATE KEY-----".into(),
                    passphrase: None,
                    public_key: Some("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIMOCK lab".into()),
                },
                None,
            )
            .unwrap();

        let backup = src
            .export_encrypted_backup_with_params("migration-pass-2026", &[], fast_params())
            .unwrap();
        assert_eq!(backup.secret_count, 1);
        assert!(!backup.envelope_json.contains("OPENSSH PRIVATE KEY"));

        let mut dst = VaultManager::new(dir.path().join("dst.portico.json"));
        dst.init_with_params("device-key-B", fast_params()).unwrap();

        // Wrong backup passphrase must fail cleanly
        assert!(matches!(
            dst.import_encrypted_backup(&backup.envelope_json, "wrong-pass", true),
            Err(CoreError::InvalidPassphrase)
        ));

        // Correct passphrase merges & preserves exact secret UUID
        let (imp, skip, _) = dst
            .import_encrypted_backup(&backup.envelope_json, "migration-pass-2026", true)
            .unwrap();
        assert_eq!((imp, skip), (1, 0));
        let (loaded, _) = dst.get_secret(&key_meta.id.to_string()).unwrap();
        assert_eq!(loaded.id, key_meta.id);
        assert_eq!(loaded.name, "lab-node-key");

        // Re-importing same backup in merge mode skips duplicates
        let (imp2, skip2, _) = dst
            .import_encrypted_backup(&backup.envelope_json, "migration-pass-2026", true)
            .unwrap();
        assert_eq!((imp2, skip2), (0, 1));
    }
}
