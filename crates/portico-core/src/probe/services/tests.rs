use uuid::Uuid;

use super::*;

#[test]
fn parses_linux_systemd_running_starting_failed_user_and_cron() {
    let sample = "\
---PORTICO:SVC_META---
OS=Linux
MGR=systemd
---PORTICO:SYSTEMD_UNITS---
docker.service loaded active running Docker Application Container Engine
nginx.service loaded active running A high performance web server
ai-worker.service loaded activating auto-restart AI Inference Worker
broken-bot.service loaded failed failed Broken Telegram Bot
systemd-journald.service loaded active running Journal Service
caddy.service loaded inactive dead Caddy Web Server
---PORTICO:SYSTEMD_FILES---
docker.service enabled enabled
nginx.service enabled enabled
ai-worker.service enabled enabled
broken-bot.service enabled enabled
caddy.service enabled enabled
redis-server.service disabled disabled
systemd-journald.service static -
---PORTICO:SYSTEMD_USER_UNITS---
ollama-user.service loaded active running Local Ollama User Daemon
---PORTICO:SYSTEMD_USER_FILES---
ollama-user.service enabled enabled
---PORTICO:CRON_REBOOT---
@reboot /home/dev/start-tunnel.sh
";
    let report = parse_services_probe_output(Uuid::new_v4(), "gpu-5090", sample);
    assert_eq!(report.platform.as_deref(), Some("linux"));
    assert!(report.managers.contains(&"systemd".to_string()));
    assert!(report.managers.contains(&"systemd_user".to_string()));
    assert!(report.managers.contains(&"cron".to_string()));

    assert_eq!(report.summary.starting, 1);
    assert_eq!(report.summary.failed, 1);
    assert_eq!(report.summary.running, 4);
    assert_eq!(report.summary.auto_start_enabled, 7);
    assert_eq!(report.summary.auto_start_inactive, 2);

    assert_eq!(report.services[0].name, "ai-worker.service");
    assert_eq!(report.services[0].state, ServiceRuntimeState::Starting);
    assert_eq!(report.services[1].name, "broken-bot.service");
    assert_eq!(report.services[1].state, ServiceRuntimeState::Failed);

    let active_user = filter_services(&report.services, HostServicesFilter::Active, false, None);
    assert!(!active_user.iter().any(|s| s.name == "systemd-journald.service"));
    assert!(active_user.iter().any(|s| s.name == "ai-worker.service"));
    assert!(active_user.iter().any(|s| s.name == "docker.service"));
    assert!(active_user.iter().any(|s| s.name == "ollama-user.service"));

    let autostart = filter_services(&report.services, HostServicesFilter::Autostart, false, None);
    assert!(autostart.iter().any(|s| s.name == "caddy.service"));
    assert!(autostart.iter().any(|s| s.name == "cron:@reboot#1"));
    assert!(!autostart.iter().any(|s| s.name == "redis-server.service"));
}

#[test]
fn parses_macos_brew_launchd_and_plists() {
    let sample = "\
---PORTICO:SVC_META---
OS=Darwin
MGR=launchd
---PORTICO:BREW_SERVICES---
Name       Status  User  File
redis      started dev ~/Library/LaunchAgents/homebrew.mxcl.redis.plist
postgresql error   dev ~/Library/LaunchAgents/homebrew.mxcl.postgresql.plist
nginx      none
---PORTICO:LAUNCHCTL_LIST---
PID\tStatus\tLabel
412\t0\thomebrew.mxcl.redis
-\t0\tcom.apple.Finder
899\t0\tcom.ollama.server
-\t78\tcom.custom.sync
---PORTICO:LAUNCHD_PLISTS---
user|/Users/dev/Library/LaunchAgents/homebrew.mxcl.redis.plist|homebrew.mxcl.redis|true|true||/opt/homebrew/bin/redis-server
user|/Users/dev/Library/LaunchAgents/com.ollama.server.plist|com.ollama.server|true||false|/usr/local/bin/ollama
user|/Users/dev/Library/LaunchAgents/com.custom.sync.plist|com.custom.sync|true||false|/usr/local/bin/sync
";
    let report = parse_services_probe_output(Uuid::new_v4(), "mac-mini", sample);
    assert_eq!(report.platform.as_deref(), Some("darwin"));
    assert!(report.managers.contains(&"launchd".to_string()));
    assert!(report.managers.contains(&"brew".to_string()));

    let redis = report.services.iter().find(|s| s.name == "redis").unwrap();
    assert_eq!(redis.manager, "brew");
    assert_eq!(redis.state, ServiceRuntimeState::Running);
    assert!(redis.auto_start);
    assert_eq!(redis.pid, Some(412));

    let ollama = report.services.iter().find(|s| s.name == "com.ollama.server").unwrap();
    assert_eq!(ollama.state, ServiceRuntimeState::Running);
    assert!(ollama.auto_start);
    assert!(!ollama.is_system);

    let failed_sync = report.services.iter().find(|s| s.name == "com.custom.sync").unwrap();
    assert_eq!(failed_sync.state, ServiceRuntimeState::Failed);
    assert!(failed_sync.auto_start);

    let apple = report.services.iter().find(|s| s.name == "com.apple.Finder").unwrap();
    assert!(apple.is_system);
}

#[test]
fn parses_openwrt_ubus_and_rcd_autostart() {
    let sample = "\
---PORTICO:SVC_META---
OS=Linux
MGR=openwrt
---PORTICO:INITD_LIST---
dropbear
uhttpd
dnsmasq
custom-vpn
---PORTICO:RCD_ENABLED---
/etc/rc.d/S50dropbear
/etc/rc.d/S50uhttpd
/etc/rc.d/S99custom-vpn
---PORTICO:OPENWRT_UBUS---
{\"dropbear\":{\"instances\":{\"instance1\":{\"running\":true,\"pid\":812}}},\"uhttpd\":{\"instances\":{\"main\":{\"running\":true,\"pid\":901}}}}
";
    let report = parse_services_probe_output(Uuid::new_v4(), "openwrt-router", sample);
    assert_eq!(report.platform.as_deref(), Some("openwrt"));
    assert_eq!(report.summary.running, 2);
    assert_eq!(report.summary.auto_start_enabled, 3);
    assert_eq!(report.summary.auto_start_inactive, 1);

    let dropbear = report.services.iter().find(|s| s.name == "dropbear").unwrap();
    assert_eq!(dropbear.state, ServiceRuntimeState::Running);
    assert_eq!(dropbear.pid, Some(812));
    assert!(dropbear.auto_start);
}

#[test]
fn parses_windows_services_and_startup_items() {
    let sample = "\
---PORTICO:SVC_META---
OS=Windows
MGR=windows_service
---PORTICO:WIN_SERVICES---
sshd|OpenSSH SSH Server|Running|Auto|false|4210|C:\\Windows\\System32\\OpenSSH\\sshd.exe
Tailscale|Tailscale|Start Pending|Auto|true|5100|C:\\Program Files\\Tailscale\\tailscaled.exe
Spooler|Print Spooler|Running|Auto|false|1200|C:\\Windows\\System32\\spoolsv.exe
OllamaSvc|Ollama Service|Stopped|Manual|false|0|C:\\Program Files\\Ollama\\ollama.exe
---PORTICO:WIN_STARTUP---
user|Portico|\"C:\\Program Files\\Portico\\Portico.Windows.exe\"|8821
system|OneDrive|\"C:\\Program Files\\Microsoft OneDrive\\OneDrive.exe\"|
";
    let report = parse_services_probe_output(Uuid::new_v4(), "win-workstation", sample);
    assert_eq!(report.platform.as_deref(), Some("windows"));
    assert_eq!(report.summary.starting, 1);
    assert_eq!(report.summary.running, 3);
    assert_eq!(report.summary.auto_start_enabled, 5);

    assert_eq!(report.services[0].name, "Tailscale");
    assert_eq!(report.services[0].state, ServiceRuntimeState::Starting);
    assert!(!report.services[0].is_system);

    let spooler = report.services.iter().find(|s| s.name == "Spooler").unwrap();
    assert!(spooler.is_system);

    let sshd = report.services.iter().find(|s| s.name == "sshd").unwrap();
    assert!(!sshd.is_system);

    let win_script = build_windows_services_probe_script();
    assert!(win_script.starts_with("powershell -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand "));
    assert!(win_script.is_ascii());

    let posix_script = build_services_probe_script();
    assert!(posix_script.starts_with("sh -c '"));
}

#[test]
fn parses_systemd_blame_inspect_ports_and_privilege_action_results() {
    assert_eq!(parse_systemd_duration_ms("1.421s"), Some(1421));
    assert_eq!(parse_systemd_duration_ms("1min 2.500s"), Some(62500));
    assert_eq!(parse_systemd_duration_ms("380ms"), Some(380));

    assert!(validate_service_name("nginx.service").is_ok());
    assert!(validate_service_name("wg-quick@wg0.service").is_ok());
    assert!(validate_service_name("nginx; rm -rf /").is_err());
    assert!(validate_service_name("../etc/passwd").is_err());

    let inspect_raw = "\
---PORTICO:INSPECT_SHOW---
LoadState=loaded
ActiveState=active
SubState=running
ActiveEnterTimestamp=Mon 2026-12-21 08:00:00 UTC
ExecStart={ path=/usr/sbin/nginx ; argv[]=/usr/sbin/nginx -g daemon on; ; ignore_errors=no }
WorkingDirectory=/etc/nginx
FragmentPath=/lib/systemd/system/nginx.service
MainPID=1234
MemoryCurrent=52428800
TasksCurrent=5
ExecMainStatus=0
Result=success
---PORTICO:INSPECT_BLAME---
1.250s nginx.service
---PORTICO:INSPECT_UNIT---
[Unit]
Description=A high performance web server
---PORTICO:INSPECT_ERRORS---
2026-12-21T08:01:00Z nginx[1234]: upstream timed out
---PORTICO:INSPECT_PORTS---
LISTEN 0 511 0.0.0.0:80 0.0.0.0:* users:((\"nginx\",pid=1234,fd=6))
LISTEN 0 511 [::]:443 [::]:* users:((\"nginx\",pid=1234,fd=7))
";
    let info = parse_service_inspect_output("nginx.service", "systemd", "system", inspect_raw);
    assert_eq!(info.main_pid, Some(1234));
    assert_eq!(info.memory_bytes, Some(52_428_800));
    assert_eq!(info.tasks_current, Some(5));
    assert_eq!(info.working_dir.as_deref(), Some("/etc/nginx"));
    assert_eq!(info.exec_start.as_deref(), Some("/usr/sbin/nginx -g daemon on;"));
    assert_eq!(info.startup_duration_ms, Some(1250));
    assert_eq!(info.listening_ports, vec![80, 443]);
    assert_eq!(info.recent_errors.len(), 1);
    assert!(info.unit_file_content.as_deref().unwrap().contains("[Unit]"));

    let ok_res = parse_service_action_result(
        "nginx.service",
        "systemd",
        portico_protocol::ServiceAction::Restart,
        "PORTICO_SVC_OK\n",
        "",
        Some("sudo systemctl restart 'nginx.service'".into()),
    );
    assert!(ok_res.ok);
    assert!(!ok_res.requires_privilege);

    let priv_res = parse_service_action_result(
        "nginx.service",
        "systemd",
        portico_protocol::ServiceAction::Restart,
        "Failed to restart nginx.service: Interactive authentication required.",
        "",
        Some("sudo systemctl restart 'nginx.service'".into()),
    );
    assert!(!priv_res.ok);
    assert!(priv_res.requires_privilege);
    assert_eq!(
        priv_res.suggested_terminal_command.as_deref(),
        Some("sudo systemctl restart 'nginx.service'")
    );
}

#[cfg(target_os = "macos")]
#[test]
fn live_macos_probe_script_executes_and_parses_cleanly() {
    let script = build_services_probe_script();
    let output = std::process::Command::new("sh")
        .arg("-c")
        .arg(&script)
        .output()
        .expect("run local macOS services probe");
    assert!(output.status.success(), "stderr: {}", String::from_utf8_lossy(&output.stderr));
    let stdout = String::from_utf8_lossy(&output.stdout);
    let report = parse_services_probe_output(Uuid::new_v4(), "localhost-mac", &stdout);
    assert_eq!(report.platform.as_deref(), Some("darwin"));
    assert!(report.managers.contains(&"launchd".to_string()));
    assert!(report.summary.total > 0, "expected launchd services on macOS");
    assert!(report.summary.running > 0, "expected running services on macOS");
}
