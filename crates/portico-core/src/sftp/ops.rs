use std::time::Duration;

use chrono::{DateTime, Utc};
use portico_protocol::{
    ArchiveFormat, Host, RemoteFileEntry, SftpArchiveResult, SftpDirSizeResult, SftpListResult,
    SftpSearchResult, SftpStatResult, TransferOperation,
};

use crate::sftp::client::SftpClient;
use crate::sftp::helper_inject::REMOTE_HELPER_EXEC_CMD;
use crate::sftp::shell_fallback::{
    self, is_sftp_subsystem_missing,
};
use crate::sftp::wire::{
    SftpAttrs, format_mode_permissions, join_remote_path, normalize_remote_path,
    parent_remote_path, parse_owner_group_from_longname, shell_escape,
};
use crate::ssh::{ResolvedAuth, SftpTransportMode, SshSessionPool, select_endpoint};
use crate::{CoreError, CoreResult};

const DEFAULT_SFTP_TIMEOUT: Duration = Duration::from_secs(20);

pub async fn open_exec_channel_for_host(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    timeout: Duration,
) -> CoreResult<russh::Channel<russh::client::Msg>> {
    if let Some(channel) = pool.try_open_cached_session_channel(host.id, timeout).await {
        return Ok(channel);
    }
    let selection = select_endpoint(host, Some(Duration::from_millis(2500))).await;
    let ep = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;
    let (channel, _fp) = pool
        .open_session_channel(host, ep.endpoint_id, &ep.address, ep.port, auth, timeout)
        .await?;
    Ok(channel)
}

pub async fn open_sftp_for_host(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    timeout: Duration,
) -> CoreResult<SftpClient> {
    match pool.sftp_transport_mode(host.id).await {
        Some(SftpTransportMode::ShellFallback) => {
            return Err(CoreError::Ssh(
                "remote host does not support SFTP subsystem".into(),
            ));
        }
        Some(SftpTransportMode::InjectedHelper) => {
            let ch = open_exec_channel_for_host(host, pool, auth, timeout).await?;
            match SftpClient::start_on_exec(ch, REMOTE_HELPER_EXEC_CMD, timeout).await {
                Ok(client) => return Ok(client),
                Err(_) => {
                    pool.mark_sftp_unsupported(host.id).await;
                    return Err(CoreError::Ssh(
                        "remote host does not support SFTP subsystem".into(),
                    ));
                }
            }
        }
        _ => {}
    }

    // Try native SFTP subsystem first (reusing warm SSH session if available).
    let native_res = if let Some(channel) = pool.try_open_cached_session_channel(host.id, timeout).await {
        match SftpClient::start(channel, timeout).await {
            Ok(client) => Ok(client),
            Err(e) if is_sftp_subsystem_missing(&e) => Err(e),
            Err(_) => {
                pool.evict(host.id).await;
                let ch = open_exec_channel_for_host(host, pool, auth, timeout).await?;
                SftpClient::start(ch, timeout).await
            }
        }
    } else {
        let ch = open_exec_channel_for_host(host, pool, auth, timeout).await?;
        SftpClient::start(ch, timeout).await
    };

    match native_res {
        Ok(client) => {
            pool.set_sftp_transport_mode(host.id, SftpTransportMode::NativeSftp)
                .await;
            Ok(client)
        }
        Err(e) if is_sftp_subsystem_missing(&e) => {
            // Native SFTP subsystem absent (e.g. OpenWrt/Dropbear): check if Portico's lightweight
            // helper is already deployed at `~/.portico/bin/portico-sftp-server`.
            if let Ok(ch) = open_exec_channel_for_host(host, pool, auth, timeout).await {
                if let Ok(client) =
                    SftpClient::start_on_exec(ch, REMOTE_HELPER_EXEC_CMD, timeout).await
                {
                    pool.set_sftp_transport_mode(host.id, SftpTransportMode::InjectedHelper)
                        .await;
                    return Ok(client);
                }
            }
            pool.mark_sftp_unsupported(host.id).await;
            Err(e)
        }
        Err(e) => Err(e),
    }
}

/// Runs an SFTP metadata/directory operation on the host's persistent warm SFTP channel.
/// Transparently reconnects once if the cached channel dropped.
macro_rules! run_pooled_sftp {
    ($host:expr, $pool:expr, $auth:expr, $timeout:expr, |$sftp:ident| $body:block) => {{
        let slot = $pool.sftp_slot($host.id).await;
        let mut guard = slot.lock().await;
        let mut attempt = 0u8;
        loop {
            if guard.is_none() {
                let client = open_sftp_for_host($host, $pool, $auth, $timeout).await?;
                *guard = Some(client);
            }
            let $sftp = guard.as_mut().expect("just initialized");
            match (async { $body }).await {
                Ok(val) => break Ok(val),
                Err(err) => {
                    let is_logical = matches!(
                        err,
                        CoreError::NotFound(_) | CoreError::InvalidInput(_)
                    ) || matches!(
                        &err,
                        CoreError::Ssh(msg) if msg.contains("permission denied")
                    ) || is_sftp_subsystem_missing(&err);
                    if is_logical || attempt == 1 {
                        if !is_logical {
                            *guard = None;
                        }
                        break Err(err);
                    }
                    *guard = None;
                    attempt += 1;
                }
            }
        }
    }};
}

/// Transparently falls back to POSIX/BusyBox SSH exec when a host (e.g. OpenWrt/Dropbear)
/// lacks `sftp-server`.
macro_rules! with_shell_fallback {
    ($host:expr, $pool:expr, $sftp_expr:expr, $shell_expr:expr) => {{
        if $pool.is_sftp_unsupported($host.id).await {
            $shell_expr
        } else {
            match $sftp_expr {
                Ok(v) => Ok(v),
                Err(e) if is_sftp_subsystem_missing(&e) => {
                    $pool.mark_sftp_unsupported($host.id).await;
                    $shell_expr
                }
                Err(e) => Err(e),
            }
        }
    }};
}

pub async fn exec_on_resolved_host(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    command: &str,
    timeout: Duration,
) -> CoreResult<crate::ssh::ExecOutput> {
    if let Some(out) = pool
        .try_exec_cached_any_endpoint(host.id, command, timeout)
        .await
    {
        return Ok(out);
    }
    let selection = select_endpoint(host, Some(Duration::from_millis(2500))).await;
    let ep = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;
    let (out, _fp) = pool
        .exec_on_host(
            host,
            ep.endpoint_id,
            &ep.address,
            ep.port,
            auth,
            command,
            timeout,
        )
        .await?;
    Ok(out)
}

fn attrs_to_entry(
    name: String,
    path: String,
    longname: Option<&str>,
    attrs: &SftpAttrs,
    symlink_target: Option<String>,
) -> RemoteFileEntry {
    let mode = attrs.permissions.unwrap_or(0o100644);
    let (owner, group) = match longname {
        Some(ln) => parse_owner_group_from_longname(ln, attrs.uid, attrs.gid),
        None => (
            attrs.uid.map(|u| u.to_string()).unwrap_or_else(|| "-".into()),
            attrs.gid.map(|g| g.to_string()).unwrap_or_else(|| "-".into()),
        ),
    };
    RemoteFileEntry {
        name,
        path,
        is_dir: attrs.is_dir(),
        is_symlink: attrs.is_symlink(),
        symlink_target,
        permissions: attrs.permissions_string(),
        mode,
        size_bytes: attrs.size.unwrap_or(0),
        modified_at: attrs.modified_datetime(),
        owner,
        group,
    }
}

pub async fn sftp_realpath(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<String> {
    let query = if path.trim().is_empty() { "." } else { path.trim() };
    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            sftp.realpath(query).await
        }),
        shell_fallback::shell_realpath(host, pool, auth, query).await
    )
}

pub async fn sftp_list_dir(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: Option<&str>,
) -> CoreResult<SftpListResult> {
    let requested = path
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .or_else(|| host.profile.work_dir.as_deref().map(str::trim).filter(|s| !s.is_empty()))
        .unwrap_or(".");
    let host_id = host.id;

    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            // Skip redundant SSH_FXP_REALPATH RTT when path is already clean & absolute.
            let is_clean_abs = requested.starts_with('/')
                && !requested.contains("/..")
                && !requested.ends_with("/..");
            let canonical = if is_clean_abs {
                normalize_remote_path(requested)
            } else {
                match sftp.realpath(requested).await {
                    Ok(p) => p,
                    Err(_) if requested != "." => sftp.realpath(".").await?,
                    Err(e) => return Err(e),
                }
            };

            let raw_items = sftp.list_dir(&canonical).await?;
            let mut entries = Vec::with_capacity(raw_items.len());
            for item in raw_items {
                let full_path = join_remote_path(&canonical, &item.filename);
                let mut is_dir = item.attrs.is_dir();
                let mut symlink_target = None;
                if item.attrs.is_symlink() {
                    symlink_target = sftp.readlink(&full_path).await.ok();
                    if let Ok(target_attrs) = sftp.stat(&full_path).await {
                        if target_attrs.is_dir() {
                            is_dir = true;
                        }
                    }
                }
                let mut entry = attrs_to_entry(
                    item.filename,
                    full_path,
                    Some(&item.longname),
                    &item.attrs,
                    symlink_target,
                );
                entry.is_dir = is_dir;
                entries.push(entry);
            }

            let mode_str = pool
                .sftp_transport_mode(host_id)
                .await
                .unwrap_or(SftpTransportMode::NativeSftp)
                .as_wire_str()
                .to_string();

            Ok(SftpListResult {
                host_id,
                path: canonical.clone(),
                canonical_path: canonical,
                entries,
                fetched_at: Utc::now(),
                transport_mode: mode_str,
            })
        }),
        shell_fallback::shell_list_dir(host, pool, auth, path).await
    )
}

pub async fn sftp_stat(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<SftpStatResult> {
    let norm = normalize_remote_path(path);
    let host_id = host.id;
    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            let attrs = sftp.lstat(&norm).await?;
            let symlink_target = if attrs.is_symlink() {
                sftp.readlink(&norm).await.ok()
            } else {
                None
            };
            let name = norm
                .rsplit('/')
                .next()
                .filter(|s| !s.is_empty())
                .unwrap_or("/")
                .to_string();
            Ok(SftpStatResult {
                host_id,
                entry: attrs_to_entry(name, norm.clone(), None, &attrs, symlink_target),
            })
        }),
        shell_fallback::shell_stat(host, pool, auth, &norm).await
    )
}

pub async fn sftp_mkdir(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<()> {
    let norm = normalize_remote_path(path);
    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            sftp.mkdir(&norm).await
        }),
        shell_fallback::shell_mkdir(host, pool, auth, &norm).await
    )
}

pub async fn sftp_create_file(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<()> {
    let norm = normalize_remote_path(path);
    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            let handle = sftp.open_write(&norm, false).await?;
            sftp.close(&handle).await
        }),
        shell_fallback::shell_create_file(host, pool, auth, &norm).await
    )
}

pub async fn sftp_rename(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    old_path: &str,
    new_path: &str,
) -> CoreResult<()> {
    let old_n = normalize_remote_path(old_path);
    let new_n = normalize_remote_path(new_path);
    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            sftp.rename(&old_n, &new_n).await
        }),
        shell_fallback::shell_rename(host, pool, auth, &old_n, &new_n).await
    )
}

pub async fn sftp_delete(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    paths: &[String],
) -> CoreResult<usize> {
    let normalized: Vec<String> = paths.iter().map(|p| normalize_remote_path(p)).collect();
    for norm in &normalized {
        if norm == "/" {
            return Err(CoreError::InvalidInput("refusing to delete root '/'".into()));
        }
    }
    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            let mut deleted = 0;
            for norm in &normalized {
                sftp.remove_recursive(norm).await?;
                deleted += 1;
            }
            Ok(deleted)
        }),
        shell_fallback::shell_delete(host, pool, auth, &normalized).await
    )
}

pub async fn sftp_chmod(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
    octal_mode: &str,
) -> CoreResult<String> {
    let clean = octal_mode.trim().trim_start_matches("0o").trim_start_matches('0');
    let parsed = u32::from_str_radix(if clean.is_empty() { "0" } else { clean }, 8)
        .map_err(|_| CoreError::InvalidInput(format!("invalid octal mode '{octal_mode}'")))?;
    if parsed > 0o7777 {
        return Err(CoreError::InvalidInput(format!(
            "mode '{octal_mode}' out of valid POSIX range"
        )));
    }
    let norm = normalize_remote_path(path);
    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            sftp.set_permissions(&norm, parsed).await?;
            let attrs = sftp.lstat(&norm).await.ok();
            Ok(attrs
                .map(|a| a.permissions_string())
                .unwrap_or_else(|| format_mode_permissions(0o100000 | parsed)))
        }),
        shell_fallback::shell_chmod(host, pool, auth, &norm, octal_mode).await
    )
}

pub async fn sftp_symlink(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    target_path: &str,
    link_path: &str,
) -> CoreResult<()> {
    let target = target_path.trim();
    let link = normalize_remote_path(link_path);
    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            sftp.symlink(target, &link).await
        }),
        shell_fallback::shell_symlink(host, pool, auth, target, &link).await
    )
}

pub async fn sftp_readlink(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<(String, String)> {
    let norm = normalize_remote_path(path);
    with_shell_fallback!(
        host,
        pool,
        run_pooled_sftp!(host, pool, auth, DEFAULT_SFTP_TIMEOUT, |sftp| {
            let target = sftp.readlink(&norm).await?;
            let resolved = sftp.realpath(&norm).await.unwrap_or_else(|_| target.clone());
            Ok((target, resolved))
        }),
        shell_fallback::shell_readlink(host, pool, auth, &norm).await
    )
}

pub async fn sftp_same_host_op(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    sources: &[String],
    target_dir: &str,
    operation: TransferOperation,
) -> CoreResult<usize> {
    let dst = normalize_remote_path(target_dir);
    let mut count = 0;
    match operation {
        TransferOperation::Move => {
            for src in sources {
                let norm_src = normalize_remote_path(src);
                let name = norm_src
                    .rsplit('/')
                    .next()
                    .ok_or_else(|| CoreError::InvalidInput("invalid source path".into()))?;
                let dst_path = join_remote_path(&dst, name);
                if norm_src != dst_path {
                    sftp_rename(host, pool, auth, &norm_src, &dst_path).await?;
                }
                count += 1;
            }
        }
        TransferOperation::Copy => {
            for src in sources {
                let norm_src = normalize_remote_path(src);
                let name = norm_src
                    .rsplit('/')
                    .next()
                    .ok_or_else(|| CoreError::InvalidInput("invalid source path".into()))?;
                let mut dst_path = join_remote_path(&dst, name);
                if norm_src == dst_path {
                    dst_path = join_remote_path(&dst, &duplicate_filename(name));
                }
                let cmd = format!(
                    "cp -a -- {} {}",
                    shell_escape(&norm_src),
                    shell_escape(&dst_path)
                );
                let out = exec_on_resolved_host(host, pool, auth, &cmd, Duration::from_secs(60)).await?;
                if out.exit_code.unwrap_or(1) != 0 {
                    return Err(CoreError::Ssh(format!(
                        "remote copy failed: {}",
                        out.stderr.trim()
                    )));
                }
                count += 1;
            }
        }
    }
    Ok(count)
}

pub async fn sftp_compress(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    paths: &[String],
    format: ArchiveFormat,
    archive_name: Option<&str>,
) -> CoreResult<SftpArchiveResult> {
    if paths.is_empty() {
        return Err(CoreError::InvalidInput("no paths specified to compress".into()));
    }
    let first = normalize_remote_path(&paths[0]);
    let parent = parent_remote_path(&first);
    let first_name = first.rsplit('/').next().unwrap_or("archive");
    let ext = match format {
        ArchiveFormat::TarGz => ".tar.gz",
        ArchiveFormat::Zip => ".zip",
    };
    let out_name = archive_name
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|s| {
            if s.ends_with(ext) {
                s.to_string()
            } else {
                format!("{s}{ext}")
            }
        })
        .unwrap_or_else(|| {
            if paths.len() == 1 {
                format!("{first_name}{ext}")
            } else {
                format!("archive_{}{ext}", Utc::now().format("%Y%m%d_%H%M%S"))
            }
        });
    let archive_path = join_remote_path(&parent, &out_name);

    let names: Vec<String> = paths
        .iter()
        .map(|p| {
            let norm = normalize_remote_path(p);
            norm.rsplit('/').next().unwrap_or(&norm).to_string()
        })
        .collect();
    let escaped_names = names
        .iter()
        .map(|n| shell_escape(n))
        .collect::<Vec<_>>()
        .join(" ");

    // Prefix with `./` instead of `--` so GNU tar, BSD/macOS tar, AND BusyBox tar (OpenWrt)
    // all work identically while still blocking leading-`-` option injection.
    let tar_names = names
        .iter()
        .map(|n| shell_escape(&format!("./{n}")))
        .collect::<Vec<_>>()
        .join(" ");

    let cmd = match format {
        ArchiveFormat::TarGz => format!(
            "cd {} && tar -czf {} {}",
            shell_escape(&parent),
            shell_escape(&out_name),
            tar_names
        ),
        ArchiveFormat::Zip => format!(
            "cd {} && zip -rq {} -- {}",
            shell_escape(&parent),
            shell_escape(&out_name),
            escaped_names
        ),
    };
    let out = exec_on_resolved_host(host, pool, auth, &cmd, Duration::from_secs(120)).await?;
    if out.exit_code.unwrap_or(1) != 0 {
        return Err(CoreError::Ssh(format!(
            "compress failed: {}",
            out.stderr.trim()
        )));
    }

    Ok(SftpArchiveResult {
        host_id: host.id,
        archive_path,
        target_dir: parent,
    })
}

pub async fn sftp_extract(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    archive_path: &str,
    dest_dir: Option<&str>,
) -> CoreResult<SftpArchiveResult> {
    let norm = normalize_remote_path(archive_path);
    let target_dir = dest_dir
        .map(normalize_remote_path)
        .unwrap_or_else(|| parent_remote_path(&norm));
    let lower = norm.to_lowercase();

    let cmd = if lower.ends_with(".zip") {
        format!(
            "mkdir -p {} && unzip -oq {} -d {}",
            shell_escape(&target_dir),
            shell_escape(&norm),
            shell_escape(&target_dir)
        )
    } else if lower.ends_with(".tar.gz") || lower.ends_with(".tgz") {
        format!(
            "mkdir -p {} && tar -xzf {} -C {}",
            shell_escape(&target_dir),
            shell_escape(&norm),
            shell_escape(&target_dir)
        )
    } else if lower.ends_with(".tar.xz") || lower.ends_with(".txz") {
        format!(
            "mkdir -p {} && tar -xJf {} -C {}",
            shell_escape(&target_dir),
            shell_escape(&norm),
            shell_escape(&target_dir)
        )
    } else if lower.ends_with(".tar.bz2") || lower.ends_with(".tbz2") {
        format!(
            "mkdir -p {} && tar -xjf {} -C {}",
            shell_escape(&target_dir),
            shell_escape(&norm),
            shell_escape(&target_dir)
        )
    } else if lower.ends_with(".tar") {
        format!(
            "mkdir -p {} && tar -xf {} -C {}",
            shell_escape(&target_dir),
            shell_escape(&norm),
            shell_escape(&target_dir)
        )
    } else if lower.ends_with(".gz") {
        format!("gunzip -fk {}", shell_escape(&norm))
    } else {
        return Err(CoreError::InvalidInput(format!(
            "unsupported archive format for '{norm}'"
        )));
    };

    let out = exec_on_resolved_host(host, pool, auth, &cmd, Duration::from_secs(120)).await?;
    if out.exit_code.unwrap_or(1) != 0 {
        return Err(CoreError::Ssh(format!(
            "extract failed: {}",
            out.stderr.trim()
        )));
    }

    Ok(SftpArchiveResult {
        host_id: host.id,
        archive_path: norm,
        target_dir,
    })
}

pub async fn sftp_search(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    root: &str,
    query: &str,
    use_regex: bool,
    max_results: usize,
) -> CoreResult<SftpSearchResult> {
    let norm_root = normalize_remote_path(root);
    let q = query.trim();
    if q.is_empty() {
        return Ok(SftpSearchResult {
            host_id: host.id,
            root: norm_root,
            query: String::new(),
            entries: Vec::new(),
            truncated: false,
        });
    }
    let limit = max_results.clamp(1, 300);

    // Portable POSIX find: works on GNU Linux, BusyBox, and BSD/macOS!
    let find_expr = if use_regex {
        // GNU find uses -regextype posix-extended; fallback gracefully to -E on BSD/macOS
        let pattern = format!(".*{q}.*");
        format!(
            "(find {} -maxdepth 6 -regextype posix-extended -iregex {} 2>/dev/null || find -E {} -maxdepth 6 -iregex {} 2>/dev/null)",
            shell_escape(&norm_root),
            shell_escape(&pattern),
            shell_escape(&norm_root),
            shell_escape(&pattern),
        )
    } else {
        let glob = if q.contains('*') || q.contains('?') {
            q.to_string()
        } else {
            format!("*{q}*")
        };
        format!(
            "find {} -maxdepth 6 -iname {} 2>/dev/null",
            shell_escape(&norm_root),
            shell_escape(&glob),
        )
    };

    // Emit path + type + size + mtime using portable stat/printf when available, else plain path.
    let cmd = format!(
        "{find_expr} | head -n {} | while IFS= read -r p; do [ -z \"$p\" ] && continue; if [ -L \"$p\" ]; then t=l; elif [ -d \"$p\" ]; then t=d; else t=f; fi; sz=$(stat -c '%s' \"$p\" 2>/dev/null || stat -f '%z' \"$p\" 2>/dev/null || echo 0); mt=$(stat -c '%Y' \"$p\" 2>/dev/null || stat -f '%m' \"$p\" 2>/dev/null || echo 0); printf '%s\\t%s\\t%s\\t%s\\n' \"$t\" \"$sz\" \"$mt\" \"$p\"; done",
        limit + 1
    );

    let out = exec_on_resolved_host(host, pool, auth, &cmd, Duration::from_secs(20)).await?;
    let mut entries = Vec::new();
    let mut truncated = false;

    for line in out.stdout.lines() {
        if entries.len() >= limit {
            truncated = true;
            break;
        }
        let mut parts = line.splitn(4, '\t');
        let kind = parts.next().unwrap_or("f");
        let size: u64 = parts.next().and_then(|s| s.parse().ok()).unwrap_or(0);
        let mtime_secs: i64 = parts.next().and_then(|s| s.parse().ok()).unwrap_or(0);
        let Some(raw_path) = parts.next() else { continue };
        let norm_path = normalize_remote_path(raw_path);
        if norm_path == norm_root {
            continue;
        }
        let name = norm_path
            .rsplit('/')
            .next()
            .unwrap_or(&norm_path)
            .to_string();
        let is_dir = kind == "d";
        let is_symlink = kind == "l";
        let mode = if is_dir { 0o040755 } else if is_symlink { 0o120777 } else { 0o100644 };
        entries.push(RemoteFileEntry {
            name,
            path: norm_path,
            is_dir,
            is_symlink,
            symlink_target: None,
            permissions: format_mode_permissions(mode),
            mode,
            size_bytes: if is_dir { 0 } else { size },
            modified_at: if mtime_secs > 0 {
                DateTime::from_timestamp(mtime_secs, 0)
            } else {
                None
            },
            owner: host.username.clone(),
            group: "-".into(),
        });
    }

    Ok(SftpSearchResult {
        host_id: host.id,
        root: norm_root,
        query: q.to_string(),
        entries,
        truncated,
    })
}

pub async fn sftp_dir_size(
    host: &Host,
    pool: &SshSessionPool,
    auth: &ResolvedAuth,
    path: &str,
) -> CoreResult<SftpDirSizeResult> {
    let norm = normalize_remote_path(path);
    let esc = shell_escape(&norm);
    // Portable GNU/BSD: try `du -sb` (exact bytes on GNU), fallback to `du -sk` * 1024 on macOS/BusyBox.
    let cmd = format!(
        "b=$(du -sb {esc} 2>/dev/null | awk '{{print $1}}'); if [ -z \"$b\" ]; then k=$(du -sk {esc} 2>/dev/null | awk '{{print $1}}'); b=$(( ${{k:-0}} * 1024 )); fi; c=$(find {esc} 2>/dev/null | wc -l | tr -d ' '); printf '%s\\t%s\\n' \"$b\" \"$c\""
    );
    let out = exec_on_resolved_host(host, pool, auth, &cmd, Duration::from_secs(30)).await?;
    let line = out.stdout.lines().next().unwrap_or("0\t0");
    let mut parts = line.split('\t');
    let total_bytes: u64 = parts.next().and_then(|s| s.trim().parse().ok()).unwrap_or(0);
    let file_count: Option<u64> = parts.next().and_then(|s| s.trim().parse().ok());
    Ok(SftpDirSizeResult {
        host_id: host.id,
        path: norm,
        total_bytes,
        file_count,
    })
}

fn duplicate_filename(name: &str) -> String {
    if let Some((stem, ext)) = name.rsplit_once('.') {
        if !stem.is_empty() {
            return format!("{stem}_copy.{ext}");
        }
    }
    format!("{name}_copy")
}
