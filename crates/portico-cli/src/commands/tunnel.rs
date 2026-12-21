use clap::{Args, Subcommand, ValueEnum};
use portico_core::AppPaths;
use portico_protocol::{CreatePortForwardRuleInput, PortForwardKind, PortForwardRule, PortForwardRuleStatus};
use serde_json::{Value, json};
use uuid::Uuid;

use crate::client::{CliResult, IpcClient};
use crate::output::print_json;

#[derive(Debug, Clone, Copy, ValueEnum)]
pub enum ForwardKindChoice {
    Local,
    Remote,
    Socks5,
}

impl From<ForwardKindChoice> for PortForwardKind {
    fn from(v: ForwardKindChoice) -> Self {
        match v {
            ForwardKindChoice::Local => PortForwardKind::Local,
            ForwardKindChoice::Remote => PortForwardKind::Remote,
            ForwardKindChoice::Socks5 => PortForwardKind::DynamicSocks5,
        }
    }
}

#[derive(Debug, Args)]
pub struct TunnelArgs {
    #[command(subcommand)]
    pub action: TunnelAction,
}

#[derive(Debug, Subcommand)]
pub enum TunnelAction {
    /// List persisted port-forwarding rules (`-L`, `-R`, `-D` SOCKS5) and their live status
    List,
    /// Save (and optionally start) a persistent `-L` local, `-R` remote, or `-D` SOCKS5 rule
    Add {
        /// Target SSH host (name, alias, or UUID)
        host: String,
        /// Forwarding mode: local (-L), remote (-R), or socks5 (-D)
        #[arg(long, value_enum, default_value_t = ForwardKindChoice::Local)]
        kind: ForwardKindChoice,
        /// Local listening port (or local target port for `-R`)
        #[arg(long)]
        local_port: u16,
        /// Remote target port (for `-L`) or remote listening port (for `-R`); omit for `-D`
        #[arg(long, default_value_t = 0)]
        remote_port: u16,
        /// Target address (default 127.0.0.1)
        #[arg(long, default_value = "127.0.0.1")]
        remote_host: String,
        /// Bind interface (127.0.0.1 or 0.0.0.0)
        #[arg(long, default_value = "127.0.0.1")]
        bind: String,
        /// Optional label for this rule
        #[arg(long, default_value = "")]
        label: String,
        /// Disable automatic restore on startup / wake
        #[arg(long)]
        no_auto_start: bool,
        /// Save the rule without starting it immediately
        #[arg(long)]
        no_start: bool,
    },
    /// Start a saved port-forwarding rule by UUID
    Start { id: Uuid },
    /// Stop an active port-forwarding rule (keeps rule saved)
    Stop { id: Uuid },
    /// Stop and permanently delete a saved port-forwarding rule
    Remove { id: Uuid },
    /// Reconnect all active and auto-start saved port-forwarding rules
    Reconnect,
}

pub async fn run(args: TunnelArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    match args.action {
        TunnelAction::List => {
            let items: Vec<PortForwardRuleStatus> = client.call("tunnel.rule_list", json!({})).await?;
            if json_out {
                print_json(&items)?;
            } else if items.is_empty() {
                println!("No persisted port-forward rules yet. Add one with `portico tunnel add`.");
            } else {
                println!(
                    "{:<36} {:<8} {:<16} {:<6} {:<10} {}",
                    "ID", "STATE", "HOST", "MODE", "AUTO", "ACCESS"
                );
                println!("{}", "-".repeat(96));
                for item in items {
                    let st = if item.active { "RUNNING" } else { "STOPPED" };
                    let auto = if item.rule.auto_start { "yes" } else { "no" };
                    println!(
                        "{:<36} {:<8} {:<16} {:<6} {:<10} {} ({})",
                        item.rule.id,
                        st,
                        item.rule.host_name,
                        item.rule.kind.flag(),
                        auto,
                        item.access_url,
                        item.rule.label
                    );
                }
            }
            Ok(())
        }
        TunnelAction::Add {
            host,
            kind,
            local_port,
            remote_port,
            remote_host,
            bind,
            label,
            no_auto_start,
            no_start,
        } => {
            let input = CreatePortForwardRuleInput {
                host,
                kind: kind.into(),
                label,
                bind_address: bind,
                local_port,
                remote_host,
                remote_port,
                target_host_id: None,
                auto_start: !no_auto_start,
                start_now: !no_start,
            };
            let status: PortForwardRuleStatus =
                client.call("tunnel.rule_add", serde_json::to_value(input)?).await?;
            if json_out {
                print_json(&status)?;
            } else {
                println!(
                    "Saved {} rule '{}' ({}) -> {} [{}]",
                    status.rule.kind.flag(),
                    status.rule.label,
                    status.rule.id,
                    status.access_url,
                    if status.active { "RUNNING" } else { "SAVED" }
                );
            }
            Ok(())
        }
        TunnelAction::Start { id } => {
            let status: PortForwardRuleStatus =
                client.call("tunnel.rule_start", json!({ "id": id })).await?;
            if json_out {
                print_json(&status)?;
            } else {
                println!("Started {} -> {}", status.rule.label, status.access_url);
            }
            Ok(())
        }
        TunnelAction::Stop { id } => {
            let status: PortForwardRuleStatus =
                client.call("tunnel.rule_stop", json!({ "id": id })).await?;
            if json_out {
                print_json(&status)?;
            } else {
                println!("Stopped {}", status.rule.label);
            }
            Ok(())
        }
        TunnelAction::Remove { id } => {
            let removed: PortForwardRule =
                client.call("tunnel.rule_remove", json!({ "id": id })).await?;
            if json_out {
                print_json(&removed)?;
            } else {
                println!("Removed port-forward rule '{}' ({})", removed.label, removed.id);
            }
            Ok(())
        }
        TunnelAction::Reconnect => {
            let res: Value = client.call("tunnel.reconnect_all", json!({})).await?;
            if json_out {
                print_json(&res)?;
            } else {
                println!(
                    "Reconnected {} rule(s).",
                    res["reconnected"].as_u64().unwrap_or(0)
                );
            }
            Ok(())
        }
    }
}
