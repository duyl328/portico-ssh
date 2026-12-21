use portico_protocol::{
    DaemonStatus, EndpointSelection, Host, HostServicesFilter, HostServicesReport, HostSnapshot,
    ImportSshConfigResult, ServiceAutoStartState, ServiceRuntimeState, VaultSecretMeta,
    VaultStatus,
};
use serde::Serialize;

use crate::client::CliResult;

pub fn print_json<T: Serialize>(value: &T) -> CliResult<()> {
    println!("{}", serde_json::to_string_pretty(value)?);
    Ok(())
}

pub fn print_hosts_table(hosts: &[Host]) {
    if hosts.is_empty() {
        println!("No hosts configured. Add one with `portico host add` or `portico host import-ssh-config`.");
        return;
    }

    println!(
        "{:<20} {:<12} {:<24} {:<14} {}",
        "NAME", "GROUP", "PRIMARY ENDPOINT", "USER", "PROFILE / TAGS"
    );
    println!("{}", "-".repeat(88));
    for h in hosts {
        let group = h.group.as_deref().unwrap_or("-");
        let ep = h
            .endpoints
            .first()
            .map(|e| format!("{} ({}:{})", e.label, e.address, e.port))
            .unwrap_or_else(|| "-".into());
        let mut summary = Vec::new();
        if let Some(ref hw) = h.profile.hardware {
            summary.push(hw.clone());
        }
        if let Some(ref purpose) = h.profile.purpose {
            summary.push(purpose.clone());
        }
        if summary.is_empty() && !h.tags.is_empty() {
            summary.push(h.tags.join(", "));
        }
        let info = if summary.is_empty() {
            "-".into()
        } else {
            summary.join(" · ")
        };
        println!(
            "{:<20} {:<12} {:<24} {:<14} {}",
            truncate(&h.name, 19),
            truncate(group, 11),
            truncate(&ep, 23),
            truncate(&h.username, 13),
            info
        );
    }
}

pub fn print_host_detail(host: &Host) {
    println!("Host: {} ({})", host.name, host.id);
    if let Some(ref alias) = host.alias {
        println!("  Alias:       {alias}");
    }
    if let Some(ref group) = host.group {
        println!("  Group:       {group}");
    }
    println!("  User:        {}", host.username);
    if !host.tags.is_empty() {
        println!("  Tags:        {}", host.tags.join(", "));
    }
    if let Some(ref pj) = host.proxy_jump {
        println!("  ProxyJump:   {pj}");
    }
    println!("  Endpoints:");
    for ep in &host.endpoints {
        let lock = if ep.locked { " [locked]" } else { "" };
        println!(
            "    - [{}] {}:{} (priority={}){}",
            ep.label, ep.address, ep.port, ep.priority, lock
        );
    }
    let p = &host.profile;
    if p.purpose.is_some()
        || p.hardware.is_some()
        || p.os_hint.is_some()
        || p.work_dir.is_some()
        || !p.key_services.is_empty()
        || !p.notes.as_deref().unwrap_or("").is_empty()
        || !p.cautions.is_empty()
        || !p.workspaces.is_empty()
    {
        println!("  Host Profile:");
        if let Some(ref v) = p.purpose {
            println!("    Purpose:   {v}");
        }
        if let Some(ref v) = p.hardware {
            println!("    Hardware:  {v}");
        }
        if let Some(ref v) = p.os_hint {
            println!("    OS:        {v}");
        }
        if let Some(ref v) = p.work_dir {
            println!("    WorkDir:   {v}");
        }
        if !p.key_services.is_empty() {
            println!("    Services:  {}", p.key_services.join(", "));
        }
        if let Some(ref v) = p.notes {
            println!("    Notes:     {v}");
        }
        if !p.cautions.is_empty() {
            println!("    Cautions:");
            for c in &p.cautions {
                println!("      ! {c}");
            }
        }
        if !p.workspaces.is_empty() {
            println!("    Workspaces:");
            for ws in &p.workspaces {
                let extra = ws
                    .build_cmd
                    .as_deref()
                    .map(|b| format!(" (build: {b})"))
                    .unwrap_or_default();
                println!("      - {}: {}{}", ws.name, ws.root, extra);
            }
        }
    }
}

pub fn print_daemon_status(status: &DaemonStatus) {
    println!("porticod v{} (protocol {})", status.version, status.protocol_version);
    println!("  PID:         {}", status.pid);
    println!("  Started:     {}", status.started_at.to_rfc3339());
    println!("  Data Dir:    {}", status.data_dir);
    println!("  IPC Socket:  {}", status.socket_path);
    if let Some(ref bin) = status.binary_path {
        println!("  Binary:      {bin}");
    }
    if !status.capabilities.is_empty() {
        println!("  Caps:        {}", status.capabilities.join(", "));
    }
    println!("  Hosts:       {}", status.host_count);
    println!(
        "  Vault:       {}",
        if !status.vault_initialized {
            "not initialized"
        } else if status.vault_unlocked {
            "unlocked"
        } else {
            "locked"
        }
    );
}

pub fn print_import_result(res: &ImportSshConfigResult) {
    println!(
        "Imported {} host(s) from {} (skipped {} duplicate/empty).",
        res.imported, res.source_path, res.skipped
    );
    if !res.host_names.is_empty() {
        println!("  Added: {}", res.host_names.join(", "));
    }
}

pub fn print_vault_status(status: &VaultStatus) {
    println!("Vault: {}", status.vault_path);
    println!("  Initialized: {}", status.initialized);
    println!("  Unlocked:    {}", status.unlocked);
    if status.unlocked {
        println!("  Secrets:     {}", status.secret_count);
    }
}

pub fn print_vault_secrets(secrets: &[VaultSecretMeta]) {
    if secrets.is_empty() {
        println!("Vault is empty.");
        return;
    }
    println!("{:<24} {:<16} {:<38}", "NAME", "KIND", "ID");
    println!("{}", "-".repeat(80));
    for s in secrets {
        println!("{:<24} {:<16?} {}", truncate(&s.name, 23), s.kind, s.id);
    }
}

pub fn print_endpoint_selection(sel: &EndpointSelection) {
    println!("Endpoint probe for {} ({}):", sel.host_name, sel.host_id);
    for c in &sel.candidates {
        let marker = sel
            .selected
            .as_ref()
            .map(|s| s.endpoint_id == c.endpoint_id)
            .unwrap_or(false);
        let prefix = if marker { "*" } else { " " };
        let status = if c.reachable {
            format!("OK ({}ms)", c.rtt_ms.unwrap_or(0))
        } else {
            format!("FAIL ({})", c.error.as_deref().unwrap_or("unreachable"))
        };
        let lock = if c.locked { " [locked]" } else { "" };
        println!(
            " {prefix} [{:<8}] {:<22} {:<24}{lock}",
            c.label,
            format!("{}:{}", c.address, c.port),
            status
        );
    }
}

pub fn print_snapshot(snap: &HostSnapshot) {
    let ep = snap
        .active_endpoint
        .as_ref()
        .map(|e| format!("{} · {}ms ({}:{})", e.label, e.rtt_ms, e.address, e.port))
        .unwrap_or_else(|| "unreachable".into());
    println!("Snapshot {}  [{}]", snap.host_id, ep);
    if let Some(ref err) = snap.error {
        println!("  Error:  {err}");
        return;
    }
    if let Some(cpu) = snap.cpu_percent {
        println!("  CPU:    {cpu:.1}%");
    }
    if let Some(ref mem) = snap.memory {
        println!(
            "  Memory: {} / {} ({:.1}%)",
            format_bytes(mem.used_bytes),
            format_bytes(mem.total_bytes),
            pct(mem.used_bytes, mem.total_bytes)
        );
    }
    for d in &snap.disks {
        println!(
            "  Disk {}: {} / {} ({:.1}%)",
            d.mount_point,
            format_bytes(d.used_bytes),
            format_bytes(d.total_bytes),
            pct(d.used_bytes, d.total_bytes)
        );
    }
    for g in &snap.gpus {
        let util = g
            .utilization_percent
            .map(|v| format!("{v:.0}%"))
            .unwrap_or_else(|| "-".into());
        let temp = g
            .temperature_celsius
            .map(|v| format!("{v:.1}°C"))
            .unwrap_or_else(|| "-".into());
        println!("  GPU {}: util={util}, temp={temp}", g.name);
    }
    if !snap.containers.is_empty() {
        println!("  Docker ({} containers):", snap.containers.len());
        for c in &snap.containers {
            let cpu = c
                .cpu_percent
                .map(|v| format!("{v:.1}%"))
                .unwrap_or_else(|| "-".into());
            let mem = c
                .memory_used_bytes
                .map(format_bytes)
                .unwrap_or_else(|| "-".into());
            println!("    - {:<18} {:<10} cpu={:<6} mem={}", c.name, c.state, cpu, mem);
        }
    }
}

pub fn print_snapshots_table(snaps: &[HostSnapshot]) {
    if snaps.is_empty() {
        println!("No hosts probed.");
        return;
    }
    println!(
        "{:<36} {:<16} {:<8} {:<14} {:<14} {}",
        "HOST ID", "ENDPOINT", "CPU", "MEM", "DISK /", "DOCKER / GPU"
    );
    println!("{}", "-".repeat(104));
    for s in snaps {
        let ep = s
            .active_endpoint
            .as_ref()
            .map(|e| format!("{}·{}ms", e.label, e.rtt_ms))
            .unwrap_or_else(|| "offline".into());
        let cpu = s
            .cpu_percent
            .map(|v| format!("{v:.1}%"))
            .unwrap_or_else(|| "-".into());
        let mem = s
            .memory
            .as_ref()
            .map(|m| format!("{:.0}%", pct(m.used_bytes, m.total_bytes)))
            .unwrap_or_else(|| "-".into());
        let disk = s
            .disks
            .iter()
            .find(|d| d.mount_point == "/")
            .or_else(|| s.disks.first())
            .map(|d| format!("{:.0}%", pct(d.used_bytes, d.total_bytes)))
            .unwrap_or_else(|| "-".into());
        let extra = if let Some(ref err) = s.error {
            format!("err: {}", truncate(err, 28))
        } else {
            let running = s.containers.iter().filter(|c| c.state == "running").count();
            let mut parts = Vec::new();
            if !s.containers.is_empty() {
                parts.push(format!("docker {running}/{}", s.containers.len()));
            }
            if let Some(g) = s.gpus.first() {
                if let Some(u) = g.utilization_percent {
                    parts.push(format!("gpu {u:.0}%"));
                }
            }
            if parts.is_empty() { "-".into() } else { parts.join(" · ") }
        };
        println!(
            "{:<36} {:<16} {:<8} {:<14} {:<14} {}",
            s.host_id, ep, cpu, mem, disk, extra
        );
    }
}

pub fn print_services_report(report: &HostServicesReport, mode: HostServicesFilter) {
    let mgrs = if report.managers.is_empty() {
        "-".to_string()
    } else {
        report.managers.join(", ")
    };
    println!(
        "Host Services: {} (managers: {}, filter: {})",
        report.host_name,
        mgrs,
        mode.as_str()
    );
    println!(
        "  Summary: total={}  running={}  starting={}  failed={}  auto-start={} (inactive={})",
        report.summary.total,
        report.summary.running,
        report.summary.starting,
        report.summary.failed,
        report.summary.auto_start_enabled,
        report.summary.auto_start_inactive
    );
    for w in &report.warnings {
        println!("  Warning: {w}");
    }
    if report.services.is_empty() {
        println!("  No matching services.");
        return;
    }
    println!(
        "\n{:<32} {:<10} {:<10} {:<14} {:<8} {}",
        "SERVICE", "STATE", "AUTOSTART", "MANAGER", "PID", "DETAIL"
    );
    println!("{}", "-".repeat(108));
    for svc in &report.services {
        let st = match svc.state {
            ServiceRuntimeState::Starting => "starting",
            ServiceRuntimeState::Running => "running",
            ServiceRuntimeState::Exited => "exited",
            ServiceRuntimeState::Stopping => "stopping",
            ServiceRuntimeState::Failed => "failed",
            ServiceRuntimeState::Stopped => "stopped",
            ServiceRuntimeState::Unknown => "unknown",
        };
        let auto = match svc.auto_start_state {
            ServiceAutoStartState::Enabled => "enabled",
            ServiceAutoStartState::EnabledRuntime => "runtime",
            ServiceAutoStartState::Static => "static",
            ServiceAutoStartState::Disabled => "disabled",
            ServiceAutoStartState::Masked => "masked",
            ServiceAutoStartState::Indirect => "indirect",
            ServiceAutoStartState::Manual => "manual",
            ServiceAutoStartState::Unknown => "-",
        };
        let mgr = if svc.scope == "user" {
            format!("{}(u)", svc.manager)
        } else {
            svc.manager.clone()
        };
        let pid = svc
            .pid
            .map(|p| p.to_string())
            .unwrap_or_else(|| "-".into());
        let detail = svc
            .description
            .as_deref()
            .or(svc.command_or_path.as_deref())
            .or(svc.raw_state.as_deref())
            .unwrap_or("-");
        println!(
            "{:<32} {:<10} {:<10} {:<14} {:<8} {}",
            truncate(&svc.name, 31),
            st,
            auto,
            truncate(&mgr, 13),
            pid,
            truncate(detail, 42)
        );
    }
}

fn pct(used: u64, total: u64) -> f64 {
    if total == 0 {
        0.0
    } else {
        (used as f64 / total as f64) * 100.0
    }
}

fn format_bytes(bytes: u64) -> String {
    const GIB: f64 = 1024.0 * 1024.0 * 1024.0;
    const MIB: f64 = 1024.0 * 1024.0;
    let b = bytes as f64;
    if b >= GIB {
        format!("{:.1} GiB", b / GIB)
    } else if b >= MIB {
        format!("{:.0} MiB", b / MIB)
    } else {
        format!("{bytes} B")
    }
}

fn truncate(s: &str, max_chars: usize) -> String {
    if s.chars().count() <= max_chars {
        s.to_string()
    } else {
        let mut out: String = s.chars().take(max_chars.saturating_sub(1)).collect();
        out.push('…');
        out
    }
}
