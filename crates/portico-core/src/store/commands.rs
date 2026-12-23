use std::collections::BTreeMap;
use std::path::PathBuf;

use portico_protocol::{
    AtomicCommand, CommandSuggestion, CreateAtomicCommandInput, CreatePlaybookInput, Host,
    Playbook, PlaybookStep, PolicyEffect, PolicyRule, PolicyScope, RiskLevel,
};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::ai::command_intent::describe_skeleton_deterministically;
use crate::ai::policy_matrix::scope_matches_host;
use crate::paths::atomic_write_file;
use crate::ssh::terminal::shell_quote;
use crate::{CoreError, CoreResult};

const COMMAND_STORE_VERSION: u32 = 1;

fn is_legacy_boilerplate_description(desc: &str) -> bool {
    let trimmed = desc.trim();
    trimmed.is_empty()
        || trimmed.starts_with("自动沉淀")
        || trimmed.starts_with("固化自 ")
        || trimmed.starts_with("收藏自 ")
        || trimmed.starts_with("自动收藏自 ")
        || trimmed == "AI 收藏的常用命令"
}

const fn default_command_store_version() -> u32 {
    COMMAND_STORE_VERSION
}

#[path = "command_suggestions.rs"]
pub mod command_suggestions;

pub use command_suggestions::{UpsertSuggestionInput, compute_friction_score};

#[derive(Debug, Clone, Serialize, Deserialize)]
struct CommandDocument {
    #[serde(default = "default_command_store_version")]
    version: u32,
    #[serde(default)]
    commands: Vec<AtomicCommand>,
    #[serde(default)]
    playbooks: Vec<Playbook>,
    #[serde(default)]
    policy_rules: Vec<PolicyRule>,
    #[serde(default)]
    suggestions: Vec<CommandSuggestion>,
}

impl Default for CommandDocument {
    fn default() -> Self {
        Self {
            version: COMMAND_STORE_VERSION,
            commands: Vec::new(),
            playbooks: Vec::new(),
            policy_rules: Vec::new(),
            suggestions: Vec::new(),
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
        let mut doc: CommandDocument = serde_json::from_str(&raw)?;
        for cmd in &mut doc.commands {
            if is_legacy_boilerplate_description(&cmd.description) {
                cmd.description = describe_skeleton_deterministically(&cmd.command_template, None);
            }
        }
        for sug in &mut doc.suggestions {
            if is_legacy_boilerplate_description(&sug.description) {
                let sample = sug
                    .sample_commands
                    .first()
                    .map(String::as_str)
                    .unwrap_or(&sug.skeleton_template);
                sug.description = describe_skeleton_deterministically(
                    sample,
                    sug.workspace.as_deref(),
                );
            }
        }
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

    /// Returns atomic commands applicable to `host` and its resolved `os_family`, ordered by
    /// specificity descending: explicit host match > tag/OS match > global/auto commands.
    pub fn commands_for_host(&self, host: &Host, os_family: Option<&str>) -> Vec<AtomicCommand> {
        let host_name = host.name.trim();
        let host_alias = host.alias.as_deref().map(str::trim).unwrap_or("");
        let os_tag = os_family.map(str::trim).filter(|s| !s.is_empty());

        let mut scored: Vec<(u8, &AtomicCommand)> = self
            .doc
            .commands
            .iter()
            .filter_map(|cmd| {
                if cmd.target_tags.is_empty() {
                    return Some((1, cmd));
                }
                let mut best_score = 0u8;
                let mut has_os_or_host_constraint = false;
                for raw_tag in &cmd.target_tags {
                    let tag = raw_tag.trim();
                    if tag.is_empty() {
                        continue;
                    }
                    if let Some(target_host) = tag.strip_prefix("host:") {
                        has_os_or_host_constraint = true;
                        let th = target_host.trim();
                        if th.eq_ignore_ascii_case(host_name)
                            || (!host_alias.is_empty() && th.eq_ignore_ascii_case(host_alias))
                            || th == host.id.to_string()
                        {
                            best_score = best_score.max(4);
                        }
                        continue;
                    }
                    if tag.eq_ignore_ascii_case(host_name)
                        || (!host_alias.is_empty() && tag.eq_ignore_ascii_case(host_alias))
                    {
                        best_score = best_score.max(4);
                        continue;
                    }
                    if host.tags.iter().any(|ht| ht.eq_ignore_ascii_case(tag)) {
                        best_score = best_score.max(3);
                        continue;
                    }
                    if let Some(os) = os_tag {
                        if matches!(
                            tag.to_ascii_lowercase().as_str(),
                            "windows" | "linux" | "macos" | "darwin" | "posix"
                        ) {
                            has_os_or_host_constraint = true;
                            let matches_os = tag.eq_ignore_ascii_case(os)
                                || (tag.eq_ignore_ascii_case("darwin") && os.eq_ignore_ascii_case("macos"))
                                || (tag.eq_ignore_ascii_case("posix")
                                    && (os.eq_ignore_ascii_case("linux") || os.eq_ignore_ascii_case("macos")));
                            if matches_os {
                                best_score = best_score.max(2);
                            }
                            continue;
                        }
                    }
                    if matches!(tag.to_ascii_lowercase().as_str(), "auto" | "ai" | "global") {
                        best_score = best_score.max(1);
                    }
                }
                // If the command explicitly targets a different OS/host and only had a generic `auto` tag, don't leak it cross-OS.
                if has_os_or_host_constraint && best_score < 2 {
                    return None;
                }
                if best_score > 0 {
                    Some((best_score, cmd))
                } else {
                    None
                }
            })
            .collect();

        scored.sort_by(|(sa, a), (sb, b)| sb.cmp(sa).then_with(|| a.name.cmp(&b.name)));
        scored.into_iter().map(|(_, c)| c.clone()).collect()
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

    pub fn update_command(
        &mut self,
        query: &str,
        input: CreateAtomicCommandInput,
    ) -> CoreResult<AtomicCommand> {
        let id = self
            .find_command(query)
            .map(|c| c.id)
            .ok_or_else(|| CoreError::NotFound(format!("atomic command '{query}'")))?;
        let name = input.name.trim().to_string();
        if name.is_empty() {
            return Err(CoreError::InvalidInput("command name cannot be empty".into()));
        }
        if input.command_template.trim().is_empty() {
            return Err(CoreError::InvalidInput(
                "command template cannot be empty".into(),
            ));
        }
        if self
            .doc
            .commands
            .iter()
            .any(|c| c.id != id && c.name.eq_ignore_ascii_case(&name))
        {
            return Err(CoreError::AlreadyExists(format!("atomic command '{name}'")));
        }

        let cmd = self
            .doc
            .commands
            .iter_mut()
            .find(|c| c.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("atomic command '{query}'")))?;
        cmd.name = name;
        cmd.description = input.description.trim().to_string();
        cmd.risk_level = input.risk_level;
        cmd.command_template = input.command_template.trim().to_string();
        cmd.params = input.params;
        cmd.target_tags = input.target_tags;
        let updated = cmd.clone();
        self.save()?;
        Ok(updated)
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

    pub fn update_playbook(
        &mut self,
        query: &str,
        input: CreatePlaybookInput,
    ) -> CoreResult<Playbook> {
        let id = self
            .find_playbook(query)
            .map(|p| p.id)
            .ok_or_else(|| CoreError::NotFound(format!("playbook '{query}'")))?;
        let name = input.name.trim().to_string();
        if name.is_empty() {
            return Err(CoreError::InvalidInput("playbook name cannot be empty".into()));
        }
        if input.steps.is_empty() {
            return Err(CoreError::InvalidInput(
                "playbook must contain at least one step".into(),
            ));
        }
        if self
            .doc
            .playbooks
            .iter()
            .any(|p| p.id != id && p.name.eq_ignore_ascii_case(&name))
        {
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

        let pb = self
            .doc
            .playbooks
            .iter_mut()
            .find(|p| p.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("playbook '{query}'")))?;
        pb.name = name;
        pb.description = input.description.trim().to_string();
        pb.steps = steps;
        pb.target_tags = input.target_tags;
        let updated = pb.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn remove_playbook(&mut self, query: &str) -> CoreResult<Playbook> {
        let id = self
            .find_playbook(query)
            .map(|p| p.id)
            .ok_or_else(|| CoreError::NotFound(format!("playbook '{query}'")))?;
        let idx = self
            .doc
            .playbooks
            .iter()
            .position(|p| p.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("playbook '{query}'")))?;
        let removed = self.doc.playbooks.remove(idx);
        self.save()?;
        Ok(removed)
    }

    pub fn add_policy_rule(
        &mut self,
        pattern: String,
        risk_level: RiskLevel,
        reason: Option<String>,
    ) -> CoreResult<PolicyRule> {
        self.add_scoped_policy_rule(pattern, risk_level, reason, PolicyScope::Global, None)
    }

    pub fn add_scoped_policy_rule(
        &mut self,
        pattern: String,
        risk_level: RiskLevel,
        reason: Option<String>,
        scope: PolicyScope,
        effect: Option<PolicyEffect>,
    ) -> CoreResult<PolicyRule> {
        let pat = pattern.trim().to_string();
        if pat.is_empty() {
            return Err(CoreError::InvalidInput(
                "policy rule pattern cannot be empty".into(),
            ));
        }
        let cleaned_scope = normalize_policy_scope(scope)?;
        let cleaned_reason = reason.and_then(|r| {
            let trimmed = r.trim();
            if trimmed.is_empty() {
                None
            } else {
                Some(trimmed.to_string())
            }
        });
        let rule = PolicyRule {
            id: Uuid::new_v4(),
            pattern: pat,
            risk_level,
            reason: cleaned_reason,
            scope: cleaned_scope,
            effect,
        };
        self.doc.policy_rules.push(rule.clone());
        self.save()?;
        Ok(rule)
    }

    pub fn update_policy_rule(
        &mut self,
        id: Uuid,
        pattern: String,
        risk_level: RiskLevel,
        reason: Option<String>,
        scope: PolicyScope,
        effect: Option<PolicyEffect>,
    ) -> CoreResult<PolicyRule> {
        let pat = pattern.trim().to_string();
        if pat.is_empty() {
            return Err(CoreError::InvalidInput(
                "policy rule pattern cannot be empty".into(),
            ));
        }
        let cleaned_scope = normalize_policy_scope(scope)?;
        let cleaned_reason = reason.and_then(|r| {
            let trimmed = r.trim();
            if trimmed.is_empty() {
                None
            } else {
                Some(trimmed.to_string())
            }
        });

        let rule = self
            .doc
            .policy_rules
            .iter_mut()
            .find(|r| r.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("policy rule '{id}'")))?;
        rule.pattern = pat;
        rule.risk_level = risk_level;
        rule.reason = cleaned_reason;
        rule.scope = cleaned_scope;
        rule.effect = effect;
        let updated = rule.clone();
        self.save()?;
        Ok(updated)
    }

    pub fn find_policy_rule(&self, id: Uuid) -> Option<&PolicyRule> {
        self.doc.policy_rules.iter().find(|r| r.id == id)
    }

    /// Returns all policy rules applicable to `host`, ordered by scope specificity descending
    /// (`Host > Tag > Group > Tier > Global`) and stricter effect descending.
    pub fn policy_rules_for_host(&self, host: &Host) -> Vec<PolicyRule> {
        let mut matched: Vec<PolicyRule> = self
            .doc
            .policy_rules
            .iter()
            .filter(|r| scope_matches_host(&r.scope, host))
            .cloned()
            .collect();
        matched.sort_by(|a, b| {
            b.scope
                .specificity()
                .cmp(&a.scope.specificity())
                .then_with(|| b.effect.cmp(&a.effect))
                .then_with(|| b.risk_level.cmp(&a.risk_level))
        });
        matched
    }

    pub fn remove_policy_rule(&mut self, id: Uuid) -> CoreResult<PolicyRule> {
        let idx = self
            .doc
            .policy_rules
            .iter()
            .position(|r| r.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("policy rule '{id}'")))?;
        let removed = self.doc.policy_rules.remove(idx);
        self.save()?;
        Ok(removed)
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

fn normalize_policy_scope(scope: PolicyScope) -> CoreResult<PolicyScope> {
    match scope {
        PolicyScope::Global => Ok(PolicyScope::Global),
        PolicyScope::Tier { tier } => Ok(PolicyScope::Tier { tier }),
        PolicyScope::Group { group } => {
            let trimmed = group.trim();
            if trimmed.is_empty() {
                return Err(CoreError::InvalidInput(
                    "policy rule group scope cannot be empty".into(),
                ));
            }
            Ok(PolicyScope::Group {
                group: trimmed.to_string(),
            })
        }
        PolicyScope::Tag { tag } => {
            let trimmed = tag.trim();
            if trimmed.is_empty() {
                return Err(CoreError::InvalidInput(
                    "policy rule tag scope cannot be empty".into(),
                ));
            }
            Ok(PolicyScope::Tag {
                tag: trimmed.to_string(),
            })
        }
        PolicyScope::Host { host } => {
            let trimmed = host.trim();
            if trimmed.is_empty() {
                return Err(CoreError::InvalidInput(
                    "policy rule host scope cannot be empty".into(),
                ));
            }
            Ok(PolicyScope::Host {
                host: trimmed.to_string(),
            })
        }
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

        // Update atomic command, update & remove playbook, add & remove policy rule
        let updated_cmd = store
            .update_command(
                &cmd.id.to_string(),
                CreateAtomicCommandInput {
                    name: "docker-tail-v2".into(),
                    description: "Updated tail".into(),
                    risk_level: RiskLevel::Controlled,
                    command_template: "docker logs --tail {{lines}} {{container}}".into(),
                    params: cmd.params.clone(),
                    target_tags: vec!["docker".into()],
                },
            )
            .unwrap();
        assert_eq!(updated_cmd.name, "docker-tail-v2");
        assert_eq!(updated_cmd.risk_level, RiskLevel::Controlled);

        let updated_pb = store
            .update_playbook(
                &pb.id.to_string(),
                CreatePlaybookInput {
                    name: "check-nav-v2".into(),
                    description: "Updated playbook".into(),
                    steps: vec!["docker-tail-v2".into()],
                    target_tags: vec!["docker".into()],
                },
            )
            .unwrap();
        assert_eq!(updated_pb.name, "check-nav-v2");

        let removed_pb = store.remove_playbook("check-nav-v2").unwrap();
        assert_eq!(removed_pb.id, pb.id);
        assert!(store.list_playbooks().is_empty());

        let rule = store
            .add_policy_rule(
                "reset_motor_bus".into(),
                RiskLevel::HighRisk,
                Some("Hardware safety".into()),
            )
            .unwrap();
        assert_eq!(store.list_policy_rules().len(), 1);
        let removed_rule = store.remove_policy_rule(rule.id).unwrap();
        assert_eq!(removed_rule.id, rule.id);
        assert!(store.list_policy_rules().is_empty());
    }

    #[test]
    fn persists_scoped_policy_rules_and_upgrades_legacy_json_losslessly() {
        use chrono::Utc;
        use portico_protocol::{
            AuthRef, Endpoint, HostProfile, HostSecurityPolicy, HostTier, ProbePolicy,
            TransportMode,
        };

        let dir = tempdir().unwrap();
        let path = dir.path().join("commands.json");

        // 1. Legacy JSON containing a policy rule without `scope` or `effect`.
        let legacy_rule_id = Uuid::new_v4();
        let legacy_json = serde_json::json!({
            "version": 1,
            "commands": [],
            "playbooks": [],
            "policy_rules": [{
                "id": legacy_rule_id,
                "pattern": "motor_enable",
                "risk_level": "high_risk",
                "reason": "legacy robot interlock"
            }]
        });
        std::fs::write(&path, serde_json::to_vec_pretty(&legacy_json).unwrap()).unwrap();

        let mut store = CommandStore::load(path.clone()).unwrap();
        let legacy = store.find_policy_rule(legacy_rule_id).unwrap();
        assert_eq!(legacy.scope, PolicyScope::Global);
        assert_eq!(legacy.effect, None);

        // 2. Reject empty scoped targets.
        assert!(store
            .add_scoped_policy_rule(
                "systemctl".into(),
                RiskLevel::Controlled,
                None,
                PolicyScope::Host { host: "   ".into() },
                Some(PolicyEffect::Ask),
            )
            .is_err());

        // 3. Add scoped rules across Tier / Group / Tag / Host and update one.
        let tier_rule = store
            .add_scoped_policy_rule(
                "systemctl restart".into(),
                RiskLevel::Controlled,
                Some("tier policy".into()),
                PolicyScope::Tier {
                    tier: HostTier::Staging,
                },
                Some(PolicyEffect::CountdownAuto),
            )
            .unwrap();
        let host_rule = store
            .add_scoped_policy_rule(
                "systemctl restart".into(),
                RiskLevel::Controlled,
                Some("host override".into()),
                PolicyScope::Host {
                    host: " staging-api ".into(),
                },
                Some(PolicyEffect::Ask),
            )
            .unwrap();
        assert_eq!(
            host_rule.scope,
            PolicyScope::Host {
                host: "staging-api".into()
            }
        );

        let updated = store
            .update_policy_rule(
                tier_rule.id,
                "systemctl reload".into(),
                RiskLevel::Controlled,
                Some("updated tier rule".into()),
                PolicyScope::Tag {
                    tag: " web ".into(),
                },
                Some(PolicyEffect::Allow),
            )
            .unwrap();
        assert_eq!(
            updated.scope,
            PolicyScope::Tag {
                tag: "web".into()
            }
        );
        assert_eq!(updated.effect, Some(PolicyEffect::Allow));

        // 4. Reload from disk and verify lossless persistence + host specificity ordering.
        let reloaded = CommandStore::load(path).unwrap();
        assert_eq!(reloaded.list_policy_rules().len(), 3);
        let now = Utc::now();
        let host = Host {
            id: Uuid::new_v4(),
            name: "staging-api".into(),
            alias: None,
            group: Some("backend".into()),
            tags: vec!["web".into()],
            profile: HostProfile::default(),
            endpoints: vec![Endpoint::new("LAN", "10.0.0.5", 22, 0)],
            username: "ops".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            fingerprint: None,
            probe_policy: ProbePolicy::default(),
            tier: HostTier::Staging,
            transport_mode: TransportMode::Exec,
            security_policy: HostSecurityPolicy::default(),
            created_at: now,
            updated_at: now,
        };
        let matching = reloaded.policy_rules_for_host(&host);
        assert_eq!(matching.len(), 3);
        assert_eq!(matching[0].id, host_rule.id); // Host (4)
        assert_eq!(matching[1].id, tier_rule.id); // Tag (3)
        assert_eq!(matching[2].id, legacy_rule_id); // Global (0)
    }
}
