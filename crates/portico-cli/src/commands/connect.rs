use std::process::Command;

use clap::{Args, ValueEnum};
use portico_core::AppPaths;
use portico_protocol::{
    ConnectPlan, EndpointSelection, EnrollKeyInput, EnrollKeyResult, HostServicesFilter,
    HostServicesReport, HostSnapshot, LaunchTerminalInput, LaunchTerminalResult, TerminalApp,
};
use serde_json::json;

use crate::client::{CliError, CliResult, IpcClient};
use crate::output::{
    print_endpoint_selection, print_json, print_services_report, print_snapshot,
    print_snapshots_table,
};

#[derive(Debug, Clone, Copy, ValueEnum)]
pub enum TerminalChoice {
    Auto,
    System,
    Ghostty,
    Iterm2,
    Kitty,
    Warp,
    Wt,
}

impl From<TerminalChoice> for TerminalApp {
    fn from(value: TerminalChoice) -> Self {
        match value {
            TerminalChoice::Auto => TerminalApp::Auto,
            TerminalChoice::System => TerminalApp::SystemDefault,
            TerminalChoice::Ghostty => TerminalApp::Ghostty,
            TerminalChoice::Iterm2 => TerminalApp::ITerm2,
            TerminalChoice::Kitty => TerminalApp::Kitty,
            TerminalChoice::Warp => TerminalApp::Warp,
            TerminalChoice::Wt => TerminalApp::WindowsTerminal,
        }
    }
}

#[derive(Debug, Args)]
pub struct ConnectArgs {
    /// Host UUID, name, or alias
    pub host: String,
    /// Open in an external native terminal instead of attaching inline in the current terminal
    #[arg(long)]
    pub external: bool,
    /// Preferred external terminal app (when --external is set)
    #[arg(long, value_enum, default_value_t = TerminalChoice::Auto)]
    pub terminal: TerminalChoice,
    /// Initial remote working directory
    #[arg(long)]
    pub dir: Option<String>,
    /// Remote command to run interactively
    #[arg(long)]
    pub cmd: Option<String>,
}

#[derive(Debug, Args)]
pub struct ProbeArgs {
    /// Host UUID, name, or alias
    pub host: String,
}

#[derive(Debug, Args)]
pub struct StatusArgs {
    /// Optional host UUID, name, or alias (omit to probe all enabled hosts)
    pub host: Option<String>,
}

#[derive(Debug, Clone, Copy, ValueEnum)]
pub enum ServiceModeChoice {
    All,
    Active,
    Starting,
    Autostart,
}

impl From<ServiceModeChoice> for HostServicesFilter {
    fn from(value: ServiceModeChoice) -> Self {
        match value {
            ServiceModeChoice::All => HostServicesFilter::All,
            ServiceModeChoice::Active => HostServicesFilter::Active,
            ServiceModeChoice::Starting => HostServicesFilter::Starting,
            ServiceModeChoice::Autostart => HostServicesFilter::Autostart,
        }
    }
}

#[derive(Debug, Args)]
pub struct ServicesArgs {
    /// Host UUID, name, or alias
    pub host: String,
    /// Filter mode: all, active (running/starting/failed), starting (starting/failed), autostart
    #[arg(long, value_enum, default_value_t = ServiceModeChoice::All)]
    pub mode: ServiceModeChoice,
    /// Shorthand for --mode starting (detect services currently starting / activating / failed)
    #[arg(long)]
    pub starting: bool,
    /// Shorthand for --mode autostart (list boot/login auto-start services)
    #[arg(long)]
    pub autostart: bool,
    /// Include low-level OS built-in services (systemd-*, com.apple.*, core Windows)
    #[arg(long)]
    pub include_system: bool,
    /// Optional substring filter on service name, description, or command
    #[arg(long, short = 'q')]
    pub query: Option<String>,
}

#[derive(Debug, Args)]
pub struct EnrollKeyArgs {
    /// Host UUID, name, or alias
    pub host: String,
    /// Optional name for the generated Ed25519 key in the vault
    #[arg(long)]
    pub key_name: Option<String>,
    /// Initial login password (omit to enter interactively)
    #[arg(long, env = "PORTICO_ENROLL_PASSWORD")]
    pub password: Option<String>,
    /// Trust a newly observed host fingerprint
    #[arg(long, default_value_t = true)]
    pub trust_new_fingerprint: bool,
}

pub async fn run_connect(args: ConnectArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());

    if args.external {
        let input = LaunchTerminalInput {
            host: args.host,
            terminal: args.terminal.into(),
            remote_command: args.cmd,
            working_dir: args.dir,
        };
        let res: LaunchTerminalResult = client
            .call("host.launch_terminal", serde_json::to_value(input)?)
            .await?;
        if json_out {
            print_json(&res)?;
        } else {
            println!(
                "Launched {} -> {} via {} ({}, {}ms)",
                res.terminal_used,
                res.host_name,
                res.endpoint_label,
                res.endpoint_address,
                res.rtt_ms
            );
        }
        return Ok(());
    }

    let plan: ConnectPlan = client
        .call(
            "host.connect_plan",
            json!({
                "host": args.host,
                "working_dir": args.dir,
                "remote_command": args.cmd,
            }),
        )
        .await?;

    if json_out {
        print_json(&plan)?;
        return Ok(());
    }

    println!(
        "Connecting to {} via {} ({}:{}, {}ms)...",
        plan.host_name,
        plan.endpoint.label,
        plan.endpoint.address,
        plan.endpoint.port,
        plan.endpoint.rtt_ms.unwrap_or(0)
    );

    let mut cmd = Command::new("ssh");
    cmd.args(&plan.ssh_args);

    if let Some(ref sock) = plan.agent_socket {
        cmd.env("SSH_AUTH_SOCK", sock);
    }
    if let Some(ref token) = plan.askpass_token {
        let exe = std::env::current_exe().unwrap_or_else(|_| "portico".into());
        cmd.env("PORTICO_ASKPASS_TOKEN", token);
        cmd.env("PORTICO_DATA_DIR", paths.data_dir());
        cmd.env("PORTICO_SOCKET", paths.ipc_endpoint());
        cmd.env("SSH_ASKPASS", exe);
        cmd.env("SSH_ASKPASS_REQUIRE", "force");
        cmd.env("DISPLAY", "portico:0");
    }

    let status = cmd.status()?;
    if !status.success() {
        std::process::exit(status.code().unwrap_or(1));
    }
    Ok(())
}

pub async fn run_probe(args: ProbeArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    let selection: EndpointSelection = client
        .call("host.probe_endpoints", json!({ "host": args.host }))
        .await?;
    if json_out {
        print_json(&selection)?;
    } else {
        print_endpoint_selection(&selection);
    }
    Ok(())
}

pub async fn run_status(args: StatusArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    if let Some(host) = args.host {
        let snap: HostSnapshot = client
            .call("host.snapshot", json!({ "host": host }))
            .await?;
        if json_out {
            print_json(&snap)?;
        } else {
            print_snapshot(&snap);
        }
    } else {
        let snaps: Vec<HostSnapshot> = client.call("host.probe_all", json!({})).await?;
        if json_out {
            print_json(&snaps)?;
        } else {
            print_snapshots_table(&snaps);
        }
    }
    Ok(())
}

pub async fn run_services(args: ServicesArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    let mode: HostServicesFilter = if args.starting {
        HostServicesFilter::Starting
    } else if args.autostart {
        HostServicesFilter::Autostart
    } else {
        args.mode.into()
    };
    let report: HostServicesReport = client
        .call(
            "host.services",
            json!({
                "host": args.host,
                "mode": mode,
                "include_system": args.include_system,
                "query": args.query,
            }),
        )
        .await?;
    if json_out {
        print_json(&report)?;
    } else {
        print_services_report(&report, mode);
    }
    Ok(())
}

pub async fn run_enroll_key(args: EnrollKeyArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let password = match args.password {
        Some(pw) => pw,
        None => rpassword::prompt_password(format!("SSH password for {}: ", args.host))
            .map_err(|e| CliError::Message(format!("failed to read password: {e}")))?,
    };
    let client = IpcClient::new(paths.ipc_endpoint());
    let input = EnrollKeyInput {
        host: args.host,
        password,
        key_name: args.key_name,
        trust_new_fingerprint: args.trust_new_fingerprint,
    };
    let res: EnrollKeyResult = client
        .call("host.enroll_key", serde_json::to_value(input)?)
        .await?;
    if json_out {
        print_json(&res)?;
    } else {
        println!(
            "Enrolled & verified Ed25519 key '{}' on '{}'.",
            res.secret_name, res.host_name
        );
        println!("  Secret ID:   {}", res.secret_id);
        println!("  Fingerprint: {}", res.host_fingerprint);
        println!("  Public Key:  {}", res.public_key);
    }
    Ok(())
}

/// Invoked automatically by OpenSSH via SSH_ASKPASS when PORTICO_ASKPASS_TOKEN is set.
pub async fn run_askpass(paths: &AppPaths) -> CliResult<()> {
    let token = std::env::var("PORTICO_ASKPASS_TOKEN")
        .map_err(|_| CliError::Message("PORTICO_ASKPASS_TOKEN not set".into()))?;
    let client = IpcClient::new(paths.ipc_endpoint());
    let resp: serde_json::Value = client
        .call("askpass.consume", json!({ "token": token }))
        .await?;
    let secret = resp
        .get("secret")
        .and_then(|v| v.as_str())
        .ok_or_else(|| CliError::Message("invalid askpass response".into()))?;
    println!("{secret}");
    Ok(())
}
