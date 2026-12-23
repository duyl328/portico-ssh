use std::sync::Arc;
use std::time::Duration;

use portico_core::CoreError;
use portico_core::ai::PolicyActionKind;
use portico_core::ssh::resolve_host_auth;
use portico_protocol::{CreatePortForwardRuleInput, PortForwardRuleStatus, RiskLevel};
use serde::Deserialize;
use serde_json::{Value, json};
use uuid::Uuid;

use crate::ai_dispatch::resolve_host_fuzzy;
use crate::state::policy_gate::{GateCallOptions, GateRequest, extract_gate_options};
use crate::state::DaemonState;

/// Handles persistent port-forwarding rule RPCs (`-L`, `-R`, `-D` SOCKS5):
/// - `tunnel.rule_list`
/// - `tunnel.rule_add`
/// - `tunnel.rule_remove`
/// - `tunnel.rule_start`
/// - `tunnel.rule_stop`
/// - `tunnel.rule_update_auto_start`
/// - `tunnel.reconnect_all`
pub async fn dispatch(
    state: &Arc<DaemonState>,
    method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    let gate_opts = extract_gate_options(&params);
    match method {
        "tunnel.rule_list" => {
            let rules = state.tunnel_rules.read().await.list().to_vec();
            let mut statuses = Vec::with_capacity(rules.len());
            for rule in &rules {
                statuses.push(state.tunnels.rule_status(rule).await);
            }
            Ok(serde_json::to_value(statuses)?)
        }
        "tunnel.rule_add" => {
            let input: CreatePortForwardRuleInput = parse_params(params)?;
            let host = resolve_host_fuzzy(state, &input.host).await?;
            let rule = {
                let mut store = state.tunnel_rules.write().await;
                store.add(
                    &host,
                    input.kind,
                    input.label,
                    input.bind_address,
                    input.local_port,
                    input.remote_host,
                    input.remote_port,
                    input.target_host_id,
                    input.auto_start,
                )?
            };
            if input.start_now {
                let status = start_persisted_rule(state, rule.id, &gate_opts).await?;
                Ok(serde_json::to_value(status)?)
            } else {
                let status = state.tunnels.rule_status(&rule).await;
                Ok(serde_json::to_value(status)?)
            }
        }
        "tunnel.rule_remove" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
            }
            let p: Params = parse_params(params)?;
            state.tunnels.stop_rule(p.id).await;
            let removed = state.tunnel_rules.write().await.remove(p.id)?;
            Ok(serde_json::to_value(removed)?)
        }
        "tunnel.rule_start" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
            }
            let p: Params = parse_params(params)?;
            let status = start_persisted_rule(state, p.id, &gate_opts).await?;
            Ok(serde_json::to_value(status)?)
        }
        "tunnel.rule_stop" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
            }
            let p: Params = parse_params(params)?;
            state.tunnels.stop_rule(p.id).await;
            let rule = state
                .tunnel_rules
                .read()
                .await
                .find(p.id)
                .cloned()
                .ok_or_else(|| CoreError::NotFound(format!("port forward rule '{}'", p.id)))?;
            let status = state.tunnels.rule_status(&rule).await;
            Ok(serde_json::to_value(status)?)
        }
        "tunnel.rule_update_auto_start" => {
            #[derive(Deserialize)]
            struct Params {
                id: Uuid,
                auto_start: bool,
            }
            let p: Params = parse_params(params)?;
            let updated = state
                .tunnel_rules
                .write()
                .await
                .set_auto_start(p.id, p.auto_start)?;
            let status = state.tunnels.rule_status(&updated).await;
            Ok(serde_json::to_value(status)?)
        }
        "tunnel.reconnect_all" => {
            let active_ids = state.tunnels.active_rule_ids().await;
            let rules = state.tunnel_rules.read().await.list().to_vec();
            let mut target_ids: Vec<Uuid> = Vec::new();
            for rule in &rules {
                if rule.auto_start || active_ids.contains(&rule.id) {
                    target_ids.push(rule.id);
                }
            }
            let mut reconnected = 0usize;
            let mut failed: Vec<String> = Vec::new();
            for id in target_ids {
                match start_persisted_rule(state, id, &gate_opts).await {
                    Ok(_) => reconnected += 1,
                    Err(e) => failed.push(format!("{id}: {e}")),
                }
            }
            Ok(json!({
                "reconnected": reconnected,
                "failed": failed
            }))
        }
        _ => Err(CoreError::InvalidInput(format!(
            "unknown tunnel method '{method}'"
        ))),
    }
}

async fn start_persisted_rule(
    state: &Arc<DaemonState>,
    rule_id: Uuid,
    gate_opts: &GateCallOptions,
) -> Result<PortForwardRuleStatus, CoreError> {
    let rule = state
        .tunnel_rules
        .read()
        .await
        .find(rule_id)
        .cloned()
        .ok_or_else(|| CoreError::NotFound(format!("port forward rule '{rule_id}'")))?;

    let host = {
        let hosts = state.hosts.read().await;
        hosts
            .get_by_id(rule.host_id)
            .or_else(|| hosts.find(&rule.host_name))
            .cloned()
            .ok_or_else(|| CoreError::NotFound(format!("host '{}'", rule.host_name)))?
    };

    let tunnel_cmd = format!(
        "tunnel.rule_start {:?} {}:{}",
        rule.kind, rule.remote_host, rule.remote_port
    );
    state
        .policy_gate
        .enforce_or_err(
            state,
            GateRequest {
                host: &host,
                action: PolicyActionKind::Tunnel,
                command: &tunnel_cmd,
                approval_key: None,
                base_risk: RiskLevel::Controlled,
                target_paths: &[],
                cwd: None,
                reason_override: Some(format!(
                    "Start port-forward rule '{}' ({:?}) on host '{}'",
                    rule.label, rule.kind, host.name
                )),
                approval_id: gate_opts.approval_id,
                source: gate_opts.source.clone(),
                task: gate_opts.task.clone(),
                wait_approval_secs: gate_opts.wait_approval_secs,
            },
        )
        .await?;

    let selection = state
        .ssh_pool
        .select_endpoint(&host, Some(Duration::from_millis(2500)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let auth = {
        let vault = state.vault.read().await;
        resolve_host_auth(&host, &vault)?
    };

    state
        .tunnels
        .start_rule(
            rule,
            Arc::clone(&state.ssh_pool),
            host,
            endpoint.endpoint_id,
            endpoint.address,
            endpoint.port,
            auth,
        )
        .await
}

fn parse_params<T: for<'de> Deserialize<'de>>(params: Value) -> Result<T, CoreError> {
    serde_json::from_value(params)
        .map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}
