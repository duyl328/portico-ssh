use std::path::PathBuf;

use chrono::{DateTime, Utc};
use portico_protocol::{SecretKind, VaultSecretMeta, VaultStatus};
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
}
