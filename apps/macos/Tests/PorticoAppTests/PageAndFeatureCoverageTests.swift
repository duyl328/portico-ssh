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
        XCTAssertEqual(snap.total_calls, 12)
    }

    func testWindowNavigationCoversEverySidebarSectionAndMasterDetailTransition() {
        let nav = WindowNavigationState()
        XCTAssertEqual(nav.activeSection, .status)
        XCTAssertNil(nav.inspectingHostId)

        // Transition into Host Detail
        nav.inspectingHostId = "host-5090"
        XCTAssertEqual(nav.inspectingHostId, "host-5090")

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
}
