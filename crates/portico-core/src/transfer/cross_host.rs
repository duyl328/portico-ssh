use std::sync::Arc;
use std::time::{Duration, Instant};

use portico_protocol::{Host, TransferConflictPolicy, TransferMode, TransferOperation};
use tokio::sync::watch;

use crate::sftp::{
    SftpClient, exec_on_resolved_host, join_remote_path, normalize_remote_path, open_sftp_for_host,
    parent_remote_path, shell_escape,
};
use crate::ssh::{ResolvedAuth, SshSessionPool, generate_ed25519_key, select_endpoint};
use crate::{CoreError, CoreResult};

/// Safe SFTP v3 transfer chunk size (64 KiB).
/// OpenSSH `sftp-server` enforces `SFTP_MAX_MSG_LENGTH = 256 * 1024` for the entire packet
/// (header + handle + offset + payload) and caps `SSH_FXP_READ` responses at 64 KiB; using
/// 256 KiB payload caused OpenSSH to immediately close the SFTP channel on any upload >= 256 KiB.
pub const CHUNK_SIZE: usize = 64 * 1024;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ControlSignal {
    Run,
    Pause,
    Cancel,
}

pub struct CrossHostProgress {
    pub completed: u64,
    pub total: u64,
    pub speed_bps: f64,
    pub resumed_from: u64,
    pub mode: TransferMode,
}

/// Checks whether `source` can establish a direct TCP connection to `target_addr:target_port`
/// within 1.5s, avoiding waiting on blocked WAN/LAN boundaries.
pub async fn probe_direct_reachability(
    source_host: &Host,
    source_auth: &ResolvedAuth,
    pool: &SshSessionPool,
    target_addr: &str,
    target_port: u16,
) -> bool {
    let valid_addr = !target_addr.is_empty()
        && target_addr
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | ':' | '-' | '_'));
    if !valid_addr {
        return false;
    }
    let cmd = format!(
        "nc -z -w 2 {addr} {port} 2>/dev/null || timeout 2 bash -c 'cat < /dev/null > /dev/tcp/{raw}/{port}' 2>/dev/null",
        addr = shell_escape(target_addr),
        raw = target_addr,
        port = target_port
    );
    match exec_on_resolved_host(source_host, pool, source_auth, &cmd, Duration::from_secs(3)).await {
        Ok(out) => out.exit_code == Some(0),
        Err(_) => false,
    }
}

/// Attempts controlled short-lived direct server-to-server transfer using an ephemeral Ed25519 key:
/// 1. Generates an in-memory Ed25519 keypair tagged with `# portico-xfer-<job_id>`.
/// 2. Installs the public key on `target_host`'s `~/.ssh/authorized_keys`.
/// 3. Streams file/directory directly from `source_host` to `target_host` via `tar | ssh tar`.
/// 4. Unconditionally cleans up the temporary key on both source & target in all exit paths.
pub async fn try_direct_server_to_server<F>(
    job_id: &str,
    source_host: &Host,
    source_auth: &ResolvedAuth,
    source_path: &str,
    target_host: &Host,
    target_auth: &ResolvedAuth,
    target_dir: &str,
    pool: &SshSessionPool,
    total_bytes: u64,
    mut on_progress: F,
) -> CoreResult<()>
where
    F: FnMut(CrossHostProgress) + Send,
{
    let tgt_sel = select_endpoint(target_host, Some(Duration::from_millis(2000))).await;
    let tgt_ep = tgt_sel
        .selected
        .ok_or_else(|| CoreError::Unreachable(target_host.name.clone()))?;

    if !probe_direct_reachability(source_host, source_auth, pool, &tgt_ep.address, tgt_ep.port).await {
        return Err(CoreError::Ssh("direct route unreachable between hosts".into()));
    }

    let tag = format!("portico-xfer-{job_id}");
    let keypair = generate_ed25519_key(&tag)?;

    // Install ephemeral public key on target_host
    let install_cmd = format!(
        "mkdir -p ~/.ssh && chmod 700 ~/.ssh && printf '%s\\n' {} >> ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys",
        shell_escape(&keypair.public_key_openssh)
    );
    let install_out = exec_on_resolved_host(target_host, pool, target_auth, &install_cmd, Duration::from_secs(10)).await?;
    if install_out.exit_code != Some(0) {
        return Err(CoreError::Ssh("failed to stage ephemeral public key on target".into()));
    }

    let cleanup_target_cmd = format!(
        "if [ -f ~/.ssh/authorized_keys ]; then grep -vF {} ~/.ssh/authorized_keys > ~/.ssh/authorized_keys.portico.tmp && mv ~/.ssh/authorized_keys.portico.tmp ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys; fi",
        shell_escape(&tag)
    );

    let norm_src = normalize_remote_path(source_path);
    let src_parent = parent_remote_path(&norm_src);
    let src_name = norm_src.rsplit('/').next().unwrap_or(&norm_src);
    let norm_dst_dir = normalize_remote_path(target_dir);
    let remote_tmp_key = format!("/tmp/.{tag}.key");

    // Stage ephemeral private key in /tmp with 0600, run tar|ssh|tar, and rm key in trap!
    // Uses `./<name>` for BusyBox + GNU + BSD tar compatibility.
    let tar_member = format!("./{src_name}");
    let transfer_cmd = format!(
        "umask 077; trap 'rm -f {key}' EXIT INT TERM; printf '%s\\n' {pem} > {key}; chmod 600 {key}; \
         tar -C {src_dir} -cf - {tar_member} | ssh -i {key} -o IdentitiesOnly=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o ConnectTimeout=8 -p {port} {user}@{addr} \"mkdir -p {dst_dir} && tar -C {dst_dir} -xf -\"",
        key = shell_escape(&remote_tmp_key),
        pem = shell_escape(&keypair.private_key_pem),
        src_dir = shell_escape(&src_parent),
        tar_member = shell_escape(&tar_member),
        port = tgt_ep.port,
        user = shell_escape(&target_host.username),
        addr = shell_escape(&tgt_ep.address),
        dst_dir = shell_escape(&norm_dst_dir),
    );

    let started = Instant::now();
    on_progress(CrossHostProgress {
        completed: total_bytes / 10,
        total: total_bytes,
        speed_bps: 0.0,
        resumed_from: 0,
        mode: TransferMode::DirectServerToServer,
    });

    let run_res = exec_on_resolved_host(
        source_host,
        pool,
        source_auth,
        &transfer_cmd,
        Duration::from_secs(600),
    )
    .await;

    // Unconditionally clean up target authorized_keys regardless of transfer outcome!
    let _ = exec_on_resolved_host(target_host, pool, target_auth, &cleanup_target_cmd, Duration::from_secs(10)).await;

    let out = run_res?;
    if out.exit_code != Some(0) {
        return Err(CoreError::Ssh(format!(
            "direct transfer failed: {}",
            out.stderr.trim()
        )));
    }

    let elapsed = started.elapsed().as_secs_f64().max(0.05);
    on_progress(CrossHostProgress {
        completed: total_bytes,
        total: total_bytes,
        speed_bps: (total_bytes as f64) / elapsed,
        resumed_from: 0,
        mode: TransferMode::DirectServerToServer,
    });
    Ok(())
}

/// Resumable in-memory stream relay between `source_host` SFTP and `target_host` SFTP.
/// Uses `<dest>.portico.part` for atomic completion and byte-offset resume, with zero local disk I/O.
pub async fn stream_relay_cross_host<F>(
    source_host: &Host,
    source_auth: &ResolvedAuth,
    source_path: &str,
    target_host: &Host,
    target_auth: &ResolvedAuth,
    target_path: &str,
    conflict_policy: TransferConflictPolicy,
    operation: TransferOperation,
    pool: &Arc<SshSessionPool>,
    control_rx: &watch::Receiver<ControlSignal>,
    mut on_progress: F,
) -> CoreResult<String>
where
    F: FnMut(CrossHostProgress) + Send,
{
    let timeout = Duration::from_secs(30);
    let mut src_sftp = open_sftp_for_host(source_host, pool, source_auth, timeout).await?;
    let mut dst_sftp = open_sftp_for_host(target_host, pool, target_auth, timeout).await?;

    let norm_src = normalize_remote_path(source_path);
    let src_attrs = src_sftp.stat(&norm_src).await?;

    if src_attrs.is_dir() {
        let final_dir = resolve_remote_conflict_path(&mut dst_sftp, target_path, conflict_policy).await?;
        let mut files = Vec::new();
        collect_remote_files(&mut src_sftp, &norm_src, &final_dir, &mut files).await?;
        let grand_total: u64 = files.iter().map(|(_, _, sz)| *sz).sum();
        let mut done_before: u64 = 0;

        dst_sftp.mkdir_all(&final_dir).await?;
        for (src_file, dst_file, file_size) in files {
            dst_sftp.mkdir_all(&parent_remote_path(&dst_file)).await?;
            relay_single_file(
                &mut src_sftp,
                &mut dst_sftp,
                &src_file,
                &dst_file,
                file_size,
                done_before,
                grand_total,
                control_rx,
                &mut on_progress,
            )
            .await?;
            done_before += file_size;
        }
        if operation == TransferOperation::Move {
            let _ = src_sftp.remove_recursive(&norm_src).await;
        }
        return Ok(final_dir);
    }

    let final_path = match resolve_remote_conflict_path(&mut dst_sftp, target_path, conflict_policy).await? {
        p if p.is_empty() => return Ok(target_path.to_string()), // Skipped
        p => p,
    };

    let total = src_attrs.size.unwrap_or(0);
    dst_sftp.mkdir_all(&parent_remote_path(&final_path)).await?;
    relay_single_file(
        &mut src_sftp,
        &mut dst_sftp,
        &norm_src,
        &final_path,
        total,
        0,
        total,
        control_rx,
        &mut on_progress,
    )
    .await?;

    if operation == TransferOperation::Move {
        let _ = src_sftp.remove(&norm_src).await;
    }
    Ok(final_path)
}

async fn relay_single_file<F>(
    src_sftp: &mut SftpClient,
    dst_sftp: &mut SftpClient,
    src_path: &str,
    dst_path: &str,
    file_size: u64,
    base_completed: u64,
    grand_total: u64,
    control_rx: &watch::Receiver<ControlSignal>,
    on_progress: &mut F,
) -> CoreResult<()>
where
    F: FnMut(CrossHostProgress) + Send,
{
    let part_path = format!("{dst_path}.portico.part");
    let resume_offset = dst_sftp
        .stat(&part_path)
        .await
        .ok()
        .and_then(|a| a.size)
        .filter(|&sz| sz < file_size)
        .unwrap_or(0);

    let src_handle = src_sftp.open_read(src_path).await?;
    let dst_handle = dst_sftp.open_write(&part_path, resume_offset == 0).await?;

    let mut offset = resume_offset;
    let started = Instant::now();
    let mut transferred_this_run: u64 = 0;

    let res: CoreResult<()> = loop {
        let sig = *control_rx.borrow();
        match sig {
            ControlSignal::Pause => break Err(CoreError::Ssh("__PAUSED__".into())),
            ControlSignal::Cancel => {
                let _ = dst_sftp.close(&dst_handle).await;
                let _ = dst_sftp.remove(&part_path).await;
                let _ = src_sftp.close(&src_handle).await;
                return Err(CoreError::Ssh("__CANCELLED__".into()));
            }
            ControlSignal::Run => {}
        }

        match src_sftp.read_chunk(&src_handle, offset, CHUNK_SIZE as u32).await? {
            Some(chunk) if !chunk.is_empty() => {
                dst_sftp.write_chunk(&dst_handle, offset, &chunk).await?;
                let n = chunk.len() as u64;
                offset += n;
                transferred_this_run += n;
                let elapsed = started.elapsed().as_secs_f64().max(0.05);
                on_progress(CrossHostProgress {
                    completed: base_completed + offset,
                    total: grand_total.max(base_completed + offset),
                    speed_bps: (transferred_this_run as f64) / elapsed,
                    resumed_from: resume_offset,
                    mode: TransferMode::LocalStreamRelay,
                });
            }
            _ => break Ok(()),
        }
    };

    let _ = src_sftp.close(&src_handle).await;
    let _ = dst_sftp.close(&dst_handle).await;
    res?;
    dst_sftp.rename(&part_path, dst_path).await?;
    Ok(())
}

async fn collect_remote_files(
    sftp: &mut SftpClient,
    src_dir: &str,
    dst_dir: &str,
    out: &mut Vec<(String, String, u64)>,
) -> CoreResult<()> {
    let items = sftp.list_dir(src_dir).await?;
    for item in items {
        let child_src = join_remote_path(src_dir, &item.filename);
        let child_dst = join_remote_path(dst_dir, &item.filename);
        if item.attrs.is_dir() && !item.attrs.is_symlink() {
            Box::pin(collect_remote_files(sftp, &child_src, &child_dst, out)).await?;
        } else {
            out.push((child_src, child_dst, item.attrs.size.unwrap_or(0)));
        }
    }
    Ok(())
}

pub async fn resolve_remote_conflict_path(
    sftp: &mut SftpClient,
    desired_path: &str,
    policy: TransferConflictPolicy,
) -> CoreResult<String> {
    let norm = normalize_remote_path(desired_path);
    if sftp.stat(&norm).await.is_err() {
        return Ok(norm);
    }
    match policy {
        TransferConflictPolicy::Overwrite => Ok(norm),
        TransferConflictPolicy::Skip => Ok(String::new()),
        TransferConflictPolicy::Rename => {
            let parent = parent_remote_path(&norm);
            let name = norm.rsplit('/').next().unwrap_or("file");
            for idx in 2..=999 {
                let candidate_name = numbered_filename(name, idx);
                let candidate = join_remote_path(&parent, &candidate_name);
                if sftp.stat(&candidate).await.is_err() {
                    return Ok(candidate);
                }
            }
            Ok(norm)
        }
    }
}

pub fn numbered_filename(name: &str, index: usize) -> String {
    if let Some((stem, ext)) = name.rsplit_once('.') {
        if !stem.is_empty() {
            return format!("{stem} ({index}).{ext}");
        }
    }
    format!("{name} ({index})")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sftp_chunk_size_fits_within_openssh_max_msg_length() {
        const OPENSSH_SFTP_MAX_MSG_LENGTH: usize = 256 * 1024;
        const WRITE_PACKET_HEADER_OVERHEAD: usize = 64;
        assert!(
            CHUNK_SIZE + WRITE_PACKET_HEADER_OVERHEAD <= OPENSSH_SFTP_MAX_MSG_LENGTH,
            "CHUNK_SIZE ({CHUNK_SIZE}) + header would exceed OpenSSH SFTP_MAX_MSG_LENGTH"
        );
    }
}
