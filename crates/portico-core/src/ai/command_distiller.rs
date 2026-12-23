use std::collections::HashMap;

use portico_protocol::{InferredParamSpec, RiskLevel};
use uuid::Uuid;

use crate::ai::classify_command;
use crate::ai::sudo_exec::command_requires_sudo;
use crate::telemetry::sanitize_detail;

pub use super::command_intent::{
    describe_skeleton_deterministically, resolve_command_description, sanitize_task_intent,
};
pub use super::friction_radar::{
    FRICTION_WINDOW_SECS, FrictionBucketKey, FrictionMatch, FrictionRadar, score_shell_friction,
};

const MIN_COMMAND_LEN: usize = 8;
const MAX_COMMAND_LEN: usize = 320;

/// Bucket key scoping skeleton deduplication by host / OS family / workspace.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CommandBucket {
    pub host_id: Option<Uuid>,
    pub host_name: Option<String>,
    pub os_family: String,
    pub workspace: Option<String>,
}

impl CommandBucket {
    pub fn bucket_key(&self) -> String {
        let host_part = self
            .host_id
            .map(|id| id.to_string())
            .or_else(|| self.host_name.as_deref().map(|h| h.trim().to_ascii_lowercase()))
            .unwrap_or_else(|| "global".into());
        let os_part = normalize_os_family(&self.os_family);
        let ws_part = self
            .workspace
            .as_deref()
            .map(|w| w.trim().to_ascii_lowercase())
            .filter(|w| !w.is_empty())
            .unwrap_or_else(|| "-".into());
        format!("{host_part}|{os_part}|{ws_part}")
    }
}

/// Dual-track safety routing for distilled commands.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CommandTrack {
    /// Track A: Strictly read-only diagnostic commands eligible for silent auto-promotion.
    ReadOnlyAutoPromote,
    /// Track B: Controlled/mutating/build/deploy/sudo commands — MUST NEVER auto-promote silently.
    ControlledSuggestion(RiskLevel),
}

/// Deterministic, zero-LLM output of distilling a single concrete command invocation.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DistilledCommand {
    pub skeleton_hash: String,
    pub skeleton_template: String,
    pub suggested_name: String,
    pub description: String,
    pub description_from_task: bool,
    pub inferred_params: Vec<InferredParamSpec>,
    pub sanitized_sample: String,
    pub track: CommandTrack,
    pub os_family: String,
}

pub fn normalize_os_family(raw: &str) -> String {
    let lower = raw.trim().to_ascii_lowercase();
    if lower.contains("win") {
        "windows".into()
    } else if lower.contains("mac") || lower.contains("darwin") || lower.contains("osx") {
        "macos".into()
    } else if ["linux", "ubuntu", "debian", "centos", "alpine", "arch", "fedora", "rhel"].iter().any(|k| lower.contains(k)) {
        "linux".into()
    } else {
        "posix".into()
    }
}

/// Distills a concrete command with an optional caller-supplied `task` intent.
pub fn distill_command(raw_cmd: &str, bucket: &CommandBucket) -> Option<DistilledCommand> {
    distill_command_with_task(raw_cmd, bucket, None)
}

pub fn distill_command_with_task(
    raw_cmd: &str,
    bucket: &CommandBucket,
    task: Option<&str>,
) -> Option<DistilledCommand> {
    if raw_cmd.contains('\n') || raw_cmd.contains('\r') {
        return None;
    }
    let normalized = normalize_whitespace(raw_cmd);
    if normalized.len() < MIN_COMMAND_LEN || normalized.len() > MAX_COMMAND_LEN
        || contains_sensitive_or_ephemeral(&normalized) || is_trivial_noise(&normalized)
    {
        return None;
    }
    let sanitized = sanitize_detail(&normalized);
    if sanitized != normalized || sanitized.contains("[REDACTED]") || sanitized.contains("redacted") {
        return None;
    }
    let tokens = tokenize_shell(&normalized);
    if tokens.is_empty() {
        return None;
    }
    let (skeleton_template, inferred_params) = parameterize_tokens(&tokens);
    if contains_sensitive_or_ephemeral(&skeleton_template)
        || inferred_params.iter().any(|p| {
            p.default_value
                .as_deref()
                .is_some_and(|v| contains_sensitive_or_ephemeral(v) || sanitize_detail(v) != v)
        })
    {
        return None;
    }
    let os_family = normalize_os_family(&bucket.os_family);
    let track = classify_distill_track(&normalized);
    let skeleton_hash = format!("{:016x}", fnv1a_64(format!("{}\n{}", bucket.bucket_key(), skeleton_template).as_bytes()));
    let suggested_name = build_suggested_name(&skeleton_template, track);
    let (description, description_from_task) =
        resolve_command_description(task, &skeleton_template, bucket.workspace.as_deref());
    Some(DistilledCommand {
        skeleton_hash,
        skeleton_template,
        suggested_name,
        description,
        description_from_task,
        inferred_params,
        sanitized_sample: normalized,
        track,
        os_family,
    })
}

pub fn classify_distill_track(cmd: &str) -> CommandTrack {
    let eval = classify_command(cmd, &[]);
    let lower = cmd.to_ascii_lowercase();
    if eval.risk == RiskLevel::HighRisk || command_requires_sudo(cmd)
        || ["rm -rf", "mkfs", "dd if=", "reboot", "shutdown", "poweroff", "git reset --hard", "git push --force", "git push -f"]
            .iter()
            .any(|p| lower.contains(p))
    {
        return CommandTrack::ControlledSuggestion(RiskLevel::HighRisk);
    }
    if eval.risk == RiskLevel::Controlled || is_mutating_or_build_command(&lower) {
        return CommandTrack::ControlledSuggestion(RiskLevel::Controlled);
    }
    CommandTrack::ReadOnlyAutoPromote
}

pub fn contains_sensitive_or_ephemeral(cmd: &str) -> bool {
    let lower = cmd.to_ascii_lowercase();
    const BLOCKED: &[&str] = &[
        "password", "passwd", "passphrase", "secret", "token=", "token:", "api_key", "apikey",
        "authorization:", "bearer ", "basic ", "-----begin", "private key", "aws_secret",
        "aws_access_key", "ghp_", "gho_", "ghu_", "sk-", "xoxb-", "xoxp-", "ssh-rsa ",
        "ssh-ed25519 ", "/tmp/", "/var/tmp/", "/private/tmp/", "/dev/shm/", "\\temp\\", "%temp%",
        "$env:temp",
    ];
    BLOCKED.iter().any(|b| lower.contains(b))
}

fn is_mutating_or_build_command(lower: &str) -> bool {
    const MUTATING: &[&str] = &[
        "sudo ", "su ", "doas ", "pkexec ", "rm ", "mv ", "cp ", "chmod ", "chown ", "dd ",
        "mkfs", "reboot", "shutdown", "kill ", "pkill ", "killall ", "tee ", " >", ">>",
        "git push", "git pull", "git reset", "git checkout", "git switch", "git commit",
        "git merge", "git rebase", "git clean", "git apply", "docker rm", "docker stop",
        "docker start", "docker kill", "docker restart", "docker build", "docker run",
        "docker exec", "docker compose up", "docker compose down", "docker compose restart",
        "docker-compose up", "docker-compose down", "systemctl restart", "systemctl stop",
        "systemctl start", "systemctl reload", "systemctl enable", "systemctl disable",
        "apt install", "apt remove", "apt upgrade", "yum install", "dnf install", "brew install",
        "pip install", "npm install", "npm run build", "yarn build", "pnpm build", "cargo build",
        "cargo install", "cargo publish", "cargo test", "dotnet build", "dotnet publish",
        "dotnet test", "dotnet clean", "swift build", "swift test", "cmake --build", "msbuild",
        "make ", "restart-service", "stop-service", "start-service", "remove-item", "new-item",
        "set-content", "copy-item", "move-item",
    ];
    MUTATING.iter().any(|p| lower.contains(p))
}

fn is_trivial_noise(cmd: &str) -> bool {
    let lower = cmd.to_ascii_lowercase();
    let first = lower.split_whitespace().next().unwrap_or("");
    matches!(
        first,
        "ls" | "ll" | "pwd" | "whoami" | "id" | "uname" | "date" | "echo" | "printf" | "cd"
            | "cat" | "head" | "tail" | "true" | "false" | "sleep" | "which" | "type"
            | "hostname" | "clear" | "exit" | "dir" | "cls"
    )
}

#[derive(Default)]
struct SlotTracker {
    counts: HashMap<&'static str, usize>,
    params: Vec<InferredParamSpec>,
}

impl SlotTracker {
    fn register(&mut self, kind: &'static str, description: &str, sample: &str) -> String {
        let entry = self.counts.entry(kind).or_insert(0);
        *entry += 1;
        let name = if *entry == 1 {
            kind.to_string()
        } else {
            format!("{kind}_{}", *entry)
        };
        let cleaned = strip_outer_quotes(sample).to_string();
        self.params.push(InferredParamSpec {
            name: name.clone(),
            description: description.to_string(),
            required: true,
            default_value: Some(cleaned.clone()),
            sample_values: vec![cleaned],
        });
        format!("{{{{{name}}}}}")
    }
}

fn parameterize_tokens(tokens: &[String]) -> (String, Vec<InferredParamSpec>) {
    let mut tracker = SlotTracker::default();
    let mut out = Vec::with_capacity(tokens.len());
    let (mut tool, mut subcmd, mut subcmd2, mut prev_flag) =
        (String::new(), String::new(), String::new(), String::new());
    let mut skip_flag_value = false;

    for tok in tokens {
        if matches!(tok.as_str(), "&&" | "||" | "|" | ";") {
            out.push(tok.clone());
            tool.clear();
            subcmd.clear();
            subcmd2.clear();
            prev_flag.clear();
            skip_flag_value = false;
            continue;
        }
        let unquoted = strip_outer_quotes(tok);
        let lower = unquoted.to_ascii_lowercase();

        if tool.is_empty() {
            if matches!(lower.as_str(), "sudo" | "env" | "command" | "nohup")
                || is_env_assignment(unquoted)
            {
                out.push(tok.clone());
                continue;
            }
            tool = base_tool_name(&lower);
            out.push(tok.clone());
            continue;
        }
        if unquoted.contains("{{") && unquoted.contains("}}") {
            out.push(tok.clone());
            prev_flag.clear();
            skip_flag_value = false;
            continue;
        }
        if tok.starts_with('-') {
            if let Some(replaced) = parameterize_inline_flag(tok, &mut tracker) {
                out.push(replaced);
                prev_flag.clear();
                continue;
            }
            prev_flag = lower.clone();
            skip_flag_value = flag_takes_non_slot_value(&tool, &lower);
            out.push(tok.clone());
            continue;
        }
        if let Some(slot) = parameterize_flag_value(&tool, &prev_flag, tok, unquoted, &mut tracker)
        {
            out.push(slot);
            prev_flag.clear();
            continue;
        }
        if skip_flag_value {
            skip_flag_value = false;
            prev_flag.clear();
            out.push(if is_likely_path(unquoted) {
                tracker.register("path", "文件或目录路径", tok)
            } else {
                tok.clone()
            });
            continue;
        }
        prev_flag.clear();

        if subcmd.is_empty() && tool_uses_subcommand(&tool) && is_subcommand_word(&lower) {
            subcmd = lower;
            out.push(tok.clone());
            continue;
        }
        if subcmd == "compose" && subcmd2.is_empty() && is_subcommand_word(&lower) {
            subcmd2 = lower;
            out.push(tok.clone());
            continue;
        }
        if is_service_argument(&tool, &subcmd, &subcmd2) && !is_likely_path(unquoted) {
            out.push(tracker.register("service", "服务或容器名称", tok));
            continue;
        }
        if is_git_ref_argument(&tool, &subcmd, unquoted) || is_short_commit_hash(unquoted) {
            out.push(tracker.register("ref", "Git 分支/Tag 或 Commit Hash", tok));
            continue;
        }
        if matches!(tool.as_str(), "dotnet" | "msbuild" | "cmake" | "xcodebuild")
            && matches!(unquoted, "Debug" | "Release" | "RelWithDebInfo" | "MinSizeRel")
        {
            out.push(tracker.register("config", "构建配置", tok));
            continue;
        }
        if let Some(replaced) = replace_inline_port(tok, &mut tracker) {
            out.push(replaced);
            continue;
        }
        if is_likely_path(unquoted) {
            out.push(tracker.register("path", "文件或目录路径", tok));
            continue;
        }
        out.push(tok.clone());
    }
    (out.join(" "), tracker.params)
}

fn parameterize_inline_flag(tok: &str, tracker: &mut SlotTracker) -> Option<String> {
    let (flag, val) = tok.split_once('=')?;
    let fl = flag.to_ascii_lowercase();
    if matches!(fl.as_str(), "--unit" | "--service" | "--name") && !val.is_empty() {
        return Some(format!("{flag}={}", tracker.register("service", "服务或容器名称", val)));
    }
    if matches!(fl.as_str(), "--configuration" | "--config" | "--profile") && !val.is_empty() {
        return Some(format!("{flag}={}", tracker.register("config", "构建配置/Profile", val)));
    }
    if matches!(fl.as_str(), "--port" | "-p") && is_port_number(val) {
        return Some(format!("{flag}={}", tracker.register("port", "端口号", val)));
    }
    if is_likely_path(val) {
        return Some(format!("{flag}={}", tracker.register("path", "文件或目录路径", val)));
    }
    None
}

fn parameterize_flag_value(
    tool: &str,
    prev_flag: &str,
    tok: &str,
    unquoted: &str,
    tracker: &mut SlotTracker,
) -> Option<String> {
    if matches!(prev_flag, "-c" | "--configuration" | "--config" | "--profile")
        && matches!(tool, "dotnet" | "msbuild" | "cmake" | "cargo" | "xcodebuild" | "swift")
    {
        return Some(tracker.register("config", "构建配置/Profile", tok));
    }
    if matches!(prev_flag, "-u" | "--unit") && tool == "journalctl" {
        return Some(tracker.register("service", "systemd 服务名", tok));
    }
    if prev_flag == "-name"
        && matches!(tool, "get-service" | "restart-service" | "start-service" | "stop-service")
    {
        return Some(tracker.register("service", "Windows 服务名", tok));
    }
    if matches!(prev_flag, "-p" | "--port" | "-port" | "--listen") && is_port_number(unquoted) {
        return Some(tracker.register("port", "端口号", tok));
    }
    None
}

fn tool_uses_subcommand(tool: &str) -> bool {
    matches!(
        tool,
        "systemctl" | "docker" | "docker-compose" | "git" | "dotnet" | "cargo" | "swift" | "brew"
            | "supervisorctl" | "kubectl" | "npm" | "pnpm" | "yarn"
    )
}

fn is_subcommand_word(word: &str) -> bool {
    !word.is_empty()
        && word.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
}

fn flag_takes_non_slot_value(tool: &str, flag: &str) -> bool {
    match tool {
        "docker" | "docker-compose" => matches!(
            flag,
            "--tail" | "-n" | "--since" | "--until" | "--format" | "-f" | "--file" | "-e"
                | "--env" | "-w" | "--workdir" | "--project-name"
        ),
        "journalctl" => matches!(flag, "-n" | "--lines" | "--since" | "--until" | "-o" | "--output"),
        "git" => matches!(flag, "-m" | "-n" | "--format" | "--pretty" | "-c"),
        "dotnet" | "cargo" => matches!(
            flag,
            "--filter" | "--framework" | "-f" | "--runtime" | "-r" | "--verbosity" | "-v"
                | "--package" | "-p"
        ),
        _ => false,
    }
}

fn is_service_argument(tool: &str, subcmd: &str, subcmd2: &str) -> bool {
    match tool {
        "systemctl" => matches!(
            subcmd,
            "status" | "restart" | "start" | "stop" | "reload" | "enable" | "disable"
                | "is-active" | "cat"
        ),
        "service" | "get-service" | "restart-service" | "start-service" | "stop-service" => true,
        "docker" if subcmd == "compose" => {
            matches!(subcmd2, "restart" | "logs" | "up" | "down" | "stop" | "start")
        }
        "docker" => matches!(
            subcmd,
            "logs" | "restart" | "start" | "stop" | "kill" | "rm" | "inspect" | "stats" | "top"
                | "port"
        ),
        "docker-compose" => matches!(subcmd, "restart" | "logs" | "up" | "down" | "stop" | "start"),
        "supervisorctl" => matches!(subcmd, "status" | "restart" | "start" | "stop"),
        "brew" => subcmd == "services" && matches!(subcmd2, "restart" | "start" | "stop" | "info"),
        _ => false,
    }
}

fn is_git_ref_argument(tool: &str, subcmd: &str, unquoted: &str) -> bool {
    tool == "git"
        && !unquoted.is_empty()
        && !unquoted.starts_with('-')
        && !matches!(unquoted, "origin" | "upstream" | "HEAD" | "." | "--")
        && matches!(
            subcmd,
            "checkout" | "switch" | "merge" | "rebase" | "reset" | "cherry-pick" | "show"
                | "rev-parse" | "push" | "pull"
        )
        && !is_likely_path(unquoted)
}

fn is_short_commit_hash(s: &str) -> bool {
    (7..=40).contains(&s.len())
        && s.bytes().all(|b| b.is_ascii_hexdigit())
        && s.bytes().any(|b| b.is_ascii_digit())
        && s.bytes().any(|b| matches!(b, b'a'..=b'f' | b'A'..=b'F'))
}

fn is_port_number(s: &str) -> bool {
    s.parse::<u16>().map(|p| p >= 1).unwrap_or(false)
}

fn replace_inline_port(tok: &str, tracker: &mut SlotTracker) -> Option<String> {
    let unquoted = strip_outer_quotes(tok);
    if unquoted.starts_with("http://") || unquoted.starts_with("https://") {
        let scheme_end = unquoted.find("://")? + 3;
        let rest = &unquoted[scheme_end..];
        let host_port_end = rest.find('/').unwrap_or(rest.len());
        let (host, port_str) = rest[..host_port_end].rsplit_once(':')?;
        if is_port_number(port_str) && !host.is_empty() {
            let ph = tracker.register("port", "服务端口号", port_str);
            return Some(format!("{}{host}:{ph}{}", &unquoted[..scheme_end], &rest[host_port_end..]));
        }
        return None;
    }
    let (host, port_str) = unquoted.rsplit_once(':')?;
    if is_port_number(port_str)
        && matches!(host, "127.0.0.1" | "localhost" | "0.0.0.0" | "")
    {
        return Some(format!("{host}:{}", tracker.register("port", "监听端口号", port_str)));
    }
    None
}

fn is_likely_path(s: &str) -> bool {
    if s.is_empty()
        || matches!(s, "/" | "." | ".." | "/dev/null" | "/dev/stdout" | "/dev/stderr")
        || s.starts_with("http://") || s.starts_with("https://") || s.starts_with("ssh://")
        || s.contains("{{")
    {
        return false;
    }
    let bytes = s.as_bytes();
    if s.starts_with('/') || s.starts_with("./") || s.starts_with("../") || s.starts_with("~/")
        || s.starts_with(".\\") || s.starts_with("..\\") || s.contains('\\')
        || (bytes.len() >= 3 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' && matches!(bytes[2], b'\\' | b'/'))
    {
        return true;
    }
    if s.contains('/') && !s.contains('=') && !s.contains(':') {
        let segs: Vec<&str> = s.split('/').filter(|p| !p.is_empty()).collect();
        return segs.len() >= 2 && (segs.last().is_some_and(|l| l.contains('.')) || segs.len() >= 3);
    }
    false
}

pub(super) fn is_env_assignment(s: &str) -> bool {
    s.split_once('=').is_some_and(|(k, _)| {
        !k.is_empty()
            && k.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_')
            && !k.bytes().next().unwrap_or(b'0').is_ascii_digit()
    })
}

pub(super) fn base_tool_name(lower: &str) -> String {
    let trimmed = lower.rsplit(['/', '\\']).next().unwrap_or(lower);
    trimmed.strip_suffix(".exe").unwrap_or(trimmed).to_string()
}

pub(super) fn strip_outer_quotes(s: &str) -> &str {
    if s.len() >= 2
        && ((s.starts_with('\'') && s.ends_with('\'')) || (s.starts_with('"') && s.ends_with('"')))
    {
        &s[1..s.len() - 1]
    } else {
        s
    }
}

pub(super) fn normalize_whitespace(raw: &str) -> String {
    raw.split_whitespace().collect::<Vec<_>>().join(" ")
}

pub(super) fn tokenize_shell(cmd: &str) -> Vec<String> {
    let mut tokens = Vec::new();
    let mut cur = String::new();
    let mut quote: Option<char> = None;
    let mut chars = cmd.chars().peekable();
    let flush = |cur: &mut String, tokens: &mut Vec<String>| {
        if !cur.is_empty() {
            tokens.push(std::mem::take(cur));
        }
    };
    while let Some(ch) = chars.next() {
        if let Some(q) = quote {
            cur.push(ch);
            if ch == q {
                quote = None;
            }
            continue;
        }
        match ch {
            '\'' | '"' => {
                quote = Some(ch);
                cur.push(ch);
            }
            c if c.is_whitespace() => flush(&mut cur, &mut tokens),
            '&' if chars.peek() == Some(&'&') => {
                flush(&mut cur, &mut tokens);
                chars.next();
                tokens.push("&&".into());
            }
            '|' if chars.peek() == Some(&'|') => {
                flush(&mut cur, &mut tokens);
                chars.next();
                tokens.push("||".into());
            }
            '|' | ';' => {
                flush(&mut cur, &mut tokens);
                tokens.push(ch.to_string());
            }
            _ => cur.push(ch),
        }
    }
    flush(&mut cur, &mut tokens);
    tokens
}

fn build_suggested_name(skeleton: &str, track: CommandTrack) -> String {
    let prefix = match track {
        CommandTrack::ReadOnlyAutoPromote => "auto",
        CommandTrack::ControlledSuggestion(_) => "cmd",
    };
    let parts: Vec<String> = skeleton
        .split_whitespace()
        .filter(|tok| !tok.starts_with("{{") && !tok.starts_with('-') && *tok != "sudo")
        .map(|tok| tok.chars().filter(char::is_ascii_alphanumeric).collect::<String>().to_ascii_lowercase())
        .filter(|t| t.len() >= 2 && !t.chars().all(|c| c.is_ascii_digit()))
        .take(3)
        .collect();
    if parts.is_empty() {
        format!("{prefix}-op-{:04x}", fnv1a_64(skeleton.as_bytes()) & 0xffff)
    } else {
        format!("{prefix}-{}", parts.join("-").chars().take(28).collect::<String>())
    }
}

fn fnv1a_64(bytes: &[u8]) -> u64 {
    const FNV_OFFSET: u64 = 0xcbf2_9ce4_8422_2325;
    const FNV_PRIME: u64 = 0x0000_0100_0000_01b3;
    let mut h = FNV_OFFSET;
    for &b in bytes {
        h ^= u64::from(b);
        h = h.wrapping_mul(FNV_PRIME);
    }
    h
}

#[cfg(test)]
#[path = "command_distiller_tests.rs"]
mod tests;
