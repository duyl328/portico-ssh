use std::collections::BTreeMap;

use base64::Engine;
use base64::engine::general_purpose::STANDARD as B64;
use portico_protocol::{AiFsPatchEdit, AiFsSearchHit, Host, WorkspaceProfile};

use crate::ai::win_shell_compat::EncodedRemoteCommand;
use crate::ssh::terminal::shell_quote;
use crate::{CoreError, CoreResult};

pub const DEFAULT_TOOL_PATH: &str = "$PATH:/opt/homebrew/bin:/usr/local/bin:/usr/sbin:/sbin:$HOME/.cargo/bin:$HOME/.local/bin:$HOME/.volta/bin:$HOME/.bun/bin:$HOME/.npm-global/bin:$HOME/.local/share/pnpm:$HOME/Library/pnpm:$HOME/.fnm/aliases/default/bin:$HOME/.docker/bin:$HOME/.orbstack/bin:$HOME/.rd/bin:/Applications/Docker.app/Contents/Resources/bin";

/// Lightweight POSIX snippet that probes dynamic version-manager bin directories (nvm / fnm / mise / asdf)
/// when present so tools like `node`, `npm`, `pnpm`, `codex`, and `claude` work out of the box in
/// non-login SSH exec sessions. Uses zero unguarded shell globs so `zsh` (with default `NOMATCH`)
/// never aborts when `~/.nvm` or `~/.fnm` is absent or empty.
pub const DYNAMIC_NODE_PATH_SNIPPET: &str = "for __p in \"$HOME/.local/share/mise/shims\" \"$HOME/.asdf/shims\"; do [ -d \"$__p\" ] && PATH=\"$__p:$PATH\"; done; if [ -d \"$HOME/.nvm/versions/node\" ]; then for __v in $(ls -1 \"$HOME/.nvm/versions/node\" 2>/dev/null); do [ -d \"$HOME/.nvm/versions/node/$__v/bin\" ] && PATH=\"$HOME/.nvm/versions/node/$__v/bin:$PATH\"; done; fi; if [ -d \"$HOME/.fnm/node-versions\" ]; then for __v in $(ls -1 \"$HOME/.fnm/node-versions\" 2>/dev/null); do [ -d \"$HOME/.fnm/node-versions/$__v/installation/bin\" ] && PATH=\"$HOME/.fnm/node-versions/$__v/installation/bin:$PATH\"; done; fi";

const MAX_DIFF_PREVIEW_LINES: usize = 36;
const MAX_SEARCH_LINE_CHARS: usize = 160;

#[derive(Debug, Clone)]
pub struct ResolvedContext {
    pub cwd: Option<String>,
    pub env_bootstrap: Option<String>,
    pub target_path: String,
}

/// Resolves workspace/cwd and optional relative target path against a host's `WorkspaceProfile`
/// or default `work_dir`. Absolute `path` values are preserved verbatim.
pub fn resolve_workspace_and_path(
    host: &Host,
    workspace_name: Option<&str>,
    explicit_cwd: Option<&str>,
    path: Option<&str>,
) -> CoreResult<ResolvedContext> {
    let ws: Option<&WorkspaceProfile> = if let Some(name) = workspace_name.filter(|s| !s.trim().is_empty()) {
        let found = host
            .profile
            .workspaces
            .iter()
            .find(|w| w.name.eq_ignore_ascii_case(name.trim()))
            .ok_or_else(|| {
                CoreError::NotFound(format!(
                    "workspace '{}' not configured on host '{}'",
                    name.trim(),
                    host.name
                ))
            })?;
        Some(found)
    } else {
        None
    };

    let base_dir = explicit_cwd
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .or_else(|| ws.map(|w| w.root.clone()))
        .or_else(|| host.profile.work_dir.clone());

    let env_bootstrap = ws.and_then(|w| w.env_bootstrap.clone());

    let target_path = match path.map(str::trim).filter(|s| !s.is_empty()) {
        Some(p) if is_absolute_remote_path(p) => p.to_string(),
        Some(rel) => match &base_dir {
            Some(base) => format!("{}/{}", base.trim_end_matches(['/', '\\']), rel.trim_start_matches("./")),
            None => rel.to_string(),
        },
        None => base_dir.clone().unwrap_or_else(|| ".".to_string()),
    };

    Ok(ResolvedContext {
        cwd: base_dir,
        env_bootstrap,
        target_path,
    })
}

fn is_absolute_remote_path(p: &str) -> bool {
    if p.starts_with('/') || p.starts_with('~') {
        return true;
    }
    let bytes = p.as_bytes();
    bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':'
}

/// Safely quotes a POSIX path while expanding a leading `~` or `~/...` against `$HOME`.
pub fn shell_quote_path(path: &str) -> String {
    let trimmed = path.trim();
    if trimmed == "~" {
        "\"$HOME\"".to_string()
    } else if let Some(rest) = trimmed.strip_prefix("~/") {
        format!("\"$HOME\"/{}", shell_quote(rest))
    } else {
        shell_quote(trimmed)
    }
}

/// Validates an environment variable identifier (`[A-Za-z_][A-Za-z0-9_]*`) to block shell injection.
pub fn is_valid_env_key(key: &str) -> bool {
    let mut chars = key.chars();
    match chars.next() {
        Some(c) if c.is_ascii_alphabetic() || c == '_' => {}
        _ => return false,
    }
    chars.all(|c| c.is_ascii_alphanumeric() || c == '_')
}

/// Wraps a remote command with non-interactive PATH bootstrap, optional `cd <cwd>`, and
/// optional workspace `env_bootstrap` (e.g. ROS2 `setup.bash` or Python venv).
pub fn wrap_command_with_context(
    command: &str,
    cwd: Option<&str>,
    env_bootstrap: Option<&str>,
) -> String {
    wrap_command_with_env(command, cwd, env_bootstrap, &BTreeMap::new())
}

/// Same as [`wrap_command_with_context`], additionally exporting cross-platform `env` key/value pairs.
pub fn wrap_command_with_env(
    command: &str,
    cwd: Option<&str>,
    env_bootstrap: Option<&str>,
    env: &BTreeMap<String, String>,
) -> String {
    let mut prefix = format!("PATH=\"{DEFAULT_TOOL_PATH}\"; {DYNAMIC_NODE_PATH_SNIPPET}; export PATH");
    for (k, v) in env {
        if is_valid_env_key(k) {
            prefix.push_str(&format!("; export {k}={}", shell_quote(v)));
        }
    }
    if let Some(dir) = cwd.map(str::trim).filter(|s| !s.is_empty()) {
        prefix.push_str(&format!("; cd {} || exit 1", shell_quote_path(dir)));
    }
    if let Some(boot) = env_bootstrap.map(str::trim).filter(|s| !s.is_empty()) {
        prefix.push_str(&format!("; {boot}"));
    }
    format!("{prefix}; {command}")
}

/// Deterministic fast content hash (`fnv1a64-len`) used for local checks and fallback tests.
pub fn local_content_hash(bytes: &[u8]) -> String {
    let mut hash: u64 = 0xcbf29ce484222325;
    for &b in bytes {
        hash ^= u64::from(b);
        hash = hash.wrapping_mul(0x100000001b3);
    }
    format!("{hash:016x}-{}", bytes.len())
}

/// Builds a single-shot POSIX read-only command that emits `PORTICO_HASH=<hash>` followed by
/// the requested 1-based line slice `[start, end]`.
pub fn build_fs_read_with_hash_command(path: &str, start: usize, end: usize) -> String {
    let q = shell_quote_path(path);
    format!(
        "F={q}; [ -f \"$F\" ] || {{ echo \"file not found: $F\" >&2; exit 1; }}; \
         H=$(sha256sum \"$F\" 2>/dev/null || shasum -a 256 \"$F\" 2>/dev/null || cksum \"$F\"); \
         printf \"PORTICO_HASH=%s\\n\" \"${{H%% *}}\"; \
         sed -n '{start},{end}p' \"$F\""
    )
}

/// Extracts `PORTICO_HASH=...` prefix if present, returning `(optional_short_hash, remaining_body)`.
pub fn split_hash_prefix(stdout: &str) -> (Option<String>, String) {
    if let Some(rest) = stdout.strip_prefix("PORTICO_HASH=") {
        if let Some((h, body)) = rest.split_once('\n') {
            let trimmed = h.trim();
            let short = if trimmed.len() > 16 {
                trimmed[..16].to_string()
            } else {
                trimmed.to_string()
            };
            return (
                if short.is_empty() { None } else { Some(short) },
                body.to_string(),
            );
        }
    }
    (None, stdout.to_string())
}

/// Builds a single-shot POSIX command that fetches a file's hash and base64-encoded contents
/// cleanly without any shell/UTF-8 corruption (capped at 1 MiB for safety).
pub fn build_fs_fetch_b64_command(path: &str) -> String {
    let q = shell_quote_path(path);
    format!(
        "F={q}; [ -f \"$F\" ] || {{ echo \"file not found: $F\" >&2; exit 1; }}; \
         SZ=$(wc -c < \"$F\" | tr -d ' '); \
         if [ \"$SZ\" -gt 1048576 ]; then echo \"file exceeds 1MiB patch limit ($SZ bytes)\" >&2; exit 2; fi; \
         H=$(sha256sum \"$F\" 2>/dev/null || shasum -a 256 \"$F\" 2>/dev/null || cksum \"$F\"); \
         printf \"PORTICO_HASH=%s\\n\" \"${{H%% *}}\"; \
         base64 < \"$F\" | tr -d '\\r\\n'"
    )
}

pub fn decode_fetched_b64(stdout: &str) -> CoreResult<(Option<String>, String)> {
    let (hash, b64_body) = split_hash_prefix(stdout);
    let compact: String = b64_body.chars().filter(|c| !c.is_whitespace()).collect();
    let bytes = B64
        .decode(compact.as_bytes())
        .map_err(|e| CoreError::InvalidInput(format!("failed to decode remote file base64: {e}")))?;
    let text = String::from_utf8(bytes)
        .map_err(|_| CoreError::InvalidInput("target file is not valid UTF-8 text".into()))?;
    Ok((hash, text))
}

/// Builds a read-only code search command preferring `rg` and gracefully falling back to `grep`.
pub fn build_fs_search_command(
    root: &str,
    pattern: &str,
    glob: Option<&str>,
    max_results: usize,
) -> String {
    let q_root = shell_quote_path(root);
    let q_pat = shell_quote(pattern);
    let fetch_cap = max_results.saturating_add(1);
    let rg_glob = glob
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|g| format!("-g {} ", shell_quote(g)))
        .unwrap_or_default();
    let grep_glob = glob
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(|g| format!("--include={} ", shell_quote(g)))
        .unwrap_or_default();

    format!(
        "PATH=\"{DEFAULT_TOOL_PATH}\"; export PATH; \
         if command -v rg >/dev/null 2>&1; then \
           printf \"PORTICO_TOOL=rg\\n\"; \
           rg -n --no-heading --color never --fixed-strings --max-columns 200 {rg_glob}-- {q_pat} {q_root} 2>/dev/null | head -n {fetch_cap}; \
         elif grep --help 2>&1 | grep -q 'exclude-dir'; then \
           printf \"PORTICO_TOOL=grep\\n\"; \
           grep -rnIF --exclude-dir=.git --exclude-dir=node_modules --exclude-dir=target --exclude-dir=build --exclude-dir=__pycache__ {grep_glob}-- {q_pat} {q_root} 2>/dev/null | head -n {fetch_cap}; \
         else \
           printf \"PORTICO_TOOL=busybox-grep\\n\"; \
           grep -rnF -- {q_pat} {q_root} 2>/dev/null | grep -v '/\\.git/' | head -n {fetch_cap}; \
         fi"
    )
}

pub fn parse_fs_search_output(
    stdout: &str,
    max_results: usize,
) -> (String, Vec<AiFsSearchHit>, bool) {
    let mut tool = "grep".to_string();
    let mut hits = Vec::new();
    let mut truncated = false;

    for line in stdout.lines() {
        if let Some(t) = line.strip_prefix("PORTICO_TOOL=") {
            tool = t.trim().to_string();
            continue;
        }
        if line.trim().is_empty() {
            continue;
        }
        // Standard `path:line:snippet` format from `rg -n`, `grep -rn`, and Windows `Select-String`.
        // Skip Windows drive letter colon (e.g. `C:\Users\dev\app.rs:12:text`).
        let search_offset = {
            let b = line.as_bytes();
            if b.len() >= 2 && b[0].is_ascii_alphabetic() && b[1] == b':' {
                2
            } else {
                0
            }
        };
        let Some(rel_colon1) = line[search_offset..].find(':') else {
            continue;
        };
        let colon1 = search_offset + rel_colon1;
        let path = &line[..colon1];
        let after_path = &line[colon1 + 1..];
        let Some((line_str, text)) = after_path.split_once(':') else {
            continue;
        };
        let Ok(line_no) = line_str.trim().parse::<usize>() else {
            continue;
        };
        if hits.len() >= max_results {
            truncated = true;
            break;
        }
        let clipped = if text.chars().count() > MAX_SEARCH_LINE_CHARS {
            let mut s: String = text.chars().take(MAX_SEARCH_LINE_CHARS - 1).collect();
            s.push('…');
            s
        } else {
            text.to_string()
        };
        hits.push(AiFsSearchHit {
            path: path.to_string(),
            line: line_no,
            text: clipped,
        });
    }

    (tool, hits, truncated)
}

/// Applies one or more exact search-and-replace edits atomically in order (all-or-nothing)
/// and generates a single compact Unified Diff preview across the whole file.
pub fn apply_text_edits(
    original: &str,
    edits: &[AiFsPatchEdit],
) -> CoreResult<(String, usize, Vec<String>)> {
    if edits.is_empty() {
        return Err(CoreError::InvalidInput(
            "no edits supplied; provide old_text/new_text or a non-empty edits array".into(),
        ));
    }
    let mut current = original.to_string();
    let mut total_applied = 0usize;
    for (idx, edit) in edits.iter().enumerate() {
        let label = if edits.len() > 1 {
            format!("edit #{} ", idx + 1)
        } else {
            String::new()
        };
        if edit.old_text.is_empty() {
            return Err(CoreError::InvalidInput(format!(
                "{label}old_text cannot be empty"
            )));
        }
        if edit.old_text == edit.new_text {
            return Err(CoreError::InvalidInput(format!(
                "{label}new_text is identical to old_text; nothing to patch"
            )));
        }
        let count = current.matches(&edit.old_text).count();
        if count == 0 {
            return Err(CoreError::InvalidInput(format!(
                "{label}old_text not found in remote file; re-read the file to verify exact lines"
            )));
        }
        if count > 1 && !edit.replace_all {
            return Err(CoreError::InvalidInput(format!(
                "{label}old_text matched {count} places; include more surrounding context or set replace_all=true"
            )));
        }
        current = if edit.replace_all {
            current.replace(&edit.old_text, &edit.new_text)
        } else {
            current.replacen(&edit.old_text, &edit.new_text, 1)
        };
        total_applied += if edit.replace_all { count } else { 1 };
    }
    let diff_preview = build_compact_diff(original, &current);
    Ok((current, total_applied, diff_preview))
}

/// Applies an exact search-and-replace patch locally with strict ambiguity checks and generates
/// a compact Unified Diff preview for human approval or audit.
pub fn apply_text_patch(
    original: &str,
    old_text: &str,
    new_text: &str,
    replace_all: bool,
) -> CoreResult<(String, usize, Vec<String>)> {
    apply_text_edits(
        original,
        &[AiFsPatchEdit {
            old_text: old_text.to_string(),
            new_text: new_text.to_string(),
            replace_all,
        }],
    )
}

fn build_compact_diff(before: &str, after: &str) -> Vec<String> {
    let old_lines: Vec<&str> = before.lines().collect();
    let new_lines: Vec<&str> = after.lines().collect();

    let mut prefix = 0usize;
    while prefix < old_lines.len()
        && prefix < new_lines.len()
        && old_lines[prefix] == new_lines[prefix]
    {
        prefix += 1;
    }

    let mut suffix = 0usize;
    while suffix + prefix < old_lines.len()
        && suffix + prefix < new_lines.len()
        && old_lines[old_lines.len() - 1 - suffix] == new_lines[new_lines.len() - 1 - suffix]
    {
        suffix += 1;
    }

    let old_end = old_lines.len().saturating_sub(suffix);
    let new_end = new_lines.len().saturating_sub(suffix);
    let ctx_start = prefix.saturating_sub(2);
    let ctx_end_old = (old_end + 2).min(old_lines.len());

    let mut out = vec![format!(
        "@@ -{},{} +{},{} @@",
        ctx_start + 1,
        ctx_end_old.saturating_sub(ctx_start),
        ctx_start + 1,
        (new_end + (ctx_end_old - old_end)).saturating_sub(ctx_start)
    )];

    for line in &old_lines[ctx_start..prefix] {
        out.push(format!(" {line}"));
    }
    for line in &old_lines[prefix..old_end] {
        out.push(format!("-{line}"));
    }
    for line in &new_lines[prefix..new_end] {
        out.push(format!("+{line}"));
    }
    for line in &old_lines[old_end..ctx_end_old] {
        out.push(format!(" {line}"));
    }

    if out.len() > MAX_DIFF_PREVIEW_LINES {
        let extra = out.len() - (MAX_DIFF_PREVIEW_LINES - 1);
        out.truncate(MAX_DIFF_PREVIEW_LINES - 1);
        out.push(format!("... ({extra} more diff lines omitted)"));
    }
    out
}

/// Computes a clean out-of-tree backup path under `$HOME/.portico/backups/` so `fs_patch`
/// never pollutes the user's Git working tree with sibling `.portico.bak` files.
pub fn default_backup_path(target_path: &str) -> String {
    let hash = local_content_hash(target_path.as_bytes());
    let short = &hash[..16.min(hash.len())];
    format!("~/.portico/backups/{short}.portico.bak")
}

fn shell_quote_expanding_tilde(path: &str) -> String {
    if let Some(rest) = path.strip_prefix("~/") {
        format!("\"$HOME\"/{}", shell_quote(rest))
    } else {
        shell_quote(path)
    }
}

/// Builds an atomic POSIX write command supporting both new file creation and guarded overwrites
/// with `.portico.bak` backup. Small files (<= 8 KiB) inline base64 for BastionShell compatibility;
/// larger files stream pure-ASCII base64 over SSH stdin to avoid `ARG_MAX`.
pub fn build_atomic_write_stdin_command(
    path: &str,
    new_content: &[u8],
    backup_path: &str,
    overwrite: bool,
    create_parents: bool,
    expected_hash: Option<&str>,
) -> EncodedRemoteCommand {
    let q_path = shell_quote_expanding_tilde(path);
    let q_bak = shell_quote_expanding_tilde(backup_path);
    let q_exp = shell_quote(expected_hash.unwrap_or("").trim());
    let ow_flag = if overwrite { "1" } else { "0" };
    let mkp_flag = if create_parents { "1" } else { "0" };
    let encoded = B64.encode(new_content);
    let use_inline = new_content.len() <= 8192;
    let decode_step = if use_inline {
        format!("printf '%s' '{encoded}' | (base64 -d 2>/dev/null || base64 -D) > \"$TMP\"")
    } else {
        "(base64 -d 2>/dev/null || base64 -D) > \"$TMP\"".to_string()
    };
    let cmd = format!(
        "F={q_path}; BAK={q_bak}; EXP={q_exp}; OW={ow_flag}; MKP={mkp_flag}; TMP=\"$F.portico.tmp.$$\"; \
         if [ -f \"$F\" ]; then \
           if [ \"$OW\" != \"1\" ]; then echo \"file already exists: $F\" >&2; exit 3; fi; \
           OH=$(sha256sum \"$F\" 2>/dev/null || shasum -a 256 \"$F\" 2>/dev/null || cksum \"$F\"); \
           OH=\"${{OH%% *}}\"; printf \"PORTICO_OLD_HASH=%s\\n\" \"$OH\"; \
           if [ -n \"$EXP\" ]; then \
             case \"$OH\" in \"$EXP\"*) ;; *) case \"$EXP\" in \"$OH\"*) ;; *) echo \"optimistic lock conflict: expected $EXP got $OH\" >&2; exit 4 ;; esac ;; esac; \
           fi; \
           mkdir -p \"$(dirname \"$BAK\")\" 2>/dev/null || true; \
           cp -p \"$F\" \"$BAK\" 2>/dev/null || cp \"$F\" \"$BAK\" || exit 1; \
         else \
           if [ -n \"$EXP\" ]; then echo \"optimistic lock conflict: file does not exist\" >&2; exit 4; fi; \
           PDIR=$(dirname \"$F\"); \
           if [ ! -d \"$PDIR\" ]; then \
             if [ \"$MKP\" = \"1\" ]; then mkdir -p \"$PDIR\" || exit 5; else echo \"parent directory not found: $PDIR\" >&2; exit 5; fi; \
           fi; \
         fi; \
         {decode_step} || {{ rm -f \"$TMP\"; exit 1; }}; \
         if [ -f \"$F\" ]; then chmod --reference=\"$F\" \"$TMP\" 2>/dev/null || true; fi; \
         mv -f \"$TMP\" \"$F\" || {{ rm -f \"$TMP\"; exit 1; }}; \
         H=$(sha256sum \"$F\" 2>/dev/null || shasum -a 256 \"$F\" 2>/dev/null || cksum \"$F\"); \
         printf \"PORTICO_HASH=%s\\n\" \"${{H%% *}}\""
    );
    if use_inline {
        EncodedRemoteCommand::inline(cmd)
    } else {
        let mut stdin = encoded.into_bytes();
        stdin.push(b'\n');
        EncodedRemoteCommand {
            command: cmd,
            stdin: Some(stdin),
        }
    }
}

/// Extracts `PORTICO_OLD_HASH=` and `PORTICO_HASH=` markers from atomic write output.
pub fn parse_write_hashes(stdout: &str) -> (Option<String>, Option<String>) {
    let mut old_hash = None;
    let mut new_hash = None;
    for line in stdout.lines() {
        if let Some(v) = line.strip_prefix("PORTICO_OLD_HASH=") {
            let s = v.trim();
            if !s.is_empty() {
                old_hash = Some(s[..s.len().min(16)].to_string());
            }
        } else if let Some(v) = line.strip_prefix("PORTICO_HASH=") {
            let s = v.trim();
            if !s.is_empty() {
                new_hash = Some(s[..s.len().min(16)].to_string());
            }
        }
    }
    (old_hash, new_hash)
}

/// Builds an atomic base64 write command that saves a backup first (creating parent backup dir
/// automatically), writes to a sibling temp file, preserves file mode when possible, and
/// atomically `mv`s into place.
pub fn build_atomic_write_b64_command(path: &str, new_content: &[u8], backup_path: &str) -> String {
    let encoded = B64.encode(new_content);
    let q_path = shell_quote_expanding_tilde(path);
    let q_bak = shell_quote_expanding_tilde(backup_path);
    format!(
        "F={q_path}; BAK={q_bak}; TMP=\"$F.portico.tmp.$$\"; \
         mkdir -p \"$(dirname \"$BAK\")\" 2>/dev/null || true; \
         cp -p \"$F\" \"$BAK\" 2>/dev/null || cp \"$F\" \"$BAK\" || exit 1; \
         printf '%s' '{encoded}' | (base64 -d 2>/dev/null || base64 -D) > \"$TMP\" || {{ rm -f \"$TMP\"; exit 1; }}; \
         chmod --reference=\"$F\" \"$TMP\" 2>/dev/null || true; \
         mv -f \"$TMP\" \"$F\" || {{ rm -f \"$TMP\"; exit 1; }}; \
         H=$(sha256sum \"$F\" 2>/dev/null || shasum -a 256 \"$F\" 2>/dev/null || cksum \"$F\"); \
         printf \"PORTICO_HASH=%s\\n\" \"${{H%% *}}\""
    )
}

pub fn build_fs_undo_command(path: &str, backup_path: &str) -> String {
    let q_path = shell_quote_expanding_tilde(path);
    let q_bak = shell_quote_expanding_tilde(backup_path);
    format!(
        "F={q_path}; BAK={q_bak}; \
         if [ ! -f \"$BAK\" ] && [ -f \"$F.portico.bak\" ]; then BAK=\"$F.portico.bak\"; fi; \
         [ -f \"$BAK\" ] || {{ echo \"backup not found: $BAK\" >&2; exit 1; }}; \
         mv -f \"$BAK\" \"$F\" || exit 1; \
         H=$(sha256sum \"$F\" 2>/dev/null || shasum -a 256 \"$F\" 2>/dev/null || cksum \"$F\"); \
         printf \"PORTICO_HASH=%s\\n\" \"${{H%% *}}\""
    )
}

/// Builds a strictly read-only multi-OS POSIX service probe (Docker -> systemd -> brew/launchctl -> process).
pub fn build_service_probe_command(service: &str) -> String {
    let q_svc = shell_quote(service);
    format!(
        "sh -c 'PATH=\"$PATH:/opt/homebrew/bin:/usr/local/bin:/usr/sbin:/sbin:$HOME/.docker/bin:$HOME/.orbstack/bin:$HOME/.rd/bin:/Applications/Docker.app/Contents/Resources/bin\"; export PATH; \
         SVC={q_svc}; \
         if command -v docker >/dev/null 2>&1; then \
           LINE=$(docker ps -a --format \"{{{{.Names}}}}\\t{{{{.State}}}}\\t{{{{.Status}}}}\" 2>/dev/null | grep -iF \"$SVC\" | head -n 1); \
         else \
           LINE=\"\"; \
         fi; \
         if [ -n \"$LINE\" ]; then \
           NAME=$(printf \"%s\" \"$LINE\" | cut -f1); STATE=$(printf \"%s\" \"$LINE\" | cut -f2); DETAIL=$(printf \"%s\" \"$LINE\" | cut -f3); \
           printf \"KIND=docker\\nSTATE=%s\\nDETAIL=%s\\n---LOGS---\\n\" \"$STATE\" \"$DETAIL\"; \
           docker logs --tail 60 \"$NAME\" 2>&1; \
         elif command -v systemctl >/dev/null 2>&1 && systemctl status \"$SVC\" --no-pager 2>&1 | head -n 12 | grep -q \"Loaded:\"; then \
           STATE=$(systemctl is-active \"$SVC\" 2>/dev/null || echo unknown); \
           printf \"KIND=systemd\\nSTATE=%s\\nDETAIL=systemd unit\\n---LOGS---\\n\" \"$STATE\"; \
           journalctl -u \"$SVC\" -n 60 --no-pager 2>&1 || systemctl status \"$SVC\" --no-pager 2>&1; \
         elif command -v brew >/dev/null 2>&1 && brew services list 2>/dev/null | grep -iF \"$SVC\" >/dev/null 2>&1; then \
           LINE=$(brew services list 2>/dev/null | grep -iF \"$SVC\" | head -n 1); \
           STATE=$(printf \"%s\" \"$LINE\" | awk \"{{print \\$2}}\"); \
           printf \"KIND=brew_service\\nSTATE=%s\\nDETAIL=%s\\n---LOGS---\\n\" \"$STATE\" \"$LINE\"; \
         elif command -v launchctl >/dev/null 2>&1 && launchctl list 2>/dev/null | grep -iF \"$SVC\" >/dev/null 2>&1; then \
           LINE=$(launchctl list 2>/dev/null | grep -iF \"$SVC\" | head -n 1); \
           printf \"KIND=launchd\\nSTATE=loaded\\nDETAIL=%s\\n---LOGS---\\n\" \"$LINE\"; \
         elif pgrep -af \"$SVC\" 2>/dev/null | grep -v \"sh -c\" >/dev/null 2>&1; then \
           PROCS=$(pgrep -af \"$SVC\" 2>/dev/null | grep -v \"sh -c\" | head -n 10); \
           printf \"KIND=process\\nSTATE=running\\nDETAIL=matched process\\n---LOGS---\\n%s\\n\" \"$PROCS\"; \
         else \
           printf \"KIND=unknown\\nSTATE=not_found\\nDETAIL=no matching docker/systemd/brew/launchd/process found\\n---LOGS---\\n\"; \
         fi'"
    )
}

/// Builds a single-shot read-only project map command: git branch + short status + diff stat +
/// compact 2-level directory tree excluding build/VCS noise.
pub fn build_repo_status_command(root: &str) -> String {
    let q_root = shell_quote(root);
    format!(
        "PATH=\"{DEFAULT_TOOL_PATH}\"; export PATH; \
         cd {q_root} || exit 1; \
         printf '%s\\n' '---BRANCH---'; \
         git rev-parse --abbrev-ref HEAD 2>/dev/null || true; \
         printf '%s\\n' '---STATUS---'; \
         git status --short 2>/dev/null | head -n 40 || true; \
         printf '%s\\n' '---DIFF---'; \
         git diff --stat 2>/dev/null | head -n 25 || true; \
         printf '%s\\n' '---TREE---'; \
         find . -maxdepth 2 \\( -name .git -o -name node_modules -o -name target -o -name build -o -name __pycache__ -o -name .venv \\) -prune -o -print 2>/dev/null | sed 's|^\\./||' | grep -v '^\\.$' | sort | head -n 60"
    )
}

pub fn parse_repo_status_output(raw: &str) -> (Option<String>, Vec<String>, Vec<String>, Vec<String>) {
    let mut section = "";
    let mut branch = None;
    let mut dirty = Vec::new();
    let mut diff_stat = Vec::new();
    let mut tree = Vec::new();

    for line in raw.lines() {
        let trimmed = line.trim();
        match trimmed {
            "---BRANCH---" => {
                section = "BRANCH";
                continue;
            }
            "---STATUS---" => {
                section = "STATUS";
                continue;
            }
            "---DIFF---" => {
                section = "DIFF";
                continue;
            }
            "---TREE---" => {
                section = "TREE";
                continue;
            }
            _ => {}
        }
        if trimmed.is_empty() {
            continue;
        }
        match section {
            "BRANCH" if branch.is_none() => branch = Some(trimmed.to_string()),
            "STATUS" => dirty.push(line.trim_end().to_string()),
            "DIFF" => diff_stat.push(line.trim_end().to_string()),
            "TREE" => tree.push(trimmed.to_string()),
            _ => {}
        }
    }

    (branch, dirty, diff_stat, tree)
}

#[cfg(test)]
mod tests {
    use chrono::Utc;
    use portico_protocol::{Endpoint, HostProfile};
    use uuid::Uuid;

    use super::*;

    fn sample_host() -> Host {
        Host {
            id: Uuid::new_v4(),
            name: "jetson-1".into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: HostProfile {
                work_dir: Some("/home/dev".into()),
                workspaces: vec![WorkspaceProfile {
                    name: "nav2".into(),
                    root: "/home/dev/ros2_ws".into(),
                    env_bootstrap: Some("source /opt/ros/humble/setup.bash".into()),
                    build_cmd: Some("colcon build".into()),
                    test_cmd: Some("colcon test".into()),
                }],
                ..Default::default()
            },
            endpoints: vec![Endpoint::new("LAN", "10.0.0.5", 22, 0)],
            username: "dev".into(),
            auth: Default::default(),
            proxy_jump: None,
            fingerprint: None,
            probe_policy: Default::default(),
            tier: Default::default(),
            transport_mode: Default::default(),
            security_policy: Default::default(),
            created_at: Utc::now(),
            updated_at: Utc::now(),
        }
    }

    #[test]
    fn resolves_workspace_relative_and_absolute_paths() {
        let host = sample_host();
        let ctx = resolve_workspace_and_path(&host, Some("nav2"), None, Some("src/main.cpp")).unwrap();
        assert_eq!(ctx.cwd.as_deref(), Some("/home/dev/ros2_ws"));
        assert_eq!(ctx.target_path, "/home/dev/ros2_ws/src/main.cpp");
        assert_eq!(
            ctx.env_bootstrap.as_deref(),
            Some("source /opt/ros/humble/setup.bash")
        );

        let abs = resolve_workspace_and_path(&host, Some("nav2"), None, Some("/etc/hosts")).unwrap();
        assert_eq!(abs.target_path, "/etc/hosts");

        let win_abs = resolve_workspace_and_path(&host, Some("nav2"), None, Some(r"C:\Users\alice\app.rs")).unwrap();
        assert_eq!(win_abs.target_path, r"C:\Users\alice\app.rs");
    }

    #[test]
    fn applies_exact_patch_rejects_ambiguous_and_builds_diff() {
        let orig = "fn main() {\n    let port = 8080;\n    println!(\"{port}\");\n}\n";
        let (updated, count, diff) =
            apply_text_patch(orig, "let port = 8080;", "let port = 9090;", false).unwrap();
        assert_eq!(count, 1);
        assert!(updated.contains("let port = 9090;"));
        assert!(diff.iter().any(|l| l == "-    let port = 8080;"));
        assert!(diff.iter().any(|l| l == "+    let port = 9090;"));

        let dup = "a=1\na=1\n";
        assert!(apply_text_patch(dup, "a=1", "a=2", false).is_err());
        let (all_fixed, c2, _) = apply_text_patch(dup, "a=1", "a=2", true).unwrap();
        assert_eq!(c2, 2);
        assert_eq!(all_fixed, "a=2\na=2\n");

        // Multi-edit batch applies atomically and rejects on any missing edit
        let batch_ok = apply_text_edits(
            orig,
            &[
                AiFsPatchEdit {
                    old_text: "let port = 8080;".into(),
                    new_text: "let port = 9090;".into(),
                    replace_all: false,
                },
                AiFsPatchEdit {
                    old_text: "println!(\"{port}\");".into(),
                    new_text: "println!(\"listening:{port}\");".into(),
                    replace_all: false,
                },
            ],
        )
        .unwrap();
        assert_eq!(batch_ok.1, 2);
        assert!(batch_ok.0.contains("let port = 9090;"));
        assert!(batch_ok.0.contains("listening:{port}"));

        let batch_err = apply_text_edits(
            orig,
            &[
                AiFsPatchEdit {
                    old_text: "let port = 8080;".into(),
                    new_text: "let port = 9090;".into(),
                    replace_all: false,
                },
                AiFsPatchEdit {
                    old_text: "nonexistent".into(),
                    new_text: "x".into(),
                    replace_all: false,
                },
            ],
        );
        assert!(batch_err.unwrap_err().to_string().contains("edit #2"));
    }

    #[test]
    fn parses_fs_search_and_repo_status_cleanly() {
        let search_raw = "PORTICO_TOOL=rg\nsrc/app.rs:12:let x = 42;\nsrc/lib.rs:5:pub fn run() {}\n";
        let (tool, hits, trunc) = parse_fs_search_output(search_raw, 1);
        assert_eq!(tool, "rg");
        assert_eq!(hits.len(), 1);
        assert!(trunc);
        assert_eq!(hits[0].path, "src/app.rs");
        assert_eq!(hits[0].line, 12);

        let win_search_raw = "PORTICO_TOOL=select-string\nC:\\Users\\alice\\app.rs:42:let url = \"http://127.0.0.1:3000\";\n";
        let (wtool, whits, wtrunc) = parse_fs_search_output(win_search_raw, 10);
        assert_eq!(wtool, "select-string");
        assert!(!wtrunc);
        assert_eq!(whits.len(), 1);
        assert_eq!(whits[0].path, r"C:\Users\alice\app.rs");
        assert_eq!(whits[0].line, 42);
        assert_eq!(whits[0].text, "let url = \"http://127.0.0.1:3000\";");

        let repo_raw = "---BRANCH---\nmain\n---STATUS---\n M src/app.rs\n---DIFF---\n src/app.rs | 2 +-\n---TREE---\nCargo.toml\nsrc\nsrc/app.rs\n";
        let (br, dirty, diff, tree) = parse_repo_status_output(repo_raw);
        assert_eq!(br.as_deref(), Some("main"));
        assert_eq!(dirty, vec![" M src/app.rs"]);
        assert_eq!(diff, vec![" src/app.rs | 2 +-"]);
        assert_eq!(tree.len(), 3);
    }

    #[test]
    fn wrap_command_with_env_quotes_values_and_rejects_injection_keys() {
        let mut env = BTreeMap::new();
        env.insert("RUST_LOG".into(), "debug,portico=trace".into());
        env.insert("APP_NOTE".into(), "hello world".into());
        env.insert("BAD;rm -rf /".into(), "evil".into());
        env.insert("1INVALID".into(), "nope".into());

        let wrapped = wrap_command_with_env("cargo test", Some("/srv/app"), None, &env);
        assert!(wrapped.contains("export RUST_LOG="), "missing RUST_LOG export in {wrapped}");
        assert!(wrapped.contains("export APP_NOTE='hello world'"), "missing quoted APP_NOTE in {wrapped}");
        assert!(!wrapped.contains("rm -rf"));
        assert!(!wrapped.contains("1INVALID"));
    }

    #[test]
    fn shell_quote_path_expands_tilde_safely_without_injection() {
        assert_eq!(shell_quote_path("~"), "\"$HOME\"");
        assert_eq!(shell_quote_path("~/docker/navidrome"), "\"$HOME\"/docker/navidrome");
        assert_eq!(shell_quote_path("~/my dir/$(id)"), "\"$HOME\"/'my dir/$(id)'");
        assert_eq!(shell_quote_path("/srv/app"), "/srv/app");
    }

    #[cfg(unix)]
    #[test]
    fn dynamic_node_path_snippet_succeeds_in_zsh_bash_and_sh_without_nvm() {
        let dir = tempfile::tempdir().unwrap();
        let fake_home = dir.path();

        // 1. Empty HOME (no ~/.nvm, no ~/.fnm): must exit 0 in zsh (with default NOMATCH), bash, and sh!
        let cmd = wrap_command_with_context("echo portico_ok", None, None);
        for shell in ["/bin/zsh", "/bin/bash", "/bin/sh"] {
            if !std::path::Path::new(shell).exists() {
                continue;
            }
            let out = std::process::Command::new(shell)
                .args(["-c", &cmd])
                .env("HOME", fake_home)
                .output()
                .expect("spawn shell");
            assert!(
                out.status.success(),
                "{shell} failed when ~/.nvm is missing: stderr={}",
                String::from_utf8_lossy(&out.stderr)
            );
            assert_eq!(String::from_utf8_lossy(&out.stdout).trim(), "portico_ok");
        }

        // 2. Populated ~/.nvm/versions/node/v22.1.0/bin: must prepend it to PATH in zsh & sh!
        let nvm_bin = fake_home.join(".nvm/versions/node/v22.1.0/bin");
        std::fs::create_dir_all(&nvm_bin).unwrap();
        let cmd_path = wrap_command_with_context("printf '%s' \"$PATH\"", None, None);
        for shell in ["/bin/zsh", "/bin/sh"] {
            if !std::path::Path::new(shell).exists() {
                continue;
            }
            let out = std::process::Command::new(shell)
                .args(["-c", &cmd_path])
                .env("HOME", fake_home)
                .output()
                .expect("spawn shell");
            assert!(out.status.success());
            assert!(
                String::from_utf8_lossy(&out.stdout).contains("v22.1.0/bin"),
                "{shell} did not add nvm bin to PATH: {}",
                String::from_utf8_lossy(&out.stdout)
            );
        }
    }
}
