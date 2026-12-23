use std::collections::HashMap;
use std::path::Path;

/// Resolved caller attribution detected from explicit CLI/MCP args or runtime environment.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CallerAttribution {
    pub source: String,
    pub agent_kind: String,
    pub session_id: Option<String>,
    pub session_label: Option<String>,
    pub cwd: Option<String>,
}

/// Normalizes raw client names or source strings into canonical agent kind identifiers.
pub fn normalize_agent_kind(raw: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return "mcp".into();
    }
    let lower = trimmed.to_ascii_lowercase();
    if lower.contains("antigravity") || lower == "agy" || lower.starts_with("agy-") {
        return "antigravity".into();
    }
    if lower.contains("codex") {
        return "codex".into();
    }
    if lower.contains("claude") {
        return "claude-code".into();
    }
    if lower.contains("cursor") {
        return "cursor".into();
    }
    if lower.contains("gemini") {
        return "gemini-cli".into();
    }
    if lower.contains("windsurf") || lower.contains("codeium") {
        return "windsurf".into();
    }
    if lower.contains("opencode") {
        return "opencode".into();
    }
    if lower.contains("cline") || lower.contains("roo") {
        return "cline".into();
    }
    if lower == "zed" || lower.starts_with("zed-") || lower.contains("zed-editor") {
        return "zed".into();
    }
    if lower == "mcp" || lower == "mcp-client" || lower == "ai client" {
        return "mcp".into();
    }
    if lower == "cli" || lower == "cli-ai" || lower == "pssh" || lower == "portico" {
        return "cli".into();
    }
    if lower.contains("macos") || lower.contains("windows") || lower.contains("linux-gtk") {
        return "portico-app".into();
    }

    let slug: String = lower
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || c == '-' || c == '_' {
                c
            } else {
                '-'
            }
        })
        .collect();
    let compact = slug.trim_matches('-').to_string();
    if compact.is_empty() {
        "mcp".into()
    } else {
        compact
    }
}

/// Returns a clean user-facing display name for a canonical agent kind.
pub fn agent_display_name(agent_kind: &str, fallback: &str) -> String {
    match agent_kind {
        "antigravity" => "Antigravity".into(),
        "codex" => "Codex".into(),
        "claude-code" => "Claude Code".into(),
        "cursor" => "Cursor".into(),
        "gemini-cli" => "Gemini CLI".into(),
        "windsurf" => "Windsurf".into(),
        "opencode" => "OpenCode".into(),
        "cline" => "Cline".into(),
        "zed" => "Zed".into(),
        "portico-app" => "Portico App".into(),
        "cli" => "CLI".into(),
        "mcp" => {
            let trimmed = fallback.trim();
            if trimmed.is_empty() || trimmed.eq_ignore_ascii_case("mcp") {
                "MCP Client".into()
            } else {
                trimmed.to_string()
            }
        }
        _ => {
            let trimmed = fallback.trim();
            if trimmed.is_empty() {
                agent_kind.to_string()
            } else {
                trimmed.to_string()
            }
        }
    }
}

/// Derives a concise session context label (explicit label > workspace basename > short session id).
pub fn derive_session_label(
    explicit_label: Option<&str>,
    cwd: Option<&str>,
    session_id: Option<&str>,
) -> Option<String> {
    if let Some(label) = explicit_label.map(str::trim).filter(|s| !s.is_empty()) {
        return Some(clip_label(label));
    }
    if let Some(dir) = cwd.map(str::trim).filter(|s| !s.is_empty()) {
        if let Some(name) = basename_for_label(dir) {
            return Some(clip_label(&name));
        }
    }
    if let Some(sid) = session_id.map(str::trim).filter(|s| !s.is_empty()) {
        let core = sid.strip_prefix("ai_").unwrap_or(sid);
        let short: String = core.chars().take(6).collect();
        if !short.is_empty() {
            return Some(format!("#{short}"));
        }
    }
    None
}

fn basename_for_label(raw_path: &str) -> Option<String> {
    let cleaned = raw_path
        .strip_prefix("file://")
        .unwrap_or(raw_path)
        .trim_end_matches(['/', '\\']);
    if cleaned.is_empty() {
        return None;
    }
    let name = Path::new(cleaned)
        .file_name()
        .and_then(|s| s.to_str())
        .map(str::trim)
        .filter(|s| !s.is_empty())?;
    // Ignore unhelpful root/home-parent names.
    if matches!(
        name.to_ascii_lowercase().as_str(),
        "/" | "users" | "home" | "root" | "tmp" | "var"
    ) {
        return None;
    }
    Some(name.to_string())
}

fn clip_label(label: &str) -> String {
    let mut chars = label.chars();
    let clipped: String = chars.by_ref().take(32).collect();
    if chars.next().is_some() {
        format!("{clipped}…")
    } else {
        clipped
    }
}

/// Detects the calling agent & session context from the current process environment and working dir.
pub fn detect_caller_attribution_from_env() -> CallerAttribution {
    let env_map: HashMap<String, String> = std::env::vars().collect();
    let cwd = std::env::current_dir()
        .ok()
        .map(|p| p.to_string_lossy().to_string());
    detect_caller_attribution(&env_map, cwd.as_deref())
}

/// Pure, testable attribution detector operating on an explicit env map and optional cwd.
pub fn detect_caller_attribution(
    env: &HashMap<String, String>,
    cwd: Option<&str>,
) -> CallerAttribution {
    let get = |k: &str| {
        env.get(k)
            .map(|v| v.trim())
            .filter(|v| !v.is_empty())
            .map(str::to_string)
    };
    let has = |k: &str| get(k).is_some();

    let explicit_source = get("PORTICO_AGENT").or_else(|| get("PORTICO_SOURCE"));
    let explicit_session_id = get("PORTICO_SESSION_ID");
    let explicit_label = get("PORTICO_SESSION_LABEL");

    let (detected_source, detected_session_id) = if let Some(src) = explicit_source {
        (src, explicit_session_id)
    } else if has("ANTIGRAVITY_AGENT")
        || has("ANTIGRAVITY_CONVERSATION_ID")
        || has("AGY_SESSION_ID")
        || has("AGY_CONVERSATION_ID")
        || get("TERM_PROGRAM")
            .map(|t| t.to_ascii_lowercase().contains("antigravity"))
            .unwrap_or(false)
    {
        let sid = explicit_session_id
            .or_else(|| get("ANTIGRAVITY_CONVERSATION_ID"))
            .or_else(|| get("AGY_CONVERSATION_ID"))
            .or_else(|| get("AGY_SESSION_ID"));
        ("antigravity".into(), sid)
    } else if has("CODEX_THREAD_ID")
        || has("CODEX_SANDBOX")
        || has("CODEX_CI")
        || has("CODEX_MANAGED_BY_NPM")
        || has("OPENAI_CODEX")
    {
        let sid = explicit_session_id.or_else(|| get("CODEX_THREAD_ID"));
        ("codex".into(), sid)
    } else if has("CLAUDECODE")
        || has("CLAUDE_CODE")
        || has("CLAUDE_CODE_ENTRYPOINT")
        || has("CLAUDE_SESSION_ID")
    {
        let sid = explicit_session_id.or_else(|| get("CLAUDE_SESSION_ID"));
        ("claude-code".into(), sid)
    } else if has("CURSOR_AGENT")
        || has("CURSOR_TRACE_ID")
        || has("CURSOR_SESSION_ID")
        || get("TERM_PROGRAM")
            .map(|t| t.to_ascii_lowercase().contains("cursor"))
            .unwrap_or(false)
    {
        let sid = explicit_session_id
            .or_else(|| get("CURSOR_SESSION_ID"))
            .or_else(|| get("CURSOR_TRACE_ID"));
        ("cursor".into(), sid)
    } else if has("GEMINI_CLI") || has("GEMINI_SESSION_ID") {
        let sid = explicit_session_id.or_else(|| get("GEMINI_SESSION_ID"));
        ("gemini-cli".into(), sid)
    } else if has("WINDSURF_SESSION_ID")
        || get("TERM_PROGRAM")
            .map(|t| t.to_ascii_lowercase().contains("windsurf"))
            .unwrap_or(false)
    {
        let sid = explicit_session_id.or_else(|| get("WINDSURF_SESSION_ID"));
        ("windsurf".into(), sid)
    } else if has("OPENCODE") || has("OPENCODE_SESSION_ID") {
        let sid = explicit_session_id.or_else(|| get("OPENCODE_SESSION_ID"));
        ("opencode".into(), sid)
    } else if has("ZED_TERM")
        || get("TERM_PROGRAM")
            .map(|t| t.to_ascii_lowercase().contains("zed"))
            .unwrap_or(false)
    {
        ("zed".into(), explicit_session_id)
    } else {
        ("cli".into(), explicit_session_id)
    };

    let agent_kind = normalize_agent_kind(&detected_source);
    let session_id = detected_session_id.map(|s| normalize_session_id(&agent_kind, &s));
    let session_label = derive_session_label(
        explicit_label.as_deref(),
        cwd,
        session_id.as_deref(),
    );

    CallerAttribution {
        source: detected_source,
        agent_kind,
        session_id,
        session_label,
        cwd: cwd.map(str::to_string),
    }
}

fn normalize_session_id(agent_kind: &str, raw: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.starts_with("ai_") || trimmed.len() <= 24 {
        trimmed.to_string()
    } else {
        let short: String = trimmed
            .chars()
            .filter(|c| c.is_ascii_alphanumeric())
            .take(10)
            .collect();
        format!("{agent_kind}_{short}")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalizes_known_agent_names_and_aliases() {
        assert_eq!(normalize_agent_kind("codex-cli"), "codex");
        assert_eq!(normalize_agent_kind("Codex Desktop"), "codex");
        assert_eq!(normalize_agent_kind("claude-code"), "claude-code");
        assert_eq!(normalize_agent_kind("Claude Desktop"), "claude-code");
        assert_eq!(normalize_agent_kind("cursor-vscode"), "cursor");
        assert_eq!(normalize_agent_kind("Antigravity IDE"), "antigravity");
        assert_eq!(normalize_agent_kind("gemini-code-assist"), "gemini-cli");
        assert_eq!(normalize_agent_kind("cli-ai"), "cli");
        assert_eq!(normalize_agent_kind("mcp"), "mcp");
    }

    #[test]
    fn detects_agent_and_session_context_from_env() {
        let mut env = HashMap::new();
        env.insert("CODEX_THREAD_ID".into(), "thread-9a8b7c6d5e4f".into());
        let attr = detect_caller_attribution(&env, Some("/Users/dev/code/portico-ssh"));
        assert_eq!(attr.agent_kind, "codex");
        assert_eq!(attr.source, "codex");
        assert_eq!(attr.session_id.as_deref(), Some("thread-9a8b7c6d5e4f"));
        assert_eq!(attr.session_label.as_deref(), Some("portico-ssh"));

        let mut agy = HashMap::new();
        agy.insert(
            "ANTIGRAVITY_CONVERSATION_ID".into(),
            "1317282a-e420-48af-a0d4-743cf2787a02".into(),
        );
        let attr2 = detect_caller_attribution(&agy, Some("/tmp/my-app"));
        assert_eq!(attr2.agent_kind, "antigravity");
        assert_eq!(attr2.session_id.as_deref(), Some("antigravity_1317282ae4"));
        assert_eq!(attr2.session_label.as_deref(), Some("my-app"));
    }

    #[test]
    fn explicit_portico_agent_override_wins() {
        let mut env = HashMap::new();
        env.insert("CLAUDECODE".into(), "1".into());
        env.insert("PORTICO_AGENT".into(), "cursor".into());
        env.insert("PORTICO_SESSION_LABEL".into(), "prod-hotfix".into());
        let attr = detect_caller_attribution(&env, Some("/Users/dev/code/repo"));
        assert_eq!(attr.agent_kind, "cursor");
        assert_eq!(attr.session_label.as_deref(), Some("prod-hotfix"));
    }
}
