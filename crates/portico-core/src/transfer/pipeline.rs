use std::collections::{BTreeMap, HashMap};
use std::path::Path;
use std::time::Instant;

use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::sync::watch;

use crate::sftp::SftpClient;
use crate::transfer::cross_host::{CHUNK_SIZE, ControlSignal};
use crate::{CoreError, CoreResult};

/// Number of concurrent 64 KiB SFTP packets kept in flight during upload/download.
/// Keeps OpenSSH `sftp-server` saturated across 20–100ms links (up to 768 KiB in flight)
/// without exhausting remote channel windows.
pub const PIPELINE_WINDOW: usize = 12;

/// Matches a filename/directory component against simple glob patterns (`*` wildcard or exact).
pub fn is_excluded_name(name: &str, patterns: &[String]) -> bool {
    patterns.iter().any(|pat| {
        let p = pat.trim();
        if p.is_empty() {
            return false;
        }
        wildcard_match(p, name)
    })
}

fn wildcard_match(pattern: &str, text: &str) -> bool {
    let p: Vec<char> = pattern.chars().collect();
    let t: Vec<char> = text.chars().collect();
    let (mut pi, mut ti) = (0usize, 0usize);
    let (mut star_idx, mut match_idx) = (None, 0usize);

    while ti < t.len() {
        if pi < p.len() && (p[pi] == '?' || p[pi] == t[ti]) {
            pi += 1;
            ti += 1;
        } else if pi < p.len() && p[pi] == '*' {
            star_idx = Some(pi);
            match_idx = ti;
            pi += 1;
        } else if let Some(si) = star_idx {
            pi = si + 1;
            match_idx += 1;
            ti = match_idx;
        } else {
            return false;
        }
    }
    while pi < p.len() && p[pi] == '*' {
        pi += 1;
    }
    pi == p.len()
}

/// Pipelined SFTP file upload keeping up to `PIPELINE_WINDOW` 64 KiB writes in flight.
pub async fn pipelined_upload_chunks<F, Fut>(
    sftp: &mut SftpClient,
    handle: &[u8],
    file: &mut tokio::fs::File,
    resume_offset: u64,
    control_rx: &watch::Receiver<ControlSignal>,
    mut on_progress: F,
) -> CoreResult<u64>
where
    F: FnMut(u64, f64) -> Fut,
    Fut: std::future::Future<Output = ()>,
{
    let mut next_offset = resume_offset;
    let mut acked_bytes = resume_offset;
    let mut sent_this_run = 0u64;
    let mut eof = false;
    let mut in_flight: HashMap<u32, u64> = HashMap::with_capacity(PIPELINE_WINDOW);
    let mut buf = vec![0u8; CHUNK_SIZE];
    let started = Instant::now();
    let mut last_progress_tick = Instant::now();

    loop {
        match *control_rx.borrow() {
            ControlSignal::Pause => return Err(CoreError::Ssh("__PAUSED__".into())),
            ControlSignal::Cancel => return Err(CoreError::Ssh("__CANCELLED__".into())),
            ControlSignal::Run => {}
        }

        while !eof && in_flight.len() < PIPELINE_WINDOW {
            let n = file.read(&mut buf).await?;
            if n == 0 {
                eof = true;
                break;
            }
            let id = sftp.send_write_packet(handle, next_offset, &buf[..n]).await?;
            next_offset += n as u64;
            in_flight.insert(id, n as u64);
        }

        if in_flight.is_empty() {
            break;
        }

        let ack_id = sftp.recv_status_any().await?;
        let chunk_len = in_flight.remove(&ack_id).ok_or_else(|| {
            CoreError::Ssh(format!("unexpected SFTP write ack id {ack_id}"))
        })?;
        acked_bytes += chunk_len;
        sent_this_run += chunk_len;

        if in_flight.is_empty() || last_progress_tick.elapsed().as_millis() >= 60 {
            let elapsed = started.elapsed().as_secs_f64().max(0.02);
            on_progress(acked_bytes, (sent_this_run as f64) / elapsed).await;
            last_progress_tick = Instant::now();
        }
    }

    Ok(acked_bytes)
}

/// Pipelined SFTP file download keeping up to `PIPELINE_WINDOW` 64 KiB reads in flight,
/// reassembling out-of-order responses cleanly before writing sequentially to `out`.
pub async fn pipelined_download_chunks<F, Fut>(
    sftp: &mut SftpClient,
    handle: &[u8],
    out: &mut tokio::fs::File,
    resume_offset: u64,
    file_size: u64,
    control_rx: &watch::Receiver<ControlSignal>,
    mut on_progress: F,
) -> CoreResult<u64>
where
    F: FnMut(u64, f64) -> Fut,
    Fut: std::future::Future<Output = ()>,
{
    let mut req_offset = resume_offset;
    let mut write_offset = resume_offset;
    let mut read_this_run = 0u64;
    let mut saw_eof = false;
    let mut in_flight: HashMap<u32, (u64, u32)> = HashMap::with_capacity(PIPELINE_WINDOW);
    let mut ready: BTreeMap<u64, Vec<u8>> = BTreeMap::new();
    let started = Instant::now();
    let mut last_progress_tick = Instant::now();

    loop {
        match *control_rx.borrow() {
            ControlSignal::Pause => return Err(CoreError::Ssh("__PAUSED__".into())),
            ControlSignal::Cancel => return Err(CoreError::Ssh("__CANCELLED__".into())),
            ControlSignal::Run => {}
        }

        while !saw_eof && in_flight.len() < PIPELINE_WINDOW {
            if file_size > 0 && req_offset >= file_size {
                break;
            }
            let want = if file_size > 0 {
                (file_size - req_offset).min(CHUNK_SIZE as u64) as u32
            } else {
                CHUNK_SIZE as u32
            };
            if want == 0 {
                break;
            }
            let id = sftp.send_read_packet(handle, req_offset, want).await?;
            in_flight.insert(id, (req_offset, want));
            req_offset += want as u64;
        }

        if in_flight.is_empty() {
            break;
        }

        let (rid, data_opt) = sftp.recv_read_any().await?;
        let (chunk_off, requested_len) = in_flight.remove(&rid).ok_or_else(|| {
            CoreError::Ssh(format!("unexpected SFTP read response id {rid}"))
        })?;

        match data_opt {
            Some(bytes) if !bytes.is_empty() => {
                let got_len = bytes.len() as u32;
                ready.insert(chunk_off, bytes);
                // If server returned a short chunk before file_size (e.g. OpenSSH 32 KiB cap),
                // rewind follow-up scheduling or stop queuing past EOF.
                if got_len < requested_len && file_size == 0 {
                    saw_eof = true;
                }
            }
            _ => {
                saw_eof = true;
            }
        }

        // Flush contiguous chunks in exact offset order; if a server returned a short read
        // (e.g. 32 KiB for a 64 KiB request) leaving a small gap before the next pipelined offset,
        // wait until in_flight drains or fetch any gap cleanly.
        while let Some(chunk) = ready.remove(&write_offset) {
            out.write_all(&chunk).await?;
            let n = chunk.len() as u64;
            write_offset += n;
            read_this_run += n;
        }

        // Handle short-read gaps if a server caps single-read responses below CHUNK_SIZE.
        if in_flight.is_empty() && !ready.is_empty() {
            let next_ready_off = *ready.keys().next().expect("non-empty");
            if write_offset < next_ready_off {
                let gap = (next_ready_off - write_offset).min(CHUNK_SIZE as u64) as u32;
                let id = sftp.send_read_packet(handle, write_offset, gap).await?;
                in_flight.insert(id, (write_offset, gap));
                saw_eof = false;
            }
        }

        if in_flight.is_empty() || last_progress_tick.elapsed().as_millis() >= 60 {
            let elapsed = started.elapsed().as_secs_f64().max(0.02);
            on_progress(write_offset, (read_this_run as f64) / elapsed).await;
            last_progress_tick = Instant::now();
        }
    }

    Ok(write_offset)
}

/// Returns local Unix permission bits (`0o777`) when running on Unix, preserving `+x` bits.
pub fn local_unix_mode(path: &Path) -> Option<u32> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::metadata(path)
            .ok()
            .map(|m| m.permissions().mode() & 0o777)
    }
    #[cfg(not(unix))]
    {
        let _ = path;
        None
    }
}

/// Applies remote POSIX mode bits (`0o777`) to a downloaded local file on Unix.
pub fn apply_unix_mode(path: &Path, remote_mode: Option<u32>) {
    #[cfg(unix)]
    if let Some(mode) = remote_mode {
        use std::os::unix::fs::PermissionsExt;
        let bits = mode & 0o777;
        if bits != 0 {
            let _ = std::fs::set_permissions(path, std::fs::Permissions::from_mode(bits));
        }
    }
    #[cfg(not(unix))]
    let _ = (path, remote_mode);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exclude_matcher_handles_exact_and_wildcards() {
        let pats = vec![
            "__pycache__".to_string(),
            "*.pyc".to_string(),
            ".git".to_string(),
            "target".to_string(),
        ];
        assert!(is_excluded_name("__pycache__", &pats));
        assert!(is_excluded_name("window.cpython-312.pyc", &pats));
        assert!(is_excluded_name(".git", &pats));
        assert!(is_excluded_name("target", &pats));
        assert!(!is_excluded_name("window.py", &pats));
        assert!(!is_excluded_name("Cargo.toml", &pats));
    }
}
