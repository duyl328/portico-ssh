use portico_protocol::{IpcRequest, IpcResponse};
use serde::de::DeserializeOwned;
use serde_json::Value;
use thiserror::Error;
use tokio::io::{AsyncBufReadExt, AsyncRead, AsyncWrite, AsyncWriteExt, BufReader};

#[derive(Debug, Error)]
pub enum CliError {
    #[error("{0}")]
    Core(#[from] portico_core::CoreError),

    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),

    #[error("JSON error: {0}")]
    Json(#[from] serde_json::Error),

    #[error("daemon is not running at {0} (start it with `portico daemon start`)")]
    DaemonUnavailable(String),

    #[error("daemon error [{code}]: {message}")]
    Rpc { code: String, message: String },

    #[error("{0}")]
    Message(String),

    #[error("")]
    SilentExit(i32),
}

pub type CliResult<T> = Result<T, CliError>;

pub struct IpcClient {
    endpoint: String,
}

impl IpcClient {
    pub fn new(endpoint: String) -> Self {
        Self { endpoint }
    }

    pub async fn call<T: DeserializeOwned>(&self, method: &str, params: Value) -> CliResult<T> {
        let req = IpcRequest {
            id: 1,
            method: method.to_string(),
            params,
        };
        let resp = self.send_raw(&req).await?;
        if let Some(err) = resp.error {
            if err.message.contains("unknown method") && method != "daemon.status" {
                let hint = match self.send_raw(&IpcRequest {
                    id: 2,
                    method: "daemon.status".into(),
                    params: serde_json::json!({}),
                }).await {
                    Ok(st) if st.result.is_some() => {
                        let r = st.result.unwrap_or(Value::Null);
                        let pid = r.get("pid").and_then(|v| v.as_u64()).unwrap_or(0);
                        let proto = r.get("protocol_version").and_then(|v| v.as_str()).unwrap_or("?");
                        let bin = r.get("binary_path").and_then(|v| v.as_str()).unwrap_or("unknown binary");
                        format!(
                            "{} (running porticod PID {pid}, protocol {proto}, binary: {bin} — restart porticod with `portico daemon stop` and relaunch your latest build)",
                            err.message
                        )
                    }
                    _ => format!(
                        "{} (hint: an older porticod may be holding {} — restart it)",
                        err.message, self.endpoint
                    ),
                };
                return Err(CliError::Rpc {
                    code: err.code,
                    message: hint,
                });
            }
            return Err(CliError::Rpc {
                code: err.code,
                message: err.message,
            });
        }
        let val = resp.result.unwrap_or(Value::Null);
        Ok(serde_json::from_value(val)?)
    }

    pub async fn is_reachable(&self) -> bool {
        self.call::<Value>("daemon.status", serde_json::json!({}))
            .await
            .is_ok()
    }

    async fn send_raw(&self, req: &IpcRequest) -> CliResult<IpcResponse> {
        #[cfg(unix)]
        {
            let stream = tokio::net::UnixStream::connect(&self.endpoint)
                .await
                .map_err(|_| CliError::DaemonUnavailable(self.endpoint.clone()))?;
            exchange(stream, req).await
        }
        #[cfg(windows)]
        {
            use tokio::net::windows::named_pipe::ClientOptions;
            const ERROR_PIPE_BUSY: i32 = 231;
            let mut attempts = 0u32;
            let client = loop {
                match ClientOptions::new().open(&self.endpoint) {
                    Ok(c) => break c,
                    Err(err) if err.raw_os_error() == Some(ERROR_PIPE_BUSY) && attempts < 20 => {
                        attempts += 1;
                        tokio::time::sleep(std::time::Duration::from_millis(25)).await;
                    }
                    Err(_) => return Err(CliError::DaemonUnavailable(self.endpoint.clone())),
                }
            };
            exchange(client, req).await
        }
    }
}

async fn exchange<S>(stream: S, req: &IpcRequest) -> CliResult<IpcResponse>
where
    S: AsyncRead + AsyncWrite + Unpin,
{
    let (reader, mut writer) = tokio::io::split(stream);
    let mut payload = serde_json::to_vec(req)?;
    payload.push(b'\n');
    writer.write_all(&payload).await?;
    writer.flush().await?;

    let mut buf_reader = BufReader::new(reader);
    let mut line = String::new();
    let n = buf_reader.read_line(&mut line).await?;
    if n == 0 {
        return Err(CliError::Message(
            "daemon closed connection before replying".into(),
        ));
    }
    Ok(serde_json::from_str(&line)?)
}
