use std::path::PathBuf;

use clap::{Args, Subcommand};
use portico_core::ai::{is_protected_system_path, normalize_posix_path};
use portico_core::{AppPaths, HostStore, parse_ssh_config_file};
use portico_protocol::{
    AuthRef, CreateHostInput, Endpoint, Host, HostProfile, HostSecurityPolicy, HostTier,
    ImportSshConfigResult, ProbePolicy, UpdateHostInput, UpdateHostProfileInput, WorkspaceProfile,
};
use serde_json::json;

use crate::client::{CliError, CliResult, IpcClient};
use crate::commands::policy::parse_host_tier;
use crate::output::{print_host_detail, print_hosts_table, print_import_result, print_json};

#[derive(Debug, Args)]
pub struct HostArgs {
    #[command(subcommand)]
    pub action: HostAction,
}

#[derive(Debug, Subcommand)]
pub enum HostAction {
    /// List all managed hosts
    List,
    /// Show detailed info and profile of a host
    Show {
        /// Host UUID, name, or alias
        query: String,
    },
    /// Add a new managed host
    Add {
        /// Display name (e.g. "Go2-03" or "jp-vps")
        #[arg(long)]
        name: String,
        /// Optional short alias
        #[arg(long)]
        alias: Option<String>,
        /// Group name (e.g. "lab" or "vps")
        #[arg(long)]
        group: Option<String>,
        /// SSH login username
        #[arg(long, short = 'u')]
        user: String,
        /// Endpoint(s) in `[label=]host[:port]` form (repeatable for multi-endpoint hosts)
        #[arg(long = "endpoint", short = 'e', required = true)]
        endpoints: Vec<String>,
        /// Optional tags (repeatable)
        #[arg(long = "tag", short = 't')]
        tags: Vec<String>,
        /// Optional external SSH key path
        #[arg(long)]
        identity_file: Option<String>,
        /// Optional ProxyJump host
        #[arg(long)]
        proxy_jump: Option<String>,
        /// Host profile: purpose
        #[arg(long)]
        purpose: Option<String>,
        /// Host profile: hardware description (e.g. "Jetson Nano 4GB")
        #[arg(long)]
        hardware: Option<String>,
        /// Security tier (`dev`, `staging`, `prod`, `hardware`, `read_only`)
        #[arg(long, value_parser = parse_host_tier, default_value = "dev")]
        tier: HostTier,
    },
    /// Remove a host by UUID, name, or alias
    Remove {
        query: String,
    },
    /// Update a host's structured Host Profile (context for humans & AI)
    Profile {
        /// Host UUID, name, or alias
        host: String,
        #[arg(long)]
        purpose: Option<String>,
        #[arg(long)]
        architecture: Option<String>,
        #[arg(long)]
        hardware: Option<String>,
        #[arg(long)]
        os_hint: Option<String>,
        #[arg(long)]
        work_dir: Option<String>,
        /// Comma-separated or repeatable key service names
        #[arg(long = "service")]
        key_services: Option<Vec<String>>,
        #[arg(long)]
        notes: Option<String>,
        /// Safety cautions / constraints (repeatable)
        #[arg(long = "caution")]
        cautions: Option<Vec<String>>,
    },
    /// Import hosts non-destructively from an OpenSSH config file (defaults to ~/.ssh/config)
    ImportSshConfig {
        /// Path to SSH config file
        #[arg(long)]
        path: Option<PathBuf>,
    },
    /// Add or update a named remote project workspace on a host (for AI/IDE bridge)
    WorkspaceSet {
        host: String,
        #[arg(long)]
        name: String,
        #[arg(long)]
        root: String,
        /// Optional shell env init (e.g. `source /opt/ros/humble/setup.bash`)
        #[arg(long)]
        env_bootstrap: Option<String>,
        #[arg(long)]
        build_cmd: Option<String>,
        #[arg(long)]
        test_cmd: Option<String>,
    },
    /// Remove a named workspace from a host
    WorkspaceRemove {
        host: String,
        name: String,
    },
    /// Configure a host's security tier (`dev`, `staging`, `prod`, `hardware`, `read_only`)
    Tier {
        /// Host UUID, name, or alias
        host: String,
        /// Target security tier (`dev`, `staging`, `prod`, `hardware`, `read_only`)
        #[arg(value_parser = parse_host_tier)]
        tier: HostTier,
        /// Optional per-host L2 countdown auto-approve delay in seconds (1..60)
        #[arg(long)]
        countdown_secs: Option<u64>,
    },
    /// Configure per-host AI write path allowlist / denylist boundaries
    Paths {
        /// Host UUID, name, or alias
        host: String,
        /// Add allowed write path prefix (repeatable; built-in protected paths like /etc and ~/.ssh remain blocked)
        #[arg(long = "allow")]
        allow: Vec<String>,
        /// Add denied write path prefix (repeatable)
        #[arg(long = "deny")]
        deny: Vec<String>,
        /// Remove a path prefix from allowed_write_paths (repeatable)
        #[arg(long = "remove-allow")]
        remove_allow: Vec<String>,
        /// Remove a path prefix from deny_paths (repeatable)
        #[arg(long = "remove-deny")]
        remove_deny: Vec<String>,
        /// Clear all entries in allowed_write_paths before applying --allow
        #[arg(long)]
        clear_allow: bool,
        /// Clear all entries in deny_paths before applying --deny
        #[arg(long)]
        clear_deny: bool,
        /// Replace existing allow/deny lists with the provided --allow/--deny arguments
        #[arg(long)]
        replace: bool,
    },
    /// Enable or disable Touch ID sudo elevation on a host (sudo NEVER auto-approves)
    #[command(name = "sudo-touchid")]
    SudoTouchid {
        /// Host UUID, name, or alias
        host: String,
        /// Enable Touch ID-authenticated sudo elevation
        #[arg(long, conflicts_with = "disable")]
        enable: bool,
        /// Disable Touch ID-authenticated sudo elevation
        #[arg(long, conflicts_with = "enable")]
        disable: bool,
    },
}

pub async fn run(args: HostArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());
    let use_daemon = client.is_reachable().await;

    match args.action {
        HostAction::List => {
            let hosts: Vec<Host> = if use_daemon {
                client.call("host.list", json!({})).await?
            } else {
                HostStore::load(paths.hosts_file())?.list().to_vec()
            };
            if json_out {
                print_json(&hosts)?;
            } else {
                print_hosts_table(&hosts);
            }
            Ok(())
        }
        HostAction::Show { query } => {
            let host: Host = if use_daemon {
                client.call("host.get", json!({ "query": query })).await?
            } else {
                HostStore::load(paths.hosts_file())?
                    .find(&query)
                    .cloned()
                    .ok_or_else(|| portico_core::CoreError::NotFound(format!("host '{query}'")))?
            };
            if json_out {
                print_json(&host)?;
            } else {
                print_host_detail(&host);
                print_host_security_summary(&host);
            }
            Ok(())
        }
        HostAction::Add {
            name,
            alias,
            group,
            user,
            endpoints,
            tags,
            identity_file,
            proxy_jump,
            purpose,
            hardware,
            tier,
        } => {
            let parsed_endpoints = endpoints
                .iter()
                .enumerate()
                .map(|(idx, raw)| parse_endpoint_spec(raw, idx as u16))
                .collect::<CliResult<Vec<_>>>()?;

            let auth = identity_file
                .map(|path| AuthRef::ExternalKeyFile { path })
                .unwrap_or(AuthRef::AgentOrDefault);

            let input = CreateHostInput {
                name,
                alias,
                group,
                tags,
                profile: HostProfile {
                    purpose,
                    hardware,
                    ..Default::default()
                },
                endpoints: parsed_endpoints,
                username: user,
                auth,
                proxy_jump,
                probe_policy: ProbePolicy::default(),
                tier,
                transport_mode: Default::default(),
                security_policy: Default::default(),
            };

            let host: Host = if use_daemon {
                client
                    .call("host.add", serde_json::to_value(input)?)
                    .await?
            } else {
                paths.ensure_dirs()?;
                let mut store = HostStore::load(paths.hosts_file())?;
                store.add(input)?
            };
            if json_out {
                print_json(&host)?;
            } else {
                print_host_detail(&host);
            }
            Ok(())
        }
        HostAction::Remove { query } => {
            let removed: Host = if use_daemon {
                client
                    .call("host.remove", json!({ "query": query }))
                    .await?
            } else {
                let mut store = HostStore::load(paths.hosts_file())?;
                store.remove(&query)?
            };
            if json_out {
                print_json(&removed)?;
            } else {
                println!("Removed host '{}' ({}).", removed.name, removed.id);
            }
            Ok(())
        }
        HostAction::Profile {
            host,
            purpose,
            architecture,
            hardware,
            os_hint,
            work_dir,
            key_services,
            notes,
            cautions,
        } => {
            let input = UpdateHostProfileInput {
                host,
                purpose,
                architecture,
                hardware,
                os_hint,
                work_dir,
                key_services,
                notes,
                cautions,
                workspaces: None,
            };
            let updated: Host = if use_daemon {
                client
                    .call("host.update_profile", serde_json::to_value(input)?)
                    .await?
            } else {
                let mut store = HostStore::load(paths.hosts_file())?;
                store.update_profile(input)?
            };
            if json_out {
                print_json(&updated)?;
            } else {
                print_host_detail(&updated);
            }
            Ok(())
        }
        HostAction::ImportSshConfig { path } => {
            let target = match path {
                Some(p) => p,
                None => default_ssh_config_path()?,
            };
            let target_str = target.to_string_lossy().to_string();
            let result: ImportSshConfigResult = if use_daemon {
                client
                    .call("host.import_ssh_config", json!({ "path": target_str }))
                    .await?
            } else {
                paths.ensure_dirs()?;
                let parsed = parse_ssh_config_file(&target)?;
                let mut store = HostStore::load(paths.hosts_file())?;
                let (imported, skipped) = store.import_missing(parsed)?;
                ImportSshConfigResult {
                    source_path: target_str,
                    imported: imported.len(),
                    skipped,
                    host_names: imported.into_iter().map(|h| h.name).collect(),
                }
            };
            if json_out {
                print_json(&result)?;
            } else {
                print_import_result(&result);
            }
            Ok(())
        }
        HostAction::WorkspaceSet {
            host,
            name,
            root,
            env_bootstrap,
            build_cmd,
            test_cmd,
        } => {
            let ws = WorkspaceProfile {
                name,
                root,
                env_bootstrap,
                build_cmd,
                test_cmd,
            };
            let updated: Host = if use_daemon {
                client
                    .call(
                        "host.workspace_set",
                        json!({
                            "host": host,
                            "name": ws.name,
                            "root": ws.root,
                            "env_bootstrap": ws.env_bootstrap,
                            "build_cmd": ws.build_cmd,
                            "test_cmd": ws.test_cmd,
                        }),
                    )
                    .await?
            } else {
                let mut store = HostStore::load(paths.hosts_file())?;
                store.upsert_workspace(&host, ws)?
            };
            if json_out {
                print_json(&updated)?;
            } else {
                print_host_detail(&updated);
            }
            Ok(())
        }
        HostAction::WorkspaceRemove { host, name } => {
            let updated: Host = if use_daemon {
                client
                    .call("host.workspace_remove", json!({ "host": host, "name": name }))
                    .await?
            } else {
                let mut store = HostStore::load(paths.hosts_file())?;
                store.remove_workspace(&host, &name)?
            };
            if json_out {
                print_json(&updated)?;
            } else {
                print_host_detail(&updated);
            }
            Ok(())
        }
        HostAction::Tier {
            host,
            tier,
            countdown_secs,
        } => {
            let security_policy = if let Some(secs) = countdown_secs {
                let current = load_host_record(&client, use_daemon, paths, &host).await?;
                let mut policy = current.security_policy;
                policy.countdown_secs = Some(secs.clamp(1, 60));
                Some(policy)
            } else {
                None
            };
            let input = UpdateHostInput {
                host,
                tier: Some(tier),
                security_policy,
                ..Default::default()
            };
            let updated = persist_host_update(&client, use_daemon, paths, input).await?;
            if json_out {
                print_json(&updated)?;
            } else {
                println!(
                    "Updated host '{}' security tier -> {}{}.",
                    updated.name,
                    updated.tier.as_str(),
                    updated
                        .security_policy
                        .countdown_secs
                        .map(|s| format!(" (L2 countdown={}s)", s))
                        .unwrap_or_default()
                );
            }
            Ok(())
        }
        HostAction::Paths {
            host,
            allow,
            deny,
            remove_allow,
            remove_deny,
            clear_allow,
            clear_deny,
            replace,
        } => {
            let current = load_host_record(&client, use_daemon, paths, &host).await?;
            let has_mutation = !allow.is_empty()
                || !deny.is_empty()
                || !remove_allow.is_empty()
                || !remove_deny.is_empty()
                || clear_allow
                || clear_deny
                || replace;

            if !has_mutation {
                if json_out {
                    print_json(&json!({
                        "host": current.name,
                        "tier": current.tier,
                        "allowed_write_paths": current.security_policy.allowed_write_paths,
                        "deny_paths": current.security_policy.deny_paths,
                    }))?;
                } else {
                    print_host_security_summary(&current);
                }
                return Ok(());
            }

            let mut policy = current.security_policy.clone();
            let warnings = apply_host_paths_update(
                &mut policy,
                &allow,
                &deny,
                &remove_allow,
                &remove_deny,
                clear_allow,
                clear_deny,
                replace,
            );
            let input = UpdateHostInput {
                host,
                security_policy: Some(policy),
                ..Default::default()
            };
            let updated = persist_host_update(&client, use_daemon, paths, input).await?;
            if json_out {
                print_json(&updated)?;
            } else {
                for warn in warnings {
                    eprintln!("warning: {warn}");
                }
                println!("Updated path boundaries for host '{}':", updated.name);
                print_host_security_summary(&updated);
            }
            Ok(())
        }
        HostAction::SudoTouchid {
            host,
            enable,
            disable,
        } => {
            let current = load_host_record(&client, use_daemon, paths, &host).await?;
            if !enable && !disable {
                if json_out {
                    print_json(&json!({
                        "host": current.name,
                        "touch_id_sudo_enabled": current.security_policy.touch_id_sudo_enabled,
                    }))?;
                } else {
                    println!(
                        "Host '{}' Touch ID sudo elevation: {}",
                        current.name,
                        if current.security_policy.touch_id_sudo_enabled {
                            "enabled"
                        } else {
                            "disabled"
                        }
                    );
                }
                return Ok(());
            }

            let mut policy = current.security_policy;
            policy.touch_id_sudo_enabled = enable;
            let input = UpdateHostInput {
                host,
                security_policy: Some(policy),
                ..Default::default()
            };
            let updated = persist_host_update(&client, use_daemon, paths, input).await?;
            if json_out {
                print_json(&updated)?;
            } else {
                println!(
                    "Host '{}' Touch ID sudo elevation: {} (sudo ALWAYS requires explicit confirmation and never auto-approves).",
                    updated.name,
                    if updated.security_policy.touch_id_sudo_enabled {
                        "enabled"
                    } else {
                        "disabled"
                    }
                );
            }
            Ok(())
        }
    }
}

async fn load_host_record(
    client: &IpcClient,
    use_daemon: bool,
    paths: &AppPaths,
    query: &str,
) -> CliResult<Host> {
    if use_daemon {
        client.call("host.get", json!({ "query": query })).await
    } else {
        Ok(HostStore::load(paths.hosts_file())?
            .find(query)
            .cloned()
            .ok_or_else(|| portico_core::CoreError::NotFound(format!("host '{query}'")))?)
    }
}

async fn persist_host_update(
    client: &IpcClient,
    use_daemon: bool,
    paths: &AppPaths,
    input: UpdateHostInput,
) -> CliResult<Host> {
    if use_daemon {
        client.call("host.update", serde_json::to_value(input)?).await
    } else {
        let mut store = HostStore::load(paths.hosts_file())?;
        Ok(store.update(input)?)
    }
}

#[allow(clippy::too_many_arguments)]
pub fn apply_host_paths_update(
    policy: &mut HostSecurityPolicy,
    allow: &[String],
    deny: &[String],
    remove_allow: &[String],
    remove_deny: &[String],
    clear_allow: bool,
    clear_deny: bool,
    replace: bool,
) -> Vec<String> {
    let mut warnings = Vec::new();
    if clear_allow || (replace && !allow.is_empty()) {
        policy.allowed_write_paths.clear();
    }
    if clear_deny || (replace && !deny.is_empty()) {
        policy.deny_paths.clear();
    }

    for raw in allow {
        let norm = normalize_posix_path(raw);
        if norm.is_empty() {
            continue;
        }
        if is_protected_system_path(&norm) {
            warnings.push(format!(
                "path '{norm}' is a built-in protected system path and will still be hard-blocked by the policy engine"
            ));
        }
        if !policy.allowed_write_paths.iter().any(|p| p == &norm) {
            policy.allowed_write_paths.push(norm);
        }
    }

    for raw in deny {
        let norm = normalize_posix_path(raw);
        if norm.is_empty() {
            continue;
        }
        if !policy.deny_paths.iter().any(|p| p == &norm) {
            policy.deny_paths.push(norm);
        }
    }

    for raw in remove_allow {
        let norm = normalize_posix_path(raw);
        policy.allowed_write_paths.retain(|p| p != &norm);
    }

    for raw in remove_deny {
        let norm = normalize_posix_path(raw);
        policy.deny_paths.retain(|p| p != &norm);
    }

    warnings
}

fn print_host_security_summary(host: &Host) {
    println!("  Security Policy:");
    println!("    Tier:        {}", host.tier.as_str());
    println!(
        "    Touch ID:    {}",
        if host.security_policy.touch_id_sudo_enabled {
            "enabled (sudo still requires explicit approval)"
        } else {
            "disabled"
        }
    );
    if let Some(secs) = host.security_policy.countdown_secs {
        println!("    Countdown:   {}s (L2 staging/countdown_auto)", secs);
    }
    let allow = if host.security_policy.allowed_write_paths.is_empty() {
        "(unrestricted outside protected/denied paths)".to_string()
    } else {
        host.security_policy.allowed_write_paths.join(", ")
    };
    let deny = if host.security_policy.deny_paths.is_empty() {
        "(built-in /etc, ~/.ssh, /boot, ... only)".to_string()
    } else {
        host.security_policy.deny_paths.join(", ")
    };
    println!("    Allow paths: {allow}");
    println!("    Deny paths:  {deny}");
}

fn default_ssh_config_path() -> CliResult<PathBuf> {
    let home = std::env::var("HOME")
        .or_else(|_| std::env::var("USERPROFILE"))
        .map_err(|_| CliError::Message("cannot resolve user home directory".into()))?;
    Ok(PathBuf::from(home).join(".ssh").join("config"))
}

/// Parses `[label=]host[:port]` (supports IPv6 `[::1]:2222`).
fn parse_endpoint_spec(raw: &str, priority: u16) -> CliResult<Endpoint> {
    let (label, host_port) = match raw.split_once('=') {
        Some((l, rest)) if !l.trim().is_empty() => (l.trim().to_string(), rest.trim()),
        _ => (format!("ep{}", priority + 1), raw.trim()),
    };

    if host_port.is_empty() {
        return Err(CliError::Message(format!("invalid endpoint '{raw}'")));
    }

    let (address, port) = if let Some(rest) = host_port.strip_prefix('[') {
        if let Some((addr, after)) = rest.split_once(']') {
            let port = if let Some(p) = after.strip_prefix(':') {
                p.parse::<u16>()
                    .map_err(|_| CliError::Message(format!("invalid port in '{raw}'")))?
            } else {
                22
            };
            (addr.to_string(), port)
        } else {
            return Err(CliError::Message(format!("malformed IPv6 endpoint '{raw}'")));
        }
    } else if let Some((addr, p)) = host_port.rsplit_once(':') {
        if let Ok(port) = p.parse::<u16>() {
            (addr.to_string(), port)
        } else {
            (host_port.to_string(), 22)
        }
    } else {
        (host_port.to_string(), 22)
    };

    Ok(Endpoint::new(label, address, port, priority))
}
