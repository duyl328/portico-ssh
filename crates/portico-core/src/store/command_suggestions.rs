use chrono::Utc;
use portico_protocol::{
    AtomicCommand, CommandSuggestion, CommandSuggestionAcceptRequest,
    CommandSuggestionAcceptResponse, CommandSuggestionExportRequest,
    CommandSuggestionExportResponse, CommandSuggestionStatus, CreateAtomicCommandInput,
    InferredParamSpec, ParamSpec, RiskLevel,
};
use uuid::Uuid;

use super::CommandStore;
use crate::{CoreError, CoreResult};

const MAX_SUGGESTIONS: usize = 200;
const MAX_SAMPLE_COMMANDS: usize = 5;
const MAX_PARAM_SAMPLES: usize = 5;

/// Input payload for creating or updating a Track-B command suggestion.
#[derive(Debug, Clone)]
pub struct UpsertSuggestionInput {
    pub skeleton_hash: String,
    pub suggested_name: String,
    pub description: String,
    pub description_from_task: bool,
    pub host_id: Option<Uuid>,
    pub host_name: Option<String>,
    pub os_family: String,
    pub workspace: Option<String>,
    pub skeleton_template: String,
    pub inferred_params: Vec<InferredParamSpec>,
    pub inferred_risk: RiskLevel,
    pub success_increment: u32,
    pub prevented_retries_increment: u32,
    pub shell_friction_bonus_increment: u32,
    pub sample_command: String,
}

impl CommandStore {
    pub fn list_suggestions(
        &self,
        status: Option<CommandSuggestionStatus>,
        host_filter: Option<&str>,
        limit: Option<usize>,
    ) -> Vec<CommandSuggestion> {
        let host_needle = host_filter
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_ascii_lowercase);

        let mut items: Vec<CommandSuggestion> = self
            .doc
            .suggestions
            .iter()
            .filter(|s| status.map(|st| s.status == st).unwrap_or(true))
            .filter(|s| {
                let Some(ref needle) = host_needle else {
                    return true;
                };
                s.host_name
                    .as_deref()
                    .map(|h| h.to_ascii_lowercase().contains(needle))
                    .unwrap_or(false)
                    || s.host_id
                        .map(|id| id.to_string().eq_ignore_ascii_case(needle))
                        .unwrap_or(false)
            })
            .cloned()
            .collect();

        items.sort_by(|a, b| {
            b.friction_score
                .cmp(&a.friction_score)
                .then_with(|| b.last_seen_at.cmp(&a.last_seen_at))
        });

        if let Some(cap) = limit {
            items.truncate(cap.max(1));
        }
        items
    }

    pub fn find_suggestion(&self, id: Uuid) -> Option<&CommandSuggestion> {
        self.doc.suggestions.iter().find(|s| s.id == id)
    }

    pub fn is_suggestion_suppressed(&self, skeleton_hash: &str) -> bool {
        self.doc.suggestions.iter().any(|s| {
            s.skeleton_hash == skeleton_hash
                && matches!(
                    s.status,
                    CommandSuggestionStatus::Dismissed | CommandSuggestionStatus::Accepted
                )
        })
    }

    /// Creates or merges a pending Track-B suggestion. Returns `Ok(None)` when the same
    /// `skeleton_hash` was already dismissed or accepted (never re-disturbs the user).
    pub fn upsert_suggestion(
        &mut self,
        input: UpsertSuggestionInput,
    ) -> CoreResult<Option<CommandSuggestion>> {
        if input.skeleton_hash.trim().is_empty() || input.skeleton_template.trim().is_empty() {
            return Err(CoreError::InvalidInput(
                "suggestion skeleton_hash and skeleton_template cannot be empty".into(),
            ));
        }
        // Track B must never silently hold ReadOnly commands as mutations; floor to Controlled.
        let effective_risk = if input.inferred_risk == RiskLevel::ReadOnly {
            RiskLevel::Controlled
        } else {
            input.inferred_risk
        };
        let now = Utc::now();

        if let Some(existing) = self
            .doc
            .suggestions
            .iter_mut()
            .find(|s| s.skeleton_hash == input.skeleton_hash)
        {
            if existing.status != CommandSuggestionStatus::Pending {
                return Ok(None);
            }
            existing.success_count = existing
                .success_count
                .saturating_add(input.success_increment.max(1));
            existing.prevented_retries = existing
                .prevented_retries
                .saturating_add(input.prevented_retries_increment);
            existing.shell_friction_bonus = existing
                .shell_friction_bonus
                .saturating_add(input.shell_friction_bonus_increment);
            existing.friction_score = compute_friction_score(
                existing.success_count,
                existing.prevented_retries,
                existing.shell_friction_bonus,
            );
            if effective_risk > existing.inferred_risk {
                existing.inferred_risk = effective_risk;
            }
            if existing.host_id.is_none() {
                existing.host_id = input.host_id;
            }
            if existing.host_name.is_none() {
                existing.host_name = input.host_name;
            }
            if existing.workspace.is_none() {
                existing.workspace = input.workspace;
            }
            if !input.description.trim().is_empty()
                && (input.description_from_task || existing.description.trim().is_empty())
            {
                existing.description = input.description.trim().to_string();
            }
            merge_inferred_params(&mut existing.inferred_params, &input.inferred_params);
            push_bounded_sample(&mut existing.sample_commands, &input.sample_command, MAX_SAMPLE_COMMANDS);
            existing.last_seen_at = now;
            let updated = existing.clone();
            self.save()?;
            return Ok(Some(updated));
        }

        let success_count = input.success_increment.max(1);
        let friction_score = compute_friction_score(
            success_count,
            input.prevented_retries_increment,
            input.shell_friction_bonus_increment,
        );
        let mut samples = Vec::new();
        push_bounded_sample(&mut samples, &input.sample_command, MAX_SAMPLE_COMMANDS);

        let suggestion = CommandSuggestion {
            id: Uuid::new_v4(),
            skeleton_hash: input.skeleton_hash,
            suggested_name: input.suggested_name,
            description: input.description.trim().to_string(),
            host_id: input.host_id,
            host_name: input.host_name,
            os_family: input.os_family,
            workspace: input.workspace,
            skeleton_template: input.skeleton_template,
            inferred_params: input.inferred_params,
            inferred_risk: effective_risk,
            success_count,
            prevented_retries: input.prevented_retries_increment,
            shell_friction_bonus: input.shell_friction_bonus_increment,
            friction_score,
            sample_commands: samples,
            last_seen_at: now,
            status: CommandSuggestionStatus::Pending,
            accepted_command_id: None,
        };

        if self.doc.suggestions.len() >= MAX_SUGGESTIONS {
            if let Some((drop_idx, _)) = self
                .doc
                .suggestions
                .iter()
                .enumerate()
                .filter(|(_, s)| s.status == CommandSuggestionStatus::Pending)
                .min_by_key(|(_, s)| (s.friction_score, s.last_seen_at))
            {
                self.doc.suggestions.remove(drop_idx);
            }
        }

        self.doc.suggestions.push(suggestion.clone());
        self.save()?;
        Ok(Some(suggestion))
    }

    /// Promotes a suggestion into a formal `AtomicCommand` with optional user edits.
    /// Idempotent when called again on an already-accepted suggestion.
    pub fn accept_suggestion(
        &mut self,
        req: CommandSuggestionAcceptRequest,
    ) -> CoreResult<CommandSuggestionAcceptResponse> {
        let idx = self
            .doc
            .suggestions
            .iter()
            .position(|s| s.id == req.id)
            .ok_or_else(|| CoreError::NotFound(format!("command suggestion '{}'", req.id)))?;

        if self.doc.suggestions[idx].status == CommandSuggestionStatus::Accepted {
            if let Some(cmd_id) = self.doc.suggestions[idx].accepted_command_id {
                if let Some(existing_cmd) = self.doc.commands.iter().find(|c| c.id == cmd_id).cloned()
                {
                    return Ok(CommandSuggestionAcceptResponse {
                        suggestion: self.doc.suggestions[idx].clone(),
                        command: existing_cmd,
                    });
                }
            }
        }

        let snap = self.doc.suggestions[idx].clone();
        let explicit_name = req
            .name
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty());
        let final_name = if let Some(custom) = explicit_name {
            custom.to_string()
        } else if self.find_command(&snap.suggested_name).is_some() {
            let suffix: String = snap.skeleton_hash.chars().take(4).collect();
            format!("{}-{suffix}", snap.suggested_name)
        } else {
            snap.suggested_name.clone()
        };

        let template = req
            .command_template
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .unwrap_or(&snap.skeleton_template)
            .to_string();

        let description = req
            .description
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string)
            .or_else(|| {
                let d = snap.description.trim();
                if d.is_empty() { None } else { Some(d.to_string()) }
            })
            .unwrap_or_else(|| {
                let host_label = snap.host_name.as_deref().unwrap_or(&snap.os_family);
                if snap.prevented_retries > 0 {
                    format!(
                        "固化自 {host_label}（成功 {} 次 · 曾重试 {} 次）",
                        snap.success_count, snap.prevented_retries
                    )
                } else {
                    format!("固化自 {host_label}（成功 {} 次）", snap.success_count)
                }
            });

        let params: Vec<ParamSpec> = req.params.unwrap_or_else(|| {
            snap.inferred_params
                .iter()
                .map(InferredParamSpec::to_param_spec)
                .collect()
        });
        let risk_level = req.risk_level.unwrap_or(snap.inferred_risk);
        let target_tags = req.target_tags.unwrap_or_else(|| default_tags_for_suggestion(&snap));

        let created = self.add_command(CreateAtomicCommandInput {
            name: final_name,
            description,
            risk_level,
            command_template: template,
            params,
            target_tags,
        })?;

        self.doc.suggestions[idx].status = CommandSuggestionStatus::Accepted;
        self.doc.suggestions[idx].accepted_command_id = Some(created.id);
        let updated_suggestion = self.doc.suggestions[idx].clone();
        self.save()?;

        Ok(CommandSuggestionAcceptResponse {
            suggestion: updated_suggestion,
            command: created,
        })
    }

    /// Marks a suggestion as dismissed (idempotent). Same `skeleton_hash` will not resurface.
    pub fn dismiss_suggestion(&mut self, id: Uuid) -> CoreResult<CommandSuggestion> {
        let idx = self
            .doc
            .suggestions
            .iter()
            .position(|s| s.id == id)
            .ok_or_else(|| CoreError::NotFound(format!("command suggestion '{id}'")))?;
        if self.doc.suggestions[idx].status != CommandSuggestionStatus::Dismissed {
            self.doc.suggestions[idx].status = CommandSuggestionStatus::Dismissed;
            self.save()?;
        }
        Ok(self.doc.suggestions[idx].clone())
    }

    /// Generates a repository-ready `.sh` or `.ps1` script and matching `AtomicCommand` wrapper.
    pub fn export_suggestion_script(
        &self,
        req: CommandSuggestionExportRequest,
    ) -> CoreResult<CommandSuggestionExportResponse> {
        let suggestion = self
            .find_suggestion(req.id)
            .ok_or_else(|| CoreError::NotFound(format!("command suggestion '{}'", req.id)))?;

        let shell = match req.shell.as_deref().map(str::trim) {
            Some(s) if s.eq_ignore_ascii_case("ps1") || s.eq_ignore_ascii_case("powershell") => {
                "ps1".to_string()
            }
            Some(s) if s.eq_ignore_ascii_case("sh") || s.eq_ignore_ascii_case("bash") => {
                "sh".to_string()
            }
            Some(other) if !other.is_empty() => {
                return Err(CoreError::InvalidInput(format!(
                    "unsupported export shell '{other}'; expected 'sh' or 'ps1'"
                )));
            }
            _ => {
                if suggestion.os_family.eq_ignore_ascii_case("windows") {
                    "ps1".to_string()
                } else {
                    "sh".to_string()
                }
            }
        };

        let slug = sanitize_script_slug(&suggestion.suggested_name);
        let filename = req
            .script_path
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_string)
            .unwrap_or_else(|| format!("scripts/{slug}.{shell}"));

        let params: Vec<ParamSpec> = suggestion
            .inferred_params
            .iter()
            .map(InferredParamSpec::to_param_spec)
            .collect();

        let (script_content, wrapper_template) = if shell == "ps1" {
            build_powershell_script(suggestion, &filename)
        } else {
            build_posix_script(suggestion, &filename)
        };

        let atomic_command = CreateAtomicCommandInput {
            name: suggestion.suggested_name.clone(),
            description: format!("脚本封装（导出自 {}）", filename),
            risk_level: suggestion.inferred_risk,
            command_template: wrapper_template,
            params,
            target_tags: default_tags_for_suggestion(suggestion),
        };

        Ok(CommandSuggestionExportResponse {
            suggestion_id: suggestion.id,
            shell,
            filename,
            script_content,
            atomic_command,
        })
    }

    /// Upserts a Track-A read-only auto-promoted command deduplicated by skeleton template.
    pub fn upsert_auto_readonly_command(
        &mut self,
        suggested_name: &str,
        skeleton_template: &str,
        skeleton_hash: &str,
        params: Vec<ParamSpec>,
        target_tags: Vec<String>,
        description: String,
        prefer_replace_description: bool,
    ) -> CoreResult<AtomicCommand> {
        if let Some(existing) = self
            .doc
            .commands
            .iter_mut()
            .find(|c| normalize_ws(&c.command_template) == normalize_ws(skeleton_template))
        {
            if !description.trim().is_empty()
                && (prefer_replace_description
                    || existing.description.trim().is_empty()
                    || existing.description.starts_with("自动沉淀"))
            {
                existing.description = description;
            }
            if existing.params.is_empty() && !params.is_empty() {
                existing.params = params;
            }
            let cloned = existing.clone();
            self.save()?;
            return Ok(cloned);
        }

        let name = if self.find_command(suggested_name).is_some() {
            let suffix: String = skeleton_hash.chars().take(4).collect();
            format!("{suggested_name}-{suffix}")
        } else {
            suggested_name.to_string()
        };

        self.add_command(CreateAtomicCommandInput {
            name,
            description,
            risk_level: RiskLevel::ReadOnly,
            command_template: skeleton_template.to_string(),
            params,
            target_tags,
        })
    }
}

pub fn compute_friction_score(
    success_count: u32,
    prevented_retries: u32,
    shell_friction_bonus: u32,
) -> u32 {
    success_count
        .saturating_add(prevented_retries.saturating_mul(3))
        .saturating_add(shell_friction_bonus)
}

fn default_tags_for_suggestion(s: &CommandSuggestion) -> Vec<String> {
    let mut tags = Vec::new();
    if !s.os_family.trim().is_empty() {
        tags.push(s.os_family.trim().to_ascii_lowercase());
    }
    if let Some(ref host) = s.host_name {
        let trimmed = host.trim();
        if !trimmed.is_empty() {
            tags.push(format!("host:{trimmed}"));
        }
    }
    tags
}

fn merge_inferred_params(target: &mut Vec<InferredParamSpec>, incoming: &[InferredParamSpec]) {
    for inc in incoming {
        if let Some(existing) = target.iter_mut().find(|p| p.name == inc.name) {
            if existing.default_value.is_none() {
                existing.default_value = inc.default_value.clone();
            }
            for val in &inc.sample_values {
                push_bounded_sample(&mut existing.sample_values, val, MAX_PARAM_SAMPLES);
            }
        } else {
            target.push(inc.clone());
        }
    }
}

fn push_bounded_sample(list: &mut Vec<String>, item: &str, max_len: usize) {
    let trimmed = item.trim();
    if trimmed.is_empty() {
        return;
    }
    if let Some(pos) = list.iter().position(|x| x == trimmed) {
        list.remove(pos);
    }
    list.insert(0, trimmed.to_string());
    list.truncate(max_len);
}

fn sanitize_script_slug(name: &str) -> String {
    let slug: String = name
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || c == '-' || c == '_' {
                c.to_ascii_lowercase()
            } else {
                '-'
            }
        })
        .collect();
    let trimmed = slug.trim_matches('-');
    if trimmed.is_empty() {
        "portico-command".into()
    } else {
        trimmed.chars().take(48).collect()
    }
}

fn to_shell_var_name(param: &str) -> String {
    let cleaned: String = param
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() {
                c.to_ascii_uppercase()
            } else {
                '_'
            }
        })
        .collect();
    if cleaned.is_empty() || cleaned.chars().next().is_some_and(|c| c.is_ascii_digit()) {
        format!("P_{cleaned}")
    } else {
        cleaned
    }
}

fn to_ps_param_name(param: &str) -> String {
    let mut out = String::new();
    for part in param.split(|c: char| !c.is_ascii_alphanumeric()) {
        if part.is_empty() {
            continue;
        }
        let mut chars = part.chars();
        if let Some(first) = chars.next() {
            out.push(first.to_ascii_uppercase());
            out.push_str(chars.as_str());
        }
    }
    if out.is_empty() {
        "Param".into()
    } else {
        out
    }
}

fn build_posix_script(suggestion: &CommandSuggestion, filename: &str) -> (String, String) {
    let mut lines = vec![
        "#!/usr/bin/env bash".to_string(),
        "set -euo pipefail".to_string(),
        format!("# Auto-exported by Portico from suggestion '{}'", suggestion.suggested_name),
    ];
    let mut rendered_cmd = suggestion.skeleton_template.clone();
    let mut wrapper_args = Vec::new();

    for (idx, p) in suggestion.inferred_params.iter().enumerate() {
        let var = to_shell_var_name(&p.name);
        let pos = idx + 1;
        if let Some(ref def) = p.default_value {
            let escaped_def = def
                .replace('\\', "\\\\")
                .replace('"', "\\\"")
                .replace('$', "\\$")
                .replace('`', "\\`");
            lines.push(format!("{var}=\"${{{pos}:-{escaped_def}}}\""));
        } else {
            lines.push(format!(
                "{var}=\"${{{pos}:?missing required argument: {}}}\"",
                p.name
            ));
        }
        rendered_cmd = rendered_cmd.replace(&format!("{{{{{}}}}}", p.name), &format!("\"${{{var}}}\""));
        wrapper_args.push(format!("{{{{{}}}}}", p.name));
    }

    lines.push(String::new());
    lines.push(rendered_cmd);
    let script = format!("{}\n", lines.join("\n"));
    let invoke = if wrapper_args.is_empty() {
        format!("bash ./{filename}")
    } else {
        format!("bash ./{filename} {}", wrapper_args.join(" "))
    };
    (script, invoke)
}

fn build_powershell_script(suggestion: &CommandSuggestion, filename: &str) -> (String, String) {
    let mut lines = vec![
        format!("# Auto-exported by Portico from suggestion '{}'", suggestion.suggested_name),
    ];
    let mut rendered_cmd = suggestion.skeleton_template.clone();
    let mut wrapper_args = Vec::new();

    if !suggestion.inferred_params.is_empty() {
        lines.push("param(".to_string());
        for (idx, p) in suggestion.inferred_params.iter().enumerate() {
            let ps_name = to_ps_param_name(&p.name);
            let comma = if idx + 1 < suggestion.inferred_params.len() {
                ","
            } else {
                ""
            };
            if let Some(ref def) = p.default_value {
                let escaped = def.replace('\'', "''");
                lines.push(format!("    [string]${ps_name} = '{escaped}'{comma}"));
            } else {
                lines.push(format!(
                    "    [Parameter(Mandatory=$true)][string]${ps_name}{comma}"
                ));
            }
            rendered_cmd = rendered_cmd.replace(&format!("{{{{{}}}}}", p.name), &format!("${ps_name}"));
            wrapper_args.push(format!("-{ps_name} {{{{{}}}}}", p.name));
        }
        lines.push(")".to_string());
        lines.push(String::new());
    }

    lines.push("$ErrorActionPreference = 'Stop'".to_string());
    lines.push(rendered_cmd);
    let script = format!("{}\n", lines.join("\n"));
    let invoke = if wrapper_args.is_empty() {
        format!("powershell -NoProfile -ExecutionPolicy Bypass -File ./{filename}")
    } else {
        format!(
            "powershell -NoProfile -ExecutionPolicy Bypass -File ./{filename} {}",
            wrapper_args.join(" ")
        )
    };
    (script, invoke)
}

fn normalize_ws(s: &str) -> String {
    s.split_whitespace().collect::<Vec<_>>().join(" ")
}
