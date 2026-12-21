use std::path::PathBuf;

use clap::Parser;
use portico_core::AppPaths;
use portico_daemon::DaemonServer;
use tracing_subscriber::EnvFilter;

#[derive(Debug, Parser)]
#[command(name = "porticod", version, about = "Portico local SSH control-plane daemon")]
struct Args {
    /// Override Portico data directory
    #[arg(long, env = "PORTICO_DATA_DIR")]
    data_dir: Option<PathBuf>,

    /// Override local IPC socket / named pipe endpoint
    #[arg(long, env = "PORTICO_SOCKET")]
    socket: Option<String>,
}

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    tracing_subscriber::fmt()
        .with_env_filter(
            EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new("info")),
        )
        .init();

    let args = Args::parse();
    let paths = AppPaths::resolve(args.data_dir, args.socket)?;
    let server = DaemonServer::new(paths)?;
    let state = server.state();

    tokio::spawn(async move {
        #[cfg(unix)]
        {
            use tokio::signal::unix::{SignalKind, signal};
            let mut sigterm = signal(SignalKind::terminate()).ok();
            tokio::select! {
                _ = tokio::signal::ctrl_c() => {}
                _ = async {
                    if let Some(ref mut s) = sigterm {
                        let _ = s.recv().await;
                    } else {
                        std::future::pending::<()>().await;
                    }
                } => {}
            }
            state.request_shutdown();
        }
        #[cfg(not(unix))]
        {
            if tokio::signal::ctrl_c().await.is_ok() {
                state.request_shutdown();
            }
        }
    });

    server.run().await?;
    Ok(())
}
