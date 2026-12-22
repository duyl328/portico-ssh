use std::collections::HashSet;
use std::path::{Path, PathBuf};

use portico_protocol::{AuthRef, CreateHostInput, Endpoint, HostProfile, ProbePolicy};

use crate::CoreResult;

#[derive(Debug, Default, Clone)]
struct RawBlock {
    patterns: Vec<String>,
    hostname: Option<String>,
    user: Option<String>,
    port: Option<u16>,
    identity_file: Option<String>,
    identity_agent: Option<String>,
    proxy_jump: Option<String>,
}

/// Discovers configured `IdentityAgent` socket paths from an OpenSSH config file (including `Include`s).
pub fn discover_identity_agents_from_ssh_config(path: &Path) -> Vec<String> {
    let mut visited = HashSet::new();
    let mut blocks = Vec::new();
    if parse_file_recursive(path, &mut visited, &mut blocks).is_err() {
        return Vec::new();
    }
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    for block in blocks {
        if let Some(agent) = block.identity_agent {
            let trimmed = agent.trim();
            if trimmed.is_empty()
                || trimmed.eq_ignore_ascii_case("none")
                || trimmed.eq_ignore_ascii_case("SSH_AUTH_SOCK")
            {
                continue;
            }
            if seen.insert(trimmed.to_string()) {
                out.push(trimmed.to_string());
            }
        }
    }
    out
}

/// Discovers `IdentityFile` paths matching a host's name, alias, or endpoint addresses in OpenSSH config.
pub fn discover_identity_files_for_host(
    path: &Path,
    host_name: &str,
    alias: Option<&str>,
    addresses: &[&str],
) -> Vec<String> {
    let mut visited = HashSet::new();
    let mut blocks = Vec::new();
    if parse_file_recursive(path, &mut visited, &mut blocks).is_err() {
        return Vec::new();
    }
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    let mut needles: Vec<String> = vec![host_name.to_ascii_lowercase()];
    if let Some(a) = alias {
        needles.push(a.to_ascii_lowercase());
    }
    for addr in addresses {
        needles.push(addr.to_ascii_lowercase());
    }
    for block in blocks {
        let Some(id_file) = block.identity_file else {
            continue;
        };
        let matches_pattern = block.patterns.iter().any(|p| {
            let pl = p.to_ascii_lowercase();
            pl == "*" || needles.iter().any(|n| n == &pl)
        });
        let matches_hostname = block
            .hostname
            .as_deref()
            .map(|hn| {
                let hnl = hn.to_ascii_lowercase();
                needles.iter().any(|n| n == &hnl)
            })
            .unwrap_or(false);
        if (matches_pattern || matches_hostname) && seen.insert(id_file.clone()) {
            out.push(id_file);
        }
    }
    out
}

/// Parses an OpenSSH config file (recursively resolving `Include` directives without cycles).
pub fn parse_ssh_config_file(path: &Path) -> CoreResult<Vec<CreateHostInput>> {
    let mut visited = HashSet::new();
    let mut blocks = Vec::new();
    parse_file_recursive(path, &mut visited, &mut blocks)?;
    Ok(blocks_to_hosts(blocks))
}

/// Parses raw OpenSSH config text (ignores `Include` paths without filesystem access).
pub fn parse_ssh_config_str(content: &str) -> Vec<CreateHostInput> {
    let mut blocks = Vec::new();
    let mut includes = Vec::new();
    parse_lines(content, &mut blocks, &mut includes);
    blocks_to_hosts(blocks)
}

fn parse_file_recursive(
    path: &Path,
    visited: &mut HashSet<PathBuf>,
    blocks: &mut Vec<RawBlock>,
) -> CoreResult<()> {
    let canonical = std::fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf());
    if !visited.insert(canonical.clone()) {
        return Ok(());
    }
    let content = std::fs::read_to_string(&canonical)?;
    let mut includes = Vec::new();
    parse_lines(&content, blocks, &mut includes);

    let base_dir = canonical.parent().unwrap_or_else(|| Path::new("."));
    for inc in includes {
        for resolved in expand_include_paths(base_dir, &inc) {
            if resolved.is_file() {
                let _ = parse_file_recursive(&resolved, visited, blocks);
            }
        }
    }
    Ok(())
}

fn parse_lines(content: &str, blocks: &mut Vec<RawBlock>, includes: &mut Vec<String>) {
    let mut current: Option<RawBlock> = None;

    for raw_line in content.lines() {
        let line = strip_comment(raw_line).trim();
        if line.is_empty() {
            continue;
        }
        let Some((key, value)) = split_directive(line) else {
            continue;
        };
        let key_lower = key.to_ascii_lowercase();
        match key_lower.as_str() {
            "include" => {
                for token in split_shell_tokens(value) {
                    includes.push(token);
                }
            }
            "host" => {
                if let Some(prev) = current.take() {
                    blocks.push(prev);
                }
                current = Some(RawBlock {
                    patterns: split_shell_tokens(value),
                    ..Default::default()
                });
            }
            "match" => {
                // End current Host block; Match blocks are conditional and skipped for static import.
                if let Some(prev) = current.take() {
                    blocks.push(prev);
                }
            }
            _ => {
                if let Some(block) = current.as_mut() {
                    match key_lower.as_str() {
                        "hostname" if block.hostname.is_none() => {
                            block.hostname = Some(unquote(value));
                        }
                        "user" if block.user.is_none() => {
                            block.user = Some(unquote(value));
                        }
                        "port" if block.port.is_none() => {
                            if let Ok(p) = unquote(value).parse::<u16>() {
                                block.port = Some(p);
                            }
                        }
                        "identityfile" if block.identity_file.is_none() => {
                            block.identity_file = Some(expand_tilde(&unquote(value)));
                        }
                        "identityagent" if block.identity_agent.is_none() => {
                            block.identity_agent = Some(expand_tilde(&unquote(value)));
                        }
                        "proxyjump" if block.proxy_jump.is_none() => {
                            block.proxy_jump = Some(unquote(value));
                        }
                        _ => {}
                    }
                }
            }
        }
    }

    if let Some(last) = current {
        blocks.push(last);
    }
}

fn blocks_to_hosts(blocks: Vec<RawBlock>) -> Vec<CreateHostInput> {
    let mut default_user: Option<String> = None;
    let mut default_port: Option<u16> = None;
    let mut default_identity: Option<String> = None;

    for block in &blocks {
        if block.patterns.iter().any(|p| p == "*") {
            if default_user.is_none() {
                default_user = block.user.clone();
            }
            if default_port.is_none() {
                default_port = block.port;
            }
            if default_identity.is_none() {
                default_identity = block.identity_file.clone();
            }
        }
    }

    let fallback_user = default_user
        .or_else(|| std::env::var("USER").ok())
        .or_else(|| std::env::var("USERNAME").ok())
        .unwrap_or_else(|| "root".into());

    let mut seen = HashSet::new();
    let mut raw_entries: Vec<(String, String, CreateHostInput)> = Vec::new();

    for block in blocks {
        for pattern in &block.patterns {
            if is_wildcard_pattern(pattern) {
                continue;
            }
            let key = pattern.to_lowercase();
            if !seen.insert(key) {
                continue;
            }

            let address = block
                .hostname
                .clone()
                .unwrap_or_else(|| pattern.clone());
            let port = block.port.or(default_port).unwrap_or(22);
            let username = block.user.clone().unwrap_or_else(|| fallback_user.clone());

            // Skip Git-only SSH aliases (e.g. `User git`, github.com, gitlab.com, gitea endpoints)
            // which do not provide an interactive login shell or server metrics.
            if is_git_only_host(&username, pattern, &address) {
                continue;
            }

            let auth = block
                .identity_file
                .clone()
                .or_else(|| default_identity.clone())
                .map(|path| AuthRef::ExternalKeyFile { path })
                .unwrap_or(AuthRef::AgentOrDefault);

            let (base_name, suffix_label) = split_network_suffix(pattern);
            let label = suffix_label.unwrap_or_else(|| infer_endpoint_label(&address));
            let priority = endpoint_label_priority(&label);

            let host_input = CreateHostInput {
                name: base_name.clone(),
                alias: Some(pattern.clone()),
                group: None,
                tags: Vec::new(),
                profile: HostProfile::default(),
                endpoints: vec![Endpoint::new(label, address, port, priority)],
                username,
                auth,
                proxy_jump: block.proxy_jump.clone(),
                probe_policy: ProbePolicy::default(),
                tier: Default::default(),
                transport_mode: Default::default(),
                security_policy: Default::default(),
            };
            raw_entries.push((base_name.to_lowercase(), pattern.clone(), host_input));
        }
    }

    // Merge sibling entries representing different network routes of the same physical machine
    // (same base name + username + auth, e.g. `lab-box` + `lab-box-lan`, `workstation` + `workstation-tailscale`).
    let mut out: Vec<CreateHostInput> = Vec::new();
    for (base_lower, original_name, mut candidate) in raw_entries {
        if let Some(existing) = out.iter_mut().find(|h| {
            h.name.to_lowercase() == base_lower
                && h.username == candidate.username
                && h.auth == candidate.auth
        }) {
            for ep in candidate.endpoints.drain(..) {
                let dup = existing
                    .endpoints
                    .iter()
                    .any(|e| e.address.eq_ignore_ascii_case(&ep.address) && e.port == ep.port);
                if !dup {
                    existing.endpoints.push(ep);
                }
            }
            existing.endpoints.sort_by_key(|e| e.priority);
            for (idx, ep) in existing.endpoints.iter_mut().enumerate() {
                ep.priority = idx as u16;
            }
            // Prefer the clean unsuffixed base name when merging
            if original_name.eq_ignore_ascii_case(&existing.name) {
                existing.name = original_name;
            }
        } else {
            out.push(candidate);
        }
    }

    out
}

pub fn is_git_only_host(username: &str, alias: &str, address: &str) -> bool {
    if username.eq_ignore_ascii_case("git") {
        return true;
    }
    let git_domains = [
        "github.com",
        "gitlab.com",
        "bitbucket.org",
        "gitee.com",
        "codeberg.org",
        "ssh.dev.azure.com",
        "source.developers.google.com",
    ];
    let addr_lower = address.to_ascii_lowercase();
    let alias_lower = alias.to_ascii_lowercase();
    git_domains.iter().any(|d| {
        addr_lower == *d
            || addr_lower.ends_with(&format!(".{d}"))
            || alias_lower == *d
    })
}

pub fn split_network_suffix(name: &str) -> (String, Option<String>) {
    let lower = name.to_ascii_lowercase();
    let suffixes: &[(&str, &str)] = &[
        ("-easytier", "EasyTier"),
        ("_easytier", "EasyTier"),
        ("-tailscale", "Tailscale"),
        ("_tailscale", "Tailscale"),
        ("-zerotier", "ZeroTier"),
        ("_zerotier", "ZeroTier"),
        ("-public", "公网"),
        ("_public", "公网"),
        ("-local", "LAN"),
        ("_local", "LAN"),
        ("-wifi", "Wi-Fi"),
        ("_wifi", "Wi-Fi"),
        ("-lan", "LAN"),
        ("_lan", "LAN"),
        ("-vpn", "VPN"),
        ("_vpn", "VPN"),
        ("-wan", "公网"),
        ("_wan", "公网"),
        ("-pub", "公网"),
        ("_pub", "公网"),
        ("-ts", "Tailscale"),
        ("_ts", "Tailscale"),
        ("-et", "EasyTier"),
        ("_et", "EasyTier"),
        ("-wg", "VPN"),
        ("_wg", "VPN"),
    ];
    for (suf, label) in suffixes {
        if lower.ends_with(suf) && name.len() > suf.len() {
            let base = &name[..name.len() - suf.len()];
            if !base.is_empty() {
                return (base.to_string(), Some((*label).to_string()));
            }
        }
    }
    (name.to_string(), None)
}

pub fn infer_endpoint_label(address: &str) -> String {
    if address.ends_with(".local") {
        return "LAN".into();
    }
    if let Ok(std::net::IpAddr::V4(v4)) = address.parse::<std::net::IpAddr>() {
        let [a, b, _, _] = v4.octets();
        if a == 192 && b == 168 {
            return "LAN".into();
        }
        if a == 100 && (64..=127).contains(&b) {
            return "Tailscale".into();
        }
        if a == 10 || (a == 172 && (16..=31).contains(&b)) {
            return "VPN".into();
        }
        return "公网".into();
    }
    "默认".into()
}

pub fn endpoint_label_priority(label: &str) -> u16 {
    let lower = label.to_ascii_lowercase();
    if lower == "lan" || lower == "wi-fi" || lower == "wifi" || lower == "local" {
        0
    } else if lower == "easytier" || lower == "tailscale" || lower == "vpn" || lower == "zerotier" {
        1
    } else {
        2
    }
}

fn is_wildcard_pattern(pattern: &str) -> bool {
    pattern.contains('*') || pattern.contains('?') || pattern.starts_with('!')
}

fn strip_comment(line: &str) -> &str {
    let mut in_quotes = false;
    for (idx, ch) in line.char_indices() {
        match ch {
            '"' => in_quotes = !in_quotes,
            '#' if !in_quotes => return &line[..idx],
            _ => {}
        }
    }
    line
}

fn split_directive(line: &str) -> Option<(&str, &str)> {
    let bytes = line.as_bytes();
    let mut i = 0;
    while i < bytes.len() && !bytes[i].is_ascii_whitespace() && bytes[i] != b'=' {
        i += 1;
    }
    if i == 0 || i >= bytes.len() {
        return None;
    }
    let key = &line[..i];
    let rest = line[i..].trim_start();
    let value = rest.strip_prefix('=').unwrap_or(rest).trim();
    if value.is_empty() {
        None
    } else {
        Some((key, value))
    }
}

fn split_shell_tokens(input: &str) -> Vec<String> {
    let mut tokens = Vec::new();
    let mut current = String::new();
    let mut in_quotes = false;

    for ch in input.chars() {
        match ch {
            '"' => in_quotes = !in_quotes,
            c if c.is_ascii_whitespace() && !in_quotes => {
                if !current.is_empty() {
                    tokens.push(std::mem::take(&mut current));
                }
            }
            _ => current.push(ch),
        }
    }
    if !current.is_empty() {
        tokens.push(current);
    }
    tokens
}

fn unquote(val: &str) -> String {
    let trimmed = val.trim();
    if trimmed.len() >= 2 && trimmed.starts_with('"') && trimmed.ends_with('"') {
        trimmed[1..trimmed.len() - 1].to_string()
    } else {
        trimmed.to_string()
    }
}

fn expand_tilde(path: &str) -> String {
    if let Some(rest) = path.strip_prefix("~/").or_else(|| path.strip_prefix("~\\")) {
        if let Ok(home) = std::env::var("HOME").or_else(|_| std::env::var("USERPROFILE")) {
            return PathBuf::from(home).join(rest).to_string_lossy().to_string();
        }
    }
    path.to_string()
}

fn expand_include_paths(base_dir: &Path, pattern: &str) -> Vec<PathBuf> {
    let expanded = expand_tilde(pattern);
    // Normalize forward slashes to native separators so Windows verbatim `\\?\` base dirs join cleanly.
    let normalized = if cfg!(windows) {
        expanded.replace('/', "\\")
    } else {
        expanded
    };
    let target = if Path::new(&normalized).is_absolute() {
        PathBuf::from(&normalized)
    } else {
        base_dir.join(&normalized)
    };

    // Handle simple trailing `/*` or `\*` directory globs (e.g. `Include config.d/*`).
    let target_str = target.to_string_lossy();
    if let Some(prefix) = target_str
        .strip_suffix("/*")
        .or_else(|| target_str.strip_suffix("\\*"))
    {
        let dir = Path::new(prefix);
        if let Ok(entries) = std::fs::read_dir(dir) {
            let mut files: Vec<PathBuf> = entries
                .filter_map(|e| e.ok().map(|entry| entry.path()))
                .filter(|p| p.is_file())
                .collect();
            files.sort();
            return files;
        }
        return Vec::new();
    }

    vec![target]
}

#[cfg(test)]
mod tests {
    use tempfile::tempdir;

    use super::*;

    #[test]
    fn parses_standard_ssh_config_and_ignores_wildcards() {
        let raw = r#"
# Global defaults
Host *
    User ops
    Port 2222

Host jp-vps
    HostName 203.0.113.10
    User root
    Port 22
    IdentityFile ~/.ssh/id_jp

Host go2-dog-01 go2-dog-02
    HostName 192.168.123.15
    User=unitree
    ProxyJump lab-bastion

Host *.internal
    User dev
"#;
        let hosts = parse_ssh_config_str(raw);
        assert_eq!(hosts.len(), 3);

        assert_eq!(hosts[0].name, "jp-vps");
        assert_eq!(hosts[0].endpoints[0].address, "203.0.113.10");
        assert_eq!(hosts[0].endpoints[0].port, 22);
        assert_eq!(hosts[0].username, "root");
        assert!(matches!(hosts[0].auth, AuthRef::ExternalKeyFile { .. }));

        assert_eq!(hosts[1].name, "go2-dog-01");
        assert_eq!(hosts[1].endpoints[0].port, 2222);
        assert_eq!(hosts[1].username, "unitree");
        assert_eq!(hosts[1].proxy_jump.as_deref(), Some("lab-bastion"));
    }

    #[test]
    fn parses_include_directory() {
        let dir = tempdir().unwrap();
        let conf_d = dir.path().join("config.d");
        std::fs::create_dir_all(&conf_d).unwrap();
        std::fs::write(
            conf_d.join("lab.conf"),
            "Host jetson-01\n  HostName 10.0.0.5\n  User nvidia\n",
        )
        .unwrap();
        let main = dir.path().join("config");
        std::fs::write(&main, "Include config.d/*\nHost main-vps\n  HostName 1.2.3.4\n").unwrap();

        let hosts = parse_ssh_config_file(&main).unwrap();
        let names: Vec<&str> = hosts.iter().map(|h| h.name.as_str()).collect();
        assert!(names.contains(&"main-vps"));
        assert!(names.contains(&"jetson-01"));
    }

    #[test]
    fn skips_git_aliases_and_merges_multi_network_siblings() {
        let raw = r#"
Host github.com
    HostName github.com
    User git

Host lab-gitea
    HostName 192.168.1.20
    Port 2222
    User git

Host lab-box
    HostName 10.200.0.10
    User dev

Host lab-box-lan
    HostName 192.168.1.10
    User dev

Host workstation
    HostName 192.168.1.20
    User alice

Host workstation-tailscale
    HostName 100.64.0.20
    User alice
"#;
        let hosts = parse_ssh_config_str(raw);
        assert_eq!(hosts.len(), 2);

        let lab = hosts.iter().find(|h| h.name == "lab-box").unwrap();
        assert_eq!(lab.endpoints.len(), 2);
        assert_eq!(lab.endpoints[0].label, "LAN");
        assert_eq!(lab.endpoints[0].address, "192.168.1.10");
        assert_eq!(lab.endpoints[1].address, "10.200.0.10");

        let ws = hosts.iter().find(|h| h.name == "workstation").unwrap();
        assert_eq!(ws.endpoints.len(), 2);
        assert_eq!(ws.endpoints[0].label, "LAN");
        assert_eq!(ws.endpoints[1].label, "Tailscale");
    }
}
