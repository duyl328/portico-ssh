use std::path::PathBuf;
use std::sync::Arc;

use portico_core::sftp::{
    list_bundled_helpers, sftp_chmod, sftp_compress, sftp_create_file, sftp_delete, sftp_dir_size,
    sftp_extract, sftp_helper_status, sftp_inject_helper, sftp_list_dir, sftp_mkdir,
    sftp_readlink, sftp_realpath, sftp_remove_helper, sftp_rename, sftp_same_host_op, sftp_search,
    sftp_stat, sftp_symlink,
};
use portico_core::ssh::{ResolvedAuth, resolve_host_auth};
use portico_core::CoreError;
use portico_protocol::{ArchiveFormat, Host, TransferConflictPolicy, TransferOperation};
use serde::Deserialize;
use serde_json::{Value, json};
use uuid::Uuid;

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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
            let res = sftp_helper_status(&host, &state.ssh_pool, &auth).await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.inject_helper" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
            let res = sftp_inject_helper(&host, &state.ssh_pool, &auth).await?;
            Ok(serde_json::to_value(res)?)
        }
        "sftp.remove_helper" => {
            #[derive(Deserialize)]
            struct P {
                host: String,
            }
            let p: P = parse(params)?;
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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
            let (src_host, src_auth) = lookup_host_and_auth(state, &p.source_host).await?;
            let (dst_host, dst_auth) = lookup_host_and_auth(state, &p.target_host).await?;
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
            let (host, auth) = lookup_host_and_auth(state, &p.host).await?;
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

async fn lookup_host_and_auth(
    state: &Arc<DaemonState>,
    query: &str,
) -> Result<(Host, ResolvedAuth), CoreError> {
    let host = {
        let hosts = state.hosts.read().await;
        hosts
            .find(query)
            .cloned()
            .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))?
    };
    let auth = {
        let vault = state.vault.read().await;
        resolve_host_auth(&host, &vault)?
    };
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
