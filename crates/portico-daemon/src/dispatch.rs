use std::path::PathBuf;
use std::sync::Arc;
use std::time::Duration;

use chrono::{DateTime, Utc};
use portico_core::probe::{
    DockerAction, ProbeRuntimeHint, filter_services, inspect_container_with_auth,
    inspect_host_service_with_auth, probe_host_services_with_auth,
    probe_host_snapshot_with_cascade, probe_listening_ports_with_auth, run_docker_action_with_auth,
    run_host_service_action_with_auth,
};
use portico_core::ssh::{
    AuthCascadeOptions, CascadeOutcome, ResolvedAuth, build_auth_candidate_plan,
    build_ssh_args_with_options, connect_ssh_with_cascade_in_pool, enroll_ed25519_key_with_pool,
    launch_external_terminal, resolve_host_auth,
};
use portico_core::{CoreError, SecretPayload, parse_ssh_config_file};
use portico_protocol::{
    AiApprovalPolicyConfig, AuthRef, AutoAuthInput, ConnectPlan, ConnectWithPasswordInput,
    CreateHostInput, EnrollKeyInput, EnrollKeyResult, Host, HostServicesFilter, HostSnapshot,
    ImportSshConfigResult, IpcRequest, IpcResponse, LaunchTerminalInput, LaunchTerminalResult,
    NetworkPolicy, ProbeMode, ServiceAction, UpdateHostInput, UpdateHostProfileInput,
    UpgradeToDedicatedKeyInput, VaultBackupImportResult,
};
use serde::Deserialize;
use serde_json::{Value, json};

use crate::state::DaemonState;

pub async fn handle_request(state: &Arc<DaemonState>, req: IpcRequest) -> IpcResponse {
    let started = std::time::Instant::now();
    let host_hint = req
        .params
        .get("host")
        .and_then(|v| v.as_str())
        .map(str::to_string);
    let source_hint = req
        .params
        .get("_ai_source")
        .or_else(|| req.params.get("source"))
        .and_then(|v| v.as_str())
        .map(str::to_string);

    let res = dispatch_inner(state, &req.method, req.params).await;
    let duration_ms = started.elapsed().as_millis() as u64;

    match res {
        Ok(value) => {
            state.telemetry.record_rpc(
                &req.method,
                duration_ms,
                host_hint.as_deref(),
                source_hint.as_deref(),
                None,
                None,
            );
            IpcResponse::ok(req.id, value)
        }
        Err(err) => {
            let code = error_code(&err);
            let msg = err.to_string();
            state.telemetry.record_rpc(
                &req.method,
                duration_ms,
                host_hint.as_deref(),
                source_hint.as_deref(),
                Some(code),
                Some(&msg),
            );
            IpcResponse::err(req.id, code, msg)
        }
    }
}

/// Maps clean domain-oriented RPC names (`exec.run`, `fleet.overview`, `host.inspect`,
/// `remote.fs_*`, `tunnel.open`, `cmd.run`, etc.) to internal handler keys while preserving
/// full backwards compatibility for legacy `ai.*` RPC callers.
pub(crate) fn canonical_rpc_method(method: &str) -> &str {
    match method {
        "exec.run" => "ai.exec",
        "exec.start" => "ai.exec_start",
        "exec.poll" => "ai.exec_poll",
        "exec.cancel" => "ai.exec_cancel",
        "exec.read_output" => "ai.read_output",
        "fleet.overview" => "ai.overview",
        "host.inspect" => "ai.inspect",
        "host.service" => "ai.service",
        "remote.services" => "ai.services",
        "cmd.run" => "ai.run_atomic",
        "remote.fs_list" => "ai.fs_list",
        "remote.fs_read" => "ai.fs_read",
        "remote.fs_search" => "ai.fs_search",
        "remote.fs_patch" => "ai.fs_patch",
        "remote.fs_undo" => "ai.fs_undo",
        "remote.repo_status" => "ai.repo_status",
        "tunnel.open" => "ai.tunnel_open",
        "tunnel.list" => "ai.tunnel_list",
        "tunnel.close" => "ai.tunnel_close",
        other => other,
    }
}

async fn dispatch_inner(
    state: &Arc<DaemonState>,
    raw_method: &str,
    params: Value,
) -> Result<Value, CoreError> {
    let method = canonical_rpc_method(raw_method);
    if method.starts_with("telemetry.") {
        return crate::telemetry_dispatch::dispatch(state, method, params).await;
    }
    if method.starts_with("tunnel.") {
        return crate::tunnel_dispatch::dispatch(state, method, params).await;
    }
    if matches!(method, "remote.cp" | "remote.sync") {
        let started = std::time::Instant::now();
        let ps = params.clone();
        let res = crate::sync_dispatch::dispatch(state, method, params).await;
        crate::activity_hook::record_ai_rpc_call(
            state,
            method,
            &ps,
            &res,
            started.elapsed().as_millis() as u64,
        )
        .await;
        return res;
    }
    if matches!(
        method,
        "ai.session_register"
            | "ai.session_heartbeat"
            | "ai.session_unregister"
            | "ai.activity"
            | "ai.activity_clear"
    ) {
        return crate::activity_hook::dispatch(state, method, params).await;
    }
    if matches!(
        method,
        "ai.tunnel_open"
            | "ai.tunnel_list"
            | "ai.tunnel_close"
            | "ai.fs_search"
            | "ai.fs_patch"
            | "ai.fs_undo"
            | "ai.repo_status"
            | "host.workspace_set"
            | "host.workspace_remove"
    ) {
        let started = std::time::Instant::now();
        let params_snapshot = if method.starts_with("ai.") {
            Some(params.clone())
        } else {
            None
        };
        let res = crate::bridge_dispatch::dispatch(state, method, params).await;
        if let Some(ref ps) = params_snapshot {
            crate::activity_hook::record_ai_rpc_call(
                state,
                method,
                ps,
                &res,
                started.elapsed().as_millis() as u64,
            )
            .await;
        }
        return res;
    }
    if matches!(method, "ai.exec_start" | "ai.exec_poll" | "ai.exec_cancel") {
        let started = std::time::Instant::now();
        let ps = params.clone();
        let res = crate::async_exec::dispatch(state, method, params).await;
        crate::activity_hook::record_ai_rpc_call(
            state,
            method,
            &ps,
            &res,
            started.elapsed().as_millis() as u64,
        )
        .await;
        return res;
    }
    if method.starts_with("ai.")
        || method.starts_with("cmd.")
        || method.starts_with("approval.")
        || method.starts_with("agent.")
    {
        let started = std::time::Instant::now();
        let params_snapshot = if method.starts_with("ai.") {
            Some(params.clone())
        } else {
            None
        };
        let res = crate::ai_dispatch::dispatch(state, method, params).await;
        if let Some(ref ps) = params_snapshot {
            crate::activity_hook::record_ai_rpc_call(
                state,
                method,
                ps,
                &res,
                started.elapsed().as_millis() as u64,
            )
            .await;
        }
        return res;
    }

    if let Some(res) = crate::sftp_dispatch::dispatch_sftp_or_transfer(state, method, params.clone()).await {
        return res;
    }
    match method {
        "daemon.status" => Ok(serde_json::to_value(state.status().await)?),
        "daemon.reset_pool" => {
            state.ssh_pool.evict_all().await;
            Ok(json!({ "ok": true }))
        }
        "config.network.get" => {
            let policy = *state.network_policy.read().await;
            Ok(serde_json::to_value(policy)?)
        }
        "config.network.set" => {
            let policy: NetworkPolicy = parse_params(params)?;
            let saved = state.update_network_policy(policy).await?;
            Ok(serde_json::to_value(saved)?)
        }
        "config.ai_approval.get" => {
            let mode = *state.ai_approval_mode.read().await;
            Ok(serde_json::to_value(AiApprovalPolicyConfig { mode })?)
        }
        "config.ai_approval.set" => {
            let cfg: AiApprovalPolicyConfig = parse_params(params)?;
            let saved = state.update_ai_approval_mode(cfg.mode).await?;
            Ok(serde_json::to_value(saved)?)
        }
        "daemon.stop" => {
            state.async_jobs.cancel_all().await;
            state.tunnels.close_all().await;
            state.agents.clear_all().await;
            let live_pool = state.ssh_pool.stats().await;
            state.telemetry.sync_pool_stats(&live_pool);
            let _ = state.telemetry.flush_now();
            state.request_shutdown();
            Ok(json!({ "stopping": true }))
        }

        // --- Host CRUD & Profiles ---
        "host.list" => {
            let hosts = state.hosts.read().await;
            Ok(serde_json::to_value(hosts.list())?)
        }
        "host.get" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
            }
            let p: Params = parse_params(params)?;
            let host = lookup_host(state, &p.query).await?;
            Ok(serde_json::to_value(host)?)
        }
        "host.add" => {
            let input: CreateHostInput = parse_params(params)?;
            let mut hosts = state.hosts.write().await;
            let host = hosts.add(input)?;
            Ok(serde_json::to_value(host)?)
        }
        "host.remove" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
            }
            let p: Params = parse_params(params)?;
            let mut hosts = state.hosts.write().await;
            let removed = hosts.remove(&p.query)?;
            state.ssh_pool.evict(removed.id).await;
            state.snapshots.write().await.remove(&removed.id);
            state.cpu_samples.write().await.remove(&removed.id);
            Ok(serde_json::to_value(removed)?)
        }
        "host.merge" => {
            #[derive(Deserialize)]
            struct Params {
                target: String,
                source: String,
            }
            let p: Params = parse_params(params)?;
            let (merged, removed_id) = {
                let mut hosts = state.hosts.write().await;
                hosts.merge(&p.target, &p.source)?
            };
            state.ssh_pool.evict(merged.id).await;
            state.ssh_pool.evict(removed_id).await;
            {
                let mut snaps = state.snapshots.write().await;
                snaps.remove(&removed_id);
                state.cpu_samples.write().await.remove(&removed_id);
            }
            Ok(serde_json::to_value(merged)?)
        }
        "host.update" => {
            let input: UpdateHostInput = parse_params(params)?;
            let mut hosts = state.hosts.write().await;
            let updated = hosts.update(input)?;
            state.ssh_pool.evict(updated.id).await;
            Ok(serde_json::to_value(updated)?)
        }
        "host.update_profile" => {
            let input: UpdateHostProfileInput = parse_params(params)?;
            let mut hosts = state.hosts.write().await;
            let updated = hosts.update_profile(input)?;
            Ok(serde_json::to_value(updated)?)
        }
        "host.lock_endpoint" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                endpoint_label: Option<String>,
            }
            let p: Params = parse_params(params)?;
            let mut hosts = state.hosts.write().await;
            let updated = hosts.lock_endpoint(&p.host, p.endpoint_label.as_deref())?;
            state.ssh_pool.evict(updated.id).await;
            Ok(serde_json::to_value(updated)?)
        }
        "host.trust_fingerprint" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                fingerprint: String,
            }
            let p: Params = parse_params(params)?;
            let updated = {
                let mut hosts = state.hosts.write().await;
                hosts.trust_fingerprint(&p.host, p.fingerprint)?
            };
            state.ssh_pool.evict(updated.id).await;
            state.snapshots.write().await.remove(&updated.id);
            Ok(serde_json::to_value(updated)?)
        }
        "host.clone_for_fingerprint" => {
            #[derive(Deserialize)]
            struct Params {
                source_host: String,
                new_name: String,
                fingerprint: String,
                #[serde(default)]
                group: Option<String>,
            }
            let p: Params = parse_params(params)?;
            let cloned = {
                let mut hosts = state.hosts.write().await;
                hosts.clone_for_fingerprint(&p.source_host, &p.new_name, p.fingerprint, p.group)?
            };
            Ok(serde_json::to_value(cloned)?)
        }
        "host.import_ssh_config" => {
            #[derive(Deserialize)]
            struct Params {
                path: String,
            }
            let p: Params = parse_params(params)?;
            let parsed = parse_ssh_config_file(&PathBuf::from(&p.path))?;
            let mut hosts = state.hosts.write().await;
            let (imported, skipped) = hosts.import_missing(parsed)?;
            let result = ImportSshConfigResult {
                source_path: p.path,
                imported: imported.len(),
                skipped,
                host_names: imported.into_iter().map(|h| h.name).collect(),
            };
            Ok(serde_json::to_value(result)?)
        }

        // --- Multi-endpoint Selection, Probing & Live Snapshots ---
        "host.probe_endpoints" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(default)]
                timeout_ms: Option<u64>,
            }
            let p: Params = parse_params(params)?;
            let host = lookup_host(state, &p.host).await?;
            let default_ms = state.network_policy.read().await.probe_timeout_ms;
            let selection = state
                .ssh_pool
                .select_endpoint(&host, Some(Duration::from_millis(p.timeout_ms.unwrap_or(default_ms))))
                .await;
            Ok(serde_json::to_value(selection)?)
        }
        "host.snapshot" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(default)]
                include_docker_stats: bool,
                #[serde(default)]
                refresh_static_hw: bool,
            }
            let p: Params = parse_params(params)?;
            let host = lookup_host(state, &p.host).await?;
            let snap = run_and_cache_probe(
                state,
                &host,
                p.include_docker_stats,
                p.refresh_static_hw,
            )
            .await;
            Ok(serde_json::to_value(snap)?)
        }
        "host.snapshots" => {
            let snaps: Vec<HostSnapshot> = state.snapshots.read().await.values().cloned().collect();
            Ok(serde_json::to_value(snaps)?)
        }
        "host.probe_all" => {
            let hosts: Vec<Host> = state
                .hosts
                .read()
                .await
                .list()
                .iter()
                .filter(|h| h.probe_policy.mode != ProbeMode::Off)
                .cloned()
                .collect();

            let mut tasks = Vec::with_capacity(hosts.len());
            for host in hosts {
                let st = Arc::clone(state);
                tasks.push(tokio::spawn(async move {
                    run_and_cache_probe(&st, &host, false, false).await
                }));
            }

            let mut out = Vec::with_capacity(tasks.len());
            for t in tasks {
                if let Ok(snap) = t.await {
                    out.push(snap);
                }
            }
            Ok(serde_json::to_value(out)?)
        }

        // --- Connect Plan, Zero-Disk Agent/Askpass & External Terminal ---
        "host.connect_plan" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(default)]
                working_dir: Option<String>,
                #[serde(default)]
                remote_command: Option<String>,
            }
            let p: Params = parse_params(params)?;
            let plan = build_connect_plan(
                state,
                &p.host,
                p.working_dir.as_deref(),
                p.remote_command.as_deref(),
            )
            .await?;
            Ok(serde_json::to_value(plan)?)
        }
        "host.launch_terminal" => {
            let input: LaunchTerminalInput = parse_params(params)?;
            let plan = build_connect_plan(
                state,
                &input.host,
                input.working_dir.as_deref(),
                input.remote_command.as_deref(),
            )
            .await?;
            let terminal_used = launch_external_terminal(
                &plan,
                input.terminal,
                &state.portico_bin,
                &state.paths.data_dir().to_string_lossy(),
                &state.paths.ipc_endpoint(),
            )?;
            let res = LaunchTerminalResult {
                launched: true,
                terminal_used,
                host_name: plan.host_name,
                endpoint_label: plan.endpoint.label,
                endpoint_address: plan.endpoint.address,
                rtt_ms: plan.endpoint.rtt_ms.unwrap_or(0),
            };
            Ok(serde_json::to_value(res)?)
        }
        "host.enroll_key" => {
            let input: EnrollKeyInput = parse_params(params)?;
            let result = handle_enroll_key(state, input).await?;
            Ok(serde_json::to_value(result)?)
        }
        "host.auto_auth" => {
            let input: AutoAuthInput = parse_params(params)?;
            let result = crate::auth_dispatch::handle_auto_auth(state, input).await?;
            Ok(serde_json::to_value(result)?)
        }
        "host.connect_with_password" => {
            let input: ConnectWithPasswordInput = parse_params(params)?;
            let result = crate::auth_dispatch::handle_connect_with_password(state, input).await?;
            Ok(serde_json::to_value(result)?)
        }
        "host.upgrade_to_dedicated_key" => {
            let input: UpgradeToDedicatedKeyInput = parse_params(params)?;
            let result = crate::auth_dispatch::handle_upgrade_to_dedicated_key(state, input).await?;
            Ok(serde_json::to_value(result)?)
        }
        "host.listening_ports" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
            }
            let p: Params = parse_params(params)?;
            let host = lookup_host(state, &p.host).await?;
            let resolved_auth = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)
            };
            let policy = *state.network_policy.read().await;
            let ports = probe_listening_ports_with_auth(
                &host,
                &state.ssh_pool,
                resolved_auth,
                policy.probe_timeout_ms,
                policy.connect_timeout_secs,
            )
            .await?;
            Ok(serde_json::to_value(ports)?)
        }
        "host.services" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                #[serde(default)]
                mode: HostServicesFilter,
                #[serde(default = "default_true")]
                include_system: bool,
                #[serde(default)]
                query: Option<String>,
            }
            let p: Params = parse_params(params)?;
            let host = lookup_host(state, &p.host).await?;
            let resolved_auth = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)
            };
            let policy = *state.network_policy.read().await;
            let mut report = probe_host_services_with_auth(
                &host,
                &state.ssh_pool,
                resolved_auth,
                policy.probe_timeout_ms,
                policy.connect_timeout_secs,
            )
            .await?;
            if p.mode != HostServicesFilter::All
                || !p.include_system
                || p.query.as_deref().map(|q| !q.trim().is_empty()).unwrap_or(false)
            {
                report.services = filter_services(
                    &report.services,
                    p.mode,
                    p.include_system,
                    p.query.as_deref(),
                );
            }
            Ok(serde_json::to_value(report)?)
        }
        "host.service_inspect" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                service: String,
                manager: String,
                #[serde(default = "default_system_scope")]
                scope: String,
            }
            let p: Params = parse_params(params)?;
            let host = lookup_host(state, &p.host).await?;
            let resolved_auth = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)
            };
            let policy = *state.network_policy.read().await;
            let info = inspect_host_service_with_auth(
                &host,
                &p.service,
                &p.manager,
                &p.scope,
                &state.ssh_pool,
                resolved_auth,
                policy.probe_timeout_ms,
                policy.connect_timeout_secs,
            )
            .await?;
            Ok(serde_json::to_value(info)?)
        }
        "host.service_action" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                service: String,
                manager: String,
                #[serde(default = "default_system_scope")]
                scope: String,
                action: ServiceAction,
            }
            let p: Params = parse_params(params)?;
            let host = lookup_host(state, &p.host).await?;
            let resolved_auth = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)
            };
            let policy = *state.network_policy.read().await;
            let res = run_host_service_action_with_auth(
                &host,
                &p.service,
                &p.manager,
                &p.scope,
                p.action,
                &state.ssh_pool,
                resolved_auth,
                policy.probe_timeout_ms,
                policy.connect_timeout_secs,
            )
            .await?;
            Ok(serde_json::to_value(res)?)
        }

        // --- On-Demand Container Inspect & Lifecycle Actions ---
        "docker.inspect" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                container_id: String,
            }
            let p: Params = parse_params(params)?;
            let host = lookup_host(state, &p.host).await?;
            let resolved_auth = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)
            };
            let info =
                inspect_container_with_auth(&host, &p.container_id, &state.ssh_pool, resolved_auth)
                    .await?;
            Ok(serde_json::to_value(info)?)
        }
        "docker.action" => {
            #[derive(Deserialize)]
            struct Params {
                host: String,
                container_id: String,
                action: DockerAction,
            }
            let p: Params = parse_params(params)?;
            let host = lookup_host(state, &p.host).await?;
            let resolved_auth = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)
            };
            let verb = run_docker_action_with_auth(
                &host,
                &p.container_id,
                p.action,
                &state.ssh_pool,
                resolved_auth,
            )
            .await?;
            Ok(json!({ "ok": true, "action": verb, "container_id": p.container_id }))
        }

        // --- One-time Askpass Callback ---
        "askpass.consume" => {
            #[derive(Deserialize)]
            struct Params {
                token: String,
            }
            let p: Params = parse_params(params)?;
            let secret = state.askpass.consume(&p.token).await?;
            Ok(json!({ "secret": secret }))
        }

        // --- Vault ---
        "vault.status" => {
            let vault = state.vault.read().await;
            Ok(serde_json::to_value(vault.status())?)
        }
        "vault.init" => {
            #[derive(Deserialize)]
            struct Params {
                passphrase: String,
            }
            let p: Params = parse_params(params)?;
            let mut vault = state.vault.write().await;
            let status = vault.init(&p.passphrase)?;
            Ok(serde_json::to_value(status)?)
        }
        "vault.unlock" => {
            #[derive(Deserialize)]
            struct Params {
                passphrase: String,
            }
            let p: Params = parse_params(params)?;
            let mut vault = state.vault.write().await;
            let status = vault.unlock(&p.passphrase)?;
            Ok(serde_json::to_value(status)?)
        }
        "vault.lock" => {
            state.tunnels.close_all().await;
            state.agents.clear_all().await;
            let mut vault = state.vault.write().await;
            let status = vault.lock();
            Ok(serde_json::to_value(status)?)
        }
        "vault.list" => {
            let vault = state.vault.read().await;
            let secrets = vault.list_meta()?;
            Ok(serde_json::to_value(secrets)?)
        }
        "vault.put_secret" => {
            #[derive(Deserialize)]
            struct Params {
                name: String,
                payload: SecretPayload,
                #[serde(default)]
                expires_at: Option<DateTime<Utc>>,
            }
            let p: Params = parse_params(params)?;
            let mut vault = state.vault.write().await;
            let meta = vault.put_secret(p.name, p.payload, p.expires_at)?;
            Ok(serde_json::to_value(meta)?)
        }
        "vault.reveal_secret" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
            }
            let p: Params = parse_params(params)?;
            let vault = state.vault.read().await;
            let (meta, payload) = vault.get_secret(&p.query)?;
            Ok(json!({
                "meta": meta,
                "payload": payload,
            }))
        }
        "vault.delete_secret" => {
            #[derive(Deserialize)]
            struct Params {
                query: String,
            }
            let p: Params = parse_params(params)?;
            let mut vault = state.vault.write().await;
            let removed = vault.delete_secret(&p.query)?;
            Ok(serde_json::to_value(removed)?)
        }
        "vault.export_backup" => {
            #[derive(Deserialize)]
            struct Params {
                passphrase: String,
                #[serde(default = "default_true")]
                include_hosts: bool,
            }
            let p: Params = parse_params(params)?;
            let hosts_list = if p.include_hosts {
                state.hosts.read().await.list().to_vec()
            } else {
                Vec::new()
            };
            let vault = state.vault.read().await;
            let exported = vault.export_encrypted_backup(&p.passphrase, &hosts_list)?;
            Ok(serde_json::to_value(exported)?)
        }
        "vault.import_backup" => {
            #[derive(Deserialize)]
            struct Params {
                envelope_json: String,
                passphrase: String,
                #[serde(default = "default_true")]
                merge: bool,
            }
            let p: Params = parse_params(params)?;
            let (imported_secrets, skipped_secrets, incoming_hosts) = {
                let mut vault = state.vault.write().await;
                vault.import_encrypted_backup(&p.envelope_json, &p.passphrase, p.merge)?
            };
            let (imported_hosts, skipped_hosts) = if !incoming_hosts.is_empty() {
                let mut hosts = state.hosts.write().await;
                hosts.import_backup_hosts(incoming_hosts, p.merge)?
            } else {
                (0, 0)
            };
            state.ssh_pool.evict_all().await;
            Ok(serde_json::to_value(VaultBackupImportResult {
                imported_secrets,
                skipped_secrets,
                imported_hosts,
                skipped_hosts,
            })?)
        }
        "vault.change_passphrase" => {
            #[derive(Deserialize)]
            struct Params {
                new_passphrase: String,
            }
            let p: Params = parse_params(params)?;
            let mut vault = state.vault.write().await;
            let status = vault.change_passphrase(&p.new_passphrase)?;
            Ok(serde_json::to_value(status)?)
        }

        _ => Err(CoreError::InvalidInput(format!("unknown method '{method}'"))),
    }
}

async fn lookup_host(state: &Arc<DaemonState>, query: &str) -> Result<Host, CoreError> {
    let hosts = state.hosts.read().await;
    hosts
        .find(query)
        .cloned()
        .ok_or_else(|| CoreError::NotFound(format!("host '{query}'")))
}

pub(crate) async fn run_and_cache_probe(
    state: &Arc<DaemonState>,
    host: &Host,
    include_docker_stats: bool,
    refresh_static_hw: bool,
) -> HostSnapshot {
    // Build candidate credential plan & read cached hints quickly BEFORE any network I/O
    // so concurrent vault/snapshot writes are never starved by SSH probes.
    let auth_plan = {
        let vault = state.vault.read().await;
        build_auth_candidate_plan(host, &vault)
    };
    let prev_cpu = state.cpu_samples.read().await.get(&host.id).copied();
    let prev_snap = state.snapshots.read().await.get(&host.id).cloned();
    let prev_net = prev_snap.as_ref().and_then(|s| {
        s.network
            .as_ref()
            .map(|n| (n.rx_bytes_total, n.tx_bytes_total, s.sampled_at))
    });
    let policy = *state.network_policy.read().await;

    let probe_started = std::time::Instant::now();
    let (snap, observed_fp, next_cpu, auto_bind) = probe_host_snapshot_with_cascade(
        host,
        &state.ssh_pool,
        &auth_plan,
        ProbeRuntimeHint {
            prev_cpu_sample: prev_cpu,
            prev_net_sample: prev_net,
            cached_system_info: prev_snap.as_ref().and_then(|s| s.system_info.as_ref()),
            prev_containers: prev_snap.as_ref().map(|s| s.containers.as_slice()),
            collect_docker_stats: include_docker_stats,
            refresh_static_hw,
            probe_timeout_ms: Some(policy.probe_timeout_ms),
            connect_timeout_secs: Some(policy.connect_timeout_secs),
        },
    )
    .await;
    state.telemetry.record_probe(
        &host.name,
        probe_started.elapsed().as_millis() as u64,
        snap.error.as_deref(),
    );

    // Persist auto-matched credential binding and/or initial TOFU fingerprint.
    let fp_to_pin = if host.fingerprint.is_none() {
        observed_fp
    } else {
        None
    };
    let auth_to_bind = auto_bind.map(|b| b.auth_ref);
    if auth_to_bind.is_some() || fp_to_pin.is_some() {
        let mut hosts = state.hosts.write().await;
        let _ = hosts.update_auth_and_fingerprint(host.id, auth_to_bind, fp_to_pin);
    }

    if let Some(cpu_sample) = next_cpu {
        state.cpu_samples.write().await.insert(host.id, cpu_sample);
    }
    state.snapshots.write().await.insert(host.id, snap.clone());
    snap
}

pub(crate) async fn build_connect_plan(
    state: &Arc<DaemonState>,
    host_query: &str,
    working_dir: Option<&str>,
    remote_command: Option<&str>,
) -> Result<ConnectPlan, CoreError> {
    let mut host = lookup_host(state, host_query).await?;
    let policy = *state.network_policy.read().await;
    let probe_ms = policy.probe_timeout_ms.max(2000);
    let selection = state
        .ssh_pool
        .select_endpoint(&host, Some(Duration::from_millis(probe_ms)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    // If the host is still in automatic mode (`AgentOrDefault`), run a fast silent cascade
    // against Portico Vault & local keys so opening a terminal immediately reuses any imported
    // Vault key (and remembers the binding) instead of forcing manual selection.
    if matches!(host.auth, AuthRef::AgentOrDefault) {
        let plan = {
            let vault = state.vault.read().await;
            build_auth_candidate_plan(&host, &vault)
        };
        if !plan.vault_keys.is_empty() || !plan.local_keys.is_empty() {
            let (ka_interval, ka_max, idle_secs) = state.ssh_pool.keepalive_settings();
            let cascade_opts = AuthCascadeOptions {
                allow_interactive_agent: false,
                probe_one_password_silently: false,
                max_handshakes: 3,
                timeout: Duration::from_secs(policy.connect_timeout_secs.clamp(3, 15)),
                trust_new_fingerprint: true,
            };
            if let CascadeOutcome::Authenticated(authed) = connect_ssh_with_cascade_in_pool(
                Some(&state.ssh_pool),
                &host,
                &endpoint.address,
                endpoint.port,
                &plan,
                cascade_opts,
                ka_interval,
                ka_max,
                idle_secs,
            )
            .await
            {
                let fp_opt = if host.fingerprint.is_none() && !authed.fingerprint.is_empty() {
                    Some(authed.fingerprint.clone())
                } else {
                    None
                };
                if let Some(auth_ref) = authed.should_auto_bind {
                    let mut hosts = state.hosts.write().await;
                    let _ = hosts.update_auth_and_fingerprint(
                        host.id,
                        Some(auth_ref.clone()),
                        fp_opt,
                    );
                    host.auth = auth_ref;
                }
                state
                    .ssh_pool
                    .insert_authenticated_session(
                        host.id,
                        endpoint.endpoint_id,
                        authed.fingerprint,
                        authed.handle,
                    )
                    .await;
            }
        }
    }

    let mut agent_socket = None;
    let mut askpass_token = None;
    let mut identity_file = None;

    match &host.auth {
        AuthRef::VaultSecret { .. } => {
            let resolved = {
                let vault = state.vault.read().await;
                resolve_host_auth(&host, &vault)?
            };
            match resolved {
                ResolvedAuth::PrivateKey(key) => {
                    let slot = format!("{}", host.id);
                    let sock = state.agents.ensure_key_agent(&slot, &key).await?;
                    agent_socket = Some(sock);
                }
                ResolvedAuth::Password(pw) => {
                    let token = state.askpass.issue(pw).await;
                    askpass_token = Some(token);
                }
            }
        }
        AuthRef::ExternalKeyFile { path } => {
            identity_file = Some(path.clone());
        }
        AuthRef::AgentOrDefault => {}
    }

    let shares_endpoint = state
        .hosts
        .read()
        .await
        .shares_endpoint_with_other(host.id, &endpoint.address, endpoint.port);
    let mut ssh_args = build_ssh_args_with_options(
        &host,
        &endpoint,
        identity_file.as_deref(),
        working_dir,
        remote_command,
        policy,
        shares_endpoint,
    );
    // When authenticating with a saved password, disable publickey attempts so OpenSSH never
    // offers 10+ SSH Agent keys and hits remote `MaxAuthTries` ("Too many authentication failures").
    if askpass_token.is_some() {
        ssh_args.splice(
            0..0,
            [
                "-o".into(),
                "PubkeyAuthentication=no".into(),
                "-o".into(),
                "PreferredAuthentications=password,keyboard-interactive".into(),
            ],
        );
    }

    Ok(ConnectPlan {
        host_id: host.id,
        host_name: host.name,
        username: host.username,
        endpoint,
        host_key_alias: format!("portico-{}", host.id),
        agent_socket,
        askpass_token,
        identity_file,
        proxy_jump: host.proxy_jump,
        ssh_args,
    })
}

async fn handle_enroll_key(
    state: &Arc<DaemonState>,
    input: EnrollKeyInput,
) -> Result<EnrollKeyResult, CoreError> {
    // Ensure vault is unlocked before touching the remote server so we can safely persist the new key.
    {
        let vault = state.vault.read().await;
        if !vault.is_initialized() {
            return Err(CoreError::VaultNotInitialized);
        }
        if !vault.is_unlocked() {
            return Err(CoreError::VaultLocked);
        }
    }

    let host = lookup_host(state, &input.host).await?;
    let selection = state
        .ssh_pool
        .select_endpoint(&host, Some(Duration::from_millis(3000)))
        .await;
    let endpoint = selection
        .selected
        .ok_or_else(|| CoreError::Unreachable(host.name.clone()))?;

    let secret_name = input
        .key_name
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| format!("portico-{}", host.name.to_lowercase().replace(' ', "-")));
    let comment = format!("portico:{secret_name}");

    let (generated, fingerprint) = enroll_ed25519_key_with_pool(
        &state.ssh_pool,
        &host,
        &endpoint.address,
        endpoint.port,
        &input.password,
        host.fingerprint.clone(),
        input.trust_new_fingerprint,
        &comment,
    )
    .await?;

    let secret_meta = {
        let mut vault = state.vault.write().await;
        vault.put_secret(
            &secret_name,
            SecretPayload::SshPrivateKey {
                private_key_pem: generated.private_key_pem,
                passphrase: None,
                public_key: Some(generated.public_key_openssh.clone()),
            },
            None,
        )?
    };

    {
        let mut hosts = state.hosts.write().await;
        hosts.update_auth_and_fingerprint(
            host.id,
            Some(AuthRef::VaultSecret {
                secret_id: secret_meta.id,
            }),
            Some(fingerprint.clone()),
        )?;
    }
    state.ssh_pool.evict(host.id).await;

    Ok(EnrollKeyResult {
        host_id: host.id,
        host_name: host.name,
        secret_id: secret_meta.id,
        secret_name: secret_meta.name,
        public_key: generated.public_key_openssh,
        host_fingerprint: fingerprint,
        verified: true,
    })
}

fn default_true() -> bool {
    true
}

fn default_system_scope() -> String {
    "system".to_string()
}

fn parse_params<T: for<'de> Deserialize<'de>>(params: Value) -> Result<T, CoreError> {
    serde_json::from_value(params).map_err(|e| CoreError::InvalidInput(format!("invalid params: {e}")))
}

fn error_code(err: &CoreError) -> &'static str {
    match err {
        CoreError::NotFound(_) => "not_found",
        CoreError::AlreadyExists(_) => "already_exists",
        CoreError::InvalidInput(_) => "invalid_input",
        CoreError::VaultNotInitialized => "vault_not_initialized",
        CoreError::VaultAlreadyInitialized => "vault_already_initialized",
        CoreError::VaultLocked => "vault_locked",
        CoreError::InvalidPassphrase => "invalid_passphrase",
        CoreError::Crypto(_) => "crypto_error",
        CoreError::Ssh(_) => "ssh_error",
        CoreError::FingerprintMismatch { .. } => "fingerprint_mismatch",
        CoreError::Unreachable(_) => "unreachable",
        CoreError::Io(_) => "io_error",
        CoreError::Serialization(_) => "serialization_error",
    }
}

#[cfg(test)]
mod tests {
    use portico_core::AppPaths;
    use tempfile::tempdir;

    use super::*;

    #[test]
    fn canonical_rpc_method_maps_clean_names_and_preserves_legacy_ai_aliases() {
        assert_eq!(canonical_rpc_method("exec.run"), "ai.exec");
        assert_eq!(canonical_rpc_method("exec.start"), "ai.exec_start");
        assert_eq!(canonical_rpc_method("exec.poll"), "ai.exec_poll");
        assert_eq!(canonical_rpc_method("exec.cancel"), "ai.exec_cancel");
        assert_eq!(canonical_rpc_method("exec.read_output"), "ai.read_output");
        assert_eq!(canonical_rpc_method("fleet.overview"), "ai.overview");
        assert_eq!(canonical_rpc_method("host.inspect"), "ai.inspect");
        assert_eq!(canonical_rpc_method("host.service"), "ai.service");
        assert_eq!(canonical_rpc_method("cmd.run"), "ai.run_atomic");
        assert_eq!(canonical_rpc_method("tunnel.open"), "ai.tunnel_open");
        assert_eq!(canonical_rpc_method("ai.exec"), "ai.exec");
        assert_eq!(canonical_rpc_method("tunnel.rule_list"), "tunnel.rule_list");
    }

    #[tokio::test]
    async fn daemon_status_tracks_in_flight_exec_calls_via_raii_guard() {
        let dir = tempdir().unwrap();
        let (state, _rx) = DaemonState::load(AppPaths::from_data_dir(dir.path())).unwrap();
        assert_eq!(state.status().await.active_exec_calls, 0);

        {
            let _g1 = state.track_rpc_call("exec.run");
            let _g2 = state.track_rpc_call("ai.exec");
            let _g3 = state.track_rpc_call("host.list");
            assert_eq!(state.active_exec_count(), 2);
            assert_eq!(state.active_rpc_count(), 3);
            assert_eq!(state.status().await.active_exec_calls, 2);
        }

        assert_eq!(state.active_exec_count(), 0);
        assert_eq!(state.active_rpc_count(), 0);
        assert_eq!(state.status().await.active_exec_calls, 0);
    }
}
