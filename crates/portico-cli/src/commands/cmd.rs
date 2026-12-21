use std::collections::HashSet;
use std::process::Command;
use std::time::Duration;

use clap::{Args, Subcommand, ValueEnum};
use portico_core::ai::{
    NativePromptDecision, build_handover_remote_command, prompt_approval_native,
};
use portico_core::{AppPaths, CommandStore};
use portico_protocol::{
    ApprovalHandoverResult, ApprovalRecord, AtomicCommand, ConnectPlan, CreateAtomicCommandInput,
    CreatePlaybookInput, ParamSpec, Playbook, PolicyRule, RiskLevel,
};
use serde_json::json;
use uuid::Uuid;

use crate::client::{CliError, CliResult, IpcClient};
use crate::output::print_json;

#[derive(Debug, Clone, Copy, ValueEnum)]
pub enum RiskChoice {
    ReadOnly,
    Controlled,
    HighRisk,
}

impl From<RiskChoice> for RiskLevel {
    fn from(v: RiskChoice) -> Self {
        match v {
            RiskChoice::ReadOnly => RiskLevel::ReadOnly,
            RiskChoice::Controlled => RiskLevel::Controlled,
            RiskChoice::HighRisk => RiskLevel::HighRisk,
        }
    }
}

#[derive(Debug, Args)]
pub struct CmdArgs {
    #[command(subcommand)]
    pub action: CmdAction,
}

#[derive(Debug, Subcommand)]
pub enum CmdAction {
    /// List saved atomic commands
    List,
    /// Save a new reusable atomic command (usable by humans and AI)
    Add {
        #[arg(long)]
        name: String,
        #[arg(long)]
        description: String,
        #[arg(long, value_enum, default_value_t = RiskChoice::ReadOnly)]
        risk: RiskChoice,
        /// Shell template with optional `{{param}}` placeholders
        #[arg(long)]
        template: String,
        /// Parameter spec `name[:default]` (repeatable)
        #[arg(long = "param")]
        params: Vec<String>,
        /// Applicable host tags (repeatable)
        #[arg(long = "tag")]
        tags: Vec<String>,
    },
    /// Remove an atomic command by name or ID
    Remove { query: String },
    /// List composed playbooks
    PlaybookList,
    /// Compose multiple atomic commands into a sequential playbook
    PlaybookAdd {
        #[arg(long)]
        name: String,
        #[arg(long)]
        description: String,
        #[arg(long = "step", required = true)]
        steps: Vec<String>,
        #[arg(long = "tag")]
        tags: Vec<String>,
    },
    /// Remove a playbook by name or ID
    PlaybookRemove { query: String },
    /// List custom command safety policy rules
    PolicyList,
    /// Add a custom command safety policy rule (e.g. high-risk robot motor blacklist)
    PolicyAdd {
        #[arg(long)]
        pattern: String,
        #[arg(long, value_enum, default_value_t = RiskChoice::HighRisk)]
        risk: RiskChoice,
        #[arg(long)]
        reason: Option<String>,
    },
    /// Remove a custom command safety policy rule by UUID
    PolicyRemove { id: Uuid },
}

#[derive(Debug, Args)]
pub struct ApprovalArgs {
    #[command(subcommand)]
    pub action: ApprovalAction,
}

#[derive(Debug, Subcommand)]
pub enum ApprovalAction {
    /// List pending (or all) AI command approval requests
    List {
        #[arg(long)]
        all: bool,
    },
    /// Approve a pending AI command request (defaults to the latest pending if ID omitted)
    Approve { id: Option<Uuid> },
    /// Reject a pending AI command request (defaults to the latest pending if ID omitted)
    Reject { id: Option<Uuid> },
    /// Hand over a pending L3/sudo command to your own interactive SSH terminal (password never touches AI)
    Handover {
        /// Approval ID (defaults to the latest pending request)
        id: Option<Uuid>,
        /// Run SSH inline in the current terminal instead of opening a new external terminal window
        #[arg(long)]
        inline: bool,
    },
    /// Show a lightweight native OS popup (macOS/Linux) or TTY prompt — works CLI-only without Portico Desktop
    Prompt {
        /// Approval ID (defaults to the latest pending request)
        id: Option<Uuid>,
        /// Force interactive TTY prompt instead of OS popup dialog
        #[arg(long)]
        tty: bool,
        /// If choosing Terminal Handover, run SSH inline in the current terminal
        #[arg(long)]
        inline: bool,
    },
    /// Lightweight CLI watcher that pops a native OS dialog whenever an AI agent requests approval (no Desktop app required)
    Watch {
        /// Force interactive TTY prompt instead of OS popup dialog
        #[arg(long)]
        tty: bool,
        /// Run handed-over SSH commands inline in the current terminal
        #[arg(long)]
        inline: bool,
        /// Polling interval in milliseconds
        #[arg(long, default_value_t = 900)]
        interval_ms: u64,
    },
}

pub async fn run_cmd(args: CmdArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    let use_daemon = client.is_reachable().await;

    match args.action {
        CmdAction::List => {
            let cmds: Vec<AtomicCommand> = if use_daemon {
                client.call("cmd.list", json!({})).await?
            } else {
                CommandStore::load(paths.commands_file())?
                    .list_commands()
                    .to_vec()
            };
            if json_out {
                print_json(&cmds)?;
            } else if cmds.is_empty() {
                println!("No atomic commands saved yet. Add one with `portico cmd add`.");
            } else {
                println!("{:<20} {:<12} {}", "NAME", "RISK", "DESCRIPTION");
                println!("{}", "-".repeat(72));
                for c in cmds {
                    println!("{:<20} {:<12?} {}", c.name, c.risk_level, c.description);
                }
            }
            Ok(())
        }
        CmdAction::Add {
            name,
            description,
            risk,
            template,
            params,
            tags,
        } => {
            let parsed_params = params
                .iter()
                .map(|raw| {
                    let (p_name, default_value) = match raw.split_once(':') {
                        Some((k, d)) => (k.trim().to_string(), Some(d.to_string())),
                        None => (raw.trim().to_string(), None),
                    };
                    if p_name.is_empty() {
                        return Err(CliError::Message(format!("invalid --param '{raw}'")));
                    }
                    Ok(ParamSpec {
                        required: default_value.is_none(),
                        description: p_name.clone(),
                        name: p_name,
                        default_value,
                    })
                })
                .collect::<CliResult<Vec<_>>>()?;

            let input = CreateAtomicCommandInput {
                name,
                description,
                risk_level: risk.into(),
                command_template: template,
                params: parsed_params,
                target_tags: tags,
            };
            let created: AtomicCommand = if use_daemon {
                client.call("cmd.add", serde_json::to_value(input)?).await?
            } else {
                paths.ensure_dirs()?;
                let mut store = CommandStore::load(paths.commands_file())?;
                store.add_command(input)?
            };
            if json_out {
                print_json(&created)?;
            } else {
                println!(
                    "Saved atomic command '{}' ({:?}).",
                    created.name, created.risk_level
                );
            }
            Ok(())
        }
        CmdAction::Remove { query } => {
            let removed: AtomicCommand = if use_daemon {
                client.call("cmd.remove", json!({ "query": query })).await?
            } else {
                let mut store = CommandStore::load(paths.commands_file())?;
                store.remove_command(&query)?
            };
            if json_out {
                print_json(&removed)?;
            } else {
                println!("Removed atomic command '{}'.", removed.name);
            }
            Ok(())
        }
        CmdAction::PlaybookList => {
            let pbs: Vec<Playbook> = if use_daemon {
                client.call("cmd.playbook_list", json!({})).await?
            } else {
                CommandStore::load(paths.commands_file())?
                    .list_playbooks()
                    .to_vec()
            };
            if json_out {
                print_json(&pbs)?;
            } else if pbs.is_empty() {
                println!("No playbooks configured.");
            } else {
                for p in pbs {
                    println!("{} ({} steps) — {}", p.name, p.steps.len(), p.description);
                }
            }
            Ok(())
        }
        CmdAction::PlaybookAdd {
            name,
            description,
            steps,
            tags,
        } => {
            let input = CreatePlaybookInput {
                name,
                description,
                steps,
                target_tags: tags,
            };
            let pb: Playbook = if use_daemon {
                client
                    .call("cmd.playbook_add", serde_json::to_value(input)?)
                    .await?
            } else {
                paths.ensure_dirs()?;
                let mut store = CommandStore::load(paths.commands_file())?;
                store.add_playbook(input)?
            };
            if json_out {
                print_json(&pb)?;
            } else {
                println!("Saved playbook '{}' ({} steps).", pb.name, pb.steps.len());
            }
            Ok(())
        }
        CmdAction::PlaybookRemove { query } => {
            let removed: Playbook = if use_daemon {
                client
                    .call("cmd.playbook_remove", json!({ "query": query }))
                    .await?
            } else {
                let mut store = CommandStore::load(paths.commands_file())?;
                store.remove_playbook(&query)?
            };
            if json_out {
                print_json(&removed)?;
            } else {
                println!("Removed playbook '{}'.", removed.name);
            }
            Ok(())
        }
        CmdAction::PolicyList => {
            let rules: Vec<PolicyRule> = if use_daemon {
                client.call("cmd.policy_list", json!({})).await?
            } else {
                CommandStore::load(paths.commands_file())?
                    .list_policy_rules()
                    .to_vec()
            };
            if json_out {
                print_json(&rules)?;
            } else if rules.is_empty() {
                println!("No custom policy rules configured (built-in L1/L2/L3 rules active).");
            } else {
                for r in rules {
                    println!(
                        "{}  {:<24} {:<12?} {}",
                        r.id,
                        r.pattern,
                        r.risk_level,
                        r.reason.as_deref().unwrap_or("-")
                    );
                }
            }
            Ok(())
        }
        CmdAction::PolicyAdd {
            pattern,
            risk,
            reason,
        } => {
            let risk_level: RiskLevel = risk.into();
            let rule: PolicyRule = if use_daemon {
                client
                    .call(
                        "cmd.policy_add",
                        json!({ "pattern": pattern, "risk_level": risk_level, "reason": reason }),
                    )
                    .await?
            } else {
                paths.ensure_dirs()?;
                let mut store = CommandStore::load(paths.commands_file())?;
                store.add_policy_rule(pattern, risk_level, reason)?
            };
            if json_out {
                print_json(&rule)?;
            } else {
                println!(
                    "Added policy rule '{}' ({:?}) [{}].",
                    rule.pattern, rule.risk_level, rule.id
                );
            }
            Ok(())
        }
        CmdAction::PolicyRemove { id } => {
            let removed: PolicyRule = if use_daemon {
                client.call("cmd.policy_remove", json!({ "id": id })).await?
            } else {
                let mut store = CommandStore::load(paths.commands_file())?;
                store.remove_policy_rule(id)?
            };
            if json_out {
                print_json(&removed)?;
            } else {
                println!("Removed policy rule '{}' ({}).", removed.pattern, removed.id);
            }
            Ok(())
        }
    }
}

pub async fn run_approval(args: ApprovalArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    match args.action {
        ApprovalAction::List { all } => {
            let list: Vec<ApprovalRecord> = client
                .call("approval.list", json!({ "only_pending": !all }))
                .await?;
            if json_out {
                print_json(&list)?;
            } else if list.is_empty() {
                println!("No pending AI approvals.");
            } else {
                for rec in list {
                    println!(
                        "[{}] {:?} ({:?}) host={} cmd=`{}`",
                        rec.id, rec.state, rec.risk, rec.host_name, rec.command
                    );
                    if !rec.host_cautions.is_empty() {
                        println!("  cautions: {}", rec.host_cautions.join(" | "));
                    }
                }
            }
            Ok(())
        }
        ApprovalAction::Approve { id } => {
            let target_id = resolve_approval_id(&client, id).await?;
            let rec: ApprovalRecord = client
                .call("approval.decide", json!({ "id": target_id, "approve": true }))
                .await?;
            if json_out {
                print_json(&rec)?;
            } else {
                println!("Approved {} on {}: `{}`", rec.id, rec.host_name, rec.command);
            }
            Ok(())
        }
        ApprovalAction::Reject { id } => {
            let target_id = resolve_approval_id(&client, id).await?;
            let rec: ApprovalRecord = client
                .call(
                    "approval.decide",
                    json!({ "id": target_id, "approve": false }),
                )
                .await?;
            if json_out {
                print_json(&rec)?;
            } else {
                println!("Rejected {} on {}.", rec.id, rec.host_name);
            }
            Ok(())
        }
        ApprovalAction::Handover { id, inline } => {
            let rec: ApprovalRecord = client.call("approval.get", json!({ "id": id })).await?;
            execute_handover(&client, paths, &rec, inline, json_out).await
        }
        ApprovalAction::Prompt { id, tty, inline } => {
            let rec: ApprovalRecord = client.call("approval.get", json!({ "id": id })).await?;
            handle_single_prompt(&client, paths, &rec, tty, inline, json_out).await
        }
        ApprovalAction::Watch {
            tty,
            inline,
            interval_ms,
        } => {
            let mut seen: HashSet<Uuid> = HashSet::new();
            let poll = Duration::from_millis(interval_ms.clamp(250, 10_000));
            println!(
                "Portico CLI approval watcher active (mode={}). Waiting for AI approval requests... (Ctrl+C to stop)",
                if tty { "tty" } else { "native-dialog" }
            );
            loop {
                let list: Vec<ApprovalRecord> = match client
                    .call("approval.list", json!({ "only_pending": true }))
                    .await
                {
                    Ok(v) => v,
                    Err(_) => {
                        tokio::time::sleep(poll).await;
                        continue;
                    }
                };
                let active_ids: HashSet<Uuid> = list.iter().map(|r| r.id).collect();
                seen.retain(|id| active_ids.contains(id));

                for rec in list {
                    if seen.insert(rec.id) {
                        if let Err(err) =
                            handle_single_prompt(&client, paths, &rec, tty, inline, false).await
                        {
                            eprintln!("Prompt handling error for {}: {err}", rec.id);
                        }
                    }
                }
                tokio::time::sleep(poll).await;
            }
        }
    }
}

async fn resolve_approval_id(client: &IpcClient, id: Option<Uuid>) -> CliResult<Uuid> {
    if let Some(id) = id {
        return Ok(id);
    }
    let rec: ApprovalRecord = client.call("approval.get", json!({})).await?;
    Ok(rec.id)
}

async fn handle_single_prompt(
    client: &IpcClient,
    paths: &AppPaths,
    rec: &ApprovalRecord,
    tty: bool,
    inline: bool,
    json_out: bool,
) -> CliResult<()> {
    let rec_clone = rec.clone();
    let decision = tokio::task::spawn_blocking(move || prompt_approval_native(&rec_clone, tty))
        .await
        .map_err(|e| CliError::Message(format!("prompt task failed: {e}")))??;

    match decision {
        NativePromptDecision::Approve => {
            let updated: ApprovalRecord = client
                .call("approval.decide", json!({ "id": rec.id, "approve": true }))
                .await?;
            if json_out {
                print_json(&json!({ "decision": "approved", "approval": updated }))?;
            } else {
                println!(
                    "Approved {} on {}: `{}`",
                    updated.id, updated.host_name, updated.command
                );
            }
        }
        NativePromptDecision::Handover => {
            execute_handover(client, paths, rec, inline, json_out).await?;
        }
        NativePromptDecision::Reject => {
            let updated: ApprovalRecord = client
                .call("approval.decide", json!({ "id": rec.id, "approve": false }))
                .await?;
            if json_out {
                print_json(&json!({ "decision": "rejected", "approval": updated }))?;
            } else {
                println!("Rejected {} on {}.", updated.id, updated.host_name);
            }
        }
        NativePromptDecision::Cancelled => {
            if json_out {
                print_json(&json!({ "decision": "cancelled", "approval": rec }))?;
            } else {
                println!("Skipped {} (remains pending).", rec.id);
            }
        }
    }
    Ok(())
}

async fn execute_handover(
    client: &IpcClient,
    paths: &AppPaths,
    rec: &ApprovalRecord,
    inline: bool,
    json_out: bool,
) -> CliResult<()> {
    if !inline {
        match client
            .call::<ApprovalHandoverResult>("approval.handover", json!({ "id": rec.id }))
            .await
        {
            Ok(res) => {
                if json_out {
                    print_json(&res)?;
                } else {
                    println!(
                        "Handed over {} to {} ({} via {}). Enter sudo/password directly in your terminal.",
                        res.approval.id, res.terminal_used, res.host_name, res.endpoint_address
                    );
                }
                return Ok(());
            }
            Err(err) => {
                if !json_out {
                    eprintln!(
                        "External terminal launch unavailable ({err}); falling back to inline SSH handover..."
                    );
                }
            }
        }
    }

    // Inline SSH handover: works even in headless/SSH-only environments with zero desktop GUI.
    let _ = client
        .call::<ApprovalRecord>("approval.decide", json!({ "id": rec.id, "approve": false }))
        .await;
    let remote_cmd = build_handover_remote_command(&rec.command);
    let plan: ConnectPlan = client
        .call(
            "host.connect_plan",
            json!({ "host": rec.host_name, "remote_command": remote_cmd }),
        )
        .await?;

    let mut cmd = Command::new("ssh");
    if let Some(ref sock) = plan.agent_socket {
        cmd.env("SSH_AUTH_SOCK", sock);
    }
    if let Some(ref token) = plan.askpass_token {
        let exe = std::env::current_exe()
            .map(|p| p.to_string_lossy().to_string())
            .unwrap_or_else(|_| "portico".into());
        cmd.env("PORTICO_ASKPASS_TOKEN", token)
            .env("PORTICO_DATA_DIR", paths.data_dir())
            .env("PORTICO_SOCKET", paths.ipc_endpoint())
            .env("SSH_ASKPASS", exe)
            .env("SSH_ASKPASS_REQUIRE", "force")
            .env("DISPLAY", "portico:0");
    }
    cmd.args(&plan.ssh_args);
    let status = cmd.status()?;
    if json_out {
        print_json(&json!({
            "decision": "handover_inline",
            "host": plan.host_name,
            "exit_code": status.code()
        }))?;
    }
    Ok(())
}
