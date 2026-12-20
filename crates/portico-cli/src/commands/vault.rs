use std::path::PathBuf;

use clap::{Args, Subcommand};
use portico_core::{AppPaths, SecretPayload, VaultManager};
use portico_protocol::{VaultSecretMeta, VaultStatus};
use serde_json::json;

use crate::client::{CliError, CliResult, IpcClient};
use crate::output::{print_json, print_vault_secrets, print_vault_status};

#[derive(Debug, Args)]
pub struct VaultArgs {
    #[command(subcommand)]
    pub action: VaultAction,
}

#[derive(Debug, Subcommand)]
pub enum VaultAction {
    /// Initialize a new encrypted local vault
    Init {
        /// Master passphrase (prefer omitting on CLI to enter securely via prompt or PORTICO_VAULT_PASSPHRASE)
        #[arg(long, env = "PORTICO_VAULT_PASSPHRASE")]
        passphrase: Option<String>,
    },
    /// Unlock the vault in the running porticod daemon
    Unlock {
        #[arg(long, env = "PORTICO_VAULT_PASSPHRASE")]
        passphrase: Option<String>,
    },
    /// Lock the vault in memory immediately
    Lock,
    /// Show vault status
    Status,
    /// List stored secret metadata (never prints secret plaintext)
    List,
    /// Store or update a password secret in the unlocked vault
    SetPassword {
        #[arg(long)]
        name: String,
        #[arg(long)]
        password: Option<String>,
    },
    /// Store or update an SSH private key file into the unlocked vault
    ImportKey {
        #[arg(long)]
        name: String,
        #[arg(long)]
        private_key_path: PathBuf,
        #[arg(long)]
        public_key_path: Option<PathBuf>,
    },
    /// Delete a secret by name or ID
    Delete { query: String },
    /// Export the encrypted vault envelope to a file for backup or cross-device sync
    Export {
        #[arg(long)]
        output: PathBuf,
    },
    /// Import an encrypted vault envelope from a file
    Import {
        #[arg(long)]
        input: PathBuf,
        #[arg(long)]
        overwrite: bool,
    },
}

pub async fn run(args: VaultArgs, paths: &AppPaths, json_out: bool) -> CliResult<()> {
    let client = IpcClient::new(paths.ipc_endpoint());

    match args.action {
        VaultAction::Init { passphrase } => {
            let pass = resolve_secret(passphrase, "New vault master passphrase: ")?;
            let status: VaultStatus = if client.is_reachable().await {
                client
                    .call("vault.init", json!({ "passphrase": pass }))
                    .await?
            } else {
                paths.ensure_dirs()?;
                let mut mgr = VaultManager::new(paths.vault_file());
                mgr.init(&pass)?
            };
            if json_out {
                print_json(&status)?;
            } else {
                print_vault_status(&status);
            }
            Ok(())
        }
        VaultAction::Unlock { passphrase } => {
            let pass = resolve_secret(passphrase, "Vault master passphrase: ")?;
            let status: VaultStatus = client
                .call("vault.unlock", json!({ "passphrase": pass }))
                .await?;
            if json_out {
                print_json(&status)?;
            } else {
                print_vault_status(&status);
            }
            Ok(())
        }
        VaultAction::Lock => {
            let status: VaultStatus = client.call("vault.lock", json!({})).await?;
            if json_out {
                print_json(&status)?;
            } else {
                print_vault_status(&status);
            }
            Ok(())
        }
        VaultAction::Status => {
            let status: VaultStatus = if client.is_reachable().await {
                client.call("vault.status", json!({})).await?
            } else {
                VaultManager::new(paths.vault_file()).status()
            };
            if json_out {
                print_json(&status)?;
            } else {
                print_vault_status(&status);
            }
            Ok(())
        }
        VaultAction::List => {
            let secrets: Vec<VaultSecretMeta> = client.call("vault.list", json!({})).await?;
            if json_out {
                print_json(&secrets)?;
            } else {
                print_vault_secrets(&secrets);
            }
            Ok(())
        }
        VaultAction::SetPassword { name, password } => {
            let secret = resolve_secret(password, "Target password: ")?;
            let meta: VaultSecretMeta = client
                .call(
                    "vault.put_secret",
                    json!({
                        "name": name,
                        "payload": SecretPayload::Password { password: secret },
                    }),
                )
                .await?;
            if json_out {
                print_json(&meta)?;
            } else {
                println!("Saved password secret '{}' ({}).", meta.name, meta.id);
            }
            Ok(())
        }
        VaultAction::ImportKey {
            name,
            private_key_path,
            public_key_path,
        } => {
            let private_key_pem = std::fs::read_to_string(&private_key_path)?;
            let public_key = match public_key_path {
                Some(p) => Some(std::fs::read_to_string(p)?.trim().to_string()),
                None => {
                    let pub_guess = PathBuf::from(format!("{}.pub", private_key_path.display()));
                    if pub_guess.is_file() {
                        Some(std::fs::read_to_string(pub_guess)?.trim().to_string())
                    } else {
                        None
                    }
                }
            };
            let meta: VaultSecretMeta = client
                .call(
                    "vault.put_secret",
                    json!({
                        "name": name,
                        "payload": SecretPayload::SshPrivateKey {
                            private_key_pem,
                            passphrase: None,
                            public_key,
                        },
                    }),
                )
                .await?;
            if json_out {
                print_json(&meta)?;
            } else {
                println!("Imported SSH key secret '{}' ({}).", meta.name, meta.id);
            }
            Ok(())
        }
        VaultAction::Delete { query } => {
            let removed: VaultSecretMeta = client
                .call("vault.delete_secret", json!({ "query": query }))
                .await?;
            if json_out {
                print_json(&removed)?;
            } else {
                println!("Deleted secret '{}' ({}).", removed.name, removed.id);
            }
            Ok(())
        }
        VaultAction::Export { output } => {
            let mgr = VaultManager::new(paths.vault_file());
            let bytes = mgr.export_envelope_bytes()?;
            std::fs::write(&output, bytes)?;
            if json_out {
                print_json(&json!({ "exported": output.to_string_lossy() }))?;
            } else {
                println!("Exported encrypted vault to {}.", output.display());
            }
            Ok(())
        }
        VaultAction::Import { input, overwrite } => {
            paths.ensure_dirs()?;
            let bytes = std::fs::read(&input)?;
            let mut mgr = VaultManager::new(paths.vault_file());
            let status = mgr.import_envelope_bytes(&bytes, overwrite)?;
            if json_out {
                print_json(&status)?;
            } else {
                print_vault_status(&status);
            }
            Ok(())
        }
    }
}

fn resolve_secret(provided: Option<String>, prompt: &str) -> CliResult<String> {
    if let Some(val) = provided {
        return Ok(val);
    }
    rpassword::prompt_password(prompt)
        .map_err(|e| CliError::Message(format!("failed to read secret from prompt: {e}")))
}
