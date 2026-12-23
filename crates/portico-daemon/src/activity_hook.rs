use std::sync::Arc;

use chrono::Utc;
use portico_core::ai::{
    CommandBucket, CommandTrack, DossierObservation, FrictionBucketKey, derive_session_label,
    distill_command_with_task, normalize_agent_kind, normalize_os_family,
};
use portico_core::CoreError;
use portico_core::store::UpsertSuggestionInput;
use portico_protocol::{AiActivityEntry, InferredParamSpec, RiskLevel};
use serde::Deserialize;
use serde_json::{Value, json};
use uuid::Uuid;

use crate::state::DaemonState;

#[path = "activity_format.rs"]
mod activity_format;

use activity_format::{extract_result_details, summarize_request_command};

const AUTO_PROMOTE_THRESHOLD: u32 = 2;
/// Routine read-only commands must NOT silently pollute `atomic_commands`; durable host knowledge
/// belongs in the per-host living dossier (`HostProfile`), while `atomic_commands` stays curated.
const SILENT_READONLY_AUTO_PROMOTE: bool = false;

/// Handles `ai.session_*` and `ai.activity*` RPCs for live AI connection observability.
pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    match method {
        "ai.session_register" => {
            #[derive(Deserialize)]
            struct Params {
                client_name: String,
                #[serde(default)]
                client_version: Option<String>,
                #[serde(default)]
                agent_kind: Option<String>,
                #[serde(default)]
                session_label: Option<String>,
                #[serde(default)]
                cwd: Option<String>,
                #[serde(default = "default_mcp")]
                transport: String,
                #[serde(default)]
                pid: Option<u32>,
            }
            let p: Params = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))?;
            let sess = state
                .ai_activity
                .register_session(
                    p.client_name,
                    p.client_version,
                    p.agent_kind,
                    p.session_label,
                    p.cwd,
                    p.transport,
                    p.pid,
                )
                .await;
            Ok(serde_json::to_value(sess)?)
        }
        "ai.session_heartbeat" => {
            #[derive(Deserialize)]
            struct Params {
                session_id: String,
                #[serde(default)]
                last_host: Option<String>,
            }
            let p: Params = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))?;
            state
                .ai_activity
                .heartbeat(&p.session_id, p.last_host.as_deref())
                .await;
            Ok(json!({ "ok": true }))
        }
        "ai.session_unregister" => {
            #[derive(Deserialize)]
            struct Params {
                session_id: String,
            }
            let p: Params = serde_json::from_value(params)
                .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))?;
            state.ai_activity.unregister_session(&p.session_id).await;
            Ok(json!({ "ok": true }))
        }
        "ai.activity" => {
            #[derive(Deserialize, Default)]
            struct Params {
                #[serde(default = "default_limit")]
                limit: usize,
            }
            let p: Params = if params.is_null() {
                Params::default()
            } else {
                serde_json::from_value(params)
                    .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))?
            };
            let snap = state.ai_activity.snapshot(p.limit).await;
            Ok(serde_json::to_value(snap)?)
        }
        "ai.activity_clear" => {
            state.ai_activity.clear_events().await;
            Ok(json!({ "ok": true }))
        }
        _ => Err(CoreError::InvalidInput(format!(
            "unknown activity method '{method}'"
        ))),
    }
}

/// Automatically records an audit event for any `ai.*` tool RPC (excluding internal session/activity polls),
/// evaluates high-signal "Information Growth Moments" (M1–M8) to attach a lightweight `dossier_hint`,
/// and feeds execution telemetry into FrictionRadar.
pub async fn record_ai_rpc_call(
    state: &Arc<DaemonState>,
    method: &str,
    params: &Value,
    result: &mut Result<Value, CoreError>,
    duration_ms: u64,
) {
    if matches!(
        method,
        "ai.session_register"
            | "ai.session_heartbeat"
            | "ai.session_unregister"
            | "ai.activity"
            | "ai.activity_clear"
    ) {
        return;
    }

    let action = method.strip_prefix("ai.").unwrap_or(method).to_string();
    let session_id = params
        .get("_ai_session_id")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);
    let source = params
        .get("_ai_source")
        .or_else(|| params.get("source"))
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .unwrap_or_else(|| "cli-ai".into());
    let agent_kind = params
        .get("_ai_agent_kind")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(normalize_agent_kind)
        .or_else(|| Some(normalize_agent_kind(&source)));
    let session_label = derive_session_label(
        params.get("_ai_session_label").and_then(|v| v.as_str()),
        params.get("_ai_cwd").and_then(|v| v.as_str()),
        None,
    );
    let task = params
        .get("task")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);

    let host = params
        .get("host")
        .and_then(|v| v.as_str())
        .map(str::to_string)
        .or_else(|| {
            result
                .as_ref()
                .ok()
                .and_then(|v| v.get("host").or_else(|| v.get("name")))
                .and_then(|v| v.as_str())
                .map(str::to_string)
        });
    let workspace = params
        .get("workspace")
        .or_else(|| params.get("cwd"))
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);
    let task_intent = params
        .get("task")
        .or_else(|| params.get("intent"))
        .or_else(|| params.get("purpose"))
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string);

    let command = summarize_request_command(&action, params);

    let (risk, status, result_summary, result_preview, output_ref) = match result {
        Ok(val) => extract_result_details(&action, val),
        Err(err) => (
            RiskLevel::ReadOnly,
            "error".to_string(),
            err.to_string(),
            vec![err.to_string()],
            None,
        ),
    };

    let exit_code = result
        .as_ref()
        .ok()
        .and_then(|v| v.get("exit_code"))
        .and_then(|v| v.as_i64());
    let is_exec = action == "exec";
    let is_exec_success = is_exec && status == "ok" && exit_code == Some(0);
    let is_exec_failure =
        is_exec && (status == "error" || (status == "ok" && exit_code.is_some_and(|c| c != 0)));

    let session_for_distill = session_id.clone();
    let host_for_distill = host.clone();
    let action_for_dossier = action.clone();
    let cmd_for_distill = command.clone();
    let summary_for_dossier = result_summary.clone();
    let status_for_dossier = status.clone();
    let error_text_for_friction = if is_exec_failure {
        extract_friction_error_text(result, &result_summary, &result_preview)
    } else {
        String::new()
    };

    state
        .ai_activity
        .record_event(AiActivityEntry {
            id: Uuid::new_v4(),
            timestamp: Utc::now(),
            session_id,
            source,
            agent_kind,
            session_label,
            task,
            host,
            action,
            command,
            risk,
            status,
            duration_ms,
            result_summary,
            result_preview,
            output_ref,
        })
        .await;

    let async_poll_done = if action_for_dossier == "exec_poll"
        && result.as_ref().ok().and_then(|v| v.get("running")).and_then(|v| v.as_bool()) == Some(false)
    {
        match params.get("job_id").and_then(|v| v.as_str()) {
            Some(jid) => state.async_jobs.meta_for_job(jid).await,
            None => None,
        }
    } else {
        None
    };

    if let Some(host_name_hint) = async_poll_done
        .as_ref()
        .map(|(h, _, _)| h.as_str())
        .or(host_for_distill.as_deref())
    {
        let (eff_action, eff_cmd, eff_ws) = match &async_poll_done {
            Some((_, raw_cmd, ws)) => ("exec", raw_cmd.as_str(), ws.as_deref()),
            None => (action_for_dossier.as_str(), cmd_for_distill.as_str(), workspace.as_deref()),
        };
        let succeeded_for_dossier =
            result.is_ok() && status_for_dossier == "ok" && exit_code.map(|c| c == 0).unwrap_or(true);
        let root_from_result = result.as_ref().ok().and_then(|v| v.get("root")).and_then(|v| v.as_str());
        if let Some(hint) = evaluate_dossier_signal(
            state,
            session_for_distill.as_deref().unwrap_or("default"),
            host_name_hint,
            eff_action,
            eff_cmd,
            if succeeded_for_dossier { &summary_for_dossier } else { &error_text_for_friction },
            root_from_result.or(eff_ws),
            succeeded_for_dossier,
        )
        .await
        {
            attach_dossier_hint(result, &hint);
        }
    }

    if is_exec_failure {
        record_exec_outcome_for_dictionary(
            state,
            session_for_distill.as_deref(),
            host_for_distill.as_deref(),
            workspace.as_deref(),
            &cmd_for_distill,
            task_intent.as_deref(),
            false,
            exit_code,
            &error_text_for_friction,
        )
        .await;
    } else if is_exec_success {
        record_exec_outcome_for_dictionary(
            state,
            session_for_distill.as_deref(),
            host_for_distill.as_deref(),
            workspace.as_deref(),
            &cmd_for_distill,
            task_intent.as_deref(),
            true,
            exit_code,
            "",
        )
        .await;
    }
}

/// Unified ingestion hook called by both synchronous `ai.exec` and background `async_exec`
/// completions so long-running builds/tests feed FrictionRadar and CommandDistiller identically.
#[allow(clippy::too_many_arguments)]
pub(crate) async fn record_exec_outcome_for_dictionary(
    state: &Arc<DaemonState>,
    session_id: Option<&str>,
    host_hint: Option<&str>,
    workspace: Option<&str>,
    raw_cmd: &str,
    task: Option<&str>,
    succeeded: bool,
    exit_code: Option<i64>,
    error_text: &str,
) {
    if !succeeded {
        let bucket = resolve_command_bucket(state, host_hint, workspace).await;
        let fkey = FrictionBucketKey::new(
            session_id,
            bucket.host_name.as_deref().or(host_hint),
            bucket.workspace.as_deref(),
        );
        state.friction_radar.lock().await.record_failure(
            fkey,
            raw_cmd,
            exit_code,
            error_text,
            Utc::now(),
        );
    } else {
        maybe_auto_promote_command(state, session_id, host_hint, workspace, raw_cmd, task).await;
    }
}

/// Dual-track Self-Evolving Command Dictionary ingestion:
/// - Track A (`ReadOnlyAutoPromote`): parameterized skeleton auto-promotes silently after threshold.
/// - Track B (`ControlledSuggestion`): NEVER enters `atomic_commands` silently; persisted into
///   `command_suggestions` with Friction Radar scoring for explicit user review.
async fn maybe_auto_promote_command(
    state: &Arc<DaemonState>,
    session_id: Option<&str>,
    host_hint: Option<&str>,
    workspace: Option<&str>,
    raw_cmd: &str,
    task: Option<&str>,
) {
    let bucket = resolve_command_bucket(state, host_hint, workspace).await;
    let fkey = FrictionBucketKey::new(
        session_id,
        bucket.host_name.as_deref().or(host_hint),
        bucket.workspace.as_deref(),
    );
    let friction = state
        .friction_radar
        .lock()
        .await
        .correlate_success(&fkey, raw_cmd, Utc::now());

    let Some(distilled) = distill_command_with_task(raw_cmd, &bucket, task) else {
        return;
    };

    let counter_key = format!("skel:{}", distilled.skeleton_hash);
    let count = state.ai_activity.increment_command_count(&counter_key).await;

    match distilled.track {
        CommandTrack::ReadOnlyAutoPromote => {
            if !SILENT_READONLY_AUTO_PROMOTE || count < AUTO_PROMOTE_THRESHOLD {
                return;
            }
            let mut commands = state.commands.write().await;
            let params = distilled
                .inferred_params
                .iter()
                .map(InferredParamSpec::to_param_spec)
                .collect();
            let mut tags = vec!["auto".to_string()];
            if !distilled.os_family.is_empty() {
                tags.push(distilled.os_family.clone());
            }
            let _ = commands.upsert_auto_readonly_command(
                &distilled.suggested_name,
                &distilled.skeleton_template,
                &distilled.skeleton_hash,
                params,
                tags,
                distilled.description,
                distilled.description_from_task,
            );
        }
        CommandTrack::ControlledSuggestion(inferred_risk) => {
            if count < AUTO_PROMOTE_THRESHOLD && friction.prevented_retries == 0 {
                return;
            }
            let mut commands = state.commands.write().await;
            let already_queued = commands
                .list_suggestions(None, None, None)
                .iter()
                .any(|s| s.skeleton_hash == distilled.skeleton_hash);
            let success_increment = if already_queued { 1 } else { count.max(1) };

            let _ = commands.upsert_suggestion(UpsertSuggestionInput {
                skeleton_hash: distilled.skeleton_hash,
                suggested_name: distilled.suggested_name,
                description: distilled.description,
                description_from_task: distilled.description_from_task,
                host_id: bucket.host_id,
                host_name: bucket.host_name,
                os_family: distilled.os_family,
                workspace: bucket.workspace,
                skeleton_template: distilled.skeleton_template,
                inferred_params: distilled.inferred_params,
                inferred_risk,
                success_increment,
                prevented_retries_increment: friction.prevented_retries,
                shell_friction_bonus_increment: friction.shell_friction_bonus,
                sample_command: distilled.sanitized_sample,
            });
        }
    }
}

async fn resolve_command_bucket(
    state: &Arc<DaemonState>,
    host_hint: Option<&str>,
    workspace: Option<&str>,
) -> CommandBucket {
    let mut host_id = None;
    let mut host_name = host_hint.map(str::to_string);
    let mut os_raw = String::new();

    if let Some(hint) = host_hint {
        let found = {
            let hosts = state.hosts.read().await;
            hosts.find(hint).cloned().or_else(|| {
                let needle = hint.trim().to_ascii_lowercase();
                hosts
                    .list()
                    .iter()
                    .find(|h| {
                        h.name.to_ascii_lowercase().contains(&needle)
                            || h.alias
                                .as_deref()
                                .map(|a| a.to_ascii_lowercase().contains(&needle))
                                .unwrap_or(false)
                    })
                    .cloned()
            })
        };
        if let Some(h) = found {
            host_id = Some(h.id);
            host_name = Some(h.name.clone());
            if let Some(ref os_hint) = h.profile.os_hint {
                os_raw = os_hint.clone();
            }
            if os_raw.is_empty() {
                if let Some(snap_os) = state
                    .snapshots
                    .read()
                    .await
                    .get(&h.id)
                    .and_then(|s| s.system_info.as_ref())
                    .and_then(|i| i.os_name.clone())
                {
                    os_raw = snap_os;
                }
            }
        }
    }

    CommandBucket {
        host_id,
        host_name,
        os_family: normalize_os_family(&os_raw),
        workspace: workspace.map(str::to_string),
    }
}

fn extract_friction_error_text(
    result: &Result<Value, CoreError>,
    summary: &str,
    preview: &[String],
) -> String {
    let mut parts = Vec::new();
    if !summary.is_empty() {
        parts.push(summary.to_string());
    }
    if let Ok(val) = result {
        if let Some(errs) = val.get("errors").and_then(|v| v.as_array()) {
            for e in errs.iter().take(6) {
                if let Some(s) = e.as_str() {
                    parts.push(s.to_string());
                }
            }
        }
        if let Some(reason) = val.get("reason").and_then(|v| v.as_str()) {
            parts.push(reason.to_string());
        }
    }
    for line in preview.iter().take(6) {
        parts.push(line.clone());
    }
    parts.join("\n")
}

#[allow(clippy::too_many_arguments)]
async fn evaluate_dossier_signal(
    state: &Arc<DaemonState>,
    session_id: &str,
    host_hint: &str,
    action: &str,
    command_or_path: &str,
    output_summary: &str,
    workspace_root: Option<&str>,
    succeeded: bool,
) -> Option<String> {
    if matches!(action, "overview" | "read_output" | "exec_poll" | "exec_cancel" | "tunnel_list") {
        return None;
    }
    let host = {
        let hosts = state.hosts.read().await;
        hosts.find(host_hint).cloned().or_else(|| {
            let needle = host_hint.trim().to_ascii_lowercase();
            hosts
                .list()
                .iter()
                .find(|h| {
                    h.name.to_ascii_lowercase().contains(&needle)
                        || h.alias
                            .as_deref()
                            .map(|a| a.to_ascii_lowercase().contains(&needle))
                            .unwrap_or(false)
                })
                .cloned()
        })
    }?;
    let obs = DossierObservation {
        session_id,
        host_id: host.id,
        host_name: &host.name,
        action,
        command_or_path,
        output_summary,
        workspace_root,
        succeeded,
        profile: &host.profile,
    };
    state
        .dossier_signals
        .lock()
        .await
        .observe(&obs, Utc::now())
}

fn attach_dossier_hint(result: &mut Result<Value, CoreError>, hint: &str) {
    let Ok(Value::Object(map)) = result else {
        return;
    };
    match map.get("action_hint").and_then(|v| v.as_str()) {
        Some(existing) if !existing.trim().is_empty() => {
            if !existing.contains("portico_update_host_dossier") {
                map.insert("action_hint".into(), json!(format!("{existing} {hint}")));
            }
        }
        _ => {
            map.insert("action_hint".into(), json!(hint));
        }
    }
}

fn default_mcp() -> String {
    "mcp".into()
}

const fn default_limit() -> usize {
    50
}
