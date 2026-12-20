use thiserror::Error;

pub type CoreResult<T> = Result<T, CoreError>;

#[derive(Debug, Error)]
pub enum CoreError {
    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),

    #[error("serialization error: {0}")]
    Serialization(#[from] serde_json::Error),

    #[error("not found: {0}")]
    NotFound(String),

    #[error("already exists: {0}")]
    AlreadyExists(String),

    #[error("invalid input: {0}")]
    InvalidInput(String),

    #[error("vault is not initialized")]
    VaultNotInitialized,

    #[error("vault is already initialized")]
    VaultAlreadyInitialized,

    #[error("vault is locked")]
    VaultLocked,

    #[error("invalid vault passphrase or corrupted ciphertext")]
    InvalidPassphrase,

    #[error("cryptographic error: {0}")]
    Crypto(String),

    #[error("ssh error: {0}")]
    Ssh(String),

    #[error("host fingerprint mismatch for '{host}': expected {expected}, got {actual}")]
    FingerprintMismatch {
        host: String,
        expected: String,
        actual: String,
    },

    #[error("no reachable endpoint for host '{0}'")]
    Unreachable(String),
}
