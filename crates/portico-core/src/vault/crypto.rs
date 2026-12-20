use argon2::{Algorithm, Argon2, Params, Version};
use base64::Engine;
use base64::engine::general_purpose::STANDARD as B64;
use chacha20poly1305::aead::{Aead, KeyInit};
use chacha20poly1305::{XChaCha20Poly1305, XNonce};
use rand::RngCore;
use serde::{Deserialize, Serialize};
use zeroize::{Zeroize, ZeroizeOnDrop};

use crate::{CoreError, CoreResult};

pub const ENVELOPE_VERSION: u32 = 1;
const KEY_LEN: usize = 32;
const SALT_LEN: usize = 16;
const NONCE_LEN: usize = 24;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct KdfParams {
    pub memory_kib: u32,
    pub iterations: u32,
    pub parallelism: u32,
}

impl Default for KdfParams {
    fn default() -> Self {
        Self {
            memory_kib: 65_536, // 64 MiB
            iterations: 3,
            parallelism: 1,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct EncryptedEnvelope {
    pub version: u32,
    pub kdf: String,
    pub kdf_params: KdfParams,
    pub salt_b64: String,
    pub cipher: String,
    pub nonce_b64: String,
    pub ciphertext_b64: String,
}

#[derive(Zeroize, ZeroizeOnDrop)]
pub struct DerivedKey {
    bytes: [u8; KEY_LEN],
}

impl DerivedKey {
    pub fn derive(passphrase: &str, salt: &[u8], params: &KdfParams) -> CoreResult<Self> {
        let argon_params = Params::new(
            params.memory_kib,
            params.iterations,
            params.parallelism,
            Some(KEY_LEN),
        )
        .map_err(|e| CoreError::Crypto(format!("invalid argon2 params: {e}")))?;
        let argon2 = Argon2::new(Algorithm::Argon2id, Version::V0x13, argon_params);
        let mut bytes = [0u8; KEY_LEN];
        argon2
            .hash_password_into(passphrase.as_bytes(), salt, &mut bytes)
            .map_err(|e| CoreError::Crypto(format!("argon2 derivation failed: {e}")))?;
        Ok(Self { bytes })
    }

    pub fn encrypt_with_salt(
        &self,
        plaintext: &[u8],
        salt: &[u8],
        kdf_params: &KdfParams,
    ) -> CoreResult<EncryptedEnvelope> {
        let cipher = XChaCha20Poly1305::new((&self.bytes).into());
        let mut nonce_bytes = [0u8; NONCE_LEN];
        rand::rngs::OsRng.fill_bytes(&mut nonce_bytes);
        let nonce = XNonce::from_slice(&nonce_bytes);
        let ciphertext = cipher
            .encrypt(nonce, plaintext)
            .map_err(|_| CoreError::Crypto("encryption failed".into()))?;

        Ok(EncryptedEnvelope {
            version: ENVELOPE_VERSION,
            kdf: "argon2id".into(),
            kdf_params: kdf_params.clone(),
            salt_b64: B64.encode(salt),
            cipher: "xchacha20poly1305".into(),
            nonce_b64: B64.encode(nonce_bytes),
            ciphertext_b64: B64.encode(ciphertext),
        })
    }

    pub fn decrypt_envelope(&self, envelope: &EncryptedEnvelope) -> CoreResult<Vec<u8>> {
        if envelope.version != ENVELOPE_VERSION {
            return Err(CoreError::InvalidInput(format!(
                "unsupported vault version {}",
                envelope.version
            )));
        }
        let nonce_bytes = B64
            .decode(&envelope.nonce_b64)
            .map_err(|_| CoreError::InvalidPassphrase)?;
        if nonce_bytes.len() != NONCE_LEN {
            return Err(CoreError::InvalidPassphrase);
        }
        let ciphertext = B64
            .decode(&envelope.ciphertext_b64)
            .map_err(|_| CoreError::InvalidPassphrase)?;

        let cipher = XChaCha20Poly1305::new((&self.bytes).into());
        let nonce = XNonce::from_slice(&nonce_bytes);
        cipher
            .decrypt(nonce, ciphertext.as_ref())
            .map_err(|_| CoreError::InvalidPassphrase)
    }
}

pub fn generate_salt() -> [u8; SALT_LEN] {
    let mut salt = [0u8; SALT_LEN];
    rand::rngs::OsRng.fill_bytes(&mut salt);
    salt
}

pub fn decode_salt(envelope: &EncryptedEnvelope) -> CoreResult<Vec<u8>> {
    B64.decode(&envelope.salt_b64)
        .map_err(|_| CoreError::InvalidPassphrase)
}
