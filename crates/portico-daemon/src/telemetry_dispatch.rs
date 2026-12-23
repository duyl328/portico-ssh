use std::path::PathBuf;
use std::sync::Arc;

use portico_core::CoreError;
use portico_core::telemetry::DiagExportOptions;
use portico_protocol::{TelemetryConfig, TelemetryEventInput};
use serde::Deserialize;
use serde_json::{Value, json};

use crate::state::DaemonState;

/// Handles `telemetry.*` RPCs for local daily stats, structured logs, client events, and diag export.
pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        "telemetry.config.get" => {
            let cfg = state.telemetry.config();
            Ok(serde_json::to_value(cfg)?)
        }
        "telemetry.config.set" => {
            let cfg: TelemetryConfig = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid telemetry config: {e}")))?;
            let saved = state.telemetry.set_config(cfg)?;
            state.apply_trace_verbosity(saved.verbose_logging);
            tracing::info!(verbose_logging = saved.verbose_logging, "updated telemetry verbosity");
            Ok(serde_json::to_value(saved)?)
        }
        "telemetry.stats" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default = "default_seven")]
                days: usize,
            }
            let p: Params = parse_or_default(params)?;
            let live_pool = state.ssh_pool.stats().await;
            let active_tunnels = state.tunnels.list().await.len();
            let report = state
                .telemetry
                .build_summary(p.days, true, live_pool, active_tunnels)?;
            Ok(serde_json::to_value(report)?)
        }
        "telemetry.logs" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default)]
                date: Option<String>,
                #[serde(default)]
                level: Option<String>,
                #[serde(default = "default_fifty")]
                limit: usize,
            }
            let p: Params = parse_or_default(params)?;
            let entries = state
                .telemetry
                .read_recent_logs(p.date.as_deref(), p.level.as_deref(), p.limit);
            Ok(serde_json::to_value(entries)?)
        }
        "telemetry.event" => {
            let input: TelemetryEventInput = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid telemetry event: {e}")))?;
            state.telemetry.record_client_event(input);
            Ok(json!({ "ok": true }))
        }
        "telemetry.export_diag" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default)]
                output_path: Option<String>,
                #[serde(default = "default_seven")]
                days: usize,
                #[serde(default)]
                user_note: Option<String>,
                #[serde(default)]
                format: Option<String>,
                #[serde(default)]
                client_env: Option<Value>,
            }
            let p: Params = parse_or_default(params)?;
            let live_pool = state.ssh_pool.stats().await;
            let active_tunnels = state.tunnels.list().await.len();
            let result = state
                .telemetry
                .export_diag_bundle_with_options(DiagExportOptions {
                    output_path: p.output_path.map(PathBuf::from),
                    days: p.days,
                    daemon_version: env!("CARGO_PKG_VERSION").to_string(),
                    live_pool,
                    active_tunnels,
                    user_note: p.user_note,
                    format: p.format,
                    client_env: p.client_env,
                })?;
            tracing::info!(
                output = %result.output_path,
                format = result.format.as_deref().unwrap_or("zip"),
                files = result.files_included,
                bytes = result.bytes_written,
                "exported diagnostic bundle"
            );
            Ok(serde_json::to_value(result)?)
        }
        "telemetry.clear" => {
            state.telemetry.clear_all()?;
            Ok(json!({ "ok": true }))
        }
        _ => Err(CoreError::InvalidInput(format!(
            "unknown telemetry method '{method}'"
        ))),
    }
}

fn parse_or_default<T: for<'de> Deserialize<'de> + Default>(params: Value) -> Result<T, CoreError> {
    if params.is_null() {
        return Ok(T::default());
    }
    serde_json::from_value(params)
        .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}

const fn default_seven() -> usize {
    7
}

const fn default_fifty() -> usize {
    50
}
