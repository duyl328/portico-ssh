import AppKit
import SwiftUI
import XCTest
@testable import PorticoApp

@MainActor
final class PageAndFeatureCoverageTests: XCTestCase {

    func testDaemonStatusDecodesModernCapabilitiesAndFlagsLegacyDaemons() throws {
        let modernJson = """
        {
          "version": "0.1.0",
          "protocol_version": "0.2",
          "pid": 4242,
          "started_at": "2026-12-20T16:00:00Z",
          "data_dir": "/tmp/portico",
          "socket_path": "/tmp/portico/porticod.sock",
          "host_count": 8,
          "vault_initialized": true,
          "vault_unlocked": true,
          "capabilities": ["hosts", "vault", "ai_bridge", "ai_async_exec", "sftp_pipelined"],
          "binary_path": "/usr/local/bin/porticod"
        }
        """.data(using: .utf8)!
        let modern = try JSONDecoder().decode(DaemonStatus.self, from: modernJson)
        XCTAssertTrue(modern.supports("ai_async_exec"))
        XCTAssertTrue(modern.supports("sftp_pipelined"))
        XCTAssertFalse(modern.supports("nonexistent_cap"))

        let legacyJson = """
        {
          "version": "0.1.0",
          "protocol_version": "0.1",
          "pid": 1111,
          "started_at": "2026-12-20T15:00:00Z",
          "data_dir": "/tmp/portico",
          "socket_path": "/tmp/portico/porticod.sock",
          "host_count": 3,
          "vault_initialized": false,
          "vault_unlocked": false
        }
        """.data(using: .utf8)!
        let legacy = try JSONDecoder().decode(DaemonStatus.self, from: legacyJson)
        XCTAssertFalse(legacy.supports("ai_async_exec"))
        XCTAssertNil(legacy.binary_path)
    }

    func testHostProfileDecodesWorkspacesAndBackwardCompatibleLegacyPayload() throws {
        let withWsJson = """
        {
          "purpose": "Linux GTK4 dev",
          "hardware": "RTX 5090",
          "work_dir": "/home/dev/src/portico-linux",
          "key_services": ["docker"],
          "cautions": ["Multi-user GPU server"],
          "workspaces": [
            {
              "name": "portico-linux",
              "root": "/home/dev/src/portico-linux",
              "env_bootstrap": "export PATH=\\"$HOME/.cargo/bin:$PATH\\"",
              "build_cmd": "cargo build --workspace",
              "test_cmd": "cargo test --workspace"
            }
          ]
        }
        """.data(using: .utf8)!
        let p = try JSONDecoder().decode(HostProfile.self, from: withWsJson)
        XCTAssertEqual(p.workspaces.count, 1)
        XCTAssertEqual(p.workspaces[0].name, "portico-linux")
        XCTAssertEqual(p.workspaces[0].root, "/home/dev/src/portico-linux")
        XCTAssertEqual(p.workspaces[0].build_cmd, "cargo build --workspace")

        let legacyProfileJson = """
        {
          "purpose": "Edge node",
          "key_services": [],
          "cautions": []
        }
        """.data(using: .utf8)!
        let legacy = try JSONDecoder().decode(HostProfile.self, from: legacyProfileJson)
        XCTAssertTrue(legacy.workspaces.isEmpty)
        XCTAssertEqual(legacy.purpose, "Edge node")
    }

    func testAtomicCommandModelAndAiActivitySnapshotDecodeCleanly() throws {
        let cmdJson = """
        [
          {
            "id": "cmd-1",
            "name": "gpu-health",
            "description": "Check NVIDIA GPU utilization and temperature",
            "risk_level": "read_only",
            "command_template": "nvidia-smi --query-gpu=name,utilization.gpu,temperature.gpu --format=csv",
            "target_tags": ["gpu", "linux"]
          }
        ]
        """.data(using: .utf8)!
        let cmds = try JSONDecoder().decode([AtomicCommandModel].self, from: cmdJson)
        XCTAssertEqual(cmds.count, 1)
        XCTAssertEqual(cmds[0].name, "gpu-health")
        XCTAssertEqual(cmds[0].risk_level, "read_only")

        let activityJson = """
        {
          "active_sessions": [
            {
              "session_id": "sess_1",
              "client_name": "antigravity",
              "client_version": "1.0",
              "transport": "mcp",
              "pid": 8888,
              "connected_at": "2026-12-20T16:00:00Z",
              "last_seen_at": "2026-12-20T16:01:00Z",
              "last_host": "5090",
              "call_count": 12
            }
          ],
          "recent_events": [
            {
              "id": "ev-1",
              "timestamp": "2026-12-20T16:01:00Z",
              "session_id": "sess_1",
              "source": "antigravity",
              "host": "5090",
              "action": "ai.exec_start",
              "command": "cargo test --workspace",
              "risk": "controlled",
              "status": "ok",
              "duration_ms": 1450,
              "result_summary": "exit=0",
              "result_preview": ["56 passed"],
              "output_ref": "out_12345678"
            }
          ],
          "total_calls": 12
        }
        """.data(using: .utf8)!
        let snap = try JSONDecoder().decode(AiActivitySnapshotModel.self, from: activityJson)
        XCTAssertEqual(snap.active_sessions.count, 1)
        XCTAssertEqual(snap.recent_events.count, 1)
        XCTAssertEqual(snap.recent_events[0].action, "ai.exec_start")
        XCTAssertEqual(snap.recent_events[0].resolvedAgentKind, "antigravity")
        XCTAssertEqual(snap.recent_events[0].agentDisplayName, "Antigravity")
        XCTAssertEqual(snap.total_calls, 12)
    }

    func testAiActivityOrganizerGroupsSessionsFiltersAndCollapsesPolls() {
        let snap = AiActivitySnapshotModel(
            active_sessions: [
                AiClientSessionModel(
                    session_id: "ai_1111aaaa",
                    client_name: "Antigravity",
                    agent_kind: "antigravity",
                    session_label: "portico-ssh",
                    transport: "mcp",
                    connected_at: "2026-12-23T08:00:00Z",
                    last_seen_at: "2026-12-23T08:05:00Z",
                    last_host: "5090",
                    call_count: 3
                ),
                AiClientSessionModel(
                    session_id: "ai_2222bbbb",
                    client_name: "codex-cli",
                    agent_kind: "codex",
                    session_label: "api-server",
                    transport: "mcp",
                    connected_at: "2026-12-23T08:01:00Z",
                    last_seen_at: "2026-12-23T08:04:00Z",
                    last_host: "prod-1",
                    call_count: 1
                )
            ],
            recent_events: [
                AiActivityEntryModel(
                    id: "e1",
                    timestamp: "2026-12-23T08:05:00Z",
                    session_id: "ai_1111aaaa",
                    source: "Antigravity",
                    agent_kind: "antigravity",
                    session_label: "portico-ssh",
                    task: nil,
                    host: "5090",
                    action: "exec_poll",
                    command: "poll job_1",
                    risk: "read_only",
                    status: "ok",
                    duration_ms: 10,
                    result_summary: "running"
                ),
                AiActivityEntryModel(
                    id: "e2",
                    timestamp: "2026-12-23T08:04:55Z",
                    session_id: "ai_1111aaaa",
                    source: "Antigravity",
                    agent_kind: "antigravity",
                    session_label: "portico-ssh",
                    task: nil,
                    host: "5090",
                    action: "exec_poll",
                    command: "poll job_1",
                    risk: "read_only",
                    status: "ok",
                    duration_ms: 12,
                    result_summary: "running"
                ),
                AiActivityEntryModel(
                    id: "e3",
                    timestamp: "2026-12-23T08:04:00Z",
                    session_id: "ai_2222bbbb",
                    source: "codex-cli",
                    agent_kind: "codex",
                    session_label: "api-server",
                    task: "重启测试服务",
                    host: "prod-1",
                    action: "exec",
                    command: "systemctl status api",
                    risk: "read_only",
                    status: "ok",
                    duration_ms: 45,
                    result_summary: "active"
                )
            ],
            total_calls: 3
        )

        let all = AiActivityOrganizer.organize(snapshot: snap, selectedSessionKey: nil, selectedHost: nil)
        XCTAssertEqual(all.sessions.count, 2)
        XCTAssertEqual(all.hosts, ["5090", "prod-1"])
        // Consecutive exec_poll events for job_1 collapse into a single item with repeatCount == 2.
        XCTAssertEqual(all.timelineItems.count, 2)
        XCTAssertEqual(all.timelineItems[0].repeatCount, 2)
        XCTAssertEqual(all.timelineItems[0].totalDurationMs, 22)
        XCTAssertEqual(all.groups.count, 2)
        XCTAssertEqual(all.groups[0].summary.displayName, "Antigravity")
        XCTAssertEqual(all.groups[0].summary.sessionLabel, "portico-ssh")
        XCTAssertEqual(all.groups[1].summary.displayName, "Codex")
        XCTAssertEqual(all.groups[1].items[0].primary.cleanTask, "重启测试服务")

        // Filter to codex session only
        let filtered = AiActivityOrganizer.organize(
            snapshot: snap,
            selectedSessionKey: "sess:ai_2222bbbb",
            selectedHost: nil
        )
        XCTAssertEqual(filtered.groups.count, 1)
        XCTAssertEqual(filtered.timelineItems.count, 1)
        XCTAssertEqual(filtered.timelineItems[0].primary.id, "e3")

        // Filter by host only
        let hostFiltered = AiActivityOrganizer.organize(
            snapshot: snap,
            selectedSessionKey: nil,
            selectedHost: "5090"
        )
        XCTAssertEqual(hostFiltered.groups.count, 1)
        XCTAssertEqual(hostFiltered.groups[0].summary.displayName, "Antigravity")
        XCTAssertEqual(hostFiltered.timelineItems.count, 1)
    }

    func testAiActivityOrganizerIsolatesSameBrandSessionsNeverCrossCollapsesPollsAndHandlesLegacyCli() {
        let snap = AiActivitySnapshotModel(
            active_sessions: [],
            recent_events: [
                // Two concurrent Codex sessions polling the same job name must NEVER merge
                AiActivityEntryModel(
                    id: "c1",
                    timestamp: "2026-12-23T09:00:02Z",
                    session_id: "ai_codex_a",
                    source: "codex-cli",
                    agent_kind: "codex",
                    session_label: "repo-alpha",
                    host: "5090",
                    action: "exec_poll",
                    command: "poll job_9",
                    risk: "read_only",
                    status: "ok",
                    duration_ms: 8,
                    result_summary: "running"
                ),
                AiActivityEntryModel(
                    id: "c2",
                    timestamp: "2026-12-23T09:00:01Z",
                    session_id: "ai_codex_b",
                    source: "codex-cli",
                    agent_kind: "codex",
                    session_label: "repo-beta",
                    host: "5090",
                    action: "exec_poll",
                    command: "poll job_9",
                    risk: "read_only",
                    status: "ok",
                    duration_ms: 9,
                    result_summary: "running"
                ),
                // Legacy CLI event without session_id or agent_kind
                AiActivityEntryModel(
                    id: "legacy1",
                    timestamp: "2026-12-23T08:59:00Z",
                    session_id: nil,
                    source: "cli-ai",
                    agent_kind: nil,
                    session_label: nil,
                    host: "prod-1",
                    action: "overview",
                    command: "overview",
                    risk: "read_only",
                    status: "ok",
                    duration_ms: 15,
                    result_summary: "2/2 online"
                )
            ],
            total_calls: 3
        )

        let res = AiActivityOrganizer.organize(snapshot: snap, selectedSessionKey: nil, selectedHost: nil)
        XCTAssertEqual(res.sessions.count, 3)
        XCTAssertEqual(res.groups.count, 3)
        XCTAssertEqual(res.timelineItems.count, 3, "Adjacent polls from different sessions must not collapse")
        XCTAssertTrue(res.groups.contains { $0.summary.sessionLabel == "repo-alpha" })
        XCTAssertTrue(res.groups.contains { $0.summary.sessionLabel == "repo-beta" })
        XCTAssertTrue(res.groups.contains { $0.summary.agentKind == "cli" && $0.summary.displayName == "CLI" })
    }

    @MainActor
    func testAiActivitySheetRendersOffscreenWithAttributedSessionsAndTaskIntent() throws {
        let store = AppStore()
        store.securityPolicyState.rpcInterceptor = { method, _ in
            throw DaemonError.rpcError(code: "test_offline", message: method)
        }
        store.aiActivity = AiActivitySnapshotModel(
            active_sessions: [
                AiClientSessionModel(
                    session_id: "ai_render01",
                    client_name: "Antigravity",
                    agent_kind: "antigravity",
                    session_label: "portico-ssh",
                    transport: "mcp",
                    connected_at: "2026-12-23T08:00:00Z",
                    last_seen_at: "2026-12-23T08:05:00Z",
                    last_host: "5090",
                    call_count: 5
                )
            ],
            recent_events: [
                AiActivityEntryModel(
                    id: "ev-render-1",
                    timestamp: "2026-12-23T08:05:00Z",
                    session_id: "ai_render01",
                    source: "Antigravity",
                    agent_kind: "antigravity",
                    session_label: "portico-ssh",
                    task: "巡检 GPU 负载",
                    host: "5090",
                    action: "exec",
                    command: "nvidia-smi",
                    risk: "read_only",
                    status: "ok",
                    duration_ms: 33,
                    result_summary: "GPU 12%"
                )
            ],
            total_calls: 5
        )

        let view = AiActivitySheet(store: store, isEmbeddedPage: true)
        let hostView = NSHostingView(rootView: view)
        hostView.frame = NSRect(x: 0, y: 0, width: 920, height: 600)
        hostView.layoutSubtreeIfNeeded()
        guard let rep = hostView.bitmapImageRepForCachingDisplay(in: hostView.bounds) else {
            XCTFail("Failed to allocate bitmap image rep for AiActivitySheet")
            return
        }
        hostView.cacheDisplay(in: hostView.bounds, to: rep)
        let png = rep.representation(using: .png, properties: [:])
        XCTAssertNotNil(png)
        XCTAssertGreaterThan(png?.count ?? 0, 1000)
    }

    func testWindowNavigationCoversEverySidebarSectionAndMasterDetailTransition() {
        let nav = WindowNavigationState()
        XCTAssertEqual(nav.activeSection, .status)
        XCTAssertNil(nav.inspectingHostId)

        // Transition into Host Detail & verify split-pane right services inspector state
        nav.inspectingHostId = "host-5090"
        XCTAssertEqual(nav.inspectingHostId, "host-5090")
        XCTAssertEqual(HostDetailTab.allCases, [.overview, .files])
        XCTAssertFalse(nav.isServicesInspectorOpen)
        nav.isServicesInspectorOpen = true
        nav.servicesSubTab = .containers
        XCTAssertTrue(nav.isServicesInspectorOpen)
        XCTAssertEqual(nav.servicesSubTab, .containers)

        // Verify every sidebar section can be selected cleanly
        for section in SidebarSection.allCases {
            nav.activeSection = section
            XCTAssertEqual(nav.activeSection, section)
        }

        // Return to Fleet Status Grid
        nav.activeSection = .status
        nav.inspectingHostId = nil
        XCTAssertEqual(nav.activeSection, .status)
        XCTAssertNil(nav.inspectingHostId)
    }

    func testTelemetryConfigDiagExportAndApprovalHandoverDecodeCleanly() throws {
        let cfg = try JSONDecoder().decode(
            TelemetryConfigModel.self,
            from: #"{"verbose_logging":true}"#.data(using: .utf8)!
        )
        XCTAssertTrue(cfg.verbose_logging)

        let diag = try JSONDecoder().decode(
            DiagExportResultModel.self,
            from: """
            {
              "output_path": "/tmp/portico-diag-20261221.json",
              "days_included": 7,
              "log_entries_included": 42,
              "recent_errors_included": 3,
              "bytes_written": 12800
            }
            """.data(using: .utf8)!
        )
        XCTAssertEqual(diag.recent_errors_included, 3)
        XCTAssertEqual(diag.log_entries_included, 42)

        let entry = try JSONDecoder().decode(
            TelemetryLogEntryModel.self,
            from: """
            {
              "ts": "2026-12-21T01:50:00Z",
              "level": "error",
              "category": "client",
              "event": "app.error_alert",
              "detail": "connection timeout"
            }
            """.data(using: .utf8)!
        )
        XCTAssertTrue(entry.isError)
        XCTAssertFalse(entry.isWarn)

        let handover = try JSONDecoder().decode(
            ApprovalHandoverResultModel.self,
            from: """
            {
              "approval": {
                "id": "11111111-1111-1111-1111-111111111111",
                "host_name": "5090",
                "command": "sudo apt-get install -y gir1.2-vte-3.91",
                "risk": "high_risk",
                "reason": "privilege escalation via sudo",
                "host_cautions": [],
                "source": "antigravity",
                "state": "handed_over",
                "created_at": "2026-12-21T01:50:00Z"
              },
              "launched": true,
              "terminal_used": "Terminal.app",
              "host_name": "5090",
              "endpoint_label": "LAN",
              "endpoint_address": "10.0.0.50"
            }
            """.data(using: .utf8)!
        )
        XCTAssertTrue(handover.launched)
        XCTAssertEqual(handover.approval.state, "handed_over")
        XCTAssertEqual(handover.terminal_used, "Terminal.app")
        XCTAssertEqual(handover.host_name, "5090")

        // Regression test: Rust omits `host_cautions` when empty (`skip_serializing_if = "Vec::is_empty"`).
        // AiApprovalRecord MUST decode cleanly without `host_cautions` or `source` so approval popups never fail silently!
        let minimalApproval = try JSONDecoder().decode(
            AiApprovalRecord.self,
            from: """
            {
              "id": "22222222-2222-2222-2222-222222222222",
              "host_name": "5090",
              "command": "sudo apt-get update",
              "risk": "high_risk",
              "reason": "high-risk command 'sudo' requires explicit confirmation",
              "state": "pending",
              "created_at": "2026-12-21T02:00:00Z"
            }
            """.data(using: .utf8)!
        )
        XCTAssertTrue(minimalApproval.host_cautions.isEmpty)
        XCTAssertNil(minimalApproval.source)
        XCTAssertTrue(minimalApproval.isHighRisk)

        let parsedMismatch = FingerprintMismatchInfo.parse(
            from: "host fingerprint mismatch for 'mt6000': expected SHA256:aaa111, got SHA256:bbb222"
        )
        XCTAssertEqual(parsedMismatch?.expected, "SHA256:aaa111")
        XCTAssertEqual(parsedMismatch?.actual, "SHA256:bbb222")
        XCTAssertNil(FingerprintMismatchInfo.parse(from: "connection timeout"))
    }

    func testSocks5PersistentRulesAndPlaybookPolicyModelsDecodeCleanly() throws {
        let ruleStatusJson = """
        {
          "rule": {
            "id": "33333333-3333-3333-3333-333333333333",
            "host_id": "44444444-4444-4444-4444-444444444444",
            "host_name": "lab-gpu",
            "kind": "dynamic_socks5",
            "label": "Lab SOCKS5",
            "bind_address": "127.0.0.1",
            "local_port": 1080,
            "remote_host": "127.0.0.1",
            "remote_port": 0,
            "auto_start": true,
            "created_at": "2026-12-21T05:00:00Z"
          },
          "active": true,
          "active_connections": 2,
          "access_url": "socks5h://127.0.0.1:1080"
        }
        """.data(using: .utf8)!
        let status = try JSONDecoder().decode(PortForwardRuleStatusModel.self, from: ruleStatusJson)
        XCTAssertTrue(status.active)
        XCTAssertEqual(status.rule.kindFlag, "-D")
        XCTAssertEqual(status.access_url, "socks5h://127.0.0.1:1080")

        XCTAssertEqual(PortForwardMode.dynamicSocks5.shortBadge, "SOCKS5 -D")

        let playbookJson = """
        {
          "id": "55555555-5555-5555-5555-555555555555",
          "name": "daily-check",
          "description": "Inspect GPU and Docker",
          "steps": [{ "command_id": "66666666-6666-6666-6666-666666666666", "stop_on_error": true }],
          "target_tags": ["gpu"]
        }
        """.data(using: .utf8)!
        let pb = try JSONDecoder().decode(PlaybookModel.self, from: playbookJson)
        XCTAssertEqual(pb.name, "daily-check")
        XCTAssertEqual(pb.steps.count, 1)

        let policyJson = """
        {
          "id": "77777777-7777-7777-7777-777777777777",
          "pattern": "reset_motor_bus",
          "risk_level": "high_risk",
          "reason": "Hardware safety"
        }
        """.data(using: .utf8)!
        let policy = try JSONDecoder().decode(PolicyRuleModel.self, from: policyJson)
        XCTAssertEqual(policy.pattern, "reset_motor_bus")
        XCTAssertEqual(policy.risk_level, "high_risk")
    }

    func testHostServicesReportDecodesAndFiltersRunningStartingAndAutostart() throws {
        let json = """
        {
          "host_id": "11111111-1111-1111-1111-111111111111",
          "host_name": "gpu-5090",
          "managers": ["systemd", "systemd_user", "cron"],
          "platform": "linux",
          "summary": {
            "total": 4,
            "running": 2,
            "starting": 1,
            "failed": 0,
            "stopped": 1,
            "auto_start_enabled": 3,
            "auto_start_inactive": 1
          },
          "services": [
            {
              "name": "ai-worker.service",
              "description": "AI Worker",
              "manager": "systemd",
              "scope": "system",
              "state": "starting",
              "raw_state": "activating/start",
              "auto_start": true,
              "auto_start_state": "enabled",
              "is_system": false
            },
            {
              "name": "nginx.service",
              "description": "Nginx Web Server",
              "manager": "systemd",
              "scope": "system",
              "state": "running",
              "raw_state": "active/running",
              "auto_start": true,
              "auto_start_state": "enabled",
              "is_system": false
            },
            {
              "name": "systemd-journald.service",
              "description": "Journal",
              "manager": "systemd",
              "scope": "system",
              "state": "running",
              "raw_state": "active/running",
              "auto_start": false,
              "auto_start_state": "static",
              "is_system": true
            },
            {
              "name": "caddy.service",
              "description": "Caddy",
              "manager": "systemd",
              "scope": "system",
              "state": "stopped",
              "raw_state": "inactive/dead",
              "auto_start": true,
              "auto_start_state": "enabled",
              "is_system": false
            }
          ],
          "warnings": [],
          "sampled_at": "2026-12-21T08:00:00Z"
        }
        """.data(using: .utf8)!

        let report = try JSONDecoder().decode(HostServicesReportModel.self, from: json)
        XCTAssertEqual(report.summary.starting, 1)
        XCTAssertEqual(report.summary.auto_start_enabled, 3)
        XCTAssertEqual(report.summary.auto_start_inactive, 1)

        // Default hide-system excludes systemd-journald
        let active = report.filtered(mode: .active, includeSystem: false, query: "")
        XCTAssertEqual(active.map(\.name), ["ai-worker.service", "nginx.service"])

        let starting = report.filtered(mode: .starting, includeSystem: false, query: "")
        XCTAssertEqual(starting.map(\.name), ["ai-worker.service"])

        let autostart = report.filtered(mode: .autostart, includeSystem: false, query: "")
        XCTAssertEqual(autostart.map(\.name), ["ai-worker.service", "nginx.service", "caddy.service"])
        XCTAssertTrue(autostart.last?.isAutoStartInactive == true)
        XCTAssertTrue(autostart.first?.suggestedLogCommand?.contains("journalctl -u") == true)

        let inspectJson = """
        {
          "name": "nginx.service",
          "manager": "systemd",
          "scope": "system",
          "active_state": "active",
          "working_dir": "/etc/nginx",
          "main_pid": 1234,
          "memory_bytes": 52428800,
          "startup_duration_ms": 1250,
          "recent_errors": ["upstream timeout"],
          "listening_ports": [80, 443]
        }
        """.data(using: .utf8)!
        let inspect = try JSONDecoder().decode(ServiceInspectInfoModel.self, from: inspectJson)
        XCTAssertEqual(inspect.main_pid, 1234)
        XCTAssertEqual(inspect.listening_ports, [80, 443])
        XCTAssertEqual(inspect.working_dir, "/etc/nginx")

        let actionJson = """
        {
          "ok": false,
          "service": "nginx.service",
          "manager": "systemd",
          "action": "restart",
          "requires_privilege": true,
          "suggested_terminal_command": "sudo systemctl restart 'nginx.service'",
          "message": "需要管理员权限"
        }
        """.data(using: .utf8)!
        let act = try JSONDecoder().decode(ServiceActionResultModel.self, from: actionJson)
        XCTAssertFalse(act.ok)
        XCTAssertTrue(act.requires_privilege)
        XCTAssertEqual(act.suggested_terminal_command, "sudo systemctl restart 'nginx.service'")
    }
}
