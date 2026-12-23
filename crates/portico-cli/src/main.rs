use std::path::PathBuf;

use clap::{Parser, Subcommand};
use portico_core::AppPaths;

mod client;
mod commands;
mod output;
#[cfg(test)]
mod cli_tests;

#[derive(Debug, Parser)]
#[command(
    name = "pssh",
    version,
    about = "Portico (pssh) — lightweight native SSH control plane & remote operations CLI"
)]
pub struct Cli {
    /// Output machine-readable JSON (ideal for scripts and agents)
    #[arg(long, global = true)]
    pub json: bool,

    /// Emit pretty-printed JSON for top-level remote operation commands
    #[arg(long, global = true)]
    pub pretty: bool,

    /// Override Portico data directory
    #[arg(long, global = true, env = "PORTICO_DATA_DIR")]
    pub data_dir: Option<PathBuf>,

    /// Override local IPC socket / named pipe endpoint
    #[arg(long, global = true, env = "PORTICO_SOCKET")]
    pub socket: Option<String>,

    #[command(subcommand)]
    pub command: Command,
}

#[derive(Debug, Subcommand)]
pub enum Command {
    /// Manage the local porticod control-plane daemon
    Daemon(commands::daemon::DaemonArgs),
    /// Manage hosts, multi-endpoints, SSH config imports, and host profiles
    Host(commands::host::HostArgs),
    /// Manage the local encrypted credential vault
    Vault(commands::vault::VaultArgs),
    /// Connect to a host (inline or via external native terminal) with zero-disk credential injection
    Connect(commands::connect::ConnectArgs),
    /// Probe all candidate endpoints for a host and report RTT / diagnostics
    Probe(commands::connect::ProbeArgs),
    /// Fetch live read-only hardware, GPU/Jetson, and Docker status snapshots
    Status(commands::connect::StatusArgs),
    /// Inspect running/starting services and boot/login auto-start service lists on a host
    Services(commands::connect::ServicesArgs),
    /// First-time password login -> auto-generate, deploy, and verify a per-host Ed25519 key
    EnrollKey(commands::connect::EnrollKeyArgs),
    /// First-class remote operations (`exec`/`x`, `overview`/`ov`, `inspect`, `service`, `run`, `open`, ...)
    #[command(flatten)]
    Remote(commands::ai::RemoteAction),
    /// Legacy alias namespace for remote operations (prefer top-level commands like `pssh exec`)
    #[command(hide = true)]
    Ai(commands::ai::AiArgs),
    /// Run a standard stdio MCP (Model Context Protocol) server backed by porticod
    Mcp(commands::mcp::McpArgs),
    /// Manage user-defined atomic commands, composed playbooks, and safety policy rules
    Cmd(commands::cmd::CmdArgs),
    /// Manage scoped 3D safety policy rules (`add`, `list`, `remove` with `--scope` and `--effect`)
    Policy(commands::policy::PolicyArgs),
    /// Inspect and emergency-revoke active Just-In-Time (JIT) L2 approval exemptions
    Jit(commands::policy::JitArgs),
    /// Review, approve, watch, or reject pending AI command approval requests
    Approval(commands::cmd::ApprovalArgs),
    /// Auto-detect local AI agents and incrementally install/uninstall Portico SKILL.md & MCP
    Agent(commands::agent::AgentArgs),
    /// View local-first daily runtime telemetry, SSH pool reuse, latency, and AI token savings
    Stats(commands::stats::StatsArgs),
    /// Inspect sanitized local structured logs or export a diagnostic bundle
    Diag(commands::stats::DiagArgs),
    /// Remote SFTP file operations (ls, stat, mkdir, mv, rm, chmod, ln, find, du, pack, unpack)
    Fs(commands::fs::FsArgs),
    /// Copy or move files between local and remote hosts, or directly server-to-server
    Cp(commands::cp::CpArgs),
    /// Inspect, pause, resume, or cancel background resumable transfers
    Transfer(commands::cp::TransferArgs),
    /// Manage persisted SSH port-forwarding rules (`-L`, `-R`, `-D` SOCKS5)
    Tunnel(commands::tunnel::TunnelArgs),
    /// Internal SSH_ASKPASS callback helper (reads PORTICO_ASKPASS_TOKEN)
    #[command(hide = true)]
    Askpass,
}

#[tokio::main]
async fn main() {
    // When invoked directly by OpenSSH as SSH_ASKPASS, bypass normal CLI arg parsing.
    if std::env::var("PORTICO_ASKPASS_TOKEN").is_ok()
        && std::env::args().nth(1).map(|a| a.contains("password") || a.contains("passphrase")).unwrap_or(false)
    {
        if let Ok(paths) = AppPaths::resolve(None, std::env::var("PORTICO_SOCKET").ok()) {
            if commands::connect::run_askpass(&paths).await.is_ok() {
                return;
            }
        }
        std::process::exit(1);
    }

    let cli = Cli::parse();
    let json = cli.json;
    let pretty = cli.pretty;

    let result = async {
        let paths = AppPaths::resolve(cli.data_dir, cli.socket)?;
        match cli.command {
            Command::Daemon(args) => commands::daemon::run(args, &paths, json).await,
            Command::Host(args) => commands::host::run(args, &paths, json).await,
            Command::Vault(args) => commands::vault::run(args, &paths, json).await,
            Command::Connect(args) => commands::connect::run_connect(args, &paths, json).await,
            Command::Probe(args) => commands::connect::run_probe(args, &paths, json).await,
            Command::Status(args) => commands::connect::run_status(args, &paths, json).await,
            Command::Services(args) => commands::connect::run_services(args, &paths, json).await,
            Command::EnrollKey(args) => commands::connect::run_enroll_key(args, &paths, json).await,
            Command::Remote(action) => commands::ai::run_remote(action, pretty, &paths, json).await,
            Command::Ai(args) => commands::ai::run(args, &paths, json).await,
            Command::Mcp(args) => commands::mcp::run(args, &paths).await,
            Command::Cmd(args) => commands::cmd::run_cmd(args, &paths, json).await,
            Command::Policy(args) => commands::policy::run_policy(args, &paths, json).await,
            Command::Jit(args) => commands::policy::run_jit(args, &paths, json).await,
            Command::Approval(args) => commands::cmd::run_approval(args, &paths, json).await,
            Command::Agent(args) => commands::agent::run(args, json).await,
            Command::Stats(args) => commands::stats::run_stats(args, &paths, json).await,
            Command::Diag(args) => commands::stats::run_diag(args, &paths, json).await,
            Command::Fs(args) => commands::fs::run(args, &paths, json).await,
            Command::Cp(args) => commands::cp::run_cp(args, &paths, json).await,
            Command::Transfer(args) => commands::cp::run_transfer(args, &paths, json).await,
            Command::Tunnel(args) => commands::tunnel::run(args, &paths, json).await,
            Command::Askpass => commands::connect::run_askpass(&paths).await,
        }
    }
    .await;

    if let Err(err) = result {
        if let client::CliError::SilentExit(code) = err {
            std::process::exit(code);
        }
        if json {
            let payload = serde_json::json!({ "error": err.to_string() });
            eprintln!("{payload}");
        } else {
            eprintln!("error: {err}");
        }
        std::process::exit(1);
    }
}
