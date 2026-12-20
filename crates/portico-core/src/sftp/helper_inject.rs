use std::path::PathBuf;
use std::time::Duration;

use portico_protocol::{BundledHelperInfo, Host, SftpHelperStatus, SftpInjectResult};

use crate::sftp::client::SftpClient;
use crate::sftp::ops::{exec_on_resolved_host, open_exec_channel_for_host};
use crate::sftp::wire::shell_escape;
use crate::ssh::{ResolvedAuth, SftpTransportMode, SshSessionPool};
use crate::{CoreError, CoreResult};

pub const REMOTE_HELPER_REL_PATH: &str = ".portico/bin/portico-sftp-server";
pub const REMOTE_HELPER_EXEC_CMD: &str = "\"$HOME/.portico/bin/portico-sftp-server\"";

fn normalize_os(raw: &str) -> String {
    raw.trim().to_ascii_lowercase()
}

fn normalize_arch(raw: &str) -> String {
    match raw.trim().to_ascii_lowercase().as_str() {
        "arm64" | "aarch64" => "aarch64".to_string(),
        "amd64" | "x86_64" | "x64" => "x86_64".to_string(),
        other => other.to_string(),
    }
}

/// Candidate local directories where bundled `portico-sftp-helper-<os>-<arch>` binaries live.
fn helper_search_dirs() -> Vec<PathBuf> {
    let mut dirs = Vec::new();
    if let Ok(env_dir) = std::env::var("PORTICO_HELPERS_DIR") {
        let p = PathBuf::from(env_dir.trim());
        if p.is_dir() {
            dirs.push(p);
        }
    }

    if let Ok(exe) = std::env::current_exe() {
        if let Some(exe_dir) = exe.parent() {
            // macOS app bundle: Portico.app/Contents/MacOS/porticod -> ../Resources/helpers
            let bundle_res = exe_dir.join("../Resources/helpers");
            if bundle_res.is_dir() {
                dirs.push(bundle_res);
            }
            let sibling = exe_dir.join("helpers");
            if sibling.is_dir() {
                dirs.push(sibling);
            }
            // Walk up workspace during dev runs (target/release/porticod -> dist/helpers)
            let mut cursor = exe_dir.to_path_buf();
            for _ in 0..6 {
                let candidate = cursor.join("dist/helpers");
                if candidate.is_dir() {
                    dirs.push(candidate);
                    break;
                }
                if !cursor.pop() {
                    break;
                }
            }
        }
    }

    dirs
}

pub fn list_bundled_helpers() -> Vec<BundledHelperInfo> {
    let mut seen = std::collections::HashSet::new();
    let mut out = Vec::new();
    for dir in helper_search_dirs() {
        let Ok(rd) = std::fs::read_dir(&dir) else {
            continue;
        };
        for entry in rd.flatten() {
            let name = entry.file_name().to_string_lossy().into_owned();
            let Some(rest) = name.strip_prefix("portico-sftp-helper-") else {
                continue;
            };
            let Some((os, arch)) = rest.split_once('-') else {
                continue;
            };
            let key = format!("{os}-{arch}");
            if !seen.insert(key) {
                continue;
            }
            let size_bytes = entry.metadata().map(|m| m.len()).unwrap_or(0);
            if size_bytes > 0 {
                out.push(BundledHelperInfo {
                    os: os.to_string(),
                    arch: arch.to_string(),
                    size_bytes,
                });
            }
        }
    }
    out.sort_by(|a, b| a.os.cmp(&b.os).then(a.arch.cmp(&b.arch)));
    out
}

pub fn find_bundled_helper_path(os: &str, arch: &str) -> Option<PathBuf> {
    let norm_os = normalize_os(os);
    let norm_arch = normalize_arch(arch);
    let filename = format!("portico-sftp-helper-{norm_os}-{norm_arch}");
    for dir in helper_search_dirs() {
        let candidate = dir.join(&filename);
        if candidate.is_file() {
            return Some(candidate);
        }
    }
    None
}

struct RemotePlatformInfo {
    os: String,
    arch: String,
    home: String,
    helper_installed: bool,
}

async fn detect_remote_platform(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
) -> CoreResult<RemotePlatformInfo> {
    let cmd = format!(
        "uname -s; uname -m; printf '%s\\n' \"$HOME\"; [ -x \"$HOME/{REMOTE_HELPER_REL_PATH}\" ] && echo 1 || echo 0"
    );
    let out = exec_on_resolved_host(host, pool, auth, &cmd, Duration::from_secs(15)).await?;
    let mut lines = out.stdout.lines();
    let os = normalize_os(lines.next().unwrap_or("linux"));
    let arch = normalize_arch(lines.next().unwrap_or("unknown"));
    let home = lines.next().unwrap_or("/root").trim().to_string();
    let helper_installed = lines.next().unwrap_or("0").trim() == "1";
    Ok(RemotePlatformInfo {
        os,
        arch,
        home: if home.is_empty() { "/root".into() } else { home },
        helper_installed,
    })
}

pub async fn sftp_helper_status(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
) -> CoreResult<SftpHelperStatus> {
    let info = detect_remote_platform(host, pool, auth).await?;
    let bundled = find_bundled_helper_path(&info.os, &info.arch);
    let bundled_size = bundled
        .as_ref()
        .and_then(|p| std::fs::metadata(p).ok())
        .map(|m| m.len());
    let mode = pool
        .sftp_transport_mode(host.id)
        .await
        .map(|m| m.as_wire_str())
        .unwrap_or(if info.helper_installed {
            "injected_sftp"
        } else {
            "unknown"
        });
    let remote_path = format!(
        "{}/{REMOTE_HELPER_REL_PATH}",
        info.home.trim_end_matches('/')
    );
    Ok(SftpHelperStatus {
        host_id: host.id,
        transport_mode: mode.to_string(),
        remote_os: info.os,
        remote_arch: info.arch,
        helper_installed: info.helper_installed,
        bundled_available: bundled.is_some(),
        bundled_size_bytes: bundled_size,
        remote_path,
    })
}

/// Streams the bundled static SFTP v3 helper binary to `~/.portico/bin/portico-sftp-server`
/// on the remote host (zero system pollution, no root required, works offline), verifies
/// `SSH_FXP_INIT` handshake, and switches the host's transport mode to `InjectedHelper`.
pub async fn sftp_inject_helper(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
) -> CoreResult<SftpInjectResult> {
    let info = detect_remote_platform(host, pool, auth).await?;
    let helper_path = find_bundled_helper_path(&info.os, &info.arch).ok_or_else(|| {
        CoreError::NotFound(format!(
            "no bundled SFTP helper available for {}-{}",
            info.os, info.arch
        ))
    })?;
    let binary = tokio::fs::read(&helper_path).await?;
    let size_bytes = binary.len() as u64;

    let remote_dir = format!("{}/.portico/bin", info.home.trim_end_matches('/'));
    let remote_path = format!(
        "{}/{REMOTE_HELPER_REL_PATH}",
        info.home.trim_end_matches('/')
    );
    let remote_tmp = format!("{remote_path}.tmp");

    let prep = format!("mkdir -p -- {}", shell_escape(&remote_dir));
    let prep_out = exec_on_resolved_host(host, pool, auth, &prep, Duration::from_secs(15)).await?;
    if prep_out.exit_code.unwrap_or(0) != 0 {
        return Err(CoreError::Ssh(format!(
            "failed to create {}: {}",
            remote_dir,
            prep_out.stderr.trim()
        )));
    }

    // Stream binary directly over an SSH exec channel (`cat > tmp`)
    let mut ch = open_exec_channel_for_host(host, pool, auth, Duration::from_secs(20)).await?;
    let write_cmd = format!("cat > {}", shell_escape(&remote_tmp));
    ch.exec(true, write_cmd.as_bytes())
        .await
        .map_err(|e| CoreError::Ssh(format!("helper upload exec failed: {e}")))?;

    for chunk in binary.chunks(32 * 1024) {
        ch.data(chunk)
            .await
            .map_err(|e| CoreError::Ssh(format!("helper upload write failed: {e}")))?;
    }
    ch.eof()
        .await
        .map_err(|e| CoreError::Ssh(format!("helper upload eof failed: {e}")))?;

    let mut exit_code: Option<u32> = None;
    while let Some(msg) = ch.wait().await {
        if let russh::ChannelMsg::ExitStatus { exit_status } = msg {
            exit_code = Some(exit_status);
        }
    }
    if exit_code.unwrap_or(0) != 0 {
        return Err(CoreError::Ssh(format!(
            "remote helper write failed (exit {:?})",
            exit_code
        )));
    }

    // Make executable & atomically move into place
    let finalize = format!(
        "chmod 700 -- {tmp} && mv -f -- {tmp} {dst}",
        tmp = shell_escape(&remote_tmp),
        dst = shell_escape(&remote_path)
    );
    let fin_out = exec_on_resolved_host(host, pool, auth, &finalize, Duration::from_secs(15)).await?;
    if fin_out.exit_code.unwrap_or(0) != 0 {
        return Err(CoreError::Ssh(format!(
            "failed to activate SFTP helper: {}",
            fin_out.stderr.trim()
        )));
    }

    // Verify SFTP v3 handshake succeeds on the freshly injected helper
    let verify_ch = open_exec_channel_for_host(host, pool, auth, Duration::from_secs(15)).await?;
    let verify_client =
        SftpClient::start_on_exec(verify_ch, REMOTE_HELPER_EXEC_CMD, Duration::from_secs(15)).await?;

    // Store warm verified SFTP client directly in the pool!
    pool.set_sftp_transport_mode(host.id, SftpTransportMode::InjectedHelper)
        .await;
    let slot = pool.sftp_slot(host.id).await;
    *slot.lock().await = Some(verify_client);

    Ok(SftpInjectResult {
        host_id: host.id,
        remote_path,
        arch: format!("{}-{}", info.os, info.arch),
        size_bytes,
        transport_mode: SftpTransportMode::InjectedHelper.as_wire_str().to_string(),
    })
}

/// Removes the injected `~/.portico/bin/portico-sftp-server` binary cleanly and resets transport state.
pub async fn sftp_remove_helper(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
) -> CoreResult<()> {
    let cmd = format!("rm -f -- \"$HOME/{REMOTE_HELPER_REL_PATH}\"");
    let _ = exec_on_resolved_host(host, pool, auth, &cmd, Duration::from_secs(15)).await?;
    pool.reset_sftp_transport(host.id).await;
    Ok(())
}
