use clap::{Args, Subcommand};
use portico_core::agent::{detect_agents, install_agents, uninstall_agents, user_home_dir};
use portico_protocol::{AgentInstallReport, DetectedAgent};

use crate::client::CliResult;
use crate::output::print_json;

#[derive(Debug, Args)]
pub struct AgentArgs {
    #[command(subcommand)]
    pub action: AgentAction,
}

#[derive(Debug, Subcommand)]
pub enum AgentAction {
    /// Auto-scan installed local AI agents (Codex, Claude Code, Cursor, Antigravity, OpenCode, ~/.agents)
    Detect,
    /// Incrementally install Portico SKILL.md and optional MCP registration into detected agents
    Install {
        /// Restrict installation to specific agent IDs (e.g. codex, claude-code, agents, antigravity)
        #[arg(long = "target", short = 't')]
        targets: Vec<String>,
        /// Install SKILL.md only and skip MCP config registration
        #[arg(long)]
        no_mcp: bool,
    },
    /// Cleanly uninstall Portico SKILL.md and MCP entries without touching other user settings
    Uninstall {
        #[arg(long = "target", short = 't')]
        targets: Vec<String>,
    },
}

pub async fn run(args: AgentArgs, json_out: bool) -> CliResult<()> {
    let home = user_home_dir()?;
    let portico_bin = std::env::current_exe()
        .map(|p| p.to_string_lossy().to_string())
        .unwrap_or_else(|_| "portico".into());

    match args.action {
        AgentAction::Detect => {
            let detected: Vec<DetectedAgent> = detect_agents(&home);
            if json_out {
                print_json(&detected)?;
            } else {
                println!(
                    "{:<14} {:<34} {:<10} {:<10} {}",
                    "ID", "AGENT", "DETECTED", "SKILL", "MCP"
                );
                println!("{}", "-".repeat(82));
                for a in detected {
                    println!(
                        "{:<14} {:<34} {:<10} {:<10} {}",
                        a.id,
                        a.display_name,
                        if a.detected { "yes" } else { "no" },
                        if a.skill_installed { "installed" } else { "-" },
                        if a.mcp_config_path.is_none() {
                            "n/a"
                        } else if a.mcp_installed {
                            "registered"
                        } else {
                            "-"
                        }
                    );
                }
            }
            Ok(())
        }
        AgentAction::Install { targets, no_mcp } => {
            let report: AgentInstallReport =
                install_agents(&home, &portico_bin, &targets, !no_mcp)?;
            if json_out {
                print_json(&report)?;
            } else if report.results.is_empty() {
                println!("No matching local agent directories detected.");
            } else {
                println!("Portico incrementally integrated with {} agent target(s):", report.results.len());
                for item in report.results {
                    let note = item
                        .note
                        .as_deref()
                        .map(|n| format!(" ({n})"))
                        .unwrap_or_default();
                    println!(
                        "  - {} [skill={}, mcp={}]{}",
                        item.display_name,
                        if item.skill_updated { "updated" } else { "unchanged" },
                        if item.mcp_updated { "updated" } else { "unchanged/skipped" },
                        note
                    );
                }
            }
            Ok(())
        }
        AgentAction::Uninstall { targets } => {
            let report: AgentInstallReport = uninstall_agents(&home, &targets)?;
            if json_out {
                print_json(&report)?;
            } else if report.results.is_empty() {
                println!("Nothing to remove.");
            } else {
                println!("Removed Portico entries from {} agent target(s).", report.results.len());
            }
            Ok(())
        }
    }
}
