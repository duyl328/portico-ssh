use std::collections::HashSet;
use std::path::{Path, PathBuf};

use portico_protocol::{AgentInstallItem, AgentInstallReport, DetectedAgent};
use serde_json::{Value, json};

use crate::paths::atomic_write_file;
use crate::{CoreError, CoreResult};

const TOML_BEGIN_MARKER: &str = "# >>> portico mcp (managed by portico, do not edit block) >>>";
const TOML_END_MARKER: &str = "# <<< portico mcp <<<";

/// Ultra-compact `agentskills.io` SKILL.md (~350 tokens) to minimize activation overhead.
pub fn render_skill_markdown(portico_bin: &str) -> String {
    format!(
        r#"---
name: portico
description: >-
  Inspect, debug, and develop on remote servers, VPS, Mac Mini, Jetson,
  Raspberry Pi, robots, and Docker/system services via local Portico SSH
  Remote Dev Bridge. Always prefer Portico over raw `ssh` or `interactive-ssh`/tmux
  wrappers—including `sudo` and password-prompted tasks on Portico-managed hosts.
---

# Portico SSH & Remote Dev Bridge

Prefer registered `portico` MCP tools when available; otherwise run `{portico_bin} ai <subcommand>`.

## Workflow (Minimal Tokens)
1. **Fleet status first**: `portico_overview` / `ai overview` (online status, RTT, CPU/Mem/Disk/GPU/Docker, alerts).
2. **Host context before actions**: `portico_inspect` / `ai inspect <host> [--full-containers]` (reads `profile.cautions`, `workspaces`, and `atomic_commands`).
3. **Remote Ops & Diagnostics**:
   - Services & logs: `portico_service` / `ai service <host> <svc>`; running/autostart list: `portico_services` / `ai services <host> [--mode starting|autostart]`
   - Saved user recipes: `portico_run_atomic` / `ai run-atomic <host> <name> -p k=v`
   - Bookmark commands: `portico_save_command` (repeated safe cmds auto-promote)
   - Remote shell (`workspace`/`cwd`/`raw`): `portico_exec` / `ai exec <host> "<cmd>"`
   - Long builds/tests (incremental cursor stream): `portico_exec_start` -> `portico_exec_poll(job_id, cursor)` / `ai exec-start` + `ai exec-poll`
   - Native terminal handover: `portico_open_terminal` / `ai open-terminal <host>`
4. **Remote IDE / Dev Bridge** (pass `workspace` when configured):
   - Project map: `portico_repo_status` (branch, dirty files, diff stat, 2-level tree)
   - Code search & bounded read: `portico_fs_search`, `portico_fs_list`, `portico_fs_read` (returns `content_hash`)
   - Safe patch & rollback: `portico_fs_patch` (with `expected_hash`, atomic `.bak`), `portico_fs_undo`
   - Loopback preview tunnel: `portico_tunnel_open` (`127.0.0.1` + TTL), `portico_tunnel_list`, `portico_tunnel_close`
5. **Agent-First Review, `sudo` Handover & Safety Fuse**:
   - Portico delegates routine review to YOU. Before mutating, destructive, `sudo`, or hardware (`ros2`) actions, check `profile.cautions` and confirm if risky/ambiguous.
   - **Keep `sudo`/password tasks in Portico**: never fall back to raw `ssh` or `interactive-ssh`/`issh`, and skip `sudo -n` probes. Send the `sudo` command directly to `portico_exec` — its popup offers one-click **"Run in Terminal"** (`approval.handover`) on the verified route.
   - Gate statuses: `pending_approval` -> wait; `handed_over` -> user took over in terminal, wait and verify read-only (don't re-run); `rejected` -> stop and never bypass.
   - If `truncated: true`, paginate only what you need via `portico_read_output(output_ref)` / `ai read-output <output_ref>`.
"#
    )
}

#[derive(Debug, Clone)]
struct AgentSpec {
    id: &'static str,
    display_name: &'static str,
    base_dir: PathBuf,
    /// Canonical Skill destination (agents adhering to agentskills.io share `~/.agents/skills/portico/SKILL.md`).
    skill_path: PathBuf,
    /// Legacy duplicate skill directories to prune automatically so an agent never loads Portico twice.
    legacy_skill_dirs: Vec<PathBuf>,
    mcp_config_path: Option<PathBuf>,
    mcp_kind: McpConfigKind,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum McpConfigKind {
    None,
    CodexToml,
    JsonMcpServers,
}

fn candidate_agents(home: &Path) -> Vec<AgentSpec> {
    let shared_skill = home
        .join(".agents")
        .join("skills")
        .join("portico")
        .join("SKILL.md");

    vec![
        AgentSpec {
            id: "agents",
            display_name: "Agent Skills Standard (~/.agents)",
            base_dir: home.join(".agents"),
            skill_path: shared_skill.clone(),
            legacy_skill_dirs: Vec::new(),
            mcp_config_path: None,
            mcp_kind: McpConfigKind::None,
        },
        AgentSpec {
            id: "codex",
            display_name: "OpenAI Codex",
            base_dir: home.join(".codex"),
            skill_path: shared_skill.clone(),
            legacy_skill_dirs: vec![home.join(".codex").join("skills").join("portico")],
            mcp_config_path: Some(home.join(".codex").join("config.toml")),
            mcp_kind: McpConfigKind::CodexToml,
        },
        AgentSpec {
            id: "claude-code",
            display_name: "Claude Code",
            base_dir: home.join(".claude"),
            skill_path: home
                .join(".claude")
                .join("skills")
                .join("portico")
                .join("SKILL.md"),
            legacy_skill_dirs: Vec::new(),
            mcp_config_path: Some(home.join(".claude.json")),
            mcp_kind: McpConfigKind::JsonMcpServers,
        },
        AgentSpec {
            id: "cursor",
            display_name: "Cursor",
            base_dir: home.join(".cursor"),
            skill_path: shared_skill.clone(),
            legacy_skill_dirs: vec![home.join(".cursor").join("skills").join("portico")],
            mcp_config_path: Some(home.join(".cursor").join("mcp.json")),
            mcp_kind: McpConfigKind::JsonMcpServers,
        },
        AgentSpec {
            id: "antigravity",
            display_name: "Antigravity",
            base_dir: home.join(".gemini"),
            skill_path: home
                .join(".gemini")
                .join("config")
                .join("skills")
                .join("portico")
                .join("SKILL.md"),
            legacy_skill_dirs: Vec::new(),
            mcp_config_path: Some(
                home.join(".gemini").join("config").join("mcp_config.json"),
            ),
            mcp_kind: McpConfigKind::JsonMcpServers,
        },
        AgentSpec {
            id: "opencode",
            display_name: "OpenCode",
            base_dir: home.join(".config").join("opencode"),
            skill_path: shared_skill,
            legacy_skill_dirs: vec![home
                .join(".config")
                .join("opencode")
                .join("skills")
                .join("portico")],
            mcp_config_path: None,
            mcp_kind: McpConfigKind::None,
        },
    ]
}

pub fn user_home_dir() -> CoreResult<PathBuf> {
    std::env::var("HOME")
        .or_else(|_| std::env::var("USERPROFILE"))
        .map(PathBuf::from)
        .map_err(|_| CoreError::InvalidInput("cannot resolve user home directory".into()))
}

/// Auto-scans the local machine for installed AI agent directories and checks Portico integration status.
pub fn detect_agents(home: &Path) -> Vec<DetectedAgent> {
    candidate_agents(home)
        .into_iter()
        .map(|spec| {
            let detected = spec.base_dir.exists();
            let skill_installed = spec.skill_path.is_file();
            let mcp_installed = match (&spec.mcp_config_path, spec.mcp_kind) {
                (Some(p), McpConfigKind::CodexToml) => has_codex_toml_entry(p),
                (Some(p), McpConfigKind::JsonMcpServers) => has_json_mcp_entry(p),
                _ => false,
            };
            DetectedAgent {
                id: spec.id.to_string(),
                display_name: spec.display_name.to_string(),
                detected,
                base_dir: spec.base_dir.to_string_lossy().to_string(),
                skill_path: spec.skill_path.to_string_lossy().to_string(),
                skill_installed,
                mcp_config_path: spec
                    .mcp_config_path
                    .map(|p| p.to_string_lossy().to_string()),
                mcp_installed,
            }
        })
        .collect()
}

/// Incrementally and idempotently installs Portico Skill (`SKILL.md`) and optional MCP config
/// into detected agents:
/// - deduplicates shared skill paths (e.g. `~/.agents/skills/portico/SKILL.md`) across agents
/// - prunes any legacy duplicate skill folders so no agent loads Portico twice
/// - skips redundant writes when files are already up-to-date
pub fn install_agents(
    home: &Path,
    portico_bin: &str,
    targets: &[String],
    include_mcp: bool,
) -> CoreResult<AgentInstallReport> {
    let skill_md = render_skill_markdown(portico_bin);
    let mut written_skill_paths: HashSet<PathBuf> = HashSet::new();
    let mut results = Vec::new();

    for spec in candidate_agents(home) {
        let explicitly_selected = !targets.is_empty()
            && targets.iter().any(|t| t.eq_ignore_ascii_case(spec.id));
        if !targets.is_empty() && !explicitly_selected {
            continue;
        }
        if targets.is_empty() && !spec.base_dir.exists() {
            continue;
        }

        let mut notes = Vec::new();

        // 1. Prune legacy duplicate skill folders (prevents Codex/Cursor loading two copies).
        for legacy in &spec.legacy_skill_dirs {
            if legacy.exists() && legacy != spec.skill_path.parent().unwrap_or(legacy) {
                let _ = std::fs::remove_dir_all(legacy);
                notes.push(format!("removed duplicate legacy {}", legacy.display()));
            }
        }

        // 2. Write SKILL.md at most once per canonical path and only if content changed.
        let mut skill_updated = false;
        if written_skill_paths.insert(spec.skill_path.clone()) {
            let already_same = std::fs::read_to_string(&spec.skill_path)
                .map(|existing| existing == skill_md)
                .unwrap_or(false);
            if !already_same {
                atomic_write_file(&spec.skill_path, skill_md.as_bytes(), false)?;
                skill_updated = true;
            } else {
                notes.push("skill already up-to-date".into());
            }
        } else {
            notes.push("shares ~/.agents/skills/portico".into());
        }

        // 3. Incrementally merge MCP entry only when needed.
        let mut mcp_updated = false;
        let mut mcp_path_str = None;
        if include_mcp {
            if let Some(ref cfg_path) = spec.mcp_config_path {
                mcp_path_str = Some(cfg_path.to_string_lossy().to_string());
                match spec.mcp_kind {
                    McpConfigKind::CodexToml => {
                        mcp_updated = upsert_codex_toml(cfg_path, portico_bin)?;
                        if !mcp_updated {
                            notes.push("mcp already up-to-date".into());
                        }
                    }
                    McpConfigKind::JsonMcpServers => {
                        mcp_updated = upsert_json_mcp(cfg_path, portico_bin)?;
                        if !mcp_updated {
                            notes.push("mcp already up-to-date".into());
                        }
                    }
                    McpConfigKind::None => {}
                }
            }
        }

        results.push(AgentInstallItem {
            agent_id: spec.id.to_string(),
            display_name: spec.display_name.to_string(),
            skill_updated,
            mcp_updated,
            skill_path: Some(spec.skill_path.to_string_lossy().to_string()),
            mcp_config_path: mcp_path_str,
            note: if notes.is_empty() {
                None
            } else {
                Some(notes.join("; "))
            },
        });
    }

    Ok(AgentInstallReport {
        action: "install".into(),
        portico_bin: portico_bin.to_string(),
        results,
    })
}

/// Cleanly removes only Portico's own skill folders (including legacy duplicates) and MCP entries.
pub fn uninstall_agents(home: &Path, targets: &[String]) -> CoreResult<AgentInstallReport> {
    let mut removed_skill_dirs: HashSet<PathBuf> = HashSet::new();
    let mut results = Vec::new();

    for spec in candidate_agents(home) {
        if !targets.is_empty() && !targets.iter().any(|t| t.eq_ignore_ascii_case(spec.id)) {
            continue;
        }
        let mut skill_removed = false;
        if let Some(skill_dir) = spec.skill_path.parent() {
            if removed_skill_dirs.insert(skill_dir.to_path_buf()) && skill_dir.exists() {
                std::fs::remove_dir_all(skill_dir)?;
                skill_removed = true;
            }
        }
        for legacy in &spec.legacy_skill_dirs {
            if removed_skill_dirs.insert(legacy.clone()) && legacy.exists() {
                std::fs::remove_dir_all(legacy)?;
                skill_removed = true;
            }
        }

        let mut mcp_removed = false;
        if let Some(ref cfg_path) = spec.mcp_config_path {
            if cfg_path.is_file() {
                mcp_removed = match spec.mcp_kind {
                    McpConfigKind::CodexToml => remove_codex_toml(cfg_path)?,
                    McpConfigKind::JsonMcpServers => remove_json_mcp(cfg_path)?,
                    McpConfigKind::None => false,
                };
            }
        }

        if skill_removed || mcp_removed {
            results.push(AgentInstallItem {
                agent_id: spec.id.to_string(),
                display_name: spec.display_name.to_string(),
                skill_updated: skill_removed,
                mcp_updated: mcp_removed,
                skill_path: Some(spec.skill_path.to_string_lossy().to_string()),
                mcp_config_path: spec
                    .mcp_config_path
                    .map(|p| p.to_string_lossy().to_string()),
                note: Some("removed".into()),
            });
        }
    }

    Ok(AgentInstallReport {
        action: "uninstall".into(),
        portico_bin: String::new(),
        results,
    })
}

fn has_codex_toml_entry(path: &Path) -> bool {
    std::fs::read_to_string(path)
        .map(|s| s.contains("[mcp_servers.portico]"))
        .unwrap_or(false)
}

/// Returns `Ok(true)` if the file was modified, `Ok(false)` if already up-to-date.
fn upsert_codex_toml(path: &Path, portico_bin: &str) -> CoreResult<bool> {
    let existing = if path.is_file() {
        std::fs::read_to_string(path)?
    } else {
        String::new()
    };

    let escaped_bin = portico_bin.replace('\\', "\\\\").replace('"', "\\\"");
    let managed_block = format!(
        "{TOML_BEGIN_MARKER}\n[mcp_servers.portico]\ncommand = \"{escaped_bin}\"\nargs = [\"mcp\"]\n{TOML_END_MARKER}"
    );

    let updated = if let (Some(start), Some(end)) =
        (existing.find(TOML_BEGIN_MARKER), existing.find(TOML_END_MARKER))
    {
        let after = end + TOML_END_MARKER.len();
        format!("{}{managed_block}{}", &existing[..start], &existing[after..])
    } else if existing.contains("[mcp_servers.portico]") {
        return Ok(false);
    } else if existing.trim().is_empty() {
        format!("{managed_block}\n")
    } else {
        format!("{}\n\n{managed_block}\n", existing.trim_end())
    };

    if updated == existing {
        return Ok(false);
    }
    atomic_write_file(path, updated.as_bytes(), false)?;
    Ok(true)
}

fn remove_codex_toml(path: &Path) -> CoreResult<bool> {
    let existing = std::fs::read_to_string(path)?;
    if let (Some(start), Some(end)) =
        (existing.find(TOML_BEGIN_MARKER), existing.find(TOML_END_MARKER))
    {
        let after = end + TOML_END_MARKER.len();
        let before = existing[..start].trim_end();
        let rest = existing[after..].trim_start_matches('\n');
        let cleaned = if before.is_empty() {
            rest.to_string()
        } else if rest.is_empty() {
            format!("{before}\n")
        } else {
            format!("{before}\n\n{rest}")
        };
        atomic_write_file(path, cleaned.as_bytes(), false)?;
        return Ok(true);
    }
    Ok(false)
}

fn has_json_mcp_entry(path: &Path) -> bool {
    let Ok(raw) = std::fs::read_to_string(path) else {
        return false;
    };
    let Ok(val) = serde_json::from_str::<Value>(&raw) else {
        return false;
    };
    val.get("mcpServers")
        .and_then(|m| m.get("portico"))
        .is_some()
}

/// Returns `Ok(true)` if the file was modified, `Ok(false)` if already up-to-date.
fn upsert_json_mcp(path: &Path, portico_bin: &str) -> CoreResult<bool> {
    let mut root = if path.is_file() {
        let raw = std::fs::read_to_string(path)?;
        if raw.trim().is_empty() {
            json!({})
        } else {
            serde_json::from_str::<Value>(&raw)?
        }
    } else {
        json!({})
    };

    let desired = json!({
        "command": portico_bin,
        "args": ["mcp"]
    });

    if root
        .get("mcpServers")
        .and_then(|m| m.get("portico"))
        == Some(&desired)
    {
        return Ok(false);
    }

    let obj = root
        .as_object_mut()
        .ok_or_else(|| CoreError::InvalidInput(format!("{} is not a JSON object", path.display())))?;
    let servers = obj
        .entry("mcpServers")
        .or_insert_with(|| json!({}))
        .as_object_mut()
        .ok_or_else(|| {
            CoreError::InvalidInput(format!("mcpServers in {} is not an object", path.display()))
        })?;

    servers.insert("portico".into(), desired);

    let bytes = serde_json::to_vec_pretty(&root)?;
    atomic_write_file(path, &bytes, false)?;
    Ok(true)
}

fn remove_json_mcp(path: &Path) -> CoreResult<bool> {
    let raw = std::fs::read_to_string(path)?;
    if raw.trim().is_empty() {
        return Ok(false);
    }
    let mut root: Value = serde_json::from_str(&raw)?;
    let removed = root
        .as_object_mut()
        .and_then(|o| o.get_mut("mcpServers"))
        .and_then(|m| m.as_object_mut())
        .and_then(|servers| servers.remove("portico"))
        .is_some();
    if removed {
        let bytes = serde_json::to_vec_pretty(&root)?;
        atomic_write_file(path, &bytes, false)?;
    }
    Ok(removed)
}

#[cfg(test)]
mod tests {
    use tempfile::tempdir;

    use super::*;

    #[test]
    fn incremental_install_deduplicates_legacy_skills_is_idempotent_and_uninstalls_cleanly() {
        let home = tempdir().unwrap();
        let agents_dir = home.path().join(".agents");
        let codex_dir = home.path().join(".codex");
        let claude_dir = home.path().join(".claude");
        std::fs::create_dir_all(&agents_dir).unwrap();
        std::fs::create_dir_all(codex_dir.join("skills").join("portico")).unwrap();
        std::fs::create_dir_all(&claude_dir).unwrap();

        // Simulate a stale duplicate legacy skill in ~/.codex/skills/portico
        std::fs::write(
            codex_dir.join("skills").join("portico").join("SKILL.md"),
            "old duplicate",
        )
        .unwrap();

        let codex_toml = codex_dir.join("config.toml");
        std::fs::write(
            &codex_toml,
            "model = \"gpt-5-codex\"\n\n[mcp_servers.other]\ncommand = \"other-mcp\"\n",
        )
        .unwrap();

        let claude_json = home.path().join(".claude.json");
        std::fs::write(
            &claude_json,
            r#"{"theme":"dark","mcpServers":{"existing":{"command":"foo"}}}"#,
        )
        .unwrap();

        // First install: writes shared skill once, prunes legacy ~/.codex/skills/portico, updates MCPs
        let report1 = install_agents(home.path(), "/usr/local/bin/portico", &[], true).unwrap();
        assert_eq!(report1.results.len(), 3);
        assert!(!codex_dir.join("skills").join("portico").exists());
        assert!(agents_dir.join("skills").join("portico").join("SKILL.md").is_file());

        // Second install: strictly idempotent — zero redundant writes!
        let report2 = install_agents(home.path(), "/usr/local/bin/portico", &[], true).unwrap();
        assert!(report2.results.iter().all(|r| !r.skill_updated && !r.mcp_updated));

        let toml_after = std::fs::read_to_string(&codex_toml).unwrap();
        assert!(toml_after.contains("model = \"gpt-5-codex\""));
        assert!(toml_after.contains("[mcp_servers.other]"));
        assert_eq!(toml_after.matches("[mcp_servers.portico]").count(), 1);

        let json_after: Value =
            serde_json::from_str(&std::fs::read_to_string(&claude_json).unwrap()).unwrap();
        assert_eq!(json_after["theme"], "dark");
        assert!(json_after["mcpServers"]["existing"].is_object());
        assert_eq!(json_after["mcpServers"]["portico"]["command"], "/usr/local/bin/portico");

        // Uninstall cleans only Portico entries while keeping existing configs intact
        let un = uninstall_agents(home.path(), &[]).unwrap();
        assert!(un.results.len() >= 2);
        let toml_final = std::fs::read_to_string(&codex_toml).unwrap();
        assert!(toml_final.contains("[mcp_servers.other]"));
        assert!(!toml_final.contains("[mcp_servers.portico]"));

        let json_final: Value =
            serde_json::from_str(&std::fs::read_to_string(&claude_json).unwrap()).unwrap();
        assert!(json_final["mcpServers"]["existing"].is_object());
        assert!(json_final["mcpServers"].get("portico").is_none());
    }

    #[test]
    fn antigravity_install_and_uninstall_manages_mcp_config_including_empty_file() {
        let home = tempdir().unwrap();
        let gemini_cfg_dir = home.path().join(".gemini").join("config");
        std::fs::create_dir_all(&gemini_cfg_dir).unwrap();
        let mcp_cfg = gemini_cfg_dir.join("mcp_config.json");
        // Reproduce a 0-byte empty mcp_config.json as present on real machines.
        std::fs::write(&mcp_cfg, "").unwrap();

        let detected = detect_agents(home.path());
        let agy = detected
            .iter()
            .find(|a| a.id == "antigravity")
            .expect("antigravity agent spec missing");
        assert!(agy.detected);
        assert_eq!(
            agy.mcp_config_path.as_deref(),
            Some(mcp_cfg.to_string_lossy().as_ref())
        );
        assert!(!agy.mcp_installed);

        // Uninstalling against an empty mcp_config.json must not fail.
        let pre_un = uninstall_agents(home.path(), &["antigravity".into()]).unwrap();
        assert!(pre_un.results.is_empty());

        // Install into Antigravity should write both SKILL.md and mcp_config.json.
        let report1 = install_agents(
            home.path(),
            "/usr/local/bin/portico",
            &["antigravity".into()],
            true,
        )
        .unwrap();
        assert_eq!(report1.results.len(), 1);
        assert!(report1.results[0].skill_updated);
        assert!(report1.results[0].mcp_updated);
        assert!(gemini_cfg_dir
            .join("skills")
            .join("portico")
            .join("SKILL.md")
            .is_file());

        let parsed: Value =
            serde_json::from_str(&std::fs::read_to_string(&mcp_cfg).unwrap()).unwrap();
        assert_eq!(
            parsed["mcpServers"]["portico"]["command"],
            "/usr/local/bin/portico"
        );
        assert_eq!(parsed["mcpServers"]["portico"]["args"], json!(["mcp"]));

        // Detect reports MCP installed and second install is strictly idempotent.
        let detected_after = detect_agents(home.path());
        let agy_after = detected_after
            .iter()
            .find(|a| a.id == "antigravity")
            .unwrap();
        assert!(agy_after.skill_installed);
        assert!(agy_after.mcp_installed);

        let report2 = install_agents(
            home.path(),
            "/usr/local/bin/portico",
            &["antigravity".into()],
            true,
        )
        .unwrap();
        assert!(!report2.results[0].skill_updated);
        assert!(!report2.results[0].mcp_updated);

        // Preserve unrelated user MCP servers on uninstall.
        let mut with_other = parsed;
        with_other["mcpServers"]["other"] = json!({"command": "other-mcp"});
        std::fs::write(&mcp_cfg, serde_json::to_vec_pretty(&with_other).unwrap()).unwrap();

        let un = uninstall_agents(home.path(), &["antigravity".into()]).unwrap();
        assert_eq!(un.results.len(), 1);
        assert!(un.results[0].mcp_updated);
        let final_json: Value =
            serde_json::from_str(&std::fs::read_to_string(&mcp_cfg).unwrap()).unwrap();
        assert!(final_json["mcpServers"].get("portico").is_none());
        assert!(final_json["mcpServers"]["other"].is_object());
    }

    #[test]
    fn rendered_skill_guides_sudo_handover_and_stays_compact() {
        let md = render_skill_markdown("/usr/local/bin/portico");
        assert!(md.contains("interactive-ssh"));
        assert!(md.contains("approval.handover"));
        assert!(md.contains("handed_over"));
        assert!(md.len() < 2800, "SKILL.md grew too large: {} bytes", md.len());
    }
}
