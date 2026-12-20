use clap::{Args, Subcommand};
use portico_core::AppPaths;
use portico_protocol::{
    ArchiveFormat, SftpArchiveResult, SftpDirSizeResult, SftpListResult, SftpSearchResult,
    SftpStatResult,
};
use serde_json::{Value, json};

use crate::client::{CliError, CliResult, IpcClient};
use crate::output::print_json;

#[derive(Debug, Args)]
pub struct FsArgs {
    #[command(subcommand)]
    pub command: FsCommand,
}

#[derive(Debug, Subcommand)]
pub enum FsCommand {
    /// List remote directory entries (e.g. `portico fs ls go2:/opt/dog_ws`)
    Ls {
        /// Remote target as `<host>` or `<host>:<path>`
        target: String,
        /// Show hidden dotfiles
        #[arg(short = 'a', long)]
        all: bool,
    },
    /// Show detailed stat metadata of a remote path
    Stat { target: String },
    /// Create a remote directory
    Mkdir { target: String },
    /// Create an empty remote file
    Touch { target: String },
    /// Rename or move a remote file/directory on the same host
    Mv {
        /// Source as `<host>:<path>`
        source: String,
        /// Destination path on the same host
        dest_path: String,
    },
    /// Delete one or more remote paths (recursive for directories)
    Rm {
        /// Host name or ID
        host: String,
        /// Remote paths to remove
        #[arg(required = true)]
        paths: Vec<String>,
    },
    /// Update POSIX permissions (e.g. `portico fs chmod 755 go2:/opt/run.sh`)
    Chmod { mode: String, target: String },
    /// Create a symbolic link on a remote host
    Ln {
        /// Existing target path the symlink points to
        target_path: String,
        /// Symlink location as `<host>:<link_path>`
        link: String,
    },
    /// Recursively search remote filenames (`--regex` for regex matching)
    Find {
        /// Root as `<host>` or `<host>:<dir>`
        root: String,
        /// Filename substring, glob, or regex
        query: String,
        #[arg(long)]
        regex: bool,
    },
    /// Compute total disk usage of a remote file or directory (`du`)
    Du { target: String },
    /// Compress remote file(s)/folder(s) into `.tar.gz` or `.zip`
    Pack {
        /// Host name or ID
        host: String,
        /// Remote paths to include
        #[arg(required = true)]
        paths: Vec<String>,
        /// Archive format: `tar.gz` (default) or `zip`
        #[arg(long, default_value = "tar.gz")]
        format: String,
        /// Optional archive file name
        #[arg(long)]
        name: Option<String>,
    },
    /// Extract a remote `.tar.gz`/`.tgz`/`.tar`/`.zip` archive
    Unpack {
        /// Remote archive as `<host>:<archive_path>`
        archive: String,
        /// Optional destination directory
        #[arg(long)]
        dest: Option<String>,
    },
}

pub async fn run(args: FsArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    match args.command {
        FsCommand::Ls { target, all } => {
            let (host, path) = split_host_optional_path(&target);
            let res: SftpListResult = client
                .call("sftp.list", json!({ "host": host, "path": path }))
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!("{} ({} items):", res.canonical_path, res.entries.len());
                for e in &res.entries {
                    if !all && e.name.starts_with('.') {
                        continue;
                    }
                    let link = e
                        .symlink_target
                        .as_deref()
                        .map(|t| format!(" -> {t}"))
                        .unwrap_or_default();
                    let sz = if e.is_dir {
                        "-".to_string()
                    } else {
                        human_bytes(e.size_bytes)
                    };
                    println!(
                        "  {:<10} {:>9}  {}{}",
                        e.permissions, sz, e.name, link
                    );
                }
            }
        }
        FsCommand::Stat { target } => {
            let (host, path) = split_host_required_path(&target)?;
            let res: SftpStatResult = client
                .call("sftp.stat", json!({ "host": host, "path": path }))
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                let e = &res.entry;
                println!("Path:        {}", e.path);
                println!("Permissions: {} (0{:o})", e.permissions, e.mode & 0o7777);
                println!("Size:        {} ({} bytes)", human_bytes(e.size_bytes), e.size_bytes);
                if let Some(t) = &e.symlink_target {
                    println!("Symlink:     -> {t}");
                }
                if let Some(mt) = e.modified_at {
                    println!("Modified:    {}", mt.to_rfc3339());
                }
            }
        }
        FsCommand::Mkdir { target } => {
            let (host, path) = split_host_required_path(&target)?;
            let res: Value = client
                .call("sftp.mkdir", json!({ "host": host, "path": path }))
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!("Created directory {host}:{path}");
            }
        }
        FsCommand::Touch { target } => {
            let (host, path) = split_host_required_path(&target)?;
            let res: Value = client
                .call("sftp.create_file", json!({ "host": host, "path": path }))
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!("Created file {host}:{path}");
            }
        }
        FsCommand::Mv { source, dest_path } => {
            let (host, old_path) = split_host_required_path(&source)?;
            let res: Value = client
                .call(
                    "sftp.rename",
                    json!({ "host": host, "old_path": old_path, "new_path": dest_path }),
                )
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!("Moved {host}:{old_path} -> {dest_path}");
            }
        }
        FsCommand::Rm { host, paths: targets } => {
            let res: Value = client
                .call("sftp.delete", json!({ "host": host, "paths": targets }))
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!("Deleted {} path(s) on {host}", targets.len());
            }
        }
        FsCommand::Chmod { mode, target } => {
            let (host, path) = split_host_required_path(&target)?;
            let res: Value = client
                .call("sftp.chmod", json!({ "host": host, "path": path, "mode": mode }))
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                let perms = res.get("permissions").and_then(|v| v.as_str()).unwrap_or(&mode);
                println!("Updated permissions on {host}:{path} -> {perms}");
            }
        }
        FsCommand::Ln { target_path, link } => {
            let (host, link_path) = split_host_required_path(&link)?;
            let res: Value = client
                .call(
                    "sftp.symlink",
                    json!({ "host": host, "target_path": target_path, "link_path": link_path }),
                )
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!("Created symlink {host}:{link_path} -> {target_path}");
            }
        }
        FsCommand::Find { root, query, regex } => {
            let (host, dir) = split_host_optional_path(&root);
            let res: SftpSearchResult = client
                .call(
                    "sftp.search",
                    json!({
                        "host": host,
                        "root": dir.unwrap_or("/"),
                        "query": query,
                        "use_regex": regex,
                        "max_results": 200
                    }),
                )
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                for e in &res.entries {
                    println!(
                        "{:<10} {:>9}  {}",
                        e.permissions,
                        if e.is_dir { "-".into() } else { human_bytes(e.size_bytes) },
                        e.path
                    );
                }
                if res.truncated {
                    println!("... results truncated at {}", res.entries.len());
                }
            }
        }
        FsCommand::Du { target } => {
            let (host, path) = split_host_required_path(&target)?;
            let res: SftpDirSizeResult = client
                .call("sftp.dir_size", json!({ "host": host, "path": path }))
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                let count_hint = res
                    .file_count
                    .map(|c| format!(" ({c} entries)"))
                    .unwrap_or_default();
                println!(
                    "{}:{}  {}{}",
                    host,
                    res.path,
                    human_bytes(res.total_bytes),
                    count_hint
                );
            }
        }
        FsCommand::Pack {
            host,
            paths: targets,
            format,
            name,
        } => {
            let fmt = match format.to_lowercase().as_str() {
                "zip" => ArchiveFormat::Zip,
                _ => ArchiveFormat::TarGz,
            };
            let res: SftpArchiveResult = client
                .call(
                    "sftp.compress",
                    json!({
                        "host": host,
                        "paths": targets,
                        "format": fmt,
                        "archive_name": name
                    }),
                )
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!("Packed archive: {host}:{}", res.archive_path);
            }
        }
        FsCommand::Unpack { archive, dest } => {
            let (host, archive_path) = split_host_required_path(&archive)?;
            let res: SftpArchiveResult = client
                .call(
                    "sftp.extract",
                    json!({
                        "host": host,
                        "archive_path": archive_path,
                        "dest_dir": dest
                    }),
                )
                .await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!("Extracted {host}:{} -> {}", res.archive_path, res.target_dir);
            }
        }
    }
    Ok(())
}

pub fn split_host_optional_path(spec: &str) -> (&str, Option<&str>) {
    match spec.split_once(':') {
        Some((host, path)) if !host.is_empty() && !path.is_empty() => (host, Some(path)),
        Some((host, _)) if !host.is_empty() => (host, None),
        _ => (spec, None),
    }
}

pub fn split_host_required_path(spec: &str) -> CliResult<(&str, &str)> {
    match spec.split_once(':') {
        Some((host, path)) if !host.is_empty() && !path.is_empty() => Ok((host, path)),
        _ => Err(CliError::Message(format!(
            "expected `<host>:<path>`, got '{spec}'"
        ))),
    }
}

pub fn human_bytes(bytes: u64) -> String {
    const GB: f64 = 1024.0 * 1024.0 * 1024.0;
    const MB: f64 = 1024.0 * 1024.0;
    const KB: f64 = 1024.0;
    let v = bytes as f64;
    if v >= GB {
        format!("{:.2} GB", v / GB)
    } else if v >= MB {
        format!("{:.1} MB", v / MB)
    } else if v >= KB {
        format!("{:.1} KB", v / KB)
    } else {
        format!("{bytes} B")
    }
}
