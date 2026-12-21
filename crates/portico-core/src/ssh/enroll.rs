use std::sync::Arc;
use std::time::Duration;

use portico_protocol::Host;
use russh::client::Handle;
use russh::keys::ssh_key::{Algorithm, LineEnding, PrivateKey};

use crate::ssh::client::{
    PorticoClientHandler, ResolvedAuth, SshSessionPool, connect_and_exec, run_exec_on_handle,
};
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

/// Builds a POSIX-safe shell command that appends `public_key_openssh` to the remote
/// `authorized_keys` file (supporting Linux, macOS, and OpenWrt/Dropbear) without duplicating
/// existing entries.
///
/// The public key is passed as positional argument `$1` to `sh -c '...' _ '<key>'` so the key
/// text is never nested inside a single-quoted script body.
pub fn build_deploy_key_command(public_key_openssh: &str) -> String {
    let escaped_pub = public_key_openssh.replace('\'', "'\\''");
    format!(
        "sh -c 'umask 077; \
if [ -d /etc/dropbear ] && [ \"$(id -u)\" = \"0\" ] && [ -w /etc/dropbear ]; then \
AUTH=/etc/dropbear/authorized_keys; \
else \
mkdir -p \"$HOME/.ssh\" && chmod 700 \"$HOME/.ssh\"; \
AUTH=\"$HOME/.ssh/authorized_keys\"; \
fi; \
touch \"$AUTH\" && chmod 600 \"$AUTH\"; \
grep -qxF \"$1\" \"$AUTH\" 2>/dev/null || printf \"%s\\n\" \"$1\" >> \"$AUTH\"; \
echo PORTICO_KEY_DEPLOYED' _ '{escaped_pub}'"
    )
}

/// Deploys a fresh per-host Ed25519 key using an already-authenticated SSH session handle
/// (e.g. established via 1Password SSH Agent or system Agent), then verifies passwordless
/// authentication with the newly deployed key before returning.
#[allow(clippy::too_many_arguments)]
pub async fn enroll_ed25519_key_on_handle(
    handle: &Handle<PorticoClientHandler>,
    host_name: &str,
    address: &str,
    port: u16,
    username: &str,
    host_fingerprint: String,
    key_comment: &str,
) -> CoreResult<(GeneratedKeyPair, String)> {
    let safe_comment = sanitize_key_comment(key_comment);
    let generated = generate_ed25519_key(&safe_comment)?;
    let timeout = Duration::from_secs(10);
    let deploy_cmd = build_deploy_key_command(&generated.public_key_openssh);

    let mut deploy_out = run_exec_on_handle(handle, &deploy_cmd, timeout).await?;
    if !deploy_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
        let win_cmd = build_windows_deploy_key_command(&generated.public_key_openssh);
        if let Ok(win_out) = run_exec_on_handle(handle, &win_cmd, timeout).await {
            if win_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
                deploy_out = win_out;
            }
        }
    }
    if !deploy_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
        let diag = [
            deploy_out.stderr.trim(),
            deploy_out.stdout.trim(),
        ]
        .into_iter()
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join(" | ");
        let code = deploy_out
            .exit_code
            .map(|c| format!("exit={c}"))
            .unwrap_or_else(|| "exit=none".into());
        return Err(CoreError::Ssh(format!(
            "failed to deploy public key on '{host_name}' ({code}): {}",
            if diag.is_empty() { "remote shell returned empty output" } else { &diag }
        )));
    }

    let expected_fp = if host_fingerprint.is_empty() {
        None
    } else {
        Some(host_fingerprint)
    };
    let (verify_out, verified_fp) = connect_and_exec(
        host_name,
        address,
        port,
        username,
        &ResolvedAuth::PrivateKey(Arc::clone(&generated.private_key)),
        expected_fp.clone(),
        expected_fp.is_none(),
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

/// Builds a Windows PowerShell `-EncodedCommand` (UTF-16LE Base64) that appends
/// `public_key_openssh` into `%USERPROFILE%\.ssh\authorized_keys` AND — when the user belongs
/// to the local `Administrators` group (where Win32-OpenSSH ignores user `.ssh\authorized_keys`) —
/// also appends into `C:\ProgramData\ssh\administrators_authorized_keys` with OpenSSH-required ACLs.
pub fn build_windows_deploy_key_command(public_key_openssh: &str) -> String {
    use base64::Engine;

    let escaped_pub = public_key_openssh.replace('\'', "''");
    let ps = format!(
        "$ErrorActionPreference='Stop'; \
[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; \
$k='{escaped_pub}'; \
$d=Join-Path $env:USERPROFILE '.ssh'; \
New-Item -ItemType Directory -Force -Path $d | Out-Null; \
$f=Join-Path $d 'authorized_keys'; \
if(!(Test-Path $f) -or -not ((Get-Content -Raw $f) -like ('*'+$k+'*'))){{ Add-Content -Path $f -Value $k -Encoding UTF8 }}; \
$isAdmin=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator); \
if($isAdmin){{ \
  $af=Join-Path $env:ProgramData 'ssh\\administrators_authorized_keys'; \
  $ad=Split-Path $af; \
  if(!(Test-Path $ad)){{ New-Item -ItemType Directory -Force -Path $ad | Out-Null }}; \
  if(!(Test-Path $af) -or -not ((Get-Content -Raw $af) -like ('*'+$k+'*'))){{ Add-Content -Path $af -Value $k -Encoding UTF8 }}; \
  icacls.exe $af /inheritance:r /grant '*S-1-5-32-544:F' /grant '*S-1-5-18:F' | Out-Null \
}}; \
Write-Output 'PORTICO_KEY_DEPLOYED'"
    );
    let utf16_bytes: Vec<u8> = ps.encode_utf16().flat_map(|u| u.to_le_bytes()).collect();
    let encoded = base64::engine::general_purpose::STANDARD.encode(utf16_bytes);
    format!("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand {encoded}")
}

/// Sanitizes an SSH key comment to safe ASCII characters so OpenSSH/Windows never rejects it.
pub fn sanitize_key_comment(raw: &str) -> String {
    let ascii: String = raw
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.' | ':') {
                c
            } else {
                '-'
            }
        })
        .collect();
    let trimmed = ascii.trim_matches('-');
    if trimmed.is_empty() {
        "portico:host".into()
    } else {
        trimmed.to_string()
    }
}

/// Pool-aware variant of `enroll_ed25519_key_on_handle` that verifies the newly deployed
/// key through `pool` (honoring `host.proxy_jump`).
#[allow(clippy::too_many_arguments)]
pub async fn enroll_ed25519_key_on_handle_with_pool(
    pool: &SshSessionPool,
    host: &Host,
    handle: &Handle<PorticoClientHandler>,
    address: &str,
    port: u16,
    host_fingerprint: String,
    key_comment: &str,
) -> CoreResult<(GeneratedKeyPair, String)> {
    let safe_comment = sanitize_key_comment(key_comment);
    let generated = generate_ed25519_key(&safe_comment)?;
    let timeout = Duration::from_secs(10);
    let deploy_cmd = build_deploy_key_command(&generated.public_key_openssh);

    let mut deploy_out = run_exec_on_handle(handle, &deploy_cmd, timeout).await?;
    if !deploy_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
        let win_cmd = build_windows_deploy_key_command(&generated.public_key_openssh);
        if let Ok(win_out) = run_exec_on_handle(handle, &win_cmd, timeout).await {
            if win_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
                deploy_out = win_out;
            }
        }
    }
    if !deploy_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
        let diag = [deploy_out.stderr.trim(), deploy_out.stdout.trim()]
            .into_iter()
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join(" | ");
        let code = deploy_out
            .exit_code
            .map(|c| format!("exit={c}"))
            .unwrap_or_else(|| "exit=none".into());
        return Err(CoreError::Ssh(format!(
            "failed to deploy public key on '{}' ({code}): {}",
            host.name,
            if diag.is_empty() { "remote shell returned empty output" } else { &diag }
        )));
    }

    let expected_fp = if host_fingerprint.is_empty() {
        None
    } else {
        Some(host_fingerprint)
    };
    let (verify_out, verified_fp) = pool
        .connect_and_exec_for_host(
            host,
            address,
            port,
            &ResolvedAuth::PrivateKey(Arc::clone(&generated.private_key)),
            expected_fp.clone(),
            expected_fp.is_none(),
            "echo PORTICO_KEY_VERIFIED",
            timeout,
        )
        .await?;

    if !verify_out.stdout.contains("PORTICO_KEY_VERIFIED") {
        return Err(CoreError::Ssh(format!(
            "public key deployed on '{}', but verification login did not return expected marker",
            host.name
        )));
    }

    Ok((generated, verified_fp))
}

/// Pool-aware variant of `enroll_ed25519_key` that honors `host.proxy_jump`.
#[allow(clippy::too_many_arguments)]
pub async fn enroll_ed25519_key_with_pool(
    pool: &SshSessionPool,
    host: &Host,
    address: &str,
    port: u16,
    password: &str,
    expected_fingerprint: Option<String>,
    trust_new_fingerprint: bool,
    key_comment: &str,
) -> CoreResult<(GeneratedKeyPair, String)> {
    let safe_comment = sanitize_key_comment(key_comment);
    let generated = generate_ed25519_key(&safe_comment)?;
    let timeout = Duration::from_secs(10);
    let deploy_cmd = build_deploy_key_command(&generated.public_key_openssh);

    let (mut deploy_out, fp) = pool
        .connect_and_exec_for_host(
            host,
            address,
            port,
            &ResolvedAuth::Password(password.to_string()),
            expected_fingerprint,
            trust_new_fingerprint,
            &deploy_cmd,
            timeout,
        )
        .await?;

    if !deploy_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
        let win_cmd = build_windows_deploy_key_command(&generated.public_key_openssh);
        if let Ok((win_out, _)) = pool
            .connect_and_exec_for_host(
                host,
                address,
                port,
                &ResolvedAuth::Password(password.to_string()),
                Some(fp.clone()),
                false,
                &win_cmd,
                timeout,
            )
            .await
        {
            if win_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
                deploy_out = win_out;
            }
        }
    }

    if !deploy_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
        let diag = [deploy_out.stderr.trim(), deploy_out.stdout.trim()]
            .into_iter()
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join(" | ");
        let code = deploy_out
            .exit_code
            .map(|c| format!("exit={c}"))
            .unwrap_or_else(|| "exit=none".into());
        return Err(CoreError::Ssh(format!(
            "failed to deploy public key on '{}' ({code}): {}",
            host.name,
            if diag.is_empty() { "remote shell returned empty output" } else { &diag }
        )));
    }

    let (verify_out, verified_fp) = pool
        .connect_and_exec_for_host(
            host,
            address,
            port,
            &ResolvedAuth::PrivateKey(Arc::clone(&generated.private_key)),
            Some(fp),
            false,
            "echo PORTICO_KEY_VERIFIED",
            timeout,
        )
        .await?;

    if !verify_out.stdout.contains("PORTICO_KEY_VERIFIED") {
        return Err(CoreError::Ssh(format!(
            "public key deployed on '{}', but verification login did not return expected marker",
            host.name
        )));
    }

    Ok((generated, verified_fp))
}

/// Zero-friction first-time key enrollment:
/// 1. Connects with the provided password and deploys a fresh Ed25519 public key into `~/.ssh/authorized_keys`
///    (handling Linux, macOS, OpenWrt, and Windows OpenSSH without duplicating existing entries).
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
    let safe_comment = sanitize_key_comment(key_comment);
    let generated = generate_ed25519_key(&safe_comment)?;
    let timeout = Duration::from_secs(10);
    let deploy_cmd = build_deploy_key_command(&generated.public_key_openssh);

    let (mut deploy_out, fp) = connect_and_exec(
        host_name,
        address,
        port,
        username,
        &ResolvedAuth::Password(password.to_string()),
        expected_fingerprint.clone(),
        trust_new_fingerprint,
        &deploy_cmd,
        timeout,
    )
    .await?;

    // If POSIX `sh` deployment failed (e.g. Windows OpenSSH cmd.exe), retry via PowerShell.
    if !deploy_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
        let win_cmd = build_windows_deploy_key_command(&generated.public_key_openssh);
        if let Ok((win_out, _)) = connect_and_exec(
            host_name,
            address,
            port,
            username,
            &ResolvedAuth::Password(password.to_string()),
            Some(fp.clone()),
            false,
            &win_cmd,
            timeout,
        )
        .await
        {
            if win_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
                deploy_out = win_out;
            }
        }
    }

    if !deploy_out.stdout.contains("PORTICO_KEY_DEPLOYED") {
        let diag = [
            deploy_out.stderr.trim(),
            deploy_out.stdout.trim(),
        ]
        .into_iter()
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join(" | ");
        let code = deploy_out
            .exit_code
            .map(|c| format!("exit={c}"))
            .unwrap_or_else(|| "exit=none".into());
        return Err(CoreError::Ssh(format!(
            "failed to deploy public key on '{host_name}' ({code}): {}",
            if diag.is_empty() { "remote shell returned empty output" } else { &diag }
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

#[cfg(all(test, unix))]
mod tests {
    use super::*;
    use std::os::unix::fs::PermissionsExt;
    use std::process::Command;
    use tempfile::tempdir;

    #[test]
    fn deploy_key_command_executes_in_real_posix_sh_idempotently_with_special_comments() {
        let home = tempdir().unwrap();
        let kp = generate_ed25519_key("portico:gomami-jp's key").unwrap();
        let cmd = build_deploy_key_command(&kp.public_key_openssh);

        for run in 0..2 {
            let output = Command::new("/bin/sh")
                .arg("-c")
                .arg(&cmd)
                .env("HOME", home.path())
                .output()
                .expect("execute /bin/sh");
            assert!(
                output.status.success(),
                "run {run} failed: stdout={} stderr={}",
                String::from_utf8_lossy(&output.stdout),
                String::from_utf8_lossy(&output.stderr)
            );
            let stdout = String::from_utf8_lossy(&output.stdout);
            assert!(
                stdout.contains("PORTICO_KEY_DEPLOYED"),
                "run {run} missing marker; stdout={stdout}"
            );
        }

        let ssh_dir = home.path().join(".ssh");
        let auth_file = ssh_dir.join("authorized_keys");
        assert_eq!(
            std::fs::metadata(&ssh_dir).unwrap().permissions().mode() & 0o777,
            0o700
        );
        assert_eq!(
            std::fs::metadata(&auth_file).unwrap().permissions().mode() & 0o777,
            0o600
        );

        let contents = std::fs::read_to_string(&auth_file).unwrap();
        let lines: Vec<&str> = contents.lines().collect();
        assert_eq!(lines.len(), 1, "expected idempotent single line, got: {lines:?}");
        assert_eq!(lines[0], kp.public_key_openssh);
    }
}
