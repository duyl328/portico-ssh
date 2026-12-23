use std::path::PathBuf;
use std::sync::Arc;

use clap::Parser;
use portico_core::AppPaths;
use portico_core::telemetry::{DailyRotatingFileWriter, install_panic_hook};
use portico_daemon::DaemonServer;
use portico_protocol::TelemetryConfig;
use tracing_subscriber::EnvFilter;
use tracing_subscriber::layer::SubscriberExt;
use tracing_subscriber::reload;
use tracing_subscriber::util::SubscriberInitExt;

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

fn build_env_filter(verbose_logging: bool) -> EnvFilter {
    if let Ok(env_filter) = EnvFilter::try_from_default_env() {
        return env_filter;
    }
    if verbose_logging {
        EnvFilter::new("info,portico_core=debug,portico_daemon=debug")
    } else {
        EnvFilter::new("info")
    }
}

fn read_initial_verbose_flag(paths: &AppPaths) -> bool {
    let cfg_path = paths.data_dir().join("telemetry.json");
    std::fs::read_to_string(cfg_path)
        .ok()
        .and_then(|raw| serde_json::from_str::<TelemetryConfig>(&raw).ok())
        .map(|cfg| cfg.verbose_logging)
        .unwrap_or(true)
}

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let args = Args::parse();
    let paths = AppPaths::resolve(args.data_dir, args.socket)?;
    paths.ensure_dirs()?;

    // Capture any unexpected Rust panics + backtraces to `<data_dir>/logs/porticod-panics.log`
    // before anything else runs (critical on Windows/macOS where GUI launches detach stderr).
    install_panic_hook(paths.logs_dir());

    let initial_verbose = read_initial_verbose_flag(&paths);
    let (filter_layer, reload_handle) = reload::Layer::new(build_env_filter(initial_verbose));
    let file_writer = DailyRotatingFileWriter::new(paths.logs_dir());

    let stderr_layer = tracing_subscriber::fmt::layer()
        .with_writer(std::io::stderr);
    let file_layer = tracing_subscriber::fmt::layer()
        .with_ansi(false)
        .with_target(true)
        .with_thread_names(true)
        .with_writer(move || file_writer.clone());

    tracing_subscriber::registry()
        .with(filter_layer)
        .with(stderr_layer)
        .with(file_layer)
        .init();

    let server = DaemonServer::new(paths.clone())?;
    let state = server.state();

    state.set_trace_reloader(Arc::new(move |verbose: bool| {
        let next = build_env_filter(verbose);
        let _ = reload_handle.reload(next);
    }));

    tracing::info!(
        version = env!("CARGO_PKG_VERSION"),
        pid = std::process::id(),
        os = std::env::consts::OS,
        arch = std::env::consts::ARCH,
        data_dir = %paths.data_dir().display(),
        ipc = %paths.ipc_endpoint(),
        verbose_logging = initial_verbose,
        "porticod starting"
    );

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
            tracing::info!("porticod received shutdown signal");
            state.request_shutdown();
        }
        #[cfg(not(unix))]
        {
            if tokio::signal::ctrl_c().await.is_ok() {
                tracing::info!("porticod received ctrl-c shutdown signal");
                state.request_shutdown();
            }
        }
    });

    server.run().await?;
    tracing::info!("porticod stopped cleanly");
    Ok(())
}
