use std::collections::BTreeMap;
use std::path::PathBuf;

use portico_protocol::{
    AtomicCommand, CreateAtomicCommandInput, CreatePlaybookInput, Playbook, PlaybookStep,
    PolicyRule, RiskLevel,
};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::paths::atomic_write_file;
use crate::ssh::terminal::shell_quote;
use crate::{CoreError, CoreResult};

const COMMAND_STORE_VERSION: u32 = 1;

#[derive(Debug, Clone, Serialize, Deserialize)]
struct CommandDocument {
    version: u32,
    commands: Vec<AtomicCommand>,
    playbooks: Vec<Playbook>,
    policy_rules: Vec<PolicyRule>,
}

impl Default for CommandDocument {
    fn default() -> Self {
        Self {
            version: COMMAND_STORE_VERSION,
            commands: Vec::new(),
            playbooks: Vec::new(),
            policy_rules: Vec::new(),
        }
    }
}

/// Persistent store for user-defined Atomic Commands, composed Playbooks, and custom Policy Rules.
#[derive(Debug, Clone)]
pub struct CommandStore {
    path: PathBuf,
    doc: CommandDocument,
}

impl CommandStore {
    pub fn load(path: PathBuf) -> CoreResult<Self> {
        if !path.exists() {
            return Ok(Self {
                path,
                doc: CommandDocument::default(),
            });
        }
        let raw = std::fs::read_to_string(&path)?;
        let doc: CommandDocument = serde_json::from_str(&raw)?;
        Ok(Self { path, doc })
    }

    pub fn list_commands(&self) -> &[AtomicCommand] {
        &self.doc.commands
    }

    pub fn list_playbooks(&self) -> &[Playbook] {
        &self.doc.playbooks
    }

    pub fn list_policy_rules(&self) -> &[PolicyRule] {
        &self.doc.policy_rules
    }

    pub fn commands_for_tags(&self, host_tags: &[String]) -> Vec<AtomicCommand> {
        self.doc
            .commands
            .iter()
            .filter(|cmd| {
                cmd.target_tags.is_empty()
                    || cmd.target_tags.iter().any(|t| {
                        host_tags
                            .iter()
                            .any(|ht| ht.eq_ignore_ascii_case(t))
                    })
            })
            .cloned()
            .collect()
    }

    pub fn playbooks_for_tags(&self, host_tags: &[String]) -> Vec<Playbook> {
        self.doc
            .playbooks
            .iter()
            .filter(|pb| {
                pb.target_tags.is_empty()
                    || pb.target_tags.iter().any(|t| {
                        host_tags
                            .iter()
                            .any(|ht| ht.eq_ignore_ascii_case(t))
                    })
            })
            .cloned()
            .collect()
    }

    pub fn find_command(&self, query: &str) -> Option<&AtomicCommand> {
        let trimmed = query.trim();
        if let Ok(id) = Uuid::parse_str(trimmed) {
            if let Some(c) = self.doc.commands.iter().find(|c| c.id == id) {
                return Some(c);
            }
        }
        self.doc
            .commands
            .iter()
            .find(|c| c.name.eq_ignore_ascii_case(trimmed))
    }

    pub fn find_playbook(&self, query: &str) -> Option<&Playbook> {
        let trimmed = query.trim();
        if let Ok(id) = Uuid::parse_str(trimmed) {
            if let Some(p) = self.doc.playbooks.iter().find(|p| p.id == id) {
                return Some(p);
            }
        }
        self.doc
            .playbooks
            .iter()
            .find(|p| p.name.eq_ignore_ascii_case(trimmed))
    }

    pub fn add_command(&mut self, input: CreateAtomicCommandInput) -> CoreResult<AtomicCommand> {
        let name = input.name.trim().to_string();
        if name.is_empty() {
            return Err(CoreError::InvalidInput("command name cannot be empty".into()));
        }
        if input.command_template.trim().is_empty() {
            return Err(CoreError::InvalidInput("command template cannot be empty".into()));
        }
        if self.find_command(&name).is_some() {
            return Err(CoreError::AlreadyExists(format!("atomic command '{name}'")));
        }
        let cmd = AtomicCommand {
            id: Uuid::new_v4(),
            name,
            description: input.description.trim().to_string(),
            risk_level: input.risk_level,
            command_template: input.command_template.trim().to_string(),
            params: input.params,
            target_tags: input.target_tags,
        };
        self.doc.commands.push(cmd.clone());
        self.save()?;
        Ok(cmd)
    }

    pub fn remove_command(&mut self, query: &str) -> CoreResult<AtomicCommand> {
        let id = self
            .find_command(query)
            .map(|c| c.id)
            .ok_or_else(|| CoreError::NotFound(format!("atomic command '{query}'")))?;
        let idx = self
            .doc
            .commands
            .iter()
            .position(|c| c.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("atomic command '{query}'")))?;
        let removed = self.doc.commands.remove(idx);
        self.save()?;
        Ok(removed)
    }

    pub fn add_playbook(&mut self, input: CreatePlaybookInput) -> CoreResult<Playbook> {
        let name = input.name.trim().to_string();
        if name.is_empty() {
            return Err(CoreError::InvalidInput("playbook name cannot be empty".into()));
        }
        if input.steps.is_empty() {
            return Err(CoreError::InvalidInput("playbook must contain at least one step".into()));
        }
        if self.find_playbook(&name).is_some() {
            return Err(CoreError::AlreadyExists(format!("playbook '{name}'")));
        }

        let mut steps = Vec::with_capacity(input.steps.len());
        for step_ref in &input.steps {
            let cmd = self.find_command(step_ref).ok_or_else(|| {
                CoreError::NotFound(format!("step atomic command '{step_ref}'"))
            })?;
            steps.push(PlaybookStep {
                command_id: cmd.id,
                stop_on_error: true,
            });
        }

        let pb = Playbook {
            id: Uuid::new_v4(),
            name,
            description: input.description.trim().to_string(),
            steps,
            target_tags: input.target_tags,
        };
        self.doc.playbooks.push(pb.clone());
        self.save()?;
        Ok(pb)
    }

    pub fn add_policy_rule(
        &mut self,
        pattern: String,
        risk_level: RiskLevel,
        reason: Option<String>,
    ) -> CoreResult<PolicyRule> {
        let pat = pattern.trim().to_string();
        if pat.is_empty() {
            return Err(CoreError::InvalidInput("policy rule pattern cannot be empty".into()));
        }
        let rule = PolicyRule {
            id: Uuid::new_v4(),
            pattern: pat,
            risk_level,
            reason,
        };
        self.doc.policy_rules.push(rule.clone());
        self.save()?;
        Ok(rule)
    }

    /// Renders an atomic command template with POSIX shell-escaped parameter values.
    pub fn render_command(
        cmd: &AtomicCommand,
        params: &BTreeMap<String, String>,
    ) -> CoreResult<String> {
        let mut rendered = cmd.command_template.clone();
        for spec in &cmd.params {
            let val = params
                .get(&spec.name)
                .cloned()
                .or_else(|| spec.default_value.clone());
            match val {
                Some(v) => {
                    let placeholder = format!("{{{{{}}}}}", spec.name);
                    rendered = rendered.replace(&placeholder, &shell_quote(&v));
                }
                None if spec.required => {
                    return Err(CoreError::InvalidInput(format!(
                        "missing required parameter '{}' for atomic command '{}'",
                        spec.name, cmd.name
                    )));
                }
                None => {}
            }
        }
        Ok(rendered)
    }

    fn save(&self) -> CoreResult<()> {
        let bytes = serde_json::to_vec_pretty(&self.doc)?;
        atomic_write_file(&self.path, &bytes, true)
    }
}

#[cfg(test)]
mod tests {
    use portico_protocol::ParamSpec;
    use tempfile::tempdir;

    use super::*;

    #[test]
    fn atomic_command_and_playbook_compose_and_escape_params() {
        let dir = tempdir().unwrap();
        let mut store = CommandStore::load(dir.path().join("commands.json")).unwrap();

        let cmd = store
            .add_command(CreateAtomicCommandInput {
                name: "docker-tail".into(),
                description: "Tail last N lines of a container".into(),
                risk_level: RiskLevel::ReadOnly,
                command_template: "docker logs --tail {{lines}} {{container}}".into(),
                params: vec![
                    ParamSpec {
                        name: "container".into(),
                        description: "Container name".into(),
                        required: true,
                        default_value: None,
                    },
                    ParamSpec {
                        name: "lines".into(),
                        description: "Line count".into(),
                        required: false,
                        default_value: Some("50".into()),
                    },
                ],
                target_tags: vec!["docker".into()],
            })
            .unwrap();

        // Parameter injection must be neutralized by POSIX quoting
        let mut params = BTreeMap::new();
        params.insert("container".into(), "nav2; rm -rf /".into());
        let rendered = CommandStore::render_command(&cmd, &params).unwrap();
        assert_eq!(rendered, "docker logs --tail 50 'nav2; rm -rf /'");

        let pb = store
            .add_playbook(CreatePlaybookInput {
                name: "check-nav".into(),
                description: "Inspect nav container".into(),
                steps: vec!["docker-tail".into()],
                target_tags: vec!["docker".into()],
            })
            .unwrap();
        assert_eq!(pb.steps.len(), 1);
    }
}
