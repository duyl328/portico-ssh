use clap::{Args, Subcommand, ValueEnum};
use portico_core::{AppPaths, CommandStore};
use portico_protocol::{
    ApprovalRecord, AtomicCommand, CreateAtomicCommandInput, CreatePlaybookInput, ParamSpec,
    Playbook, PolicyRule, RiskLevel,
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
    /// Approve a pending AI command request
    Approve { id: Uuid },
    /// Reject a pending AI command request
    Reject { id: Uuid },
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
                        "{:<24} {:<12?} {}",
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
                println!("Added policy rule '{}' ({:?}).", rule.pattern, rule.risk_level);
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
            let rec: ApprovalRecord = client
                .call("approval.decide", json!({ "id": id, "approve": true }))
                .await?;
            if json_out {
                print_json(&rec)?;
            } else {
                println!("Approved {} on {}: `{}`", rec.id, rec.host_name, rec.command);
            }
            Ok(())
        }
        ApprovalAction::Reject { id } => {
            let rec: ApprovalRecord = client
                .call("approval.decide", json!({ "id": id, "approve": false }))
                .await?;
            if json_out {
                print_json(&rec)?;
            } else {
                println!("Rejected {} on {}.", rec.id, rec.host_name);
            }
            Ok(())
        }
    }
}
