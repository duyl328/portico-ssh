use std::collections::BTreeMap;

use clap::{Args, Subcommand};
use portico_core::ai::{
    NativePromptDecision, detect_caller_attribution_from_env, normalize_agent_kind,
    prompt_approval_native,
};
use portico_core::AppPaths;
use portico_protocol::{
    AiActivitySnapshot, AiApprovalMode, AiApprovalPolicyConfig, AiAsyncJobStartRequest,
    AiAsyncJobStatus, AiExecRequest, AiExecResponse, AiExecStatus, AiFleetOverview,
    AiFsPatchRequest, AiFsPatchResponse, AiFsSearchRequest, AiFsSearchResponse, AiFsUndoRequest,
    AiHostInspect, AiHostServicesReport, AiOutputPage, AiRepoStatusResponse, AiRunAtomicRequest,
    AiServiceReport, AiTunnelInfo, AiTunnelOpenRequest, ApprovalHandoverResult, ApprovalRecord,
    LaunchTerminalInput, LaunchTerminalResult, RemoteSyncRequest, RemoteSyncResponse, TerminalApp,
};
use serde::Serialize;
use serde_json::json;
use uuid::Uuid;

use crate::client::{CliError, CliResult, IpcClient};

#[derive(Debug, Args)]
pub struct AiArgs {
    /// Emit pretty-printed JSON instead of token-saving compact single-line JSON
    #[arg(long)]
    pub pretty: bool,

    #[command(subcommand)]
    pub action: AiAction,
}

#[derive(Debug, Subcommand)]
pub enum AiAction {
    #[command(flatten)]
    Remote(RemoteAction),
    /// List running/starting services and boot/login auto-start services on a host
    Services {
        host: String,
        /// Filter mode: all, active, starting, autostart
        #[arg(long, default_value = "all")]
        mode: String,
        /// Include OS built-in services
        #[arg(long)]
        include_system: bool,
        /// Optional substring filter
        #[arg(long)]
        query: Option<String>,
        /// Maximum entries to return
        #[arg(long)]
        max_items: Option<usize>,
    },
}

#[derive(Debug, Subcommand)]
pub enum RemoteAction {
    /// Compact fleet overview (online status, RTT, CPU/Mem/Disk/GPU/Docker, warnings)
    #[command(alias = "ov")]
    Overview {
        /// Force fresh live probes instead of using cached snapshots
        #[arg(long)]
        refresh: bool,
    },
    /// Inspect one host: live metrics + HostProfile (with cautions) + available atomic commands
    #[command(alias = "info")]
    Inspect {
        host: String,
        #[arg(long)]
        no_refresh: bool,
        /// Include full container objects instead of compact summaries
        #[arg(long)]
        full_containers: bool,
    },
    /// Intent-level remote service check (Docker -> systemd -> brew -> launchd -> process + errors)
    #[command(alias = "svc")]
    Service { host: String, service: String },
    /// Read-only remote directory listing
    FsList {
        host: String,
        path: Option<String>,
        #[arg(long)]
        workspace: Option<String>,
    },
    /// Read a bounded line range of a remote file (returns optimistic lock `content_hash`)
    FsRead {
        host: String,
        path: String,
        #[arg(long)]
        workspace: Option<String>,
        #[arg(long, alias = "start-line", default_value_t = 1)]
        start: usize,
        #[arg(long, default_value_t = 80)]
        count: usize,
    },
    /// Fast read-only remote code search (auto rg -> grep fallback, skips .git/target/node_modules)
    FsSearch {
        host: String,
        pattern: String,
        #[arg(long)]
        path: Option<String>,
        #[arg(long)]
        workspace: Option<String>,
        #[arg(long)]
        glob: Option<String>,
        #[arg(long)]
        max_results: Option<usize>,
    },
    /// Exact search-replace patch on a remote file with optimistic hash lock, .bak backup & L2 diff gate
    FsPatch {
        host: String,
        path: String,
        #[arg(long)]
        old_text: String,
        #[arg(long)]
        new_text: String,
        #[arg(long)]
        workspace: Option<String>,
        #[arg(long)]
        replace_all: bool,
        #[arg(long)]
        expected_hash: Option<String>,
        #[arg(long)]
        approval_id: Option<Uuid>,
        #[arg(long)]
        source: Option<String>,
        /// Brief human-readable intent shown in AI activity & approval popups
        #[arg(long)]
        task: Option<String>,
    },
    /// Roll back a remote file from its `.portico.bak` backup (L2 controlled)
    FsUndo {
        host: String,
        path: String,
        #[arg(long)]
        workspace: Option<String>,
        #[arg(long)]
        backup_path: Option<String>,
        #[arg(long)]
        approval_id: Option<Uuid>,
        #[arg(long)]
        source: Option<String>,
        #[arg(long)]
        task: Option<String>,
    },
    /// Compact project snapshot: git branch, short status, diff stat, and 2-level tree
    #[command(alias = "repo")]
    RepoStatus {
        host: String,
        #[arg(long)]
        path: Option<String>,
        #[arg(long)]
        workspace: Option<String>,
    },
    /// Open a temporary loopback-only (127.0.0.1) SSH local port forward managed by porticod
    TunnelOpen {
        host: String,
        remote_port: u16,
        #[arg(long, default_value = "127.0.0.1")]
        remote_host: String,
        #[arg(long)]
        local_port: Option<u16>,
        #[arg(long)]
        ttl_secs: Option<u64>,
        #[arg(long)]
        label: Option<String>,
    },
    /// List active daemon-managed SSH tunnels
    TunnelList,
    /// Close an active tunnel by ID
    TunnelClose { id: String },
    /// Execute a user-defined atomic command or composed playbook
    #[command(name = "run", alias = "run-atomic")]
    RunAtomic {
        host: String,
        command: String,
        /// Parameter pairs in `key=value` format (repeatable)
        #[arg(long = "param", short = 'p')]
        params: Vec<String>,
        #[arg(long)]
        approval_id: Option<Uuid>,
        #[arg(long)]
        source: Option<String>,
        #[arg(long)]
        task: Option<String>,
    },
    /// Execute a policy-gated remote command with automatic output compaction & streaming timeout
    #[command(alias = "x")]
    Exec {
        host: String,
        command: String,
        #[arg(long)]
        cwd: Option<String>,
        #[arg(long)]
        workspace: Option<String>,
        /// Cross-platform environment variables in `KEY=VALUE` format (repeatable)
        #[arg(long = "env", short = 'e')]
        env: Vec<String>,
        #[arg(long, aliases = ["timeout-secs", "timeout"])]
        sample_secs: Option<u64>,
        #[arg(long)]
        max_lines: Option<usize>,
        /// Disable structural/spike folding and return exact cleaned lines
        #[arg(long)]
        raw: bool,
        /// Auto-promote to background async job (`job_id`) if still running after `--sample-secs`
        #[arg(long)]
        auto_async: bool,
        /// Exit with the remote command's non-zero exit code (or 1 on error/timeout) after printing JSON
        #[arg(long)]
        propagate_exit_code: bool,
        #[arg(long)]
        approval_id: Option<Uuid>,
        /// If approval is required, immediately show a lightweight native OS dialog (no Desktop GUI required)
        #[arg(long)]
        prompt: bool,
        /// Return immediately with `pending_approval` instead of waiting for user click in Portico popup
        #[arg(long)]
        no_wait: bool,
        #[arg(long)]
        source: Option<String>,
        #[arg(long)]
        task: Option<String>,
    },
    /// Start a long-running remote command asynchronously (returns job_id for incremental polling)
    #[command(alias = "start")]
    ExecStart {
        host: String,
        command: String,
        #[arg(long)]
        cwd: Option<String>,
        #[arg(long)]
        workspace: Option<String>,
        /// Cross-platform environment variables in `KEY=VALUE` format (repeatable)
        #[arg(long = "env", short = 'e')]
        env: Vec<String>,
        #[arg(long, aliases = ["sample-secs", "timeout"])]
        timeout_secs: Option<u64>,
        #[arg(long)]
        approval_id: Option<Uuid>,
        #[arg(long)]
        source: Option<String>,
        #[arg(long)]
        task: Option<String>,
    },
    /// Sync a local directory (or git-changed files) into a remote workspace/dir via compressed SFTP
    Sync {
        host: String,
        local_dir: String,
        #[arg(long)]
        workspace: Option<String>,
        #[arg(long)]
        remote_dir: Option<String>,
        /// Optional subpaths relative to `local_dir` (repeatable)
        #[arg(long = "path", short = 'p')]
        paths: Vec<String>,
        /// Additional exclude patterns (repeatable)
        #[arg(long = "exclude")]
        exclude: Vec<String>,
        /// Sync only git-modified and untracked files
        #[arg(long)]
        only_git_changed: bool,
        /// Preview file list without uploading
        #[arg(long)]
        dry_run: bool,
    },
    /// Poll incremental stdout/stderr lines from an async job started via `exec-start`
    #[command(alias = "poll")]
    ExecPoll {
        job_id: String,
        #[arg(long, default_value_t = 0)]
        cursor: usize,
        #[arg(long, aliases = ["count", "limit", "lines"], default_value_t = 80)]
        max_lines: usize,
    },
    /// Cancel a running async remote job
    #[command(alias = "cancel")]
    ExecCancel { job_id: String },
    /// Paginate omitted lines from a previous compacted output reference
    #[command(alias = "out")]
    ReadOutput {
        output_ref: String,
        #[arg(long, alias = "start-line", default_value_t = 1)]
        start: usize,
        #[arg(long, aliases = ["max-lines", "limit", "lines"], default_value_t = 60)]
        count: usize,
    },
    /// Open an interactive external native terminal for the human user
    #[command(alias = "open")]
    OpenTerminal {
        host: String,
        #[arg(long)]
        dir: Option<String>,
    },
    /// View or set Portico's AI approval mode (guard-high-risk | delegate-to-agent | strict)
    ApprovalMode {
        /// Optional new mode: guard-high-risk, delegate-to-agent, or strict
        mode: Option<String>,
    },
    /// Inspect currently connected AI sessions and recent audited AI calls
    Activity {
        #[arg(long, default_value_t = 30)]
        limit: usize,
    },
}

pub async fn run(args: AiArgs, paths: &AppPaths, global_json: bool) -> CliResult<()> {
    let pretty = args.pretty && !global_json;
    match args.action {
        AiAction::Remote(action) => run_remote(action, pretty, paths, global_json).await,
        AiAction::Services {
            host,
            mode,
            include_system,
            query,
            max_items,
        } => {
            let client = IpcClient::new(paths.ipc_endpoint());
            let res: AiHostServicesReport = client
                .call(
                    "remote.services",
                    with_cli_attribution(
                        json!({
                            "host": host,
                            "mode": mode,
                            "include_system": include_system,
                            "query": query,
                            "max_items": max_items,
                        }),
                        None,
                    ),
                )
                .await?;
            emit_ai(&res, pretty)
        }
    }
}

fn with_cli_attribution(params: serde_json::Value, explicit_source: Option<&str>) -> serde_json::Value {
    let detected = detect_caller_attribution_from_env();
    with_cli_attribution_from(params, explicit_source, detected)
}

fn with_cli_attribution_from(
    mut params: serde_json::Value,
    explicit_source: Option<&str>,
    detected: portico_core::ai::CallerAttribution,
) -> serde_json::Value {
    let resolved_source = explicit_source
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .unwrap_or(detected.source);
    let resolved_kind = normalize_agent_kind(&resolved_source);

    if let Some(obj) = params.as_object_mut() {
        obj.entry("_ai_source".to_string())
            .or_insert_with(|| json!(resolved_source));
        obj.entry("_ai_agent_kind".to_string())
            .or_insert_with(|| json!(resolved_kind));
        if let Some(sid) = detected.session_id {
            obj.entry("_ai_session_id".to_string())
                .or_insert_with(|| json!(sid));
        }
        if let Some(lbl) = detected.session_label {
            obj.entry("_ai_session_label".to_string())
                .or_insert_with(|| json!(lbl));
        }
        if let Some(cwd) = detected.cwd {
            obj.entry("_ai_cwd".to_string())
                .or_insert_with(|| json!(cwd));
        }
    }
    params
}

pub async fn run_remote(
    action: RemoteAction,
    pretty_flag: bool,
    paths: &AppPaths,
    global_json: bool,
) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    let pretty = pretty_flag && !global_json;

    match action {
        RemoteAction::Overview { refresh } => {
            let res: AiFleetOverview = client
                .call(
                    "fleet.overview",
                    with_cli_attribution(json!({ "refresh": refresh }), None),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::Inspect {
            host,
            no_refresh,
            full_containers,
        } => {
            let res: AiHostInspect = client
                .call(
                    "host.inspect",
                    with_cli_attribution(
                        json!({
                            "host": host,
                            "refresh": !no_refresh,
                            "full_containers": full_containers
                        }),
                        None,
                    ),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::Service { host, service } => {
            let res: AiServiceReport = client
                .call(
                    "host.service",
                    with_cli_attribution(json!({ "host": host, "service": service }), None),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::FsList {
            host,
            path,
            workspace,
        } => {
            let res: AiExecResponse = client
                .call(
                    "remote.fs_list",
                    with_cli_attribution(
                        json!({ "host": host, "path": path, "workspace": workspace }),
                        None,
                    ),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::FsRead {
            host,
            path,
            workspace,
            start,
            count,
        } => {
            let res: AiExecResponse = client
                .call(
                    "remote.fs_read",
                    with_cli_attribution(
                        json!({ "host": host, "path": path, "workspace": workspace, "start": start, "count": count }),
                        None,
                    ),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::FsSearch {
            host,
            pattern,
            path,
            workspace,
            glob,
            max_results,
        } => {
            let req = AiFsSearchRequest {
                host,
                pattern,
                path,
                workspace,
                glob,
                max_results,
            };
            let res: AiFsSearchResponse = client
                .call(
                    "remote.fs_search",
                    with_cli_attribution(serde_json::to_value(req)?, None),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::FsPatch {
            host,
            path,
            old_text,
            new_text,
            workspace,
            replace_all,
            expected_hash,
            approval_id,
            source,
            task,
        } => {
            let explicit_source = source.clone();
            let detected = detect_caller_attribution_from_env();
            let req = AiFsPatchRequest {
                host,
                path,
                workspace,
                old_text,
                new_text,
                replace_all,
                edits: Vec::new(),
                expected_hash,
                approval_id,
                source: source.or(Some(detected.source)),
                task,
                wait_approval_secs: Some(120),
            };
            let res: AiFsPatchResponse = client
                .call(
                    "remote.fs_patch",
                    with_cli_attribution(serde_json::to_value(req)?, explicit_source.as_deref()),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::FsUndo {
            host,
            path,
            workspace,
            backup_path,
            approval_id,
            source,
            task,
        } => {
            let explicit_source = source.clone();
            let detected = detect_caller_attribution_from_env();
            let req = AiFsUndoRequest {
                host,
                path,
                workspace,
                backup_path,
                approval_id,
                source: source.or(Some(detected.source)),
                task,
                wait_approval_secs: Some(120),
            };
            let res: AiFsPatchResponse = client
                .call(
                    "remote.fs_undo",
                    with_cli_attribution(serde_json::to_value(req)?, explicit_source.as_deref()),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::RepoStatus {
            host,
            path,
            workspace,
        } => {
            let res: AiRepoStatusResponse = client
                .call(
                    "remote.repo_status",
                    with_cli_attribution(
                        json!({ "host": host, "path": path, "workspace": workspace }),
                        None,
                    ),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::TunnelOpen {
            host,
            remote_port,
            remote_host,
            local_port,
            ttl_secs,
            label,
        } => {
            let req = AiTunnelOpenRequest {
                host,
                remote_host,
                remote_port,
                local_port,
                ttl_secs,
                label,
            };
            let res: AiTunnelInfo = client
                .call(
                    "tunnel.open",
                    with_cli_attribution(serde_json::to_value(req)?, None),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::TunnelList => {
            let res: Vec<AiTunnelInfo> = client
                .call("tunnel.list", with_cli_attribution(json!({}), None))
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::TunnelClose { id } => {
            let res: AiTunnelInfo = client
                .call("tunnel.close", with_cli_attribution(json!({ "id": id }), None))
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::RunAtomic {
            host,
            command,
            params,
            approval_id,
            source,
            task,
        } => {
            let explicit_source = source.clone();
            let detected = detect_caller_attribution_from_env();
            let parsed = parse_kv_params(&params)?;
            let req = AiRunAtomicRequest {
                host,
                command,
                params: parsed,
                approval_id,
                source: source.or(Some(detected.source)),
                task,
                wait_approval_secs: Some(120),
            };
            let res: AiExecResponse = client
                .call(
                    "cmd.run",
                    with_cli_attribution(serde_json::to_value(req)?, explicit_source.as_deref()),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::Exec {
            host,
            command,
            cwd,
            workspace,
            env,
            sample_secs,
            max_lines,
            raw,
            auto_async,
            propagate_exit_code,
            approval_id,
            prompt,
            no_wait,
            source,
            task,
        } => {
            let explicit_source = source.clone();
            let detected = detect_caller_attribution_from_env();
            let parsed_env = parse_kv_params(&env)?;
            let mut req = AiExecRequest {
                host,
                command,
                cwd,
                workspace,
                sample_secs,
                max_lines,
                raw,
                env: parsed_env,
                auto_async: if auto_async { Some(true) } else { None },
                approval_id,
                source: source.or(Some(detected.source)),
                task,
                wait_approval_secs: if prompt || no_wait { Some(0) } else { Some(120) },
                session_id: None,
            };
            let res: AiExecResponse = client
                .call(
                    "exec.run",
                    with_cli_attribution(serde_json::to_value(&req)?, explicit_source.as_deref()),
                )
                .await?;
            if prompt && res.status == AiExecStatus::PendingApproval {
                if let Some(pending_id) = res.approval_id {
                    let rec: ApprovalRecord = client
                        .call("approval.get", json!({ "id": pending_id }))
                        .await?;
                    let rec_clone = rec.clone();
                    let decision = tokio::task::spawn_blocking(move || {
                        prompt_approval_native(&rec_clone, false)
                    })
                    .await
                    .map_err(|e| CliError::Message(format!("prompt failed: {e}")))??;
                    match decision {
                        NativePromptDecision::Approve => {
                            let _: ApprovalRecord = client
                                .call(
                                    "approval.decide",
                                    json!({ "id": pending_id, "approve": true }),
                                )
                                .await?;
                            req.approval_id = Some(pending_id);
                            let final_res: AiExecResponse = client
                                .call(
                                    "exec.run",
                                    with_cli_attribution(
                                        serde_json::to_value(&req)?,
                                        explicit_source.as_deref(),
                                    ),
                                )
                                .await?;
                            return emit_exec_result(&final_res, pretty, propagate_exit_code);
                        }
                        NativePromptDecision::Handover => {
                            let handover: ApprovalHandoverResult = client
                                .call("approval.handover", json!({ "id": pending_id }))
                                .await?;
                            return emit_ai(&handover, pretty);
                        }
                        NativePromptDecision::Reject => {
                            let _: ApprovalRecord = client
                                .call(
                                    "approval.decide",
                                    json!({ "id": pending_id, "approve": false }),
                                )
                                .await?;
                            let mut rejected = res;
                            rejected.status = AiExecStatus::Rejected;
                            rejected.summary = Some("Rejected by user via native prompt.".into());
                            return emit_ai(&rejected, pretty);
                        }
                        NativePromptDecision::Cancelled => {}
                    }
                }
            }
            emit_exec_result(&res, pretty, propagate_exit_code)
        }
        RemoteAction::ExecStart {
            host,
            command,
            cwd,
            workspace,
            env,
            timeout_secs,
            approval_id,
            source,
            task,
        } => {
            let explicit_source = source.clone();
            let detected = detect_caller_attribution_from_env();
            let parsed_env = parse_kv_params(&env)?;
            let req = AiAsyncJobStartRequest {
                host,
                command,
                cwd,
                workspace,
                env: parsed_env,
                timeout_secs,
                approval_id,
                source: source.or(Some(detected.source)),
                task,
                wait_approval_secs: Some(120),
                session_id: None,
            };
            let res: AiAsyncJobStatus = client
                .call(
                    "exec.start",
                    with_cli_attribution(serde_json::to_value(req)?, explicit_source.as_deref()),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::Sync {
            host,
            local_dir,
            workspace,
            remote_dir,
            paths,
            exclude,
            only_git_changed,
            dry_run,
        } => {
            let req = RemoteSyncRequest {
                host,
                local_dir,
                workspace,
                remote_dir,
                paths,
                exclude,
                only_git_changed,
                dry_run,
            };
            let res: RemoteSyncResponse = client
                .call(
                    "remote.sync",
                    with_cli_attribution(serde_json::to_value(req)?, None),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::ExecPoll {
            job_id,
            cursor,
            max_lines,
        } => {
            let res: AiAsyncJobStatus = client
                .call(
                    "exec.poll",
                    with_cli_attribution(
                        json!({ "job_id": job_id, "cursor": cursor, "max_lines": max_lines }),
                        None,
                    ),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::ExecCancel { job_id } => {
            let res: AiAsyncJobStatus = client
                .call(
                    "exec.cancel",
                    with_cli_attribution(json!({ "job_id": job_id }), None),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::ReadOutput {
            output_ref,
            start,
            count,
        } => {
            let res: AiOutputPage = client
                .call(
                    "exec.read_output",
                    with_cli_attribution(
                        json!({ "output_ref": output_ref, "start_line": start, "count": count }),
                        None,
                    ),
                )
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::OpenTerminal { host, dir } => {
            let input = LaunchTerminalInput {
                host,
                terminal: TerminalApp::Auto,
                remote_command: None,
                working_dir: dir,
            };
            let res: LaunchTerminalResult = client
                .call("host.launch_terminal", serde_json::to_value(input)?)
                .await?;
            emit_ai(&res, pretty)
        }
        RemoteAction::ApprovalMode { mode } => {
            let res: AiApprovalPolicyConfig = if let Some(raw_mode) = mode {
                let parsed = match raw_mode.trim().to_ascii_lowercase().as_str() {
                    "strict" => AiApprovalMode::Strict,
                    "guard-high-risk" | "guard_high_risk" | "guard" => AiApprovalMode::GuardHighRisk,
                    "delegate-to-agent" | "delegate_to_agent" | "delegate" | "agent" => {
                        AiApprovalMode::DelegateToAgent
                    }
                    other => {
                        return Err(CliError::Message(format!(
                            "invalid approval mode '{other}' (expected: guard-high-risk, delegate-to-agent, or strict)"
                        )));
                    }
                };
                client
                    .call("config.ai_approval.set", serde_json::to_value(AiApprovalPolicyConfig { mode: parsed })?)
                    .await?
            } else {
                client.call("config.ai_approval.get", json!({})).await?
            };
            emit_ai(&res, pretty)
        }
        RemoteAction::Activity { limit } => {
            let res: AiActivitySnapshot = client
                .call("ai.activity", json!({ "limit": limit }))
                .await?;
            emit_ai(&res, pretty)
        }
    }
}

fn emit_exec_result(
    res: &AiExecResponse,
    pretty: bool,
    propagate_exit_code: bool,
) -> CliResult<()> {
    emit_ai(res, pretty)?;
    if propagate_exit_code {
        if res.status != AiExecStatus::Ok {
            let code = res
                .exit_code
                .filter(|&c| c != 0)
                .map(|c| (c as i32).clamp(1, 255))
                .unwrap_or(1);
            return Err(CliError::SilentExit(code));
        }
        if let Some(code) = res.exit_code.filter(|&c| c != 0) {
            return Err(CliError::SilentExit((code as i32).clamp(1, 255)));
        }
    }
    Ok(())
}

fn emit_ai<T: Serialize>(value: &T, pretty: bool) -> CliResult<()> {
    if pretty {
        println!("{}", serde_json::to_string_pretty(value)?);
    } else {
        // Default compact single-line JSON saves 35-50% tokens for LLM callers.
        println!("{}", serde_json::to_string(value)?);
    }
    Ok(())
}

fn parse_kv_params(items: &[String]) -> CliResult<BTreeMap<String, String>> {
    let mut map = BTreeMap::new();
    for item in items {
        let Some((k, v)) = item.split_once('=') else {
            return Err(CliError::Message(format!(
                "invalid --param '{item}', expected key=value"
            )));
        };
        map.insert(k.trim().to_string(), v.to_string());
    }
    Ok(map)
}

#[cfg(test)]
mod tests {
    use clap::Parser;
    use serde_json::json;

    use crate::{Cli, Command};

    use super::{AiAction, RemoteAction, with_cli_attribution_from};

    #[test]
    fn inspect_cli_parses_full_containers_flag() {
        let parsed = Cli::try_parse_from([
            "portico",
            "ai",
            "inspect",
            "prod-jp",
            "--no-refresh",
            "--full-containers",
        ])
        .unwrap();
        match parsed.command {
            Command::Ai(ai) => match ai.action {
                AiAction::Remote(RemoteAction::Inspect {
                    host,
                    no_refresh,
                    full_containers,
                }) => {
                    assert_eq!(host, "prod-jp");
                    assert!(no_refresh);
                    assert!(full_containers);
                }
                other => panic!("unexpected ai action: {other:?}"),
            },
            other => panic!("unexpected command: {other:?}"),
        }
    }

    #[test]
    fn read_output_accepts_count_max_lines_limit_and_lines_aliases() {
        for flag in ["--count", "--max-lines", "--limit", "--lines"] {
            let parsed = Cli::try_parse_from([
                "portico",
                "ai",
                "read-output",
                "out_deadbeef",
                "--start",
                "10",
                flag,
                "120",
            ])
            .unwrap_or_else(|e| panic!("failed to parse {flag}: {e}"));
            match parsed.command {
                Command::Ai(ai) => match ai.action {
                    AiAction::Remote(RemoteAction::ReadOutput {
                        output_ref,
                        start,
                        count,
                    }) => {
                        assert_eq!(output_ref, "out_deadbeef");
                        assert_eq!(start, 10);
                        assert_eq!(count, 120);
                    }
                    other => panic!("unexpected ai action: {other:?}"),
                },
                other => panic!("unexpected command: {other:?}"),
            }
        }
    }

    #[test]
    fn exec_parses_propagate_exit_code_flag() {
        let parsed = Cli::try_parse_from([
            "portico",
            "ai",
            "exec",
            "win-box",
            "cargo test",
            "--propagate-exit-code",
        ])
        .unwrap();
        match parsed.command {
            Command::Ai(ai) => match ai.action {
                AiAction::Remote(RemoteAction::Exec {
                    propagate_exit_code,
                    ..
                }) => assert!(propagate_exit_code),
                other => panic!("unexpected ai action: {other:?}"),
            },
            other => panic!("unexpected command: {other:?}"),
        }
    }

    #[test]
    fn exec_and_exec_start_accept_timeout_and_sample_aliases() {
        for flag in ["--sample-secs", "--timeout-secs", "--timeout"] {
            let parsed = Cli::try_parse_from([
                "portico",
                "ai",
                "exec",
                "win-box",
                "cargo test",
                flag,
                "120",
            ])
            .unwrap_or_else(|e| panic!("exec failed to parse {flag}: {e}"));
            match parsed.command {
                Command::Ai(ai) => match ai.action {
                    AiAction::Remote(RemoteAction::Exec { sample_secs, .. }) => {
                        assert_eq!(sample_secs, Some(120))
                    }
                    other => panic!("unexpected ai action: {other:?}"),
                },
                other => panic!("unexpected command: {other:?}"),
            }
        }

        for flag in ["--timeout-secs", "--sample-secs", "--timeout"] {
            let parsed = Cli::try_parse_from([
                "portico",
                "ai",
                "exec-start",
                "win-box",
                "cargo test",
                flag,
                "300",
            ])
            .unwrap_or_else(|e| panic!("exec-start failed to parse {flag}: {e}"));
            match parsed.command {
                Command::Ai(ai) => match ai.action {
                    AiAction::Remote(RemoteAction::ExecStart { timeout_secs, .. }) => {
                        assert_eq!(timeout_secs, Some(300))
                    }
                    other => panic!("unexpected ai action: {other:?}"),
                },
                other => panic!("unexpected command: {other:?}"),
            }
        }
    }

    #[test]
    fn top_level_pssh_short_commands_parse_without_ai_namespace() {
        let exec_parsed = Cli::try_parse_from(["pssh", "x", "5090", "nvidia-smi"]).unwrap();
        assert!(matches!(
            exec_parsed.command,
            Command::Remote(RemoteAction::Exec { ref host, ref command, .. })
                if host == "5090" && command == "nvidia-smi"
        ));

        let ov_parsed = Cli::try_parse_from(["pssh", "ov"]).unwrap();
        assert!(matches!(
            ov_parsed.command,
            Command::Remote(RemoteAction::Overview { refresh: false })
        ));

        let info_parsed = Cli::try_parse_from(["pssh", "info", "5090"]).unwrap();
        assert!(matches!(
            info_parsed.command,
            Command::Remote(RemoteAction::Inspect { ref host, .. }) if host == "5090"
        ));

        let open_parsed = Cli::try_parse_from(["pssh", "open", "5090"]).unwrap();
        assert!(matches!(
            open_parsed.command,
            Command::Remote(RemoteAction::OpenTerminal { ref host, .. }) if host == "5090"
        ));

        let out_parsed = Cli::try_parse_from(["pssh", "out", "out_abcd1234", "--count", "40"]).unwrap();
        assert!(matches!(
            out_parsed.command,
            Command::Remote(RemoteAction::ReadOutput { ref output_ref, count: 40, .. })
                if output_ref == "out_abcd1234"
        ));

        let run_parsed = Cli::try_parse_from(["pssh", "run", "5090", "gpu-check"]).unwrap();
        assert!(matches!(
            run_parsed.command,
            Command::Remote(RemoteAction::RunAtomic { ref host, ref command, .. })
                if host == "5090" && command == "gpu-check"
        ));

        let svc_parsed = Cli::try_parse_from(["pssh", "services", "5090"]).unwrap();
        assert!(matches!(svc_parsed.command, Command::Services(_)));

        let env_exec = Cli::try_parse_from([
            "pssh",
            "exec",
            "5090",
            "cargo test",
            "-e",
            "RUST_LOG=debug",
            "--auto-async",
        ])
        .unwrap();
        assert!(matches!(
            env_exec.command,
            Command::Remote(RemoteAction::Exec { ref env, auto_async: true, .. })
                if env == &vec!["RUST_LOG=debug".to_string()]
        ));

        let sync_parsed = Cli::try_parse_from([
            "pssh",
            "sync",
            "主 windows",
            ".",
            "--workspace",
            "portico-windows",
            "--only-git-changed",
            "--dry-run",
        ])
        .unwrap();
        assert!(matches!(
            sync_parsed.command,
            Command::Remote(RemoteAction::Sync {
                only_git_changed: true,
                dry_run: true,
                ..
            })
        ));
    }

    #[test]
    fn cli_parses_mcp_client_label_and_exec_task_flags_and_injects_attribution() {
        let mcp_parsed = Cli::try_parse_from([
            "pssh",
            "mcp",
            "--client",
            "codex",
            "--label",
            "api-service",
        ])
        .unwrap();
        match mcp_parsed.command {
            Command::Mcp(args) => {
                assert_eq!(args.client.as_deref(), Some("codex"));
                assert_eq!(args.label.as_deref(), Some("api-service"));
            }
            other => panic!("unexpected command: {other:?}"),
        }

        let exec_parsed = Cli::try_parse_from([
            "pssh",
            "exec",
            "5090",
            "uptime",
            "--source",
            "cursor",
            "--task",
            "检查服务器负载",
        ])
        .unwrap();
        match exec_parsed.command {
            Command::Remote(RemoteAction::Exec { source, task, .. }) => {
                assert_eq!(source.as_deref(), Some("cursor"));
                assert_eq!(task.as_deref(), Some("检查服务器负载"));
            }
            other => panic!("unexpected command: {other:?}"),
        }

        // Verify attribution helper attaches detected session & honors explicit --source override
        let detected = portico_core::ai::CallerAttribution {
            source: "codex".into(),
            agent_kind: "codex".into(),
            session_id: Some("thread-12345".into()),
            session_label: Some("portico-ssh".into()),
            cwd: Some("/Users/dev/portico-ssh".into()),
        };
        let injected = with_cli_attribution_from(json!({ "refresh": false }), None, detected.clone());
        assert_eq!(injected["_ai_source"], json!("codex"));
        assert_eq!(injected["_ai_agent_kind"], json!("codex"));
        assert_eq!(injected["_ai_session_id"], json!("thread-12345"));
        assert_eq!(injected["_ai_session_label"], json!("portico-ssh"));

        let overridden = with_cli_attribution_from(json!({ "host": "5090" }), Some("Claude Desktop"), detected);
        assert_eq!(overridden["_ai_source"], json!("Claude Desktop"));
        assert_eq!(overridden["_ai_agent_kind"], json!("claude-code"));
    }
}
