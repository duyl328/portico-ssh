use super::PolicyActionKind;

/// Maximum recursive depth when unwrapping nested shell invocations (`sh -c ...`).
const MAX_SHELL_UNWRAP_DEPTH: usize = 4;

/// Extracts probable write-destination paths from a shell command (redirections, mutating file ops,
/// wrapper-prefixed invocations such as `sudo -u root tee ...`, and inline `sh -c` scripts).
pub fn extract_write_paths_from_command(command: &str) -> Vec<String> {
    let mut paths = Vec::new();
    extract_write_paths_inner(command, 0, &mut paths);
    paths
}

fn extract_write_paths_inner(command: &str, depth: usize, paths: &mut Vec<String>) {
    if depth > MAX_SHELL_UNWRAP_DEPTH {
        return;
    }

    // 1. Scan shell redirections (`>`, `>>`, `>|`, `&>`, `&>>`) outside quotes.
    extract_redirection_targets(command, paths);

    // 2. Scan mutating file commands per segment, properly unwrapping sudo/doas/env/nohup/sh -c.
    for seg in split_command_segments_simple(command) {
        let tokens = tokenize_command_simple(&seg);
        let Some((cmd, args)) = unwrap_command_wrappers(&tokens) else {
            continue;
        };

        // Recursively inspect `sh -c <script>` / `bash -lc <script>` payloads.
        if matches!(cmd, "sh" | "bash" | "zsh" | "dash" | "ksh") {
            if let Some(script) = extract_shell_c_script(args) {
                extract_write_paths_inner(script, depth + 1, paths);
            }
            continue;
        }

        match cmd {
            "tee" | "rm" | "rmdir" | "unlink" | "shred" | "touch" | "mkdir" | "truncate" => {
                let value_flags: &[&str] = match cmd {
                    "mkdir" => &["-m", "--mode"],
                    "truncate" => &["-s", "--size", "-r", "--reference"],
                    "shred" => &["-n", "--iterations", "-s", "--size", "--random-source"],
                    "touch" => &["-d", "--date", "-r", "--reference", "-t"],
                    _ => &[],
                };
                for arg in collect_positional_args(args, value_flags) {
                    if !arg.is_empty() {
                        paths.push(arg.to_string());
                    }
                }
            }
            "cp" | "mv" | "ln" | "install" => {
                if let Some(target_dir) = extract_flag_value(args, &["-t", "--target-directory"]) {
                    if !target_dir.is_empty() {
                        paths.push(target_dir.to_string());
                    }
                } else {
                    let value_flags: &[&str] = match cmd {
                        "install" => {
                            &["-m", "--mode", "-o", "--owner", "-g", "--group", "-S", "--suffix"]
                        }
                        _ => &["-S", "--suffix"],
                    };
                    let positional = collect_positional_args(args, value_flags);
                    if let Some(dest) = positional.last() {
                        if !dest.is_empty() {
                            paths.push((*dest).to_string());
                        }
                    }
                }
            }
            "rsync" => {
                let positional =
                    collect_positional_args(args, &["-e", "--rsh", "--exclude", "--include"]);
                if positional.len() >= 2 {
                    if let Some(dest) = positional.last() {
                        if !dest.is_empty() {
                            paths.push((*dest).to_string());
                        }
                    }
                }
            }
            "chmod" | "chown" | "chgrp" => {
                let positional = collect_positional_args(args, &["--reference"]);
                if positional.len() >= 2 {
                    for p in &positional[1..] {
                        if !p.is_empty() {
                            paths.push((*p).to_string());
                        }
                    }
                }
            }
            "sed" if has_sed_in_place_flag(args) => {
                extract_sed_in_place_targets(args, paths);
            }
            "dd" => {
                for arg in args {
                    if let Some(of) = arg.strip_prefix("of=") {
                        if !of.is_empty() && of != "/dev/null" {
                            paths.push(of.to_string());
                        }
                    }
                }
            }
            "curl" => {
                if let Some(out) = extract_flag_value(args, &["-o", "--output"]) {
                    if !out.is_empty() && out != "-" && out != "/dev/null" {
                        paths.push(out.to_string());
                    }
                }
            }
            "wget" => {
                if let Some(out) = extract_flag_value(args, &["-O", "--output-document"]) {
                    if !out.is_empty() && out != "-" && out != "/dev/null" {
                        paths.push(out.to_string());
                    }
                }
            }
            "tar" if tar_is_extracting(args) => {
                if let Some(dir) = extract_flag_value(args, &["-C", "--directory"]) {
                    if !dir.is_empty() {
                        paths.push(dir.to_string());
                    }
                }
            }
            "find" if args.iter().any(|a| a == "-delete") => {
                for arg in args {
                    if arg.starts_with('-') || arg == "(" || arg == "!" {
                        break;
                    }
                    if !arg.is_empty() {
                        paths.push(arg.clone());
                    }
                }
            }
            _ => {}
        }
    }
}

/// Returns true if the operation is inherently destructive (file deletion, disk/service tear-down,
/// forceful state wipe, or hardware/robot state mutation). Used to enforce hard safety locks on
/// `HostTier::Prod` and `HostTier::Hardware`.
pub fn is_destructive_operation(action: PolicyActionKind, command: &str) -> bool {
    if action == PolicyActionKind::SftpDelete {
        return true;
    }
    is_destructive_command_inner(command, 0)
}

fn is_destructive_command_inner(command: &str, depth: usize) -> bool {
    if depth > MAX_SHELL_UNWRAP_DEPTH {
        return false;
    }

    let lower = command.to_ascii_lowercase();
    if lower.contains("drop database")
        || lower.contains("drop table")
        || lower.contains("truncate table")
    {
        return true;
    }

    for seg in split_command_segments_simple(command) {
        let tokens = tokenize_command_simple(&seg);
        let Some((cmd, args)) = unwrap_command_wrappers(&tokens) else {
            continue;
        };

        if matches!(cmd, "sh" | "bash" | "zsh" | "dash" | "ksh") {
            if let Some(script) = extract_shell_c_script(args) {
                if is_destructive_command_inner(script, depth + 1) {
                    return true;
                }
            }
            continue;
        }

        let cmd_lower = cmd.to_ascii_lowercase();
        if matches!(
            cmd_lower.as_str(),
            "rm" | "rmdir"
                | "unlink"
                | "shred"
                | "dd"
                | "mkfs"
                | "fdisk"
                | "parted"
                | "wipefs"
                | "reboot"
                | "shutdown"
                | "poweroff"
                | "halt"
                | "init"
                | "truncate"
                | "iptables"
                | "ip6tables"
                | "ufw"
                | "nft"
                | "firewall-cmd"
                | "kill"
                | "pkill"
                | "killall"
        ) || cmd_lower.starts_with("mkfs.")
        {
            return true;
        }

        match cmd_lower.as_str() {
            "systemctl" => {
                let sub = args.first().map(String::as_str).unwrap_or("");
                if matches!(
                    sub,
                    "stop" | "disable" | "mask" | "reboot" | "poweroff" | "halt"
                ) {
                    return true;
                }
            }
            "docker" | "podman" => {
                let sub = args.first().map(String::as_str).unwrap_or("");
                let sub2 = args.get(1).map(String::as_str).unwrap_or("");
                if matches!(sub, "rm" | "rmi" | "prune")
                    || (matches!(
                        sub,
                        "system" | "volume" | "network" | "container" | "image"
                    ) && matches!(sub2, "rm" | "prune"))
                {
                    return true;
                }
            }
            "kubectl" => {
                let sub = args.first().map(String::as_str).unwrap_or("");
                if matches!(sub, "delete" | "drain" | "cordon") {
                    return true;
                }
            }
            "git" => {
                let sub = args.first().map(String::as_str).unwrap_or("");
                if (sub == "reset" && args.iter().any(|a| a == "--hard"))
                    || (sub == "clean"
                        && args.iter().any(|a| {
                            a == "-f"
                                || a == "--force"
                                || (a.starts_with('-') && !a.starts_with("--") && a.contains('f'))
                        }))
                    || (sub == "push"
                        && args.iter().any(|a| {
                            a == "-f" || a == "--force" || a == "--force-with-lease"
                        }))
                {
                    return true;
                }
            }
            "find" if args.iter().any(|a| a == "-delete") => return true,
            "journalctl" if args.iter().any(|a| a.starts_with("--vacuum")) => return true,
            "ros2" => {
                let sub = args.first().map(String::as_str).unwrap_or("");
                let action = args.get(1).map(String::as_str).unwrap_or("");
                let is_readonly = matches!(
                    (sub, action),
                    ("node", "list" | "info")
                        | ("topic", "list" | "info" | "hz" | "bw" | "type" | "echo")
                        | ("service", "list" | "type")
                        | ("param", "list" | "get" | "dump")
                );
                if !is_readonly && !sub.is_empty() {
                    return true;
                }
            }
            _ => {}
        }
    }

    false
}

fn extract_redirection_targets(command: &str, paths: &mut Vec<String>) {
    let chars: Vec<char> = command.chars().collect();
    let mut in_single = false;
    let mut in_double = false;
    let mut escaped = false;
    let mut i = 0;

    while i < chars.len() {
        let ch = chars[i];
        if escaped {
            escaped = false;
            i += 1;
            continue;
        }
        if ch == '\\' && !in_single {
            escaped = true;
            i += 1;
            continue;
        }
        if ch == '\'' && !in_double {
            in_single = !in_single;
            i += 1;
            continue;
        }
        if ch == '"' && !in_single {
            in_double = !in_double;
            i += 1;
            continue;
        }
        if !in_single && !in_double && ch == '>' {
            let mut j = i + 1;
            if matches!(chars.get(j), Some('>') | Some('|')) {
                j += 1;
            }
            while j < chars.len() && chars[j].is_ascii_whitespace() {
                j += 1;
            }
            let mut target = String::new();
            let mut t_single = false;
            let mut t_double = false;
            let mut t_escaped = false;
            while j < chars.len() {
                let c = chars[j];
                if t_escaped {
                    target.push(c);
                    t_escaped = false;
                    j += 1;
                    continue;
                }
                if c == '\\' && !t_single {
                    t_escaped = true;
                    j += 1;
                    continue;
                }
                if c == '\'' && !t_double {
                    t_single = !t_single;
                    j += 1;
                    continue;
                }
                if c == '"' && !t_single {
                    t_double = !t_double;
                    j += 1;
                    continue;
                }
                if !t_single
                    && !t_double
                    && (c.is_ascii_whitespace() || matches!(c, ';' | '|' | '&' | '\n' | '<' | '>'))
                {
                    break;
                }
                target.push(c);
                j += 1;
            }
            let cleaned = target.trim();
            if !cleaned.is_empty() && cleaned != "/dev/null" && !cleaned.starts_with('&') {
                paths.push(cleaned.to_string());
            }
            i = j;
            continue;
        }
        i += 1;
    }
}

/// Unwraps leading environment assignments and command wrappers (`sudo`, `doas`, `env`, `nohup`,
/// `command`, `exec`, `nice`, `timeout`) including flags that take separate value arguments
/// (such as `sudo -u root`, `sudo -S -p ''`, `env -u FOO`, `timeout 10`).
fn unwrap_command_wrappers(tokens: &[String]) -> Option<(&str, &[String])> {
    let mut idx = 0usize;
    loop {
        while idx < tokens.len() && is_env_tok(&tokens[idx]) {
            idx += 1;
        }
        if idx >= tokens.len() {
            return None;
        }
        let cmd = base_name(&tokens[idx]);
        match cmd {
            "sudo" => {
                idx += 1;
                idx = skip_wrapper_flags(
                    tokens,
                    idx,
                    &[
                        "-u", "-g", "-p", "-C", "-D", "-R", "-T", "-h", "-r", "-t", "-U", "-a",
                        "-c", "--user", "--group", "--prompt", "--close-from", "--chdir",
                        "--chroot", "--command-timeout", "--host", "--role", "--type",
                        "--other-user",
                    ],
                    &['u', 'g', 'p', 'C', 'D', 'R', 'T', 'h', 'r', 't', 'U', 'a', 'c'],
                );
            }
            "doas" => {
                idx += 1;
                idx = skip_wrapper_flags(tokens, idx, &["-u", "-C"], &['u', 'C']);
            }
            "env" => {
                idx += 1;
                idx = skip_wrapper_flags(
                    tokens,
                    idx,
                    &["-u", "-C", "-S", "--unset", "--chdir"],
                    &['u', 'C', 'S'],
                );
            }
            "nohup" | "command" | "exec" => {
                idx += 1;
                idx = skip_wrapper_flags(tokens, idx, &[], &[]);
            }
            "nice" => {
                idx += 1;
                idx = skip_wrapper_flags(tokens, idx, &["-n", "--adjustment"], &['n']);
            }
            "timeout" => {
                idx += 1;
                idx = skip_wrapper_flags(
                    tokens,
                    idx,
                    &["-k", "-s", "--kill-after", "--signal"],
                    &['k', 's'],
                );
                if idx < tokens.len() {
                    idx += 1;
                }
            }
            _ => return Some((cmd, &tokens[idx + 1..])),
        }
    }
}

fn skip_wrapper_flags(
    tokens: &[String],
    mut idx: usize,
    value_flags: &[&str],
    short_value_chars: &[char],
) -> usize {
    while idx < tokens.len() {
        let tok = tokens[idx].as_str();
        if tok == "--" {
            idx += 1;
            break;
        }
        if !tok.starts_with('-') || tok == "-" {
            break;
        }
        if value_flags.contains(&tok) {
            idx += 2;
            continue;
        }
        if !tok.starts_with("--") && tok.len() > 2 && !tok.contains('=') {
            if let Some(last) = tok.chars().last() {
                if short_value_chars.contains(&last) {
                    idx += 2;
                    continue;
                }
            }
        }
        idx += 1;
    }
    idx
}

fn extract_shell_c_script(args: &[String]) -> Option<&str> {
    let mut i = 0;
    while i < args.len() {
        let arg = args[i].as_str();
        if arg == "--" {
            break;
        }
        if arg == "-c"
            || (arg.starts_with('-')
                && !arg.starts_with("--")
                && !arg.contains('=')
                && arg.chars().skip(1).any(|c| c == 'c'))
        {
            return args.get(i + 1).map(String::as_str);
        }
        i += 1;
    }
    None
}

fn collect_positional_args<'a>(args: &'a [String], value_flags: &[&str]) -> Vec<&'a str> {
    let mut out = Vec::new();
    let mut i = 0;
    let mut after_double_dash = false;
    while i < args.len() {
        let arg = args[i].as_str();
        if !after_double_dash {
            if arg == "--" {
                after_double_dash = true;
                i += 1;
                continue;
            }
            if value_flags.contains(&arg) {
                i += 2;
                continue;
            }
            if arg.starts_with('-') && arg != "-" {
                i += 1;
                continue;
            }
        }
        out.push(arg);
        i += 1;
    }
    out
}

fn extract_flag_value<'a>(args: &'a [String], flag_names: &[&str]) -> Option<&'a str> {
    let mut i = 0;
    while i < args.len() {
        let arg = args[i].as_str();
        if arg == "--" {
            break;
        }
        for &flag in flag_names {
            if arg == flag {
                return args.get(i + 1).map(String::as_str);
            }
            if flag.starts_with("--") {
                if let Some(rest) = arg.strip_prefix(flag).and_then(|r| r.strip_prefix('=')) {
                    return Some(rest);
                }
            } else if flag.len() == 2 && arg.starts_with(flag) && arg.len() > 2 {
                return Some(&arg[2..]);
            }
        }
        i += 1;
    }
    None
}

fn has_sed_in_place_flag(args: &[String]) -> bool {
    args.iter().take_while(|a| a.as_str() != "--").any(|arg| {
        arg == "-i"
            || arg.starts_with("-i")
            || arg == "--in-place"
            || arg.starts_with("--in-place=")
    })
}

fn extract_sed_in_place_targets(args: &[String], paths: &mut Vec<String>) {
    let mut has_explicit_script = false;
    let mut positional: Vec<&str> = Vec::new();
    let mut after_double_dash = false;
    let mut i = 0;

    while i < args.len() {
        let arg = args[i].as_str();
        if !after_double_dash {
            if arg == "--" {
                after_double_dash = true;
                i += 1;
                continue;
            }
            if matches!(arg, "-e" | "--expression" | "-f" | "--file") {
                has_explicit_script = true;
                i += 2;
                continue;
            }
            if arg.starts_with("--expression=") || arg.starts_with("--file=") {
                has_explicit_script = true;
                i += 1;
                continue;
            }
            if arg == "-i" {
                if args.get(i + 1).map(String::as_str) == Some("") {
                    i += 2;
                    continue;
                }
                i += 1;
                continue;
            }
            if arg.starts_with('-') && arg != "-" {
                i += 1;
                continue;
            }
        }
        if !arg.is_empty() {
            positional.push(arg);
        }
        i += 1;
    }

    if has_explicit_script {
        for target in positional {
            paths.push(target.to_string());
        }
    } else if positional.len() >= 2 {
        for target in &positional[1..] {
            paths.push((*target).to_string());
        }
    } else if let Some(last) = positional.last() {
        paths.push((*last).to_string());
    }
}

fn tar_is_extracting(args: &[String]) -> bool {
    args.iter().take_while(|a| a.as_str() != "--").any(|a| {
        a == "-x"
            || a == "--extract"
            || a == "--get"
            || (a.starts_with('-') && !a.starts_with("--") && a.contains('x'))
    })
}

fn base_name(token: &str) -> &str {
    token.rsplit('/').next().unwrap_or(token)
}

fn is_env_tok(token: &str) -> bool {
    if let Some((k, _)) = token.split_once('=') {
        !k.is_empty() && k.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_')
    } else {
        false
    }
}

pub(super) fn split_command_segments_simple(cmd: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut in_single = false;
    let mut in_double = false;
    let mut escaped = false;
    for ch in cmd.chars() {
        if escaped {
            cur.push(ch);
            escaped = false;
            continue;
        }
        if ch == '\\' && !in_single {
            cur.push(ch);
            escaped = true;
            continue;
        }
        if ch == '\'' && !in_double {
            in_single = !in_single;
            cur.push(ch);
            continue;
        }
        if ch == '"' && !in_single {
            in_double = !in_double;
            cur.push(ch);
            continue;
        }
        if !in_single && !in_double && matches!(ch, ';' | '|' | '&' | '\n') {
            if !cur.trim().is_empty() {
                out.push(std::mem::take(&mut cur));
            } else {
                cur.clear();
            }
            continue;
        }
        cur.push(ch);
    }
    if !cur.trim().is_empty() {
        out.push(cur);
    }
    out
}

/// Tokenizes a single shell command segment while preserving empty quoted arguments (`''`, `""`)
/// so flag-value pairs like `sudo -S -p '' tee /etc/hosts` stay aligned.
fn tokenize_command_simple(seg: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut has_token = false;
    let mut in_single = false;
    let mut in_double = false;
    let mut escaped = false;

    for ch in seg.chars() {
        if escaped {
            cur.push(ch);
            has_token = true;
            escaped = false;
            continue;
        }
        if ch == '\\' && !in_single {
            escaped = true;
            has_token = true;
            continue;
        }
        match ch {
            '\'' if !in_double => {
                in_single = !in_single;
                has_token = true;
            }
            '"' if !in_single => {
                in_double = !in_double;
                has_token = true;
            }
            c if c.is_ascii_whitespace() && !in_single && !in_double => {
                if has_token {
                    out.push(std::mem::take(&mut cur));
                    has_token = false;
                }
            }
            _ => {
                cur.push(ch);
                has_token = true;
            }
        }
    }
    if has_token {
        out.push(cur);
    }
    out
}
