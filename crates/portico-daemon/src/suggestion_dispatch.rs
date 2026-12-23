use std::sync::Arc;

use portico_core::CoreError;
use portico_protocol::{
    CommandSuggestionAcceptRequest, CommandSuggestionDismissRequest,
    CommandSuggestionExportRequest, CommandSuggestionListRequest,
};
use serde::Deserialize;
use serde_json::Value;

use crate::state::DaemonState;

/// Handles `cmd.suggestion_*` RPCs for the Track-B controlled command suggestion queue.
pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        "cmd.suggestion_list" => {
            let req: CommandSuggestionListRequest = parse_params_or_default(params)?;
            let store = state.commands.read().await;
            let list = store.list_suggestions(req.status, req.host.as_deref(), req.limit);
            Ok(serde_json::to_value(list)?)
        }
        "cmd.suggestion_accept" => {
            let req: CommandSuggestionAcceptRequest = parse_params(params)?;
            let mut store = state.commands.write().await;
            let res = store.accept_suggestion(req)?;
            Ok(serde_json::to_value(res)?)
        }
        "cmd.suggestion_dismiss" => {
            let req: CommandSuggestionDismissRequest = parse_params(params)?;
            let mut store = state.commands.write().await;
            let updated = store.dismiss_suggestion(req.id)?;
            Ok(serde_json::to_value(updated)?)
        }
        "cmd.suggestion_export_script" => {
            let req: CommandSuggestionExportRequest = parse_params(params)?;
            let store = state.commands.read().await;
            let exported = store.export_suggestion_script(req)?;
            Ok(serde_json::to_value(exported)?)
        }
        _ => Err(CoreError::InvalidInput(format!(
            "unknown suggestion method '{method}'"
        ))),
    }
}

fn parse_params<T: for<'de> Deserialize<'de>>(params: Value) -> Result<T, CoreError> {
    serde_json::from_value(params)
        .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}

fn parse_params_or_default<T: for<'de> Deserialize<'de> + Default>(
    params: Value,
) -> Result<T, CoreError> {
    if params.is_null() {
        return Ok(T::default());
    }
    serde_json::from_value(params)
        .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}
