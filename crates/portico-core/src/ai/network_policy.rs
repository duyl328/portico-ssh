//! Subcommand-aware read-only classifiers for firewall and network inspection tools.
//!
//! Shared between [`super::policy::classify_command`] and
//! [`super::policy_matrix::is_destructive_operation`] so both layers stay strictly aligned:
//! explicitly whitelisted inspection commands evaluate as read-only, while all mutating,
//! interactive, batch, or unrecognized forms remain high-risk and destructive.

/// Returns true if `cmd` is a firewall CLI managed by subcommand-aware classification.
pub fn is_firewall_command(cmd: &str) -> bool {
    matches!(
        cmd,
        "nft" | "iptables" | "ip6tables" | "ufw" | "firewall-cmd"
    )
}

/// Returns true only when a firewall CLI invocation is provably read-only.
///
/// Any unknown option, mutating verb, batch/file flag, or embedded statement separator (`;`, `\n`)
/// causes this function to return `false` so callers treat it as `HighRisk` + destructive.
pub fn is_readonly_firewall_command(cmd: &str, args: &[String]) -> bool {
    let cleaned = strip_harmless_redirections(args);
    match cmd {
        "nft" => is_readonly_nft(&cleaned),
        "iptables" | "ip6tables" => is_readonly_iptables(&cleaned),
        "ufw" => is_readonly_ufw(&cleaned),
        "firewall-cmd" => is_readonly_firewall_cmd(&cleaned),
        _ => false,
    }
}

/// Returns true only when an `ip` (iproute2) invocation is a read-only inspection query,
/// properly handling common leading formatting/family flags such as `-4`, `-6`, `-br`, `-brief`,
/// `-j`, `-o`, `-s`, `-d`, `-c`, `-f inet`.
pub fn is_readonly_ip_command(args: &[String]) -> bool {
    let cleaned = strip_harmless_redirections(args);
    if cleaned.is_empty() {
        return false;
    }

    let mut i = 0;
    while i < cleaned.len() {
        let arg = cleaned[i];
        if !arg.starts_with('-') {
            break;
        }
        if matches!(arg, "-V" | "-Version" | "--Version" | "--version" | "-h" | "-help" | "--help") {
            return i + 1 == cleaned.len();
        }
        if matches!(
            arg,
            "-4" | "-6"
                | "-B"
                | "-0"
                | "-s"
                | "-stats"
                | "-statistics"
                | "--stats"
                | "--statistics"
                | "-d"
                | "-details"
                | "--details"
                | "-o"
                | "-oneline"
                | "--oneline"
                | "-r"
                | "-resolve"
                | "--resolve"
                | "-human"
                | "-human-readable"
                | "--human"
                | "--human-readable"
                | "-iec"
                | "--iec"
                | "-br"
                | "-brief"
                | "--brief"
                | "-j"
                | "-json"
                | "--json"
                | "-p"
                | "-pretty"
                | "--pretty"
                | "-c"
                | "-color"
                | "--color"
                | "-t"
                | "-timestamp"
                | "--timestamp"
                | "-ts"
                | "-tshort"
                | "--tshort"
                | "-N"
                | "-Numeric"
        ) || arg.starts_with("-c=")
            || arg.starts_with("-color=")
            || arg.starts_with("--color=")
        {
            i += 1;
            continue;
        }
        if matches!(arg, "-f" | "-family" | "--family") {
            let Some(val) = cleaned.get(i + 1) else {
                return false;
            };
            if val.starts_with('-') {
                return false;
            }
            i += 2;
            continue;
        }
        // Reject `-b`/`-batch`, `-force`, or any unknown leading flag.
        return false;
    }

    let Some(&obj) = cleaned.get(i) else {
        return false;
    };
    let op = cleaned.get(i + 1).copied().unwrap_or("");

    let is_ro_obj = matches!(
        obj,
        "addr"
            | "address"
            | "a"
            | "route"
            | "r"
            | "ro"
            | "link"
            | "l"
            | "li"
            | "neigh"
            | "neighbour"
            | "neighbor"
            | "n"
            | "rule"
            | "ru"
    );
    is_ro_obj && matches!(op, "" | "show" | "list" | "lst" | "ls" | "get" | "help")
}

/// Drops harmless stderr/stdout `/dev/null` and `2>&1` redirection tokens produced by simple
/// whitespace tokenization. Real file redirections are left untouched (and caught separately by
/// shell hazard scanning).
fn strip_harmless_redirections(args: &[String]) -> Vec<&str> {
    let mut out = Vec::with_capacity(args.len());
    let mut i = 0;
    while i < args.len() {
        let tok = args[i].as_str();
        if matches!(
            tok,
            "2>/dev/null" | "2>&1" | "1>/dev/null" | ">/dev/null" | "&>/dev/null"
        ) {
            i += 1;
            continue;
        }
        if matches!(tok, "2>" | "1>" | ">" | "&>")
            && args.get(i + 1).map(String::as_str) == Some("/dev/null")
        {
            i += 2;
            continue;
        }
        out.push(tok);
        i += 1;
    }
    out
}

fn is_readonly_nft(args: &[&str]) -> bool {
    if args.is_empty() {
        return false;
    }

    // Block embedded multi-statement separators (`nft 'list ruleset; flush ruleset'`),
    // script loading (`-f`/`--file`), and interactive shell (`-i`/`--interactive`) anywhere in args.
    for &arg in args {
        if arg.contains(';') || arg.contains('\n') || arg.contains('\r') {
            return false;
        }
        if matches!(arg, "-f" | "--file" | "-i" | "--interactive")
            || arg.starts_with("--file=")
            || (arg.starts_with('-')
                && !arg.starts_with("--")
                && arg.len() > 1
                && arg[1..].chars().any(|c| matches!(c, 'f' | 'i')))
        {
            return false;
        }
    }

    let mut i = 0;
    while i < args.len() {
        let arg = args[i];
        if !arg.starts_with('-') {
            break;
        }
        if matches!(arg, "-v" | "--version" | "-h" | "--help") {
            return i + 1 == args.len();
        }
        let is_safe_flag = matches!(
            arg,
            "--handle"
                | "--numeric"
                | "--stateless"
                | "--service"
                | "--reversedns"
                | "--guid"
                | "--numeric-priority"
                | "--numeric-protocol"
                | "--terse"
                | "--json"
        ) || (arg.starts_with('-')
            && !arg.starts_with("--")
            && arg.len() > 1
            && arg[1..]
                .chars()
                .all(|c| matches!(c, 'a' | 'n' | 's' | 'S' | 'N' | 'u' | 'y' | 'p' | 't' | 'j')));
        if !is_safe_flag {
            return false;
        }
        i += 1;
    }

    let Some(&first_pos) = args.get(i) else {
        return false;
    };
    let verb = first_pos.split_whitespace().next().unwrap_or("");
    matches!(verb, "list" | "describe")
}

fn is_readonly_iptables(args: &[&str]) -> bool {
    if args.is_empty() {
        return false;
    }

    let mut saw_query = false;
    let mut positional_count = 0usize;
    let mut i = 0;

    while i < args.len() {
        let arg = args[i];
        if matches!(
            arg,
            "-L" | "--list" | "-S" | "--list-rules" | "-V" | "--version" | "-h" | "--help"
        ) {
            saw_query = true;
            i += 1;
            continue;
        }
        if matches!(
            arg,
            "-n" | "--numeric" | "-v" | "--verbose" | "-x" | "--exact" | "--line-numbers"
        ) {
            i += 1;
            continue;
        }
        if matches!(arg, "-t" | "--table") {
            let Some(&table) = args.get(i + 1) else {
                return false;
            };
            if table.is_empty() || table.starts_with('-') {
                return false;
            }
            i += 2;
            continue;
        }
        if let Some(table) = arg.strip_prefix("--table=") {
            if table.is_empty() {
                return false;
            }
            i += 1;
            continue;
        }
        if let Some(table) = arg.strip_prefix("-t") {
            if !table.is_empty() && table.chars().all(|c| c.is_ascii_alphanumeric() || c == '_') {
                i += 1;
                continue;
            }
            return false;
        }
        if matches!(arg, "-w" | "--wait" | "-W" | "--wait-interval") {
            i += 1;
            if args
                .get(i)
                .is_some_and(|next| !next.is_empty() && next.chars().all(|c| c.is_ascii_digit()))
            {
                i += 1;
            }
            continue;
        }
        if arg.starts_with("--wait=") || arg.starts_with("--wait-interval=") {
            i += 1;
            continue;
        }
        if arg.starts_with('-') && !arg.starts_with("--") && arg.len() > 2 {
            // Combined short flags like `-nvL`, `-Lnv`, `-vnxL`.
            // Strictly excludes `-Z` (zero counters) and every mutating flag.
            let chars = &arg[1..];
            if !chars
                .chars()
                .all(|c| matches!(c, 'L' | 'S' | 'n' | 'v' | 'x' | 'w' | 'V' | 'h'))
            {
                return false;
            }
            if chars.chars().any(|c| matches!(c, 'L' | 'S' | 'V' | 'h')) {
                saw_query = true;
            }
            i += 1;
            continue;
        }
        if arg.starts_with('-') {
            return false;
        }
        // Optional chain name (and optional rule number for `-L CHAIN NUM`).
        positional_count += 1;
        if positional_count > 2 {
            return false;
        }
        i += 1;
    }

    saw_query
}

fn is_readonly_ufw(args: &[&str]) -> bool {
    match args {
        ["status"] | ["status", "verbose"] | ["status", "numbered"] => true,
        ["version"] | ["--version"] | ["--help"] | ["-h"] => true,
        ["show", sub] => matches!(
            *sub,
            "raw"
                | "builtins"
                | "before-rules"
                | "user-rules"
                | "after-rules"
                | "logging-rules"
                | "listening"
                | "added"
        ),
        ["app", "list"] => true,
        ["app", "info", profile] if !profile.is_empty() && !profile.starts_with('-') => true,
        _ => false,
    }
}

fn is_readonly_firewall_cmd(args: &[&str]) -> bool {
    if args.is_empty() {
        return false;
    }

    let mut saw_query = false;
    let mut i = 0;

    while i < args.len() {
        let arg = args[i];
        let is_query = matches!(
            arg,
            "--state" | "--version" | "-V" | "--help" | "-h" | "--check-config"
        ) || arg.starts_with("--list-")
            || arg.starts_with("--get-")
            || arg.starts_with("--info-")
            || arg.starts_with("--query-");
        if is_query {
            saw_query = true;
            i += 1;
            continue;
        }
        if matches!(arg, "--permanent" | "--direct" | "--quiet" | "-q")
            || arg.starts_with("--zone=")
            || arg.starts_with("--policy=")
        {
            i += 1;
            continue;
        }
        if matches!(arg, "--zone" | "--policy") {
            let Some(&val) = args.get(i + 1) else {
                return false;
            };
            if val.is_empty() || val.starts_with('-') {
                return false;
            }
            i += 2;
            continue;
        }
        return false;
    }

    saw_query
}

#[cfg(test)]
mod tests {
    use chrono::Utc;
    use portico_protocol::{
        AuthRef, Endpoint, Host, HostProfile, HostSecurityPolicy, HostTier, PolicyEffect,
        ProbePolicy, RiskLevel, TransportMode,
    };
    use uuid::Uuid;

    use crate::ai::policy::classify_command;
    use crate::ai::policy_matrix::{
        PolicyActionKind, PolicyContext, evaluate_policy, is_destructive_operation,
    };

    #[test]
    fn firewall_readonly_queries_are_not_high_risk_or_destructive() {
        let readonly_cases = [
            "nft list ruleset 2>/dev/null | grep -iE 'tproxy|redirect'",
            "nft -a -n list table inet filter",
            "nft -jna list ruleset",
            "nft describe tcp dport",
            "nft \"list ruleset\"",
            "iptables -L",
            "iptables -t nat -L PREROUTING -nv --line-numbers 2>/dev/null",
            "iptables -nvL INPUT",
            "iptables -S",
            "ip6tables -t mangle -S",
            "ufw status",
            "ufw status verbose",
            "ufw status numbered",
            "ufw show added",
            "ufw app list",
            "ufw app info OpenSSH",
            "firewall-cmd --state",
            "firewall-cmd --list-all",
            "firewall-cmd --zone=public --list-ports",
            "firewall-cmd --permanent --list-all-zones 2>/dev/null",
            "firewall-cmd --direct --get-all-rules",
        ];

        for cmd in readonly_cases {
            assert_eq!(
                classify_command(cmd, &[]).risk,
                RiskLevel::ReadOnly,
                "expected ReadOnly for: {cmd}"
            );
            assert!(
                !is_destructive_operation(PolicyActionKind::Exec, cmd),
                "expected non-destructive for: {cmd}"
            );
        }
    }

    #[test]
    fn firewall_mutations_and_bypass_attempts_remain_high_risk_and_destructive() {
        let dangerous_cases = [
            "nft flush ruleset",
            "nft add rule inet filter input accept",
            "nft delete table inet filter",
            "nft -f /etc/nftables.conf",
            "nft --file=/etc/nftables.conf",
            "nft -i",
            "nft -af /tmp/rules.nft",
            "nft 'list ruleset; flush ruleset'",
            "nft list ruleset ';' flush ruleset",
            "nft monitor",
            "nft",
            "iptables -F",
            "iptables -A INPUT -j DROP",
            "iptables -t nat -D PREROUTING 1",
            "iptables -P INPUT DROP",
            "iptables -L -Z",
            "iptables -LZ",
            "ip6tables -X",
            "ufw enable",
            "ufw disable",
            "ufw allow 22/tcp",
            "ufw delete allow 80",
            "ufw reset",
            "firewall-cmd --add-port=80/tcp",
            "firewall-cmd --permanent --add-service=http",
            "firewall-cmd --reload",
            "firewall-cmd --list-all --reload",
            "firewall-cmd --panic-on",
        ];

        for cmd in dangerous_cases {
            assert_eq!(
                classify_command(cmd, &[]).risk,
                RiskLevel::HighRisk,
                "expected HighRisk for: {cmd}"
            );
            assert!(
                is_destructive_operation(PolicyActionKind::Exec, cmd),
                "expected destructive for: {cmd}"
            );
        }

        // Wrapped shell execution must still be caught as destructive for mutations,
        // while remaining non-destructive for pure read-only queries.
        assert!(is_destructive_operation(
            PolicyActionKind::Exec,
            "sh -c 'nft flush ruleset'"
        ));
        assert!(!is_destructive_operation(
            PolicyActionKind::Exec,
            "sh -c 'nft list ruleset'"
        ));
    }

    #[test]
    fn ip_readonly_handles_leading_flags_and_rule_while_blocking_mutations() {
        for cmd in [
            "ip -4 addr show br-lan",
            "ip -6 route show",
            "ip -brief link",
            "ip -br a",
            "ip -j -p addr show",
            "ip rule list",
            "ip rule",
            "ip -f inet route get 8.8.8.8",
        ] {
            assert_eq!(
                classify_command(cmd, &[]).risk,
                RiskLevel::ReadOnly,
                "expected ReadOnly for: {cmd}"
            );
        }

        for cmd in [
            "ip addr add 10.0.0.2/24 dev eth0",
            "ip link set eth0 down",
            "ip route del default",
            "ip rule add fwmark 1 table 100",
            "ip -batch /tmp/ip.cmds",
        ] {
            assert_eq!(
                classify_command(cmd, &[]).risk,
                RiskLevel::HighRisk,
                "expected HighRisk for: {cmd}"
            );
        }
    }

    #[test]
    fn policy_matrix_auto_allows_readonly_nft_on_dev_and_blocks_flush() {
        let now = Utc::now();
        let host = Host {
            id: Uuid::new_v4(),
            name: "mt6000-2".into(),
            alias: None,
            group: None,
            tags: Vec::new(),
            profile: HostProfile::default(),
            endpoints: vec![Endpoint::new("LAN", "192.168.8.1", 22, 0)],
            username: "root".into(),
            auth: AuthRef::AgentOrDefault,
            proxy_jump: None,
            fingerprint: None,
            probe_policy: ProbePolicy::default(),
            tier: HostTier::Dev,
            transport_mode: TransportMode::Exec,
            security_policy: HostSecurityPolicy::default(),
            created_at: now,
            updated_at: now,
        };

        let ro_cmd = "nft list ruleset 2>/dev/null | grep -iE 'tproxy|redirect'";
        let ro_eval = classify_command(ro_cmd, &[]);
        let ro_dec = evaluate_policy(&PolicyContext {
            host: &host,
            action: PolicyActionKind::Exec,
            command: ro_cmd,
            risk: ro_eval.risk,
            target_paths: &[],
            custom_rules: &[],
            active_grants: &[],
            source: Some("mcp"),
            active_watchers: 1,
            now,
        });
        assert_eq!(ro_dec.effective_risk, RiskLevel::ReadOnly);
        assert_eq!(ro_dec.effect, PolicyEffect::Allow);

        let mut_cmd = "nft flush ruleset";
        let mut_eval = classify_command(mut_cmd, &[]);
        let mut_dec = evaluate_policy(&PolicyContext {
            host: &host,
            action: PolicyActionKind::Exec,
            command: mut_cmd,
            risk: mut_eval.risk,
            target_paths: &[],
            custom_rules: &[],
            active_grants: &[],
            source: Some("mcp"),
            active_watchers: 1,
            now,
        });
        assert_eq!(mut_dec.effective_risk, RiskLevel::HighRisk);
        assert_eq!(mut_dec.effect, PolicyEffect::Ask);
    }
}
