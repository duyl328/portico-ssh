use std::sync::Arc;
use std::time::Duration;

use russh::keys::ssh_key::{Algorithm, LineEnding, PrivateKey};

use crate::ssh::client::{ResolvedAuth, connect_and_exec};
use crate::{CoreError, CoreResult};

#[derive(Debug, Clone)]
pub struct GeneratedKeyPair {
    pub private_key_pem: String,
    pub public_key_openssh: String,
    pub private_key: Arc<PrivateKey>,
}

/// Generates a fresh per-host Ed25519 key pair in OpenSSH format.
pub fn generate_ed25519_key(comment: &str) -> CoreResult<GeneratedKeyPair> {
    let mut seed = [0u8; 32];
    rand::RngCore::fill_bytes(&mut rand::rngs::OsRng, &mut seed);
    let keypair = russh::keys::ssh_key::private::Ed25519Keypair::from_seed(&seed);
    let private_key = PrivateKey::new(
        russh::keys::ssh_key::private::KeypairData::Ed25519(keypair),
        comment,
    )
    .map_err(|e| CoreError::Crypto(format!("failed to construct ed25519 key: {e}")))?;

    let private_key_pem = private_key
        .to_openssh(LineEnding::LF)
        .map_err(|e| CoreError::Crypto(format!("failed to encode OpenSSH key: {e}")))?
        .to_string();

    let public_key_openssh = private_key
        .public_key()
        .to_openssh()
        .map_err(|e| CoreError::Crypto(format!("failed to encode OpenSSH public key: {e}")))?;

    debug_assert_eq!(private_key.algorithm(), Algorithm::Ed25519);

    Ok(GeneratedKeyPair {
        private_key_pem,
        public_key_openssh,
        private_key: Arc::new(private_key),
    })
}

/// Zero-friction first-time key enrollment:
/// 1. Connects with the provided password and deploys a fresh Ed25519 public key into `~/.ssh/authorized_keys`
///    (handling Linux, macOS, and OpenWrt without duplicating existing entries).
/// 2. Immediately opens a fresh SSH session using ONLY the newly generated key to prove passwordless auth works.
/// 3. Never modifies remote sshd_config or locks out password auth automatically.
pub async fn enroll_ed25519_key(
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    password: &str,
    expected_fingerprint: Option<String>,
    trust_new_fingerprint: bool,
    key_comment: &str,
) -> CoreResult<(GeneratedKeyPair, String)> {
    let generated = generate_ed25519_key(key_comment)?;
    let timeout = Duration::from_secs(10);

    // Single-quote escape for POSIX sh safety
    let escaped_pub = generated.public_key_openssh.replace('\'', "'\\''");
    let deploy_cmd = format!(
        "sh -c 'umask 077; \
         if [ -d /etc/dropbear ] && [ \"$(id -u)\" = \"0\" ] && [ -w /etc/dropbear ]; then \
           AUTH=/etc/dropbear/authorized_keys; \
         else \
           mkdir -p \"$HOME/.ssh\" && chmod 700 \"$HOME/.ssh\"; \
           AUTH=\"$HOME/.ssh/authorized_keys\"; \
         fi; \
         touch \"$AUTH\" && chmod 600 \"$AUTH\"; \
         KEY='\''{escaped_pub}'\''; \
         grep -qxF \"$KEY\" \"$AUTH\" 2>/dev/null || printf \"%s\\n\" \"$KEY\" >> \"$AUTH\"; \
         echo PORTICO_KEY_DEPLOYED'"
    );

    let (deploy_out, fp) = connect_and_exec(
        host_name,
        address,
        port,
        username,
        &ResolvedAuth::Password(password.to_string()),
        expected_fingerprint,
        trust_new_fingerprint,
        &deploy_cmd,
        timeout,
    )
    .await?;

    if !deploy_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
        return Err(CoreError::Ssh(format!(
            "failed to deploy public key on '{host_name}': {}",
            deploy_out.stderr.trim()
        )));
    }

    // Step 2: Verify passwordless login works with the newly deployed key before committing.
    let (verify_out, verified_fp) = connect_and_exec(
        host_name,
        address,
        port,
        username,
        &ResolvedAuth::PrivateKey(Arc::clone(&generated.private_key)),
        Some(fp.clone()),
        false,
        "echo PORTICO_KEY_VERIFIED",
        timeout,
    )
    .await?;

    if !verify_out.stdout.contains("PORTICO_KEY_VERIFIED") {
        return Err(CoreError::Ssh(format!(
            "public key deployed on '{host_name}', but verification login did not return expected marker"
        )));
    }

    Ok((generated, verified_fp))
}
