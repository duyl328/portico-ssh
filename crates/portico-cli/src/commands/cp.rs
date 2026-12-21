use std::io::IsTerminal;
use std::path::{Path, PathBuf};
use std::time::Duration;

use clap::{Args, Subcommand};
use portico_core::AppPaths;
use portico_protocol::{
    TransferConflictPolicy, TransferJob, TransferMode, TransferOperation, TransferStatus,
};
use serde_json::{Value, json};

use crate::client::{CliError, CliResult, IpcClient};
use crate::commands::fs::human_bytes;
use crate::output::print_json;

#[derive(Debug, Args)]
pub struct CpArgs {
    /// Source path (`./local` or `<host>:<remote_path>`)
    pub source: String,
    /// Destination directory (`./local_dir` or `<host>:<remote_dir>`)
    pub destination: String,
    /// Move instead of copy (deletes source after verified completion)
    #[arg(long = "move")]
    pub move_file: bool,
    /// Force local memory stream relay instead of direct server-to-server transfer
    #[arg(long)]
    pub relay_only: bool,
    /// Conflict strategy: overwrite, skip, rename
    #[arg(long, default_value = "overwrite")]
    pub conflict: String,
    /// Exclude filename/directory patterns when uploading a directory (repeatable, e.g. `--exclude __pycache__ --exclude '*.pyc'`)
    #[arg(long = "exclude")]
    pub exclude: Vec<String>,
    /// Return immediately after enqueuing in background porticod without waiting
    #[arg(long = "async")]
    pub detach: bool,
}

#[derive(Debug, Args)]
pub struct TransferArgs {
    #[command(subcommand)]
    pub command: TransferCommand,
}

#[derive(Debug, Subcommand)]
pub enum TransferCommand {
    /// List active, paused, and recent background transfers
    List,
    /// Pause an active resumable transfer (preserves .portico.part)
    Pause { id: String },
    /// Resume a paused or failed transfer from its saved byte offset
    Resume { id: String },
    /// Cancel a transfer and clean up temporary .portico.part files
    Cancel { id: String },
    /// Clear completed/cancelled/failed transfers from the queue
    Clear,
}

pub async fn run_cp(args: CpArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    let conflict = match args.conflict.to_lowercase().as_str() {
        "skip" => TransferConflictPolicy::Skip,
        "rename" => TransferConflictPolicy::Rename,
        _ => TransferConflictPolicy::Overwrite,
    };
    let op = if args.move_file {
        TransferOperation::Move
    } else {
        TransferOperation::Copy
    };

    let src_remote = parse_remote_spec(&args.source);
    let dst_remote = parse_remote_spec(&args.destination);

    let job: TransferJob = match (src_remote, dst_remote) {
        (None, Some((dst_host, dst_dir))) => {
            let abs = std::fs::canonicalize(&args.source)
                .map_err(|_| CliError::Message(format!("local path not found: {}", args.source)))?;
            let scp_semantics = abs.is_file()
                && !dst_dir.ends_with('/')
                && !dst_dir.ends_with('\\');
            client
                .call(
                    "transfer.upload",
                    json!({
                        "host": dst_host,
                        "local_path": abs.to_string_lossy(),
                        "remote_dir": dst_dir,
                        "conflict_policy": conflict,
                        "exclude": args.exclude,
                        "scp_semantics": scp_semantics
                    }),
                )
                .await?
        }
        (Some((src_host, src_path)), None) => {
            let dest_path = Path::new(&args.destination);
            let explicit_dir = args.destination.ends_with('/') || args.destination.ends_with('\\');
            let scp_semantics = !dest_path.is_dir() && !explicit_dir;
            let local_target: PathBuf = if dest_path.exists() {
                std::fs::canonicalize(dest_path)?
            } else if dest_path.is_absolute() {
                if explicit_dir {
                    std::fs::create_dir_all(dest_path)?;
                }
                dest_path.to_path_buf()
            } else {
                let joined = std::env::current_dir()?.join(dest_path);
                if explicit_dir {
                    std::fs::create_dir_all(&joined)?;
                }
                joined
            };
            client
                .call(
                    "transfer.download",
                    json!({
                        "host": src_host,
                        "remote_path": src_path,
                        "local_dir": local_target.to_string_lossy(),
                        "conflict_policy": conflict,
                        "scp_semantics": scp_semantics
                    }),
                )
                .await?
        }
        (Some((src_host, src_path)), Some((dst_host, dst_dir))) => {
            if src_host == dst_host {
                let res: Value = client
                    .call(
                        "transfer.same_host",
                        json!({
                            "host": src_host,
                            "sources": [src_path],
                            "target_dir": dst_dir,
                            "operation": op
                        }),
                    )
                    .await?;
                if json_out {
                    print_json(&res)?;
                } else {
                    println!(
                        "{} {src_host}:{src_path} -> {dst_dir}",
                        if args.move_file { "Moved" } else { "Copied" }
                    );
                }
                return Ok(());
            }
            client
                .call(
                    "transfer.cross_host",
                    json!({
                        "source_host": src_host,
                        "source_path": src_path,
                        "target_host": dst_host,
                        "target_dir": dst_dir,
                        "operation": op,
                        "conflict_policy": conflict,
                        "direct_preferred": !args.relay_only
                    }),
                )
                .await?
        }
        (None, None) => {
            return Err(CliError::Message(
                "at least one of source or destination must be remote (`<host>:<path>`)".into(),
            ));
        }
    };

    if args.detach {
        if json_out {
            print_json(&job)?;
        } else {
            println!("Enqueued transfer {} ({} -> {})", job.id, job.source_label, job.target_label);
        }
        return Ok(());
    }

    // Stream live progress until completion/pause/error
    let interactive_tty = std::io::stderr().is_terminal();
    let mut latest = job;
    loop {
        match &latest.status {
            TransferStatus::Completed => {
                if json_out {
                    print_json(&latest)?;
                } else {
                    let mode = format_mode(latest.mode);
                    if interactive_tty {
                        println!(
                            "\rDone [{}]: {} ({}) -> {}                    ",
                            mode,
                            latest.file_name,
                            human_bytes(latest.total_bytes),
                            latest.target_path
                        );
                    } else {
                        println!(
                            "Done [{}]: {} ({}) -> {}",
                            mode,
                            latest.file_name,
                            human_bytes(latest.total_bytes),
                            latest.target_path
                        );
                    }
                }
                return Ok(());
            }
            TransferStatus::Failed { message } => {
                return Err(CliError::Message(format!("transfer failed: {message}")));
            }
            TransferStatus::Cancelled => {
                return Err(CliError::Message("transfer cancelled".into()));
            }
            TransferStatus::Paused => {
                if json_out {
                    print_json(&latest)?;
                } else {
                    println!(
                        "\nPaused transfer {} at {}. Resume with `portico transfer resume {}`",
                        latest.id,
                        human_bytes(latest.completed_bytes),
                        latest.id
                    );
                }
                return Ok(());
            }
            TransferStatus::Queued | TransferStatus::Running => {
                if !json_out && interactive_tty {
                    let pct = if latest.total_bytes > 0 {
                        (latest.completed_bytes as f64 / latest.total_bytes as f64) * 100.0
                    } else {
                        0.0
                    };
                    eprint!(
                        "\r[{}] {} {:5.1}% ({} / {}) {:.1} MB/s   ",
                        format_mode(latest.mode),
                        latest.file_name,
                        pct,
                        human_bytes(latest.completed_bytes),
                        human_bytes(latest.total_bytes),
                        latest.speed_bytes_per_sec / 1_000_000.0
                    );
                }
                tokio::time::sleep(Duration::from_millis(300)).await;
                latest = client
                    .call("transfer.get", json!({ "id": latest.id }))
                    .await?;
            }
        }
    }
}

pub async fn run_transfer(args: TransferArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    match args.command {
        TransferCommand::List => {
            let jobs: Vec<TransferJob> = client.call("transfer.list", json!({})).await?;
            if json_out {
                print_json(&jobs)?;
            } else if jobs.is_empty() {
                println!("No active or recent transfers.");
            } else {
                for j in &jobs {
                    let pct = if j.total_bytes > 0 {
                        (j.completed_bytes as f64 / j.total_bytes as f64) * 100.0
                    } else {
                        0.0
                    };
                    println!(
                        "{}  [{:<12}] {:5.1}%  {} ({} -> {})  {:?}",
                        j.id,
                        format_mode(j.mode),
                        pct,
                        j.file_name,
                        j.source_label,
                        j.target_label,
                        j.status
                    );
                }
            }
        }
        TransferCommand::Pause { id } => {
            let job: TransferJob = client.call("transfer.pause", json!({ "id": id })).await?;
            if json_out { print_json(&job)?; } else { println!("Paused {}", job.id); }
        }
        TransferCommand::Resume { id } => {
            let job: TransferJob = client.call("transfer.resume", json!({ "id": id })).await?;
            if json_out { print_json(&job)?; } else { println!("Resumed {}", job.id); }
        }
        TransferCommand::Cancel { id } => {
            let job: TransferJob = client.call("transfer.cancel", json!({ "id": id })).await?;
            if json_out { print_json(&job)?; } else { println!("Cancelled {}", job.id); }
        }
        TransferCommand::Clear => {
            let res: Value = client.call("transfer.clear_finished", json!({})).await?;
            if json_out { print_json(&res)?; } else { println!("Cleared finished transfers."); }
        }
    }
    Ok(())
}

fn parse_remote_spec(raw: &str) -> Option<(&str, &str)> {
    // Treat local paths (`./`, `/`, `~/`) or existing local files as local, not remote `<host>:<path>`.
    if raw.starts_with('/') || raw.starts_with("./") || raw.starts_with("../") || raw.starts_with('~') {
        return None;
    }
    let (host, path) = raw.split_once(':')?;
    if host.is_empty() || path.is_empty() || host.len() == 1 {
        return None;
    }
    Some((host, path))
}

fn format_mode(mode: TransferMode) -> &'static str {
    match mode {
        TransferMode::Sftp => "SFTP",
        TransferMode::DirectServerToServer => "DIRECT",
        TransferMode::LocalStreamRelay => "STREAM-RELAY",
    }
}
