use clap::{Args, Subcommand};
use portico_core::AppPaths;
use portico_daemon::DaemonServer;
use portico_protocol::DaemonStatus;
use serde_json::{Value, json};

use crate::client::{CliResult, IpcClient};
use crate::output::{print_daemon_status, print_json};

#[derive(Debug, Args)]
pub struct DaemonArgs {
    #[command(subcommand)]
    pub action: DaemonAction,
}

#[derive(Debug, Subcommand)]
pub enum DaemonAction {
    /// Start the local porticod daemon in the foreground
    Start,
    /// Query status of the running porticod daemon
    Status,
    /// Gracefully stop the running porticod daemon
    Stop,
}

pub async fn run(args: DaemonArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());

    match args.action {
        DaemonAction::Start => {
            let server = DaemonServer::new(paths.clone())?;
            let state = server.state();
            let endpoint = server.endpoint();
            if json_out {
                print_json(&json!({ "starting": true, "endpoint": endpoint }))?;
            } else {
                println!("porticod listening on {endpoint} (Ctrl+C to stop)");
            }
            tokio::spawn(async move {
                if tokio::signal::ctrl_c().await.is_ok() {
                    state.request_shutdown();
                }
            });
            server.run().await?;
            Ok(())
        }
        DaemonAction::Status => {
            let status: DaemonStatus = client.call("daemon.status", json!({})).await?;
            if json_out {
                print_json(&status)?;
            } else {
                print_daemon_status(&status);
            }
            Ok(())
        }
        DaemonAction::Stop => {
            let res: Value = client.call("daemon.stop", json!({})).await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!("porticod stop signal sent.");
            }
            Ok(())
        }
    }
}
