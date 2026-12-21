use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, Instant};

use chrono::Utc;
use portico_protocol::{
    Host, TransferConflictPolicy, TransferDirection, TransferJob, TransferMode, TransferOperation,
    TransferStatus,
};
use tokio::io::{AsyncReadExt, AsyncSeekExt, AsyncWriteExt};
use tokio::sync::{RwLock, watch};
use uuid::Uuid;

use crate::sftp::shell_fallback::{is_sftp_subsystem_missing, shell_stat};
use crate::sftp::{
    SftpClient, exec_on_resolved_host, join_remote_path, normalize_remote_path,
    open_exec_channel_for_host, open_sftp_for_host, parent_remote_path, shell_escape,
};
use crate::ssh::{ResolvedAuth, SshSessionPool};
use crate::transfer::cross_host::{
    CHUNK_SIZE, ControlSignal, numbered_filename, resolve_remote_conflict_path,
    stream_relay_cross_host, try_direct_server_to_server,
};
use crate::transfer::pipeline::{
    apply_unix_mode, is_excluded_name, local_unix_mode, pipelined_download_chunks,
    pipelined_upload_chunks,
};
use crate::{CoreError, CoreResult};

#[derive(Clone)]
enum SavedJobSpec {
    Upload {
        host: Host,
        auth: ResolvedAuth,
        local_path: PathBuf,
        remote_dir: String,
        conflict_policy: TransferConflictPolicy,
        exclude_patterns: Vec<String>,
        scp_semantics: bool,
    },
    Download {
        host: Host,
        auth: ResolvedAuth,
        remote_path: String,
        local_dir: PathBuf,
        conflict_policy: TransferConflictPolicy,
        scp_semantics: bool,
    },
    CrossHost {
        source_host: Host,
        source_auth: ResolvedAuth,
        source_path: String,
        target_host: Host,
        target_auth: ResolvedAuth,
        target_dir: String,
        operation: TransferOperation,
        conflict_policy: TransferConflictPolicy,
        direct_preferred: bool,
    },
}

struct ManagedJob {
    job: TransferJob,
    spec: SavedJobSpec,
    control_tx: watch::Sender<ControlSignal>,
}

/// Background resumable transfer manager owned by `porticod`.
/// Survives UI window closes, supports Pause/Resume (`.portico.part` byte offsets), Cancel,
/// local <-> remote uploads/downloads, and server <-> server direct/relay transfers.
pub struct TransferManager {
    jobs: Arc<RwLock<HashMap<Uuid, ManagedJob>>>,
    order: Arc<RwLock<Vec<Uuid>>>,
}

impl Default for TransferManager {
    fn default() -> Self {
        Self::new()
    }
}

impl TransferManager {
    pub fn new() -> Self {
        Self {
            jobs: Arc::new(RwLock::new(HashMap::new())),
            order: Arc::new(RwLock::new(Vec::new())),
        }
    }

    pub async fn list(&self) -> Vec<TransferJob> {
        let order = self.order.read().await;
        let jobs = self.jobs.read().await;
        order
            .iter()
            .rev()
            .filter_map(|id| jobs.get(id).map(|m| m.job.clone()))
            .collect()
    }

    pub async fn get(&self, id: Uuid) -> Option<TransferJob> {
        self.jobs.read().await.get(&id).map(|m| m.job.clone())
    }

    pub async fn active_count(&self) -> usize {
        self.jobs
            .read()
            .await
            .values()
            .filter(|m| matches!(m.job.status, TransferStatus::Queued | TransferStatus::Running))
            .count()
    }

    pub async fn pause(&self, id: Uuid) -> CoreResult<TransferJob> {
        let mut jobs = self.jobs.write().await;
        let entry = jobs
            .get_mut(&id)
            .ok_or_else(|| CoreError::NotFound(format!("transfer job '{id}'")))?;
        if entry.job.status == TransferStatus::Running || entry.job.status == TransferStatus::Queued {
            let _ = entry.control_tx.send(ControlSignal::Pause);
            entry.job.status = TransferStatus::Paused;
            entry.job.speed_bytes_per_sec = 0.0;
            entry.job.updated_at = Utc::now();
        }
        Ok(entry.job.clone())
    }

    pub async fn cancel(&self, id: Uuid) -> CoreResult<TransferJob> {
        let mut jobs = self.jobs.write().await;
        let entry = jobs
            .get_mut(&id)
            .ok_or_else(|| CoreError::NotFound(format!("transfer job '{id}'")))?;
        let _ = entry.control_tx.send(ControlSignal::Cancel);
        entry.job.status = TransferStatus::Cancelled;
        entry.job.speed_bytes_per_sec = 0.0;
        entry.job.updated_at = Utc::now();
        Ok(entry.job.clone())
    }

    pub async fn resume(&self, id: Uuid, pool: Arc<SshSessionPool>) -> CoreResult<TransferJob> {
        let (spec, control_rx) = {
            let mut jobs = self.jobs.write().await;
            let entry = jobs
                .get_mut(&id)
                .ok_or_else(|| CoreError::NotFound(format!("transfer job '{id}'")))?;
            let (tx, rx) = watch::channel(ControlSignal::Run);
            entry.control_tx = tx;
            entry.job.status = TransferStatus::Running;
            entry.job.updated_at = Utc::now();
            (entry.spec.clone(), rx)
        };
        self.spawn_worker(id, spec, control_rx, pool);
        self.get(id)
            .await
            .ok_or_else(|| CoreError::NotFound(format!("transfer job '{id}'")))
    }

    pub async fn clear_finished(&self) -> usize {
        let mut jobs = self.jobs.write().await;
        let mut order = self.order.write().await;
        let before = jobs.len();
        jobs.retain(|_, m| {
            matches!(
                m.job.status,
                TransferStatus::Queued | TransferStatus::Running | TransferStatus::Paused
            )
        });
        order.retain(|id| jobs.contains_key(id));
        before - jobs.len()
    }

    pub async fn start_upload(
        &self,
        host: Host,
        auth: ResolvedAuth,
        local_path: PathBuf,
        remote_dir: String,
        conflict_policy: TransferConflictPolicy,
        pool: Arc<SshSessionPool>,
    ) -> CoreResult<TransferJob> {
        self.start_upload_with_excludes(
            host,
            auth,
            local_path,
            remote_dir,
            conflict_policy,
            Vec::new(),
            pool,
        )
        .await
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn start_upload_with_excludes(
        &self,
        host: Host,
        auth: ResolvedAuth,
        local_path: PathBuf,
        remote_dir: String,
        conflict_policy: TransferConflictPolicy,
        exclude_patterns: Vec<String>,
        pool: Arc<SshSessionPool>,
    ) -> CoreResult<TransferJob> {
        self.start_upload_with_options(
            host,
            auth,
            local_path,
            remote_dir,
            conflict_policy,
            exclude_patterns,
            false,
            pool,
        )
        .await
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn start_upload_with_options(
        &self,
        host: Host,
        auth: ResolvedAuth,
        local_path: PathBuf,
        remote_dir: String,
        conflict_policy: TransferConflictPolicy,
        exclude_patterns: Vec<String>,
        scp_semantics: bool,
        pool: Arc<SshSessionPool>,
    ) -> CoreResult<TransferJob> {
        if !local_path.exists() {
            return Err(CoreError::NotFound(local_path.display().to_string()));
        }
        let file_name = local_path
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("upload")
            .to_string();
        let norm_dir = normalize_remote_path(&remote_dir);
        let target_path = if local_path.is_file() && scp_semantics {
            norm_dir.clone()
        } else {
            join_remote_path(&norm_dir, &file_name)
        };
        let total_bytes = compute_local_size_filtered(&local_path, &exclude_patterns).unwrap_or(0);
        let now = Utc::now();
        let id = Uuid::new_v4();

        let job = TransferJob {
            id,
            file_name,
            source_label: "本机".into(),
            target_label: format!("{}:{}", host.name, norm_dir),
            source_host_id: None,
            source_path: local_path.to_string_lossy().to_string(),
            target_host_id: Some(host.id),
            target_path,
            direction: TransferDirection::Upload,
            operation: TransferOperation::Copy,
            mode: TransferMode::Sftp,
            conflict_policy,
            total_bytes,
            completed_bytes: 0,
            speed_bytes_per_sec: 0.0,
            resumed_from_bytes: 0,
            status: TransferStatus::Running,
            created_at: now,
            updated_at: now,
        };

        let spec = SavedJobSpec::Upload {
            host,
            auth,
            local_path,
            remote_dir: norm_dir,
            conflict_policy,
            exclude_patterns,
            scp_semantics,
        };
        self.register_and_spawn(job, spec, pool).await
    }

    pub async fn start_download(
        &self,
        host: Host,
        auth: ResolvedAuth,
        remote_path: String,
        local_dir: PathBuf,
        conflict_policy: TransferConflictPolicy,
        pool: Arc<SshSessionPool>,
    ) -> CoreResult<TransferJob> {
        self.start_download_with_options(
            host,
            auth,
            remote_path,
            local_dir,
            conflict_policy,
            false,
            pool,
        )
        .await
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn start_download_with_options(
        &self,
        host: Host,
        auth: ResolvedAuth,
        remote_path: String,
        local_dir: PathBuf,
        conflict_policy: TransferConflictPolicy,
        scp_semantics: bool,
        pool: Arc<SshSessionPool>,
    ) -> CoreResult<TransferJob> {
        let norm_remote = normalize_remote_path(&remote_path);
        let file_name = norm_remote
            .rsplit('/')
            .next()
            .filter(|s| !s.is_empty())
            .unwrap_or("download")
            .to_string();
        let target_path = resolve_download_desired_local(
            &local_dir,
            &file_name,
            false,
            scp_semantics,
            local_dir.is_dir(),
        );
        let now = Utc::now();
        let id = Uuid::new_v4();

        let job = TransferJob {
            id,
            file_name,
            source_label: host.name.clone(),
            target_label: local_dir.to_string_lossy().to_string(),
            source_host_id: Some(host.id),
            source_path: norm_remote.clone(),
            target_host_id: None,
            target_path: target_path.to_string_lossy().to_string(),
            direction: TransferDirection::Download,
            operation: TransferOperation::Copy,
            mode: TransferMode::Sftp,
            conflict_policy,
            total_bytes: 0,
            completed_bytes: 0,
            speed_bytes_per_sec: 0.0,
            resumed_from_bytes: 0,
            status: TransferStatus::Running,
            created_at: now,
            updated_at: now,
        };

        let spec = SavedJobSpec::Download {
            host,
            auth,
            remote_path: norm_remote,
            local_dir,
            conflict_policy,
            scp_semantics,
        };
        self.register_and_spawn(job, spec, pool).await
    }

    #[allow(clippy::too_many_arguments)]
    pub async fn start_cross_host(
        &self,
        source_host: Host,
        source_auth: ResolvedAuth,
        source_path: String,
        target_host: Host,
        target_auth: ResolvedAuth,
        target_dir: String,
        operation: TransferOperation,
        conflict_policy: TransferConflictPolicy,
        direct_preferred: bool,
        pool: Arc<SshSessionPool>,
    ) -> CoreResult<TransferJob> {
        let norm_src = normalize_remote_path(&source_path);
        let norm_dst_dir = normalize_remote_path(&target_dir);
        let file_name = norm_src
            .rsplit('/')
            .next()
            .filter(|s| !s.is_empty())
            .unwrap_or("file")
            .to_string();
        let target_path = join_remote_path(&norm_dst_dir, &file_name);
        let now = Utc::now();
        let id = Uuid::new_v4();

        let job = TransferJob {
            id,
            file_name,
            source_label: source_host.name.clone(),
            target_label: target_host.name.clone(),
            source_host_id: Some(source_host.id),
            source_path: norm_src.clone(),
            target_host_id: Some(target_host.id),
            target_path,
            direction: TransferDirection::CrossHost,
            operation,
            mode: if direct_preferred {
                TransferMode::DirectServerToServer
            } else {
                TransferMode::LocalStreamRelay
            },
            conflict_policy,
            total_bytes: 0,
            completed_bytes: 0,
            speed_bytes_per_sec: 0.0,
            resumed_from_bytes: 0,
            status: TransferStatus::Running,
            created_at: now,
            updated_at: now,
        };

        let spec = SavedJobSpec::CrossHost {
            source_host,
            source_auth,
            source_path: norm_src,
            target_host,
            target_auth,
            target_dir: norm_dst_dir,
            operation,
            conflict_policy,
            direct_preferred,
        };
        self.register_and_spawn(job, spec, pool).await
    }

    async fn register_and_spawn(
        &self,
        job: TransferJob,
        spec: SavedJobSpec,
        pool: Arc<SshSessionPool>,
    ) -> CoreResult<TransferJob> {
        let id = job.id;
        let (tx, rx) = watch::channel(ControlSignal::Run);
        {
            let mut jobs = self.jobs.write().await;
            jobs.insert(
                id,
                ManagedJob {
                    job: job.clone(),
                    spec: spec.clone(),
                    control_tx: tx,
                },
            );
            self.order.write().await.push(id);
        }
        self.spawn_worker(id, spec, rx, pool);
        Ok(job)
    }

    fn spawn_worker(
        &self,
        id: Uuid,
        spec: SavedJobSpec,
        control_rx: watch::Receiver<ControlSignal>,
        pool: Arc<SshSessionPool>,
    ) {
        let jobs_arc = Arc::clone(&self.jobs);
        tokio::spawn(async move {
            let outcome = match spec {
                SavedJobSpec::Upload {
                    host,
                    auth,
                    local_path,
                    remote_dir,
                    conflict_policy,
                    exclude_patterns,
                    scp_semantics,
                } => {
                    run_upload(
                        id,
                        &host,
                        &auth,
                        &local_path,
                        &remote_dir,
                        conflict_policy,
                        &exclude_patterns,
                        scp_semantics,
                        &pool,
                        &control_rx,
                        &jobs_arc,
                    )
                    .await
                }
                SavedJobSpec::Download {
                    host,
                    auth,
                    remote_path,
                    local_dir,
                    conflict_policy,
                    scp_semantics,
                } => {
                    run_download(
                        id,
                        &host,
                        &auth,
                        &remote_path,
                        &local_dir,
                        conflict_policy,
                        scp_semantics,
                        &pool,
                        &control_rx,
                        &jobs_arc,
                    )
                    .await
                }
                SavedJobSpec::CrossHost {
                    source_host,
                    source_auth,
                    source_path,
                    target_host,
                    target_auth,
                    target_dir,
                    operation,
                    conflict_policy,
                    direct_preferred,
                } => {
                    run_cross_host(
                        id,
                        &source_host,
                        &source_auth,
                        &source_path,
                        &target_host,
                        &target_auth,
                        &target_dir,
                        operation,
                        conflict_policy,
                        direct_preferred,
                        &pool,
                        &control_rx,
                        &jobs_arc,
                    )
                    .await
                }
            };

            let mut jobs = jobs_arc.write().await;
            if let Some(m) = jobs.get_mut(&id) {
                m.job.speed_bytes_per_sec = 0.0;
                m.job.updated_at = Utc::now();
                match outcome {
                    Ok(final_target) => {
                        if let Some(p) = final_target {
                            m.job.target_path = p;
                        }
                        m.job.completed_bytes = m.job.total_bytes.max(m.job.completed_bytes);
                        m.job.status = TransferStatus::Completed;
                    }
                    Err(CoreError::Ssh(msg)) if msg == "__PAUSED__" => {
                        m.job.status = TransferStatus::Paused;
                    }
                    Err(CoreError::Ssh(msg)) if msg == "__CANCELLED__" => {
                        m.job.status = TransferStatus::Cancelled;
                    }
                    Err(err) => {
                        m.job.status = TransferStatus::Failed {
                            message: err.to_string(),
                        };
                    }
                }
            }
        });
    }
}

async fn update_job_progress(
    jobs_arc: &Arc<RwLock<HashMap<Uuid, ManagedJob>>>,
    id: Uuid,
    completed: u64,
    total: u64,
    speed_bps: f64,
    resumed_from: Option<u64>,
    mode: Option<TransferMode>,
) {
    let mut jobs = jobs_arc.write().await;
    if let Some(m) = jobs.get_mut(&id) {
        m.job.completed_bytes = completed;
        if total > 0 {
            m.job.total_bytes = total;
        }
        m.job.speed_bytes_per_sec = speed_bps;
        if let Some(r) = resumed_from {
            m.job.resumed_from_bytes = r;
        }
        if let Some(md) = mode {
            m.job.mode = md;
        }
        m.job.updated_at = Utc::now();
    }
}

#[allow(clippy::too_many_arguments)]
async fn run_upload(
    id: Uuid,
    host: &Host,
    auth: &ResolvedAuth,
    local_path: &Path,
    remote_dir: &str,
    conflict_policy: TransferConflictPolicy,
    exclude_patterns: &[String],
    scp_semantics: bool,
    pool: &SshSessionPool,
    control_rx: &watch::Receiver<ControlSignal>,
    jobs_arc: &Arc<RwLock<HashMap<Uuid, ManagedJob>>>,
) -> CoreResult<Option<String>> {
    let mut sftp = match open_sftp_for_host(host, pool, auth, Duration::from_secs(30)).await {
        Ok(c) => c,
        Err(e) if is_sftp_subsystem_missing(&e) => {
            return run_shell_upload(
                id,
                host,
                auth,
                local_path,
                remote_dir,
                pool,
                control_rx,
                jobs_arc,
            )
            .await;
        }
        Err(e) => return Err(e),
    };
    let name = local_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("upload");
    let remote_is_existing_dir = if local_path.is_file() && scp_semantics {
        sftp.stat(remote_dir)
            .await
            .map(|a| a.is_dir())
            .unwrap_or(false)
    } else {
        true
    };
    let desired_remote = resolve_upload_desired_remote(
        remote_dir,
        name,
        local_path.is_file(),
        scp_semantics,
        remote_is_existing_dir,
    );

    if local_path.is_dir() {
        let mut pairs = Vec::new();
        collect_local_files(local_path, &desired_remote, exclude_patterns, &mut pairs)?;
        let grand_total: u64 = pairs.iter().map(|(_, _, sz)| *sz).sum();
        let mut base_done = 0u64;
        let mut created_dirs: HashSet<String> = HashSet::new();
        sftp.mkdir_all(&desired_remote).await?;
        created_dirs.insert(desired_remote.clone());
        for (src_file, dst_file, sz) in pairs {
            let parent = parent_remote_path(&dst_file);
            if created_dirs.insert(parent.clone()) {
                sftp.mkdir_all(&parent).await?;
            }
            upload_single_file(
                id,
                &mut sftp,
                &src_file,
                &dst_file,
                sz,
                base_done,
                grand_total,
                control_rx,
                jobs_arc,
            )
            .await?;
            base_done += sz;
        }
        return Ok(Some(desired_remote));
    }

    let final_remote = match resolve_remote_conflict_path(&mut sftp, &desired_remote, conflict_policy).await? {
        p if p.is_empty() => return Ok(Some(desired_remote)),
        p => p,
    };
    let file_size = tokio::fs::metadata(local_path).await?.len();
    sftp.mkdir_all(&parent_remote_path(&final_remote)).await?;
    upload_single_file(
        id,
        &mut sftp,
        local_path,
        &final_remote,
        file_size,
        0,
        file_size,
        control_rx,
        jobs_arc,
    )
    .await?;
    Ok(Some(final_remote))
}

#[allow(clippy::too_many_arguments)]
async fn upload_single_file(
    id: Uuid,
    sftp: &mut SftpClient,
    local_file: &Path,
    remote_file: &str,
    file_size: u64,
    base_completed: u64,
    grand_total: u64,
    control_rx: &watch::Receiver<ControlSignal>,
    jobs_arc: &Arc<RwLock<HashMap<Uuid, ManagedJob>>>,
) -> CoreResult<()> {
    let part_path = format!("{remote_file}.portico.part");
    let resume_offset = sftp
        .stat(&part_path)
        .await
        .ok()
        .and_then(|a| a.size)
        .filter(|&sz| sz < file_size)
        .unwrap_or(0);

    let mut file = tokio::fs::File::open(local_file).await?;
    if resume_offset > 0 {
        file.seek(std::io::SeekFrom::Start(resume_offset)).await?;
    }
    let handle = sftp.open_write(&part_path, resume_offset == 0).await?;

    let res = pipelined_upload_chunks(
        sftp,
        &handle,
        &mut file,
        resume_offset,
        control_rx,
        |offset, speed_bps| async move {
            update_job_progress(
                jobs_arc,
                id,
                base_completed + offset,
                grand_total.max(base_completed + offset),
                speed_bps,
                Some(resume_offset),
                None,
            )
            .await;
        },
    )
    .await;

    let _ = sftp.close(&handle).await;
    if let Err(CoreError::Ssh(ref msg)) = res {
        if msg == "__CANCELLED__" {
            let _ = sftp.remove(&part_path).await;
        }
    }
    res?;
    sftp.rename(&part_path, remote_file).await?;
    // Preserve executable bit / POSIX permissions from local file when non-default.
    if let Some(mode) = local_unix_mode(local_file) {
        if (mode & 0o111) != 0 {
            let _ = sftp.set_permissions(remote_file, mode).await;
        }
    }
    Ok(())
}

#[allow(clippy::too_many_arguments)]
async fn run_download(
    id: Uuid,
    host: &Host,
    auth: &ResolvedAuth,
    remote_path: &str,
    local_dir: &Path,
    conflict_policy: TransferConflictPolicy,
    scp_semantics: bool,
    pool: &SshSessionPool,
    control_rx: &watch::Receiver<ControlSignal>,
    jobs_arc: &Arc<RwLock<HashMap<Uuid, ManagedJob>>>,
) -> CoreResult<Option<String>> {
    let mut sftp = match open_sftp_for_host(host, pool, auth, Duration::from_secs(30)).await {
        Ok(c) => c,
        Err(e) if is_sftp_subsystem_missing(&e) => {
            return run_shell_download(
                id,
                host,
                auth,
                remote_path,
                local_dir,
                conflict_policy,
                scp_semantics,
                pool,
                control_rx,
                jobs_arc,
            )
            .await;
        }
        Err(e) => return Err(e),
    };
    let attrs = sftp.stat(remote_path).await?;
    let name = remote_path
        .rsplit('/')
        .next()
        .filter(|s| !s.is_empty())
        .unwrap_or("download");
    let local_is_existing_dir = tokio::fs::metadata(local_dir)
        .await
        .map(|m| m.is_dir())
        .unwrap_or(false);
    let desired_local = resolve_download_desired_local(
        local_dir,
        name,
        attrs.is_dir(),
        scp_semantics,
        local_is_existing_dir,
    );

    if attrs.is_dir() {
        let mut pairs = Vec::new();
        collect_remote_files_for_download(&mut sftp, remote_path, &desired_local, &mut pairs).await?;
        let grand_total: u64 = pairs.iter().map(|(_, _, sz)| *sz).sum();
        let mut base_done = 0u64;
        tokio::fs::create_dir_all(&desired_local).await?;
        for (src_remote, dst_local, sz) in pairs {
            if let Some(p) = dst_local.parent() {
                tokio::fs::create_dir_all(p).await?;
            }
            download_single_file(
                id,
                &mut sftp,
                &src_remote,
                &dst_local,
                sz,
                base_done,
                grand_total,
                control_rx,
                jobs_arc,
            )
            .await?;
            base_done += sz;
        }
        return Ok(Some(desired_local.to_string_lossy().to_string()));
    }

    if let Some(parent) = desired_local.parent().filter(|p| !p.as_os_str().is_empty()) {
        tokio::fs::create_dir_all(parent).await?;
    }
    let final_local = match resolve_local_conflict_path(&desired_local, conflict_policy) {
        Some(p) => p,
        None => return Ok(Some(desired_local.to_string_lossy().to_string())),
    };
    let file_size = attrs.size.unwrap_or(0);
    update_job_progress(jobs_arc, id, 0, file_size, 0.0, None, None).await;
    download_single_file(
        id,
        &mut sftp,
        remote_path,
        &final_local,
        file_size,
        0,
        file_size,
        control_rx,
        jobs_arc,
    )
    .await?;
    Ok(Some(final_local.to_string_lossy().to_string()))
}

#[allow(clippy::too_many_arguments)]
async fn download_single_file(
    id: Uuid,
    sftp: &mut SftpClient,
    remote_file: &str,
    local_file: &Path,
    file_size: u64,
    base_completed: u64,
    grand_total: u64,
    control_rx: &watch::Receiver<ControlSignal>,
    jobs_arc: &Arc<RwLock<HashMap<Uuid, ManagedJob>>>,
) -> CoreResult<()> {
    let part_file = PathBuf::from(format!("{}.portico.part", local_file.display()));
    let resume_offset = tokio::fs::metadata(&part_file)
        .await
        .ok()
        .map(|m| m.len())
        .filter(|&sz| sz < file_size)
        .unwrap_or(0);

    let mut out = if resume_offset > 0 {
        let mut f = tokio::fs::OpenOptions::new()
            .write(true)
            .open(&part_file)
            .await?;
        f.seek(std::io::SeekFrom::Start(resume_offset)).await?;
        f
    } else {
        tokio::fs::File::create(&part_file).await?
    };

    let remote_mode = sftp.stat(remote_file).await.ok().and_then(|a| a.permissions);
    let handle = sftp.open_read(remote_file).await?;

    let res = pipelined_download_chunks(
        sftp,
        &handle,
        &mut out,
        resume_offset,
        file_size,
        control_rx,
        |offset, speed_bps| async move {
            update_job_progress(
                jobs_arc,
                id,
                base_completed + offset,
                grand_total.max(base_completed + offset),
                speed_bps,
                Some(resume_offset),
                None,
            )
            .await;
        },
    )
    .await;

    let _ = sftp.close(&handle).await;
    out.flush().await?;
    drop(out);
    if let Err(CoreError::Ssh(ref msg)) = res {
        if msg == "__CANCELLED__" {
            let _ = tokio::fs::remove_file(&part_file).await;
        }
    }
    res?;
    tokio::fs::rename(&part_file, local_file).await?;
    apply_unix_mode(local_file, remote_mode);
    Ok(())
}

/// Streaming SSH-exec upload fallback for hosts without `sftp-server` (e.g. OpenWrt / Dropbear).
#[allow(clippy::too_many_arguments)]
async fn run_shell_upload(
    id: Uuid,
    host: &Host,
    auth: &ResolvedAuth,
    local_path: &Path,
    remote_dir: &str,
    pool: &SshSessionPool,
    control_rx: &watch::Receiver<ControlSignal>,
    jobs_arc: &Arc<RwLock<HashMap<Uuid, ManagedJob>>>,
) -> CoreResult<Option<String>> {
    let name = local_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("upload");
    let desired_remote = join_remote_path(remote_dir, name);

    let pairs: Vec<(PathBuf, String, u64)> = if local_path.is_dir() {
        let mut collected = Vec::new();
        collect_local_files(local_path, &desired_remote, &[], &mut collected)?;
        collected
    } else {
        let sz = tokio::fs::metadata(local_path).await?.len();
        vec![(local_path.to_path_buf(), desired_remote.clone(), sz)]
    };

    let grand_total: u64 = pairs.iter().map(|(_, _, sz)| *sz).sum();
    let mut base_done = 0u64;

    for (src_file, dst_remote, file_size) in pairs {
        let parent = parent_remote_path(&dst_remote);
        let part_path = format!("{dst_remote}.portico.part");
        let prep_cmd = format!("mkdir -p -- {}", shell_escape(&parent));
        let _ = exec_on_resolved_host(host, pool, auth, &prep_cmd, Duration::from_secs(15)).await?;

        let channel = open_exec_channel_for_host(host, pool, auth, Duration::from_secs(20)).await?;
        let write_cmd = format!("cat > {}", shell_escape(&part_path));
        channel
            .exec(true, write_cmd.as_bytes())
            .await
            .map_err(|e| CoreError::Ssh(format!("shell upload exec failed: {e}")))?;

        let mut file = tokio::fs::File::open(&src_file).await?;
        let mut buf = vec![0u8; CHUNK_SIZE];
        let mut sent = 0u64;
        let started = Instant::now();

        loop {
            let sig = *control_rx.borrow();
            match sig {
                ControlSignal::Pause => return Err(CoreError::Ssh("__PAUSED__".into())),
                ControlSignal::Cancel => {
                    let _ = exec_on_resolved_host(
                        host,
                        pool,
                        auth,
                        &format!("rm -f -- {}", shell_escape(&part_path)),
                        Duration::from_secs(10),
                    )
                    .await;
                    return Err(CoreError::Ssh("__CANCELLED__".into()));
                }
                ControlSignal::Run => {}
            }

            let n = file.read(&mut buf).await?;
            if n == 0 {
                break;
            }
            channel
                .data(&buf[..n])
                .await
                .map_err(|e| CoreError::Ssh(format!("shell upload write failed: {e}")))?;
            sent += n as u64;
            let elapsed = started.elapsed().as_secs_f64().max(0.05);
            update_job_progress(
                jobs_arc,
                id,
                base_done + sent,
                grand_total.max(base_done + sent),
                (sent as f64) / elapsed,
                None,
                None,
            )
            .await;
        }

        channel
            .eof()
            .await
            .map_err(|e| CoreError::Ssh(format!("shell upload eof failed: {e}")))?;
        let mut exit_code: Option<u32> = None;
        let mut ch = channel;
        while let Some(msg) = ch.wait().await {
            if let russh::ChannelMsg::ExitStatus { exit_status } = msg {
                exit_code = Some(exit_status);
            }
        }
        if exit_code.unwrap_or(0) != 0 {
            return Err(CoreError::Ssh(format!(
                "remote write exited with status {:?}",
                exit_code
            )));
        }

        let mv_cmd = format!(
            "mv -f -- {} {}",
            shell_escape(&part_path),
            shell_escape(&dst_remote)
        );
        let mv_out = exec_on_resolved_host(host, pool, auth, &mv_cmd, Duration::from_secs(15)).await?;
        if mv_out.exit_code.unwrap_or(0) != 0 {
            return Err(CoreError::Ssh(format!(
                "failed to finalize uploaded file: {}",
                mv_out.stderr.trim()
            )));
        }
        base_done += file_size;
    }

    Ok(Some(desired_remote))
}

/// Streaming SSH-exec download fallback for hosts without `sftp-server` (e.g. OpenWrt / Dropbear).
#[allow(clippy::too_many_arguments)]
async fn run_shell_download(
    id: Uuid,
    host: &Host,
    auth: &ResolvedAuth,
    remote_path: &str,
    local_dir: &Path,
    conflict_policy: TransferConflictPolicy,
    scp_semantics: bool,
    pool: &SshSessionPool,
    control_rx: &watch::Receiver<ControlSignal>,
    jobs_arc: &Arc<RwLock<HashMap<Uuid, ManagedJob>>>,
) -> CoreResult<Option<String>> {
    let norm_remote = normalize_remote_path(remote_path);
    let stat = shell_stat(host, pool, auth, &norm_remote).await?;
    if stat.entry.is_dir {
        return Err(CoreError::InvalidInput(
            "directory download on non-SFTP host: compress the folder first (.tar.gz) then download".into(),
        ));
    }

    let name = norm_remote
        .rsplit('/')
        .next()
        .filter(|s| !s.is_empty())
        .unwrap_or("download");
    let local_is_existing_dir = tokio::fs::metadata(local_dir)
        .await
        .map(|m| m.is_dir())
        .unwrap_or(false);
    let desired_local = resolve_download_desired_local(
        local_dir,
        name,
        false,
        scp_semantics,
        local_is_existing_dir,
    );
    if let Some(parent) = desired_local.parent().filter(|p| !p.as_os_str().is_empty()) {
        tokio::fs::create_dir_all(parent).await?;
    }
    let final_local = match resolve_local_conflict_path(&desired_local, conflict_policy) {
        Some(p) => p,
        None => return Ok(Some(desired_local.to_string_lossy().to_string())),
    };

    let file_size = stat.entry.size_bytes;
    update_job_progress(jobs_arc, id, 0, file_size, 0.0, None, None).await;

    let part_file = PathBuf::from(format!("{}.portico.part", final_local.display()));
    let mut out = tokio::fs::File::create(&part_file).await?;

    let mut ch = open_exec_channel_for_host(host, pool, auth, Duration::from_secs(20)).await?;
    let cmd = format!("cat -- {}", shell_escape(&norm_remote));
    ch.exec(true, cmd.as_bytes())
        .await
        .map_err(|e| CoreError::Ssh(format!("shell download exec failed: {e}")))?;

    let mut received = 0u64;
    let started = Instant::now();
    let mut exit_code: Option<u32> = None;

    while let Some(msg) = ch.wait().await {
        let sig = *control_rx.borrow();
        match sig {
            ControlSignal::Pause => return Err(CoreError::Ssh("__PAUSED__".into())),
            ControlSignal::Cancel => {
                drop(out);
                let _ = tokio::fs::remove_file(&part_file).await;
                return Err(CoreError::Ssh("__CANCELLED__".into()));
            }
            ControlSignal::Run => {}
        }

        match msg {
            russh::ChannelMsg::Data { data } => {
                out.write_all(&data).await?;
                received += data.len() as u64;
                let elapsed = started.elapsed().as_secs_f64().max(0.05);
                update_job_progress(
                    jobs_arc,
                    id,
                    received,
                    file_size.max(received),
                    (received as f64) / elapsed,
                    None,
                    None,
                )
                .await;
            }
            russh::ChannelMsg::ExitStatus { exit_status } => {
                exit_code = Some(exit_status);
            }
            _ => {}
        }
    }

    out.flush().await?;
    drop(out);
    if exit_code.unwrap_or(0) != 0 {
        let _ = tokio::fs::remove_file(&part_file).await;
        return Err(CoreError::Ssh(format!(
            "remote read exited with status {:?}",
            exit_code
        )));
    }
    tokio::fs::rename(&part_file, &final_local).await?;
    Ok(Some(final_local.to_string_lossy().to_string()))
}

#[allow(clippy::too_many_arguments)]
async fn run_cross_host(
    id: Uuid,
    source_host: &Host,
    source_auth: &ResolvedAuth,
    source_path: &str,
    target_host: &Host,
    target_auth: &ResolvedAuth,
    target_dir: &str,
    operation: TransferOperation,
    conflict_policy: TransferConflictPolicy,
    direct_preferred: bool,
    pool: &Arc<SshSessionPool>,
    control_rx: &watch::Receiver<ControlSignal>,
    jobs_arc: &Arc<RwLock<HashMap<Uuid, ManagedJob>>>,
) -> CoreResult<Option<String>> {
    let name = source_path.rsplit('/').next().unwrap_or("file");
    let desired_target = join_remote_path(target_dir, name);

    // Inspect source size first so progress bar is accurate immediately
    let total_size = {
        let mut src_sftp = open_sftp_for_host(source_host, pool, source_auth, Duration::from_secs(20)).await?;
        src_sftp.stat(source_path).await.ok().and_then(|a| a.size).unwrap_or(0)
    };
    update_job_progress(jobs_arc, id, 0, total_size, 0.0, None, None).await;

    // 1. Try direct server-to-server if enabled and overwrite policy allows streaming tar directly
    if direct_preferred && conflict_policy == TransferConflictPolicy::Overwrite {
        let jobs_cb = Arc::clone(jobs_arc);
        let direct_res = try_direct_server_to_server(
            &id.to_string(),
            source_host,
            source_auth,
            source_path,
            target_host,
            target_auth,
            target_dir,
            pool,
            total_size,
            |prog| {
                let jobs_inner = Arc::clone(&jobs_cb);
                tokio::spawn(async move {
                    update_job_progress(
                        &jobs_inner,
                        id,
                        prog.completed,
                        prog.total,
                        prog.speed_bps,
                        Some(prog.resumed_from),
                        Some(prog.mode),
                    )
                    .await;
                });
            },
        )
        .await;

        if direct_res.is_ok() {
            if operation == TransferOperation::Move {
                if let Ok(mut src_sftp) =
                    open_sftp_for_host(source_host, pool, source_auth, Duration::from_secs(20)).await
                {
                    let _ = src_sftp.remove_recursive(source_path).await;
                }
            }
            return Ok(Some(desired_target));
        }
    }

    // 2. Seamless fallback to in-memory SFTP stream relay (resumable, zero local disk usage)
    update_job_progress(
        jobs_arc,
        id,
        0,
        total_size,
        0.0,
        None,
        Some(TransferMode::LocalStreamRelay),
    )
    .await;

    let jobs_cb = Arc::clone(jobs_arc);
    let final_path = stream_relay_cross_host(
        source_host,
        source_auth,
        source_path,
        target_host,
        target_auth,
        &desired_target,
        conflict_policy,
        operation,
        pool,
        control_rx,
        |prog| {
            let jobs_inner = Arc::clone(&jobs_cb);
            tokio::spawn(async move {
                update_job_progress(
                    &jobs_inner,
                    id,
                    prog.completed,
                    prog.total,
                    prog.speed_bps,
                    Some(prog.resumed_from),
                    Some(prog.mode),
                )
                .await;
            });
        },
    )
    .await?;

    Ok(Some(final_path))
}

fn compute_local_size_filtered(path: &Path, exclude_patterns: &[String]) -> std::io::Result<u64> {
    let meta = std::fs::metadata(path)?;
    if meta.is_file() {
        return Ok(meta.len());
    }
    let mut sum = 0u64;
    if meta.is_dir() {
        for entry in std::fs::read_dir(path)? {
            let entry = entry?;
            let name = entry.file_name().to_string_lossy().to_string();
            if is_excluded_name(&name, exclude_patterns) {
                continue;
            }
            sum += compute_local_size_filtered(&entry.path(), exclude_patterns).unwrap_or(0);
        }
    }
    Ok(sum)
}

fn collect_local_files(
    local_dir: &Path,
    remote_dir: &str,
    exclude_patterns: &[String],
    out: &mut Vec<(PathBuf, String, u64)>,
) -> CoreResult<()> {
    for entry in std::fs::read_dir(local_dir)? {
        let entry = entry?;
        let p = entry.path();
        let name = entry.file_name().to_string_lossy().to_string();
        if is_excluded_name(&name, exclude_patterns) {
            continue;
        }
        let child_remote = join_remote_path(remote_dir, &name);
        let meta = entry.metadata()?;
        if meta.is_dir() {
            collect_local_files(&p, &child_remote, exclude_patterns, out)?;
        } else {
            out.push((p, child_remote, meta.len()));
        }
    }
    Ok(())
}

async fn collect_remote_files_for_download(
    sftp: &mut SftpClient,
    remote_dir: &str,
    local_dir: &Path,
    out: &mut Vec<(String, PathBuf, u64)>,
) -> CoreResult<()> {
    let items = sftp.list_dir(remote_dir).await?;
    for item in items {
        let child_remote = join_remote_path(remote_dir, &item.filename);
        let child_local = local_dir.join(&item.filename);
        if item.attrs.is_dir() && !item.attrs.is_symlink() {
            Box::pin(collect_remote_files_for_download(
                sftp,
                &child_remote,
                &child_local,
                out,
            ))
            .await?;
        } else {
            out.push((child_remote, child_local, item.attrs.size.unwrap_or(0)));
        }
    }
    Ok(())
}

fn resolve_local_conflict_path(desired: &Path, policy: TransferConflictPolicy) -> Option<PathBuf> {
    if !desired.exists() {
        return Some(desired.to_path_buf());
    }
    match policy {
        TransferConflictPolicy::Overwrite => Some(desired.to_path_buf()),
        TransferConflictPolicy::Skip => None,
        TransferConflictPolicy::Rename => {
            let parent = desired.parent().unwrap_or_else(|| Path::new("."));
            let name = desired
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("file");
            for idx in 2..=999 {
                let candidate = parent.join(numbered_filename(name, idx));
                if !candidate.exists() {
                    return Some(candidate);
                }
            }
            Some(desired.to_path_buf())
        }
    }
}

fn resolve_upload_desired_remote(
    remote_dest: &str,
    local_name: &str,
    local_is_file: bool,
    scp_semantics: bool,
    remote_is_existing_dir: bool,
) -> String {
    if local_is_file && scp_semantics && !remote_is_existing_dir {
        normalize_remote_path(remote_dest)
    } else {
        join_remote_path(remote_dest, local_name)
    }
}

fn resolve_download_desired_local(
    local_dest: &Path,
    remote_name: &str,
    _remote_is_dir: bool,
    scp_semantics: bool,
    local_is_existing_dir: bool,
) -> PathBuf {
    if scp_semantics && !local_is_existing_dir {
        local_dest.to_path_buf()
    } else {
        local_dest.join(remote_name)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scp_upload_target_avoids_nested_dir_for_single_file() {
        assert_eq!(
            resolve_upload_desired_remote(
                "/C:/Users/alice/src/portico-windows/portico-src.tar.gz",
                "portico-src.tar.gz",
                true,
                true,
                false
            ),
            "/C:/Users/alice/src/portico-windows/portico-src.tar.gz"
        );
        assert_eq!(
            resolve_upload_desired_remote(
                "/C:/Users/alice/src/portico-windows",
                "portico-src.tar.gz",
                true,
                true,
                true
            ),
            "/C:/Users/alice/src/portico-windows/portico-src.tar.gz"
        );
        assert_eq!(
            resolve_upload_desired_remote(
                "/tmp/out",
                "portico-src.tar.gz",
                true,
                false,
                false
            ),
            "/tmp/out/portico-src.tar.gz"
        );
    }

    #[test]
    fn scp_download_target_avoids_nested_dir_for_file_and_new_dir() {
        // Downloading a remote file to a non-existent file path must NOT create a nested dir
        assert_eq!(
            resolve_download_desired_local(
                Path::new("/tmp/scratch/qa-shots.tar.gz"),
                "qa-shots.tar.gz",
                false,
                true,
                false
            ),
            PathBuf::from("/tmp/scratch/qa-shots.tar.gz")
        );
        // Renaming a downloaded remote file directly to a custom filename
        assert_eq!(
            resolve_download_desired_local(
                Path::new("/tmp/scratch/renamed.tar.gz"),
                "qa-shots.tar.gz",
                false,
                true,
                false
            ),
            PathBuf::from("/tmp/scratch/renamed.tar.gz")
        );
        // Downloading a remote dir to a non-existent local dir creates that dir directly
        assert_eq!(
            resolve_download_desired_local(
                Path::new("/tmp/scratch/qa-shots"),
                "qa-shots",
                true,
                true,
                false
            ),
            PathBuf::from("/tmp/scratch/qa-shots")
        );
        // Downloading into an existing local dir nests inside it (standard scp semantics)
        assert_eq!(
            resolve_download_desired_local(
                Path::new("/tmp/scratch"),
                "qa-shots.tar.gz",
                false,
                true,
                true
            ),
            PathBuf::from("/tmp/scratch/qa-shots.tar.gz")
        );
        // Non-scp mode (UI folder picker) always joins into local_dir
        assert_eq!(
            resolve_download_desired_local(
                Path::new("/tmp/out"),
                "qa-shots.tar.gz",
                false,
                false,
                false
            ),
            PathBuf::from("/tmp/out/qa-shots.tar.gz")
        );
    }

    #[test]
    fn numbered_filename_handles_extensions() {
        assert_eq!(numbered_filename("config.yaml", 2), "config (2).yaml");
        assert_eq!(numbered_filename("README", 3), "README (3)");
    }

    #[test]
    fn resolve_local_conflict_works() {
        let tmp = tempfile::tempdir().unwrap();
        let f = tmp.path().join("demo.txt");
        std::fs::write(&f, b"hi").unwrap();

        assert_eq!(resolve_local_conflict_path(&f, TransferConflictPolicy::Overwrite), Some(f.clone()));
        assert_eq!(resolve_local_conflict_path(&f, TransferConflictPolicy::Skip), None);
        assert_eq!(
            resolve_local_conflict_path(&f, TransferConflictPolicy::Rename),
            Some(tmp.path().join("demo (2).txt"))
        );
    }
}
