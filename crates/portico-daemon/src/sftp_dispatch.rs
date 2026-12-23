use std::path::PathBuf;
use std::sync::Arc;

use portico_core::CoreError;
use portico_core::ai::PolicyActionKind;
use portico_core::sftp::{
    list_bundled_helpers, parent_remote_path, sftp_chmod, sftp_compress, sftp_create_file,
    sftp_delete, sftp_dir_size, sftp_extract, sftp_helper_status, sftp_inject_helper,
    sftp_list_dir, sftp_mkdir, sftp_readlink, sftp_realpath, sftp_remove_helper, sftp_rename,
    sftp_same_host_op, sftp_search, sftp_stat, sftp_symlink,
};
use portico_core::ssh::{ResolvedAuth, resolve_host_auth};
use portico_protocol::{
    ArchiveFormat, Host, RiskLevel, TransferConflictPolicy, TransferOperation, TransportMode,
};
use serde::Deserialize;
use serde_json::{Value, json};
use uuid::Uuid;

use crate::state::policy_gate::{GateCallOptions, GateRequest, extract_gate_options};
use crate::state::DaemonState;

/// Handles all `sftp.*` and `transfer.*` IPC methods cleanly in an isolated module.
pub async fn dispatch_sftp_or_transfer(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Option<Result<Value, CoreError>> {
    if !method.starts_with("sftp.") && !method.starts_with("transfer.") {
        return None;
    }
    Some(dispatch_inner(state, method, params).await)
}

async fn dispatch_inner(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    let gate_opts = extract_gate_options(&params);
    match method {
        // --- SFTP File Operations ---
        "sftp.realpath" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                #[serde(default)]
                path: String,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            let resolved = sftp_realpath(&host, &state.ssh_pool, &auth, &p.path).await?;
            Ok(json!({ "path": resolved }))
        }
        "sftp.list" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                #[serde(default)]
                path: Option<String>,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            let res = sftp_list_dir(&host, &state.ssh_pool, &auth, p.path.as_deref()).await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.stat" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                path: String,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            let res = sftp_stat(&host, &state.ssh_pool, &auth, &p.path).await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.mkdir" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                path: String,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            let paths = [p.path.clone()];
            gate_sftp_op(
                state,
                &host,
                PolicyActionKind::SftpWrite,
                &format!("sftp.mkdir {}", p.path),
                &paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            sftp_mkdir(&host, &state.ssh_pool, &auth, &p.path).await?;
            Ok(json!({ "ok": true }))
        }
        "sftp.create_file" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                path: String,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            let paths = [p.path.clone()];
            gate_sftp_op(
                state,
                &host,
                PolicyActionKind::SftpWrite,
                &format!("sftp.create_file {}", p.path),
                &paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            sftp_create_file(&host, &state.ssh_pool, &auth, &p.path).await?;
            Ok(json!({ "ok": true }))
        }
        "sftp.rename" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                old_path: String,
                new_path: String,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            let paths = [p.old_path.clone(), p.new_path.clone()];
            gate_sftp_op(
                state,
                &host,
                PolicyActionKind::SftpWrite,
                &format!("sftp.rename {} -> {}", p.old_path, p.new_path),
                &paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            sftp_rename(&host, &state.ssh_pool, &auth, &p.old_path, &p.new_path).await?;
            Ok(json!({ "ok": true }))
        }
        "sftp.delete" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                paths: Vec<String>,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            gate_sftp_op(
                state,
                &host,
                PolicyActionKind::SftpDelete,
                &format!("sftp.delete {}", p.paths.join(" ")),
                &p.paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            let deleted = sftp_delete(&host, &state.ssh_pool, &auth, &p.paths).await?;
            Ok(json!({ "ok": true, "deleted": deleted }))
        }
        "sftp.chmod" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                path: String,
                mode: String,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            let paths = [p.path.clone()];
            gate_sftp_op(
                state,
                &host,
                PolicyActionKind::SftpWrite,
                &format!("sftp.chmod {} {}", p.mode, p.path),
                &paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            let permissions = sftp_chmod(&host, &state.ssh_pool, &auth, &p.path, &p.mode).await?;
            Ok(json!({ "ok": true, "permissions": permissions }))
        }
        "sftp.symlink" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                target_path: String,
                link_path: String,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            let paths = [p.link_path.clone()];
            gate_sftp_op(
                state,
                &host,
                PolicyActionKind::SftpWrite,
                &format!("sftp.symlink {} -> {}", p.link_path, p.target_path),
                &paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            sftp_symlink(&host, &state.ssh_pool, &auth, &p.target_path, &p.link_path).await?;
            Ok(json!({ "ok": true }))
        }
        "sftp.readlink" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                path: String,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            let (target, resolved) = sftp_readlink(&host, &state.ssh_pool, &auth, &p.path).await?;
            Ok(json!({ "target": target, "resolved": resolved }))
        }
        "sftp.compress" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                paths: Vec<String>,
                #[serde(default = "default_tar_gz")]
                format: ArchiveFormat,
                #[serde(default)]
                archive_name: Option<String>,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            let mut dest_paths = Vec::new();
            if let Some(ref name) = p.archive_name {
                if name.starts_with('/') || name.starts_with("~/") {
                    dest_paths.push(name.clone());
                } else if let Some(first) = p.paths.first() {
                    let parent = parent_remote_path(first);
                    dest_paths.push(format!("{}/{}", parent.trim_end_matches('/'), name));
                }
            } else if let Some(first) = p.paths.first() {
                dest_paths.push(parent_remote_path(first));
            }
            gate_sftp_op(
                state,
                &host,
                PolicyActionKind::SftpWrite,
                &format!("sftp.compress {}", dest_paths.join(" ")),
                &dest_paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            let res = sftp_compress(
                &host,
                &state.ssh_pool,
                &auth,
                &p.paths,
                p.format,
                p.archive_name.as_deref(),
            )
            .await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.extract" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                archive_path: String,
                #[serde(default)]
                dest_dir: Option<String>,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            let dest = p
                .dest_dir
                .clone()
                .unwrap_or_else(|| parent_remote_path(&p.archive_path));
            let paths = [dest.clone()];
            gate_sftp_op(
                state,
                &host,
                PolicyActionKind::SftpWrite,
                &format!("sftp.extract {} -> {dest}", p.archive_path),
                &paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            let res = sftp_extract(
                &host,
                &state.ssh_pool,
                &auth,
                &p.archive_path,
                p.dest_dir.as_deref(),
            )
            .await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.search" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                root: String,
                query: String,
                #[serde(default)]
                use_regex: bool,
                #[serde(default = "default_max_results")]
                max_results: usize,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            let res = sftp_search(
                &host,
                &state.ssh_pool,
                &auth,
                &p.root,
                &p.query,
                p.use_regex,
                p.max_results,
            )
            .await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.dir_size" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                path: String,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            let res = sftp_dir_size(&host, &state.ssh_pool, &auth, &p.path).await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.bundled_helpers" => {
            let helpers = list_bundled_helpers();
            Ok(serde_json::to_value(helpers)?)
        }
        "sftp.helper_status" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            let res = sftp_helper_status(&host, &state.ssh_pool, &auth).await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.inject_helper" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            let res = sftp_inject_helper(&host, &state.ssh_pool, &auth).await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.remove_helper" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            sftp_remove_helper(&host, &state.ssh_pool, &auth).await?;
            Ok(json!({ "ok": true }))
        }

        // --- Background Resumable Transfers ---
        "transfer.list" => {
            let jobs = state.transfers.list().await;
            Ok(serde_json::to_value(jobs)?)
        }
        "transfer.get" => {
            #[derive(Deserialize)]
            struct P {
                id: Uuid,
            }
            let p: P = parse(params)?;
            let job = state
                .transfers
                .get(p.id)
                .await
                .ok_or_else(|| CoreError::NotFound(format!("transfer job '{}'", p.id)))?;
            Ok(serde_json::to_value(job)?)
        }
        "transfer.upload" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                local_path: String,
                remote_dir: String,
                #[serde(default)]
                conflict_policy: TransferConflictPolicy,
                #[serde(default)]
                exclude: Vec<String>,
                #[serde(default)]
                scp_semantics: bool,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            let paths = [p.remote_dir.clone()];
            gate_sftp_op(
                state,
                &host,
                PolicyActionKind::SftpWrite,
                &format!("transfer.upload -> {}", p.remote_dir),
                &paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            let job = state
                .transfers
                .start_upload_with_options(
                    host,
                    auth,
                    PathBuf::from(p.local_path),
                    p.remote_dir,
                    p.conflict_policy,
                    p.exclude,
                    p.scp_semantics,
                    Arc::clone(&state.ssh_pool),
                )
                .await?;
            Ok(serde_json::to_value(job)?)
        }
        "transfer.download" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                remote_path: String,
                local_dir: String,
                #[serde(default)]
                conflict_policy: TransferConflictPolicy,
                #[serde(default)]
                scp_semantics: bool,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host, method).await?;
            let job = state
                .transfers
                .start_download_with_options(
                    host,
                    auth,
                    p.remote_path,
                    PathBuf::from(p.local_dir),
                    p.conflict_policy,
                    p.scp_semantics,
                    Arc::clone(&state.ssh_pool),
                )
                .await?;
            Ok(serde_json::to_value(job)?)
        }
        "transfer.cross_host" => {
            #[derive(Deserialize)]
            struct P {
                source_host: String,
                source_path: String,
                target_host: String,
                target_dir: String,
                #[serde(default)]
                operation: TransferOperation,
                #[serde(default)]
                conflict_policy: TransferConflictPolicy,
                #[serde(default = "default_true")]
                direct_preferred: bool,
            }
            let p: P = parse(params)?;
            let src_host = lookup_host_only(state, &p.source_host, method).await?;
            let dst_host = lookup_host_only(state, &p.target_host, method).await?;
            let dst_paths = [p.target_dir.clone()];
            gate_sftp_op(
                state,
                &dst_host,
                PolicyActionKind::SftpWrite,
                &format!("transfer.cross_host -> {}", p.target_dir),
                &dst_paths,
                &gate_opts,
            )
            .await?;
            if p.operation == TransferOperation::Move {
                let src_paths = [p.source_path.clone()];
                gate_sftp_op(
                    state,
                    &src_host,
                    PolicyActionKind::SftpDelete,
                    &format!("transfer.cross_host move delete {}", p.source_path),
                    &src_paths,
                    &gate_opts,
                )
                .await?;
            }
            let src_auth = resolve_auth_only(state, &src_host).await?;
            let dst_auth = resolve_auth_only(state, &dst_host).await?;
            let job = state
                .transfers
                .start_cross_host(
                    src_host,
                    src_auth,
                    p.source_path,
                    dst_host,
                    dst_auth,
                    p.target_dir,
                    p.operation,
                    p.conflict_policy,
                    p.direct_preferred,
                    Arc::clone(&state.ssh_pool),
                )
                .await?;
            Ok(serde_json::to_value(job)?)
        }
        "transfer.same_host" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
                sources: Vec<String>,
                target_dir: String,
                #[serde(default)]
                operation: TransferOperation,
            }
            let p: P = parse(params)?;
            let host = lookup_host_only(state, &p.host, method).await?;
            let mut paths = vec![p.target_dir.clone()];
            let action = if p.operation == TransferOperation::Move {
                paths.extend(p.sources.iter().cloned());
                PolicyActionKind::SftpDelete
            } else {
                PolicyActionKind::SftpWrite
            };
            gate_sftp_op(
                state,
                &host,
                action,
                &format!("transfer.same_host {:?} -> {}", p.operation, p.target_dir),
                &paths,
                &gate_opts,
            )
            .await?;
            let auth = resolve_auth_only(state, &host).await?;
            let moved = sftp_same_host_op(
                &host,
                &state.ssh_pool,
                &auth,
                &p.sources,
                &p.target_dir,
                p.operation,
            )
            .await?;
            Ok(json!({ "ok": true, "count": moved }))
        }
        "transfer.pause" => {
            #[derive(Deserialize)]
            struct P {
                id: Uuid,
            }
            let p: P = parse(params)?;
            let job = state.transfers.pause(p.id).await?;
            Ok(serde_json::to_value(job)?)
        }
        "transfer.resume" => {
            #[derive(Deserialize)]
            struct P {
                id: Uuid,
            }
            let p: P = parse(params)?;
            let job = state
                .transfers
                .resume(p.id, Arc::clone(&state.ssh_pool))
                .await?;
            Ok(serde_json::to_value(job)?)
        }
        "transfer.cancel" => {
            #[derive(Deserialize)]
            struct P {
                id: Uuid,
            }
            let p: P = parse(params)?;
            let job = state.transfers.cancel(p.id).await?;
            Ok(serde_json::to_value(job)?)
        }
        "transfer.clear_finished" => {
            let cleared = state.transfers.clear_finished().await;
            Ok(json!({ "ok": true, "cleared": cleared }))
        }
        _ => Err(CoreError::InvalidInput(format!("unknown method '{method}'"))),
    }
}

fn ensure_sftp_supported(host: &Host, method: &str) -> Result<(), CoreError> {
    if matches!(host.transport_mode, TransportMode::BastionShell { .. }) {
        return Err(CoreError::InvalidInput(format!(
            "SFTP/transfer operation '{method}' is not supported on BastionShell host '{}': \
             interactive menu-driven bastion sessions cannot open direct SSH SFTP subsystems. \
             Use `ai.exec` (or `ai.fs_list` / `ai.fs_read`) over the bastion shell, or configure \
             `ProxyJump` with `TransportMode::Exec` if direct TCP forwarding is allowed.",
            host.name
        )));
    }
    Ok(())
}

async fn lookup_host_only(
    state: &Arc<DaemonState>,
    query: &str,
    method: &str,
) -> Result<Host, CoreError> {
    let host = {
        let hosts = state.hosts.read().await;
        hosts
            .find(query)
            .cloned()
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?
    };
    ensure_sftp_supported(&host, method)?;
    Ok(host)
}

async fn resolve_auth_only(state: &Arc<DaemonState>, host: &Host) -> Result<ResolvedAuth, CoreError> {
    let vault = state.vault.read().await;
    resolve_host_auth(host, &vault)
}

async fn gate_sftp_op(
    state: &Arc<DaemonState>,
    host: &Host,
    action: PolicyActionKind,
    command: &str,
    target_paths: &[String],
    gate_opts: &GateCallOptions,
) -> Result<(), CoreError> {
    state
        .policy_gate
        .enforce_or_err(
            state,
            GateRequest {
                host,
                action,
                command,
                approval_key: None,
                base_risk: RiskLevel::Controlled,
                target_paths,
                cwd: None,
                reason_override: Some(command.to_string()),
                approval_id: gate_opts.approval_id,
                source: gate_opts.source.clone(),
                task: gate_opts.task.clone(),
                wait_approval_secs: gate_opts.wait_approval_secs,
            },
        )
        .await?;
    Ok(())
}

async fn lookup_host_and_auth(
    state: &Arc<DaemonState>,
    query: &str,
    method: &str,
) -> Result<(Host, ResolvedAuth), CoreError> {
    let host = lookup_host_only(state, query, method).await?;
    let auth = resolve_auth_only(state, &host).await?;
    Ok((host, auth))
}

fn parse<T: for<'de> Deserialize<'de>>(params: Value) -> Result<T, CoreError> {
    serde_json::from_value(params).map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}

fn default_tar_gz() -> ArchiveFormat {
    ArchiveFormat::TarGz
}

fn default_max_results() -> usize {
    200
}

fn default_true() -> bool {
    true
}
