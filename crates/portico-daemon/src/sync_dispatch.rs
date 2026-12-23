use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::Arc;
use std::time::{Duration, Instant};

use portico_core::CoreError;
use portico_core::ai::PolicyActionKind;
use portico_core::ai::remote_dev::resolve_workspace_and_path;
use portico_core::ai::remote_dev_win::{encode_powershell_user_command, normalize_win_path};
use portico_core::ssh::resolve_host_auth;
use portico_core::ssh::terminal::shell_quote;
use portico_protocol::{
    RemoteCpRequest, RemoteCpResponse, RemoteSyncRequest, RemoteSyncResponse, RiskLevel,
    TransferConflictPolicy, TransferStatus,
};
use serde_json::Value;
use uuid::Uuid;

use crate::ai_dispatch::{is_host_windows, resolve_host_fuzzy, run_raw_ssh};
use crate::state::policy_gate::{GateCallOptions, GateRequest, extract_gate_options};
use crate::state::DaemonState;

pub const DEFAULT_SYNC_EXCLUDES: &[&str] = &[
    ".git",
    "target",
    "node_modules",
    "bin",
    "obj",
    ".vs",
    ".build",
    ".next",
    "dist",
    "__pycache__",
    ".venv",
    "venv",
    ".DS_Store",
    "._*",
];

pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    let gate_opts = extract_gate_options(&params);
    match method {
        "remote.cp" => {
            let req: RemoteCpRequest = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid remote.cp params: {e}")))?;
            let resp = handle_cp(state, req, gate_opts).await?;
            Ok(serde_json::to_value(resp)?)
        }
        "remote.sync" => {
            let req: RemoteSyncRequest = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid remote.sync params: {e}")))?;
            let resp = handle_sync(state, req, gate_opts).await?;
            Ok(serde_json::to_value(resp)?)
        }
        _ => Err(CoreError::InvalidInput(format!("unknown sync method '{method}'"))),
    }
}

async fn handle_cp(
    state: &Arc<DaemonState>,
    req: RemoteCpRequest,
    gate_opts: GateCallOptions,
) -> Result<RemoteCpResponse, CoreError> {
    let started = Instant::now();
    let host = resolve_host_fuzzy(state, &req.host).await?;
    let ctx = resolve_workspace_and_path(
        &host,
        req.workspace.as_deref(),
        None,
        Some(&req.remote_path),
    )?;
    let remote_target = ctx.target_path;
    let direction = req.direction.trim().to_ascii_lowercase();

    match direction.as_str() {
        "upload" | "push" | "up" => {
            let target_paths = vec![remote_target.clone()];
            let cp_cmd = format!("remote.cp upload -> {remote_target}");
            state
                .policy_gate
                .enforce_or_err(
                    state,
                    GateRequest {
                        host: &host,
                        action: PolicyActionKind::SftpWrite,
                        command: &cp_cmd,
                        approval_key: None,
                        base_risk: RiskLevel::Controlled,
                        target_paths: &target_paths,
                        cwd: None,
                        reason_override: Some(format!(
                            "Upload local '{}' to remote '{remote_target}'",
                            req.local_path
                        )),
                        approval_id: gate_opts.approval_id,
                        source: gate_opts.source,
                        task: gate_opts.task,
                        wait_approval_secs: gate_opts.wait_approval_secs,
                    },
                )
                .await?;
            let local = PathBuf::from(&req.local_path);
            if !local.exists() {
                return Err(CoreError::NotFound(format!(
                    "local path '{}' does not exist",
                    req.local_path
                )));
            }
            let auth = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)?
            };
            let scp_semantics = local.is_file()
                && !req.remote_path.ends_with('/')
                && !req.remote_path.ends_with('\\');
            let job = state
                .transfers
                .start_upload_with_options(
                    host.clone(),
                    auth,
                    local,
                    remote_target.clone(),
                    TransferConflictPolicy::Overwrite,
                    Vec::new(),
                    scp_semantics,
                    Arc::clone(&state.ssh_pool),
                )
                .await?;
            let done = wait_for_transfer(state, job.id, Duration::from_secs(300)).await?;
            Ok(RemoteCpResponse {
                host: host.name,
                direction: "upload".into(),
                local_path: req.local_path,
                remote_path: done.target_path,
                bytes_transferred: done.completed_bytes.max(done.total_bytes),
                duration_ms: started.elapsed().as_millis() as u64,
                status: "ok".into(),
            })
        }
        "download" | "pull" | "down" => {
            let auth = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)?
            };
            let local = PathBuf::from(&req.local_path);
            let explicit_dir = req.local_path.ends_with('/') || req.local_path.ends_with('\\');
            let scp_semantics = !local.is_dir() && !explicit_dir;
            if explicit_dir {
                std::fs::create_dir_all(&local)?;
            } else if let Some(parent) = local.parent().filter(|p| !p.as_os_str().is_empty()) {
                std::fs::create_dir_all(parent)?;
            }
            let job = state
                .transfers
                .start_download_with_options(
                    host.clone(),
                    auth,
                    remote_target.clone(),
                    local,
                    TransferConflictPolicy::Overwrite,
                    scp_semantics,
                    Arc::clone(&state.ssh_pool),
                )
                .await?;
            let done = wait_for_transfer(state, job.id, Duration::from_secs(300)).await?;
            Ok(RemoteCpResponse {
                host: host.name,
                direction: "download".into(),
                local_path: done.target_path,
                remote_path: remote_target,
                bytes_transferred: done.completed_bytes.max(done.total_bytes),
                duration_ms: started.elapsed().as_millis() as u64,
                status: "ok".into(),
            })
        }
        other => Err(CoreError::InvalidInput(format!(
            "unsupported cp direction '{other}' (expected 'upload' or 'download')"
        ))),
    }
}

async fn handle_sync(
    state: &Arc<DaemonState>,
    req: RemoteSyncRequest,
    gate_opts: GateCallOptions,
) -> Result<RemoteSyncResponse, CoreError> {
    let started = Instant::now();
    let host = resolve_host_fuzzy(state, &req.host).await?;
    let ctx = resolve_workspace_and_path(
        &host,
        req.workspace.as_deref(),
        req.remote_dir.as_deref(),
        None,
    )?;
    let remote_dir = ctx.cwd.ok_or_else(|| {
        CoreError::InvalidInput(
            "specify `workspace` or `remote_dir` (or configure host default work_dir) for remote.sync".into(),
        )
    })?;

    if !req.dry_run {
        let mut target_paths = vec![remote_dir.clone()];
        let base_trimmed = remote_dir.trim_end_matches(['/', '\\']);
        for sub in &req.paths {
            let cleaned = sub.trim();
            if !cleaned.is_empty() {
                target_paths.push(format!("{base_trimmed}/{cleaned}"));
            }
        }
        let sync_cmd = format!("remote.sync -> {remote_dir}");
        state
            .policy_gate
            .enforce_or_err(
                state,
                GateRequest {
                    host: &host,
                    action: PolicyActionKind::Sync,
                    command: &sync_cmd,
                    approval_key: None,
                    base_risk: RiskLevel::Controlled,
                    target_paths: &target_paths,
                    cwd: None,
                    reason_override: Some(format!(
                        "Sync local '{}' into remote '{remote_dir}'",
                        req.local_dir
                    )),
                    approval_id: gate_opts.approval_id,
                    source: gate_opts.source,
                    task: gate_opts.task,
                    wait_approval_secs: gate_opts.wait_approval_secs,
                },
            )
            .await?;
    }

    let local_dir = PathBuf::from(&req.local_dir);
    if !local_dir.is_dir() {
        return Err(CoreError::NotFound(format!(
            "local_dir '{}' is not an existing directory",
            req.local_dir
        )));
    }

    let mut excludes: Vec<String> = DEFAULT_SYNC_EXCLUDES.iter().map(|s| s.to_string()).collect();
    for pat in &req.exclude {
        let trimmed = pat.trim();
        if !trimmed.is_empty() && !excludes.iter().any(|e| e == trimmed) {
            excludes.push(trimmed.to_string());
        }
    }

    let git_files = if req.only_git_changed {
        Some(collect_git_changed_files(&local_dir, &req.paths, &excludes)?)
    } else {
        None
    };

    if let Some(ref files) = git_files {
        if files.is_empty() {
            return Ok(RemoteSyncResponse {
                host: host.name,
                local_dir: req.local_dir,
                remote_dir,
                files_synced: 0,
                archive_bytes: 0,
                duration_ms: started.elapsed().as_millis() as u64,
                dry_run: req.dry_run,
                sample_files: Vec::new(),
            });
        }
        if req.dry_run {
            return Ok(RemoteSyncResponse {
                host: host.name,
                local_dir: req.local_dir,
                remote_dir,
                files_synced: files.len(),
                archive_bytes: 0,
                duration_ms: started.elapsed().as_millis() as u64,
                dry_run: true,
                sample_files: files.iter().take(20).cloned().collect(),
            });
        }
    }

    let archive_name = format!(".portico-sync-{}.tar.gz", &Uuid::new_v4().simple().to_string()[..10]);
    let tmp_archive = std::env::temp_dir().join(&archive_name);
    let tmp_filelist = std::env::temp_dir().join(format!("{archive_name}.list"));

    let pack_res = tokio::task::spawn_blocking({
        let local_dir = local_dir.clone();
        let tmp_archive = tmp_archive.clone();
        let tmp_filelist = tmp_filelist.clone();
        let paths = req.paths.clone();
        let excludes = excludes.clone();
        let git_files = git_files.clone();
        move || build_sync_archive(&local_dir, &tmp_archive, &tmp_filelist, &paths, &excludes, git_files.as_deref())
    })
    .await
    .map_err(|e| CoreError::Io(std::io::Error::other(format!("sync tar task failed: {e}"))))?;

    let _ = std::fs::remove_file(&tmp_filelist);
    let (files_synced, sample_files, archive_bytes) = match pack_res {
        Ok(v) => v,
        Err(e) => {
            let _ = std::fs::remove_file(&tmp_archive);
            return Err(e);
        }
    };

    if req.dry_run {
        let _ = std::fs::remove_file(&tmp_archive);
        return Ok(RemoteSyncResponse {
            host: host.name,
            local_dir: req.local_dir,
            remote_dir,
            files_synced,
            archive_bytes,
            duration_ms: started.elapsed().as_millis() as u64,
            dry_run: true,
            sample_files,
        });
    }

    let is_windows = is_host_windows(state, &host).await;
    let auth = {
        let vault = state.vault.read().await;
        resolve_host_auth(&host, &vault)?
    };

    // Ensure remote directory exists before uploading the sync bundle.
    let mkdir_cmd = if is_windows {
        let norm = normalize_win_path(&remote_dir).replace('\'', "''");
        encode_powershell_user_command(&format!(
            "New-Item -ItemType Directory -Force -Path '{norm}' | Out-Null"
        ))
    } else {
        format!("mkdir -p {}", shell_quote(&remote_dir))
    };
    let _ = run_raw_ssh(state, &host, &mkdir_cmd, Duration::from_secs(15)).await;

    let remote_archive = format!("{}/{archive_name}", remote_dir.trim_end_matches(['/', '\\']));
    let upload_res = state
        .transfers
        .start_upload_with_options(
            host.clone(),
            auth,
            tmp_archive.clone(),
            remote_archive.clone(),
            TransferConflictPolicy::Overwrite,
            Vec::new(),
            true,
            Arc::clone(&state.ssh_pool),
        )
        .await;

    let transfer_job = match upload_res {
        Ok(job) => job,
        Err(e) => {
            let _ = std::fs::remove_file(&tmp_archive);
            return Err(e);
        }
    };

    let wait_res = wait_for_transfer(state, transfer_job.id, Duration::from_secs(300)).await;
    let _ = std::fs::remove_file(&tmp_archive);
    wait_res?;

    // Extract on the remote host and immediately delete the temporary archive.
    let extract_cmd = if is_windows {
        let norm_dir = normalize_win_path(&remote_dir).replace('\'', "''");
        let norm_arc = archive_name.replace('\'', "''");
        encode_powershell_user_command(&format!(
            "Set-Location -LiteralPath '{norm_dir}'; tar -xzf '{norm_arc}'; $rc = $LASTEXITCODE; Remove-Item -Force '{norm_arc}' -ErrorAction SilentlyContinue; if ($rc -ne 0) {{ exit $rc }}"
        ))
    } else {
        format!(
            "cd {} && tar -xzf {} ; rc=$?; rm -f {}; exit $rc",
            shell_quote(&remote_dir),
            shell_quote(&archive_name),
            shell_quote(&archive_name),
        )
    };
    let (out, err, code) = run_raw_ssh(state, &host, &extract_cmd, Duration::from_secs(120)).await?;
    if code.unwrap_or(0) != 0 {
        return Err(CoreError::Ssh(format!(
            "remote tar extract failed (exit {:?}): {} {}",
            code,
            out.trim(),
            err.trim()
        )));
    }

    Ok(RemoteSyncResponse {
        host: host.name,
        local_dir: req.local_dir,
        remote_dir,
        files_synced,
        archive_bytes,
        duration_ms: started.elapsed().as_millis() as u64,
        dry_run: false,
        sample_files,
    })
}

async fn wait_for_transfer(
    state: &Arc<DaemonState>,
    job_id: Uuid,
    timeout: Duration,
) -> Result<portico_protocol::TransferJob, CoreError> {
    let deadline = tokio::time::Instant::now() + timeout;
    loop {
        let job = state
            .transfers
            .get(job_id)
            .await
            .ok_or_else(|| CoreError::NotFound(format!("transfer job '{job_id}' disappeared")))?;
        match &job.status {
            TransferStatus::Completed => return Ok(job),
            TransferStatus::Failed { message } => {
                return Err(CoreError::Ssh(format!("transfer failed: {message}")));
            }
            TransferStatus::Cancelled => {
                return Err(CoreError::Ssh("transfer was cancelled".into()));
            }
            _ => {}
        }
        if tokio::time::Instant::now() >= deadline {
            return Err(CoreError::Ssh(format!(
                "transfer timed out after {}s",
                timeout.as_secs()
            )));
        }
        tokio::time::sleep(Duration::from_millis(80)).await;
    }
}

pub(crate) fn path_matches_exclude(rel: &str, excludes: &[String]) -> bool {
    let norm = rel.replace('\\', "/");
    for seg in norm.split('/') {
        for pat in excludes {
            if let Some(prefix) = pat.strip_suffix('*') {
                if seg.starts_with(prefix) {
                    return true;
                }
            } else if let Some(suffix) = pat.strip_prefix('*') {
                if seg.ends_with(suffix) {
                    return true;
                }
            } else if seg == pat || norm == *pat {
                return true;
            }
        }
    }
    false
}

pub(crate) fn parse_git_porcelain_paths(output: &str) -> Vec<String> {
    let mut files = Vec::new();
    for line in output.lines() {
        if line.len() < 4 {
            continue;
        }
        let status = &line[..2];
        // Skip deleted files (cannot be archived into tar).
        if status.contains('D') {
            continue;
        }
        let raw_path = line[3..].trim();
        // Handle renames (`old -> new`) by taking the destination path.
        let path = raw_path
            .rsplit_once(" -> ")
            .map(|(_, dst)| dst)
            .unwrap_or(raw_path)
            .trim_matches('"');
        if !path.is_empty() {
            files.push(path.to_string());
        }
    }
    files
}

fn collect_git_changed_files(
    local_dir: &Path,
    paths: &[String],
    excludes: &[String],
) -> Result<Vec<String>, CoreError> {
    let out = Command::new("git")
        .current_dir(local_dir)
        .args(["status", "--porcelain", "-uall"])
        .output()?;
    if !out.status.success() {
        return Err(CoreError::InvalidInput(format!(
            "only_git_changed requires a git repository at '{}': {}",
            local_dir.display(),
            String::from_utf8_lossy(&out.stderr).trim()
        )));
    }
    let parsed = parse_git_porcelain_paths(&String::from_utf8_lossy(&out.stdout));
    let mut filtered = Vec::new();
    for rel in parsed {
        if path_matches_exclude(&rel, excludes) {
            continue;
        }
        if !paths.is_empty() {
            let norm = rel.replace('\\', "/");
            let matches_sub = paths.iter().any(|p| {
                let p_norm = p.trim_matches(['/', '\\']).replace('\\', "/");
                norm == p_norm || norm.starts_with(&format!("{p_norm}/"))
            });
            if !matches_sub {
                continue;
            }
        }
        if local_dir.join(&rel).is_file() {
            filtered.push(rel);
        }
    }
    Ok(filtered)
}

fn build_sync_archive(
    local_dir: &Path,
    tmp_archive: &Path,
    tmp_filelist: &Path,
    paths: &[String],
    excludes: &[String],
    git_files: Option<&[String]>,
) -> Result<(usize, Vec<String>, u64), CoreError> {
    let mut cmd = Command::new("tar");
    cmd.env("COPYFILE_DISABLE", "1").current_dir(local_dir);

    for pat in excludes {
        cmd.arg(format!("--exclude={pat}"));
    }

    if let Some(files) = git_files {
        std::fs::write(tmp_filelist, files.join("\n") + "\n")?;
        cmd.arg("-czf")
            .arg(tmp_archive)
            .arg("-T")
            .arg(tmp_filelist);
    } else {
        cmd.arg("-czf").arg(tmp_archive);
        if paths.is_empty() {
            cmd.arg(".");
        } else {
            for p in paths {
                let trimmed = p.trim();
                if !trimmed.is_empty() {
                    cmd.arg(trimmed);
                }
            }
        }
    }

    let output = cmd.output()?;
    if !output.status.success() {
        return Err(CoreError::Io(std::io::Error::other(format!(
            "local tar pack failed: {}",
            String::from_utf8_lossy(&output.stderr).trim()
        ))));
    }

    let archive_bytes = std::fs::metadata(tmp_archive)?.len();
    let list_out = Command::new("tar").arg("-tzf").arg(tmp_archive).output()?;
    let entries: Vec<String> = String::from_utf8_lossy(&list_out.stdout)
        .lines()
        .map(str::trim)
        .filter(|l| !l.is_empty() && !l.ends_with('/'))
        .map(str::to_string)
        .collect();
    let sample_files = entries.iter().take(20).cloned().collect();
    Ok((entries.len(), sample_files, archive_bytes))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn default_excludes_filter_build_dirs_and_macos_appledouble() {
        let ex: Vec<String> = DEFAULT_SYNC_EXCLUDES.iter().map(|s| s.to_string()).collect();
        assert!(path_matches_exclude("target/release/porticod", &ex));
        assert!(path_matches_exclude("apps/windows/obj/Debug/app.dll", &ex));
        assert!(path_matches_exclude("apps/macos/._Info.plist", &ex));
        assert!(path_matches_exclude(".git/HEAD", &ex));
        assert!(!path_matches_exclude("crates/portico-core/src/lib.rs", &ex));
    }

    #[test]
    fn parses_git_porcelain_including_renames_and_skips_deletions() {
        let sample = " M crates/portico-core/src/lib.rs\n?? apps/windows/NewFile.cs\n D old/deleted.rs\nR  old/a.rs -> new/b.rs\n";
        let files = parse_git_porcelain_paths(sample);
        assert_eq!(
            files,
            vec![
                "crates/portico-core/src/lib.rs",
                "apps/windows/NewFile.cs",
                "new/b.rs"
            ]
        );
    }
}
