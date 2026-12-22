use std::sync::Arc;

use portico_core::{AppPaths, CoreResult};
use portico_protocol::{IpcRequest, IpcResponse};
use tokio::io::{AsyncBufReadExt, AsyncRead, AsyncWrite, AsyncWriteExt, BufReader};
use tokio::sync::watch;
use tracing::{info, warn};

use crate::dispatch::handle_request;
use crate::state::DaemonState;

const MAX_LINE_BYTES: usize = 1024 * 1024; // 1 MiB safety cap

pub struct DaemonServer {
    state: Arc<DaemonState>,
    shutdown_rx: watch::Receiver<bool>,
}

impl DaemonServer {
    pub fn new(paths: AppPaths) -> CoreResult<Self> {
        let (state, shutdown_rx) = DaemonState::load(paths)?;
        Ok(Self { state, shutdown_rx })
    }

    pub fn state(&self) -> Arc<DaemonState> {
        Arc::clone(&self.state)
    }

    pub fn endpoint(&self) -> String {
        self.state.paths.ipc_endpoint()
    }

    pub async fn run(self) -> CoreResult<()> {
        let endpoint = self.endpoint();
        self.state
            .telemetry
            .start_background_tasks(self.shutdown_rx.clone());
        #[cfg(unix)]
        let res = run_unix(Arc::clone(&self.state), self.shutdown_rx, &endpoint).await;
        #[cfg(windows)]
        let res = run_windows(Arc::clone(&self.state), self.shutdown_rx, &endpoint).await;

        let live_pool = self.state.ssh_pool.stats().await;
        self.state.telemetry.sync_pool_stats(&live_pool);
        let _ = self.state.telemetry.flush_now();
        res
    }
}

#[cfg(unix)]
async fn run_unix(
    state: Arc<DaemonState>,
    mut shutdown_rx: watch::Receiver<bool>,
    socket_path: &str,
) -> CoreResult<()> {
    use std::os::unix::fs::PermissionsExt;
    use std::path::Path;
    use tokio::net::UnixListener;

    let path = Path::new(socket_path);
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    if path.exists() {
        let _ = std::fs::remove_file(path);
    }

    let listener = UnixListener::bind(path)?;
    let _ = std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o600));
    info!(socket = %socket_path, "porticod listening");

    loop {
        tokio::select! {
            _ = shutdown_rx.changed() => {
                if *shutdown_rx.borrow() {
                    info!("porticod shutting down");
                    break;
                }
            }
            accepted = listener.accept() => {
                match accepted {
                    Ok((stream, _)) => {
                        let st = Arc::clone(&state);
                        tokio::spawn(async move {
                            if let Err(err) = handle_stream(st, stream).await {
                                warn!(error = %err, "ipc client session error");
                            }
                        });
                    }
                    Err(err) => {
                        warn!(error = %err, "failed to accept ipc connection");
                    }
                }
            }
        }
    }

    let _ = std::fs::remove_file(path);
    drain_in_flight_calls(&state).await;
    Ok(())
}

#[cfg(windows)]
async fn run_windows(
    state: Arc<DaemonState>,
    mut shutdown_rx: watch::Receiver<bool>,
    pipe_name: &str,
) -> CoreResult<()> {
    use tokio::net::windows::named_pipe::ServerOptions;

    info!(pipe = %pipe_name, "porticod listening");
    let mut server = ServerOptions::new()
        .first_pipe_instance(true)
        .create(pipe_name)?;

    loop {
        tokio::select! {
            _ = shutdown_rx.changed() => {
                if *shutdown_rx.borrow() {
                    info!("porticod shutting down");
                    break;
                }
            }
            res = server.connect() => {
                res?;
                let connected = server;
                server = ServerOptions::new().create(pipe_name)?;
                let st = Arc::clone(&state);
                tokio::spawn(async move {
                    if let Err(err) = handle_stream(st, connected).await {
                        warn!(error = %err, "ipc client session error");
                    }
                });
            }
        }
    }
    drain_in_flight_calls(&state).await;
    Ok(())
}

async fn drain_in_flight_calls(state: &DaemonState) {
    // Allow in-flight RPCs (such as active `exec.run` / `ai.exec` builds) to reply cleanly
    // before shutting down the daemon process, bounded to 15s to prevent hangs.
    let deadline = tokio::time::Instant::now() + std::time::Duration::from_secs(15);
    loop {
        let pending = state.active_rpc_count();
        // Exclude `daemon.stop` itself if it already returned, or wait until zero.
        if pending == 0 || tokio::time::Instant::now() >= deadline {
            break;
        }
        tokio::time::sleep(std::time::Duration::from_millis(50)).await;
    }
}

async fn handle_stream<S>(state: Arc<DaemonState>, stream: S) -> std::io::Result<()>
where
    S: AsyncRead + AsyncWrite + Unpin,
{
    let (reader, mut writer) = tokio::io::split(stream);
    let mut buf_reader = BufReader::new(reader);
    let mut line = String::new();

    loop {
        line.clear();
        let read = buf_reader.read_line(&mut line).await?;
        if read == 0 {
            break;
        }
        if line.len() > MAX_LINE_BYTES {
            let resp = IpcResponse::err(0, "payload_too_large", "IPC request exceeds 1 MiB limit");
            write_response(&mut writer, &resp).await?;
            continue;
        }
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        let resp = match serde_json::from_str::<IpcRequest>(trimmed) {
            Ok(req) => {
                let req_id = req.id;
                let method = req.method.clone();
                let st = Arc::clone(&state);
                let _guard = if method != "daemon.stop" && method != "daemon.status" {
                    Some(state.track_rpc_call(&method))
                } else {
                    None
                };
                match tokio::spawn(async move { handle_request(&st, req).await }).await {
                    Ok(r) => r,
                    Err(join_err) => {
                        let msg = format!("daemon task panic in '{method}': {join_err}");
                        warn!(method = %method, error = %join_err, "ipc handler panicked");
                        state.telemetry.emit_log(portico_protocol::TelemetryLogEntry {
                            ts: chrono::Utc::now(),
                            level: "error".into(),
                            category: "daemon".into(),
                            event: method,
                            duration_ms: None,
                            host: None,
                            source: None,
                            error_code: Some("internal_panic".into()),
                            detail: Some(msg.clone()),
                        });
                        IpcResponse::err(req_id, "internal_error", msg)
                    }
                }
            }
            Err(err) => IpcResponse::err(0, "invalid_json", format!("malformed request: {err}")),
        };
        write_response(&mut writer, &resp).await?;
    }

    Ok(())
}

async fn write_response<W>(writer: &mut W, resp: &IpcResponse) -> std::io::Result<()>
where
    W: AsyncWrite + Unpin,
{
    let mut encoded = serde_json::to_vec(resp).expect("IpcResponse serialization cannot fail");
    encoded.push(b'\n');
    writer.write_all(&encoded).await?;
    writer.flush().await
}

#[cfg(all(test, windows))]
mod windows_tests {
    use portico_protocol::{CreateHostInput, DaemonStatus, Endpoint, Host, HostProfile};
    use serde_json::json;
    use tempfile::tempdir;
    use tokio::net::windows::named_pipe::ClientOptions;

    use super::*;

    async fn rpc_call(pipe: &str, id: u64, method: &str, params: serde_json::Value) -> IpcResponse {
        const ERROR_PIPE_BUSY: i32 = 231;
        let stream = loop {
            match ClientOptions::new().open(pipe) {
                Ok(c) => break c,
                Err(e) if e.raw_os_error() == Some(ERROR_PIPE_BUSY) => {
                    tokio::time::sleep(std::time::Duration::from_millis(15)).await;
                }
                Err(e) => panic!("failed to open named pipe {pipe}: {e}"),
            }
        };
        let (r, mut w) = tokio::io::split(stream);
        let req = IpcRequest {
            id,
            method: method.into(),
            params,
        };
        let mut bytes = serde_json::to_vec(&req).unwrap();
        bytes.push(b'\n');
        w.write_all(&bytes).await.unwrap();
        w.flush().await.unwrap();

        let mut reader = BufReader::new(r);
        let mut line = String::new();
        reader.read_line(&mut line).await.unwrap();
        serde_json::from_str(&line).unwrap()
    }

    #[tokio::test]
    async fn daemon_named_pipe_ipc_end_to_end_host_and_vault() {
        let dir = tempdir().unwrap();
        let pipe = format!(r"\\.\pipe\portico-test-{}", uuid::Uuid::new_v4().simple());
        let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(pipe.clone());
        let server = DaemonServer::new(paths).unwrap();
        let handle = tokio::spawn(async move { server.run().await.unwrap() });

        tokio::time::sleep(std::time::Duration::from_millis(60)).await;

        let status_resp = rpc_call(&pipe, 1, "daemon.status", json!({})).await;
        let status: DaemonStatus = serde_json::from_value(status_resp.result.unwrap()).unwrap();
        assert_eq!(status.host_count, 0);

        let add_input = CreateHostInput {
            name: "Win-Lab-01".into(),
            alias: Some("win-01".into()),
            group: Some("lab".into()),
            tags: vec!["windows".into()],
            profile: HostProfile {
                hardware: Some("RTX Workstation".into()),
                ..Default::default()
            },
            endpoints: vec![Endpoint::new("LAN", "192.168.1.60", 22, 0)],
            username: "dev".into(),
            auth: Default::default(),
            proxy_jump: None,
            probe_policy: Default::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
        };
        let add_resp = rpc_call(&pipe, 2, "host.add", serde_json::to_value(add_input).unwrap()).await;
        let added: Host = serde_json::from_value(add_resp.result.unwrap()).unwrap();
        assert_eq!(added.name, "Win-Lab-01");

        let list_resp = rpc_call(&pipe, 3, "host.list", json!({})).await;
        let list: Vec<Host> = serde_json::from_value(list_resp.result.unwrap()).unwrap();
        assert_eq!(list.len(), 1);

        let stop_resp = rpc_call(&pipe, 4, "daemon.stop", json!({})).await;
        assert!(stop_resp.error.is_none());
        handle.await.unwrap();
    }
}

#[cfg(all(test, unix))]
mod tests {
    use portico_protocol::{CreateHostInput, DaemonStatus, Endpoint, Host, HostProfile};
    use serde_json::json;
    use tempfile::tempdir;
    use tokio::net::UnixStream;

    use super::*;

    async fn rpc_call(socket: &str, id: u64, method: &str, params: serde_json::Value) -> IpcResponse {
        let stream = UnixStream::connect(socket).await.unwrap();
        let (r, mut w) = tokio::io::split(stream);
        let req = IpcRequest {
            id,
            method: method.into(),
            params,
        };
        let mut bytes = serde_json::to_vec(&req).unwrap();
        bytes.push(b'\n');
        w.write_all(&bytes).await.unwrap();
        w.flush().await.unwrap();

        let mut reader = BufReader::new(r);
        let mut line = String::new();
        reader.read_line(&mut line).await.unwrap();
        serde_json::from_str(&line).unwrap()
    }

    #[tokio::test]
    async fn daemon_ipc_end_to_end_host_and_vault() {
        let dir = tempdir().unwrap();
        let sock = dir.path().join("test.sock").to_string_lossy().to_string();
        let paths = AppPaths::from_data_dir(dir.path()).with_ipc_override(sock.clone());
        let server = DaemonServer::new(paths).unwrap();
        let handle = tokio::spawn(async move { server.run().await.unwrap() });

        // Wait briefly for listener bind
        for _ in 0..20 {
            if std::path::Path::new(&sock).exists() {
                break;
            }
            tokio::time::sleep(std::time::Duration::from_millis(20)).await;
        }

        let status_resp = rpc_call(&sock, 1, "daemon.status", json!({})).await;
        let status: DaemonStatus = serde_json::from_value(status_resp.result.unwrap()).unwrap();
        assert_eq!(status.host_count, 0);

        let add_input = CreateHostInput {
            name: "Jetson-Lab-01".into(),
            alias: Some("jetson-01".into()),
            group: Some("lab".into()),
            tags: vec!["jetson".into()],
            profile: HostProfile {
                hardware: Some("Jetson Nano".into()),
                ..Default::default()
            },
            endpoints: vec![Endpoint::new("LAN", "192.168.1.50", 22, 0)],
            username: "nvidia".into(),
            auth: Default::default(),
            proxy_jump: None,
            probe_policy: Default::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
        };
        let add_resp = rpc_call(&sock, 2, "host.add", serde_json::to_value(add_input).unwrap()).await;
        let added: Host = serde_json::from_value(add_resp.result.unwrap()).unwrap();
        assert_eq!(added.name, "Jetson-Lab-01");

        let list_resp = rpc_call(&sock, 3, "host.list", json!({})).await;
        let list: Vec<Host> = serde_json::from_value(list_resp.result.unwrap()).unwrap();
        assert_eq!(list.len(), 1);

        // Shut down daemon cleanly
        let stop_resp = rpc_call(&sock, 4, "daemon.stop", json!({})).await;
        assert!(stop_resp.error.is_none());
        handle.await.unwrap();
    }
}
