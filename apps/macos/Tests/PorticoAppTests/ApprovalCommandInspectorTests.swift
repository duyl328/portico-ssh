import AppKit
import SwiftUI
import XCTest
@testable import PorticoApp

final class ApprovalCommandInspectorTests: XCTestCase {
    func testSplitsLongChainedCommandAndHighlightsTriggerStep() {
        let cmd = """
        chmod +x /opt/gitea-runner/gitea-runner && mkdir -p /opt/gitea-runner/work && cd /opt/gitea-runner && ./gitea-runner --version && TOKEN=$(docker exec -u git gitea gitea actions generate-runner-token) && ./gitea-runner register --no-interactive --instance http://127.0.0.1:3000 --token "$TOKEN" --name host-runner --labels "host-runner:host,macos-arm64:host" --config /opt/gitea-runner/config.yaml && launchctl bootout gui/$(id -u) /Library/LaunchAgents/org.gitea.runner.plist 2>/dev/null || true; launchctl bootstrap gui/$(id -u) /Library/LaunchAgents/org.gitea.runner.plist && sleep 3 && launchctl print gui/$(id -u)/org.gitea.runner | grep -E "state =|pid =" && tail -n 15 /opt/gitea-runner/runner.log /opt/gitea-runner/runner.err.log 2>/dev/null || true
        """
        let analysis = ApprovalCommandInspector.analyze(
            command: cmd,
            reason: "high-risk command 'chmod' requires explicit confirmation",
            risk: "high_risk",
            matchedRule: "tier:dev"
        )

        XCTAssertTrue(analysis.isMultiStep)
        XCTAssertTrue(analysis.isLongCommand)
        XCTAssertGreaterThanOrEqual(analysis.steps.count, 10)
        XCTAssertEqual(analysis.triggerKeyword, "chmod")
        XCTAssertTrue(analysis.steps[0].isRiskTrigger)
        XCTAssertEqual(analysis.steps[0].triggerKeyword, "chmod")
        XCTAssertTrue(analysis.steps[0].command.hasPrefix("chmod +x /opt/gitea-runner/gitea-runner"))

        // Subshell `$(...)` should stay intact inside its step rather than splitting prematurely.
        XCTAssertTrue(
            analysis.steps.contains(where: { $0.command.contains("TOKEN=$(docker exec -u git gitea gitea actions generate-runner-token)") })
        )

        // Deterministic impacts should identify chmod, docker, and launchctl.
        let impactKeywords = Set(analysis.impacts.map(\.keyword))
        XCTAssertTrue(impactKeywords.contains("chmod"))
        XCTAssertTrue(impactKeywords.contains("docker"))
        XCTAssertTrue(impactKeywords.contains("launchctl"))
        XCTAssertEqual(analysis.impacts.first?.severity, .high)

        // Reason should be localized to clear Chinese with the exact command keyword.
        XCTAssertEqual(analysis.localizedReason, "命中高危命令 chmod（修改文件权限），需人工确认")
    }

    func testRespectsQuotesWhenSplittingShellCommand() {
        let cmd = "echo \"a && b; c\" && rm -rf /tmp/demo"
        let analysis = ApprovalCommandInspector.analyze(
            command: cmd,
            reason: "high-risk command 'rm' requires explicit confirmation",
            risk: "high_risk",
            matchedRule: "tier:dev"
        )

        XCTAssertEqual(analysis.steps.count, 2)
        XCTAssertEqual(analysis.steps[0].command, "echo \"a && b; c\"")
        XCTAssertFalse(analysis.steps[0].isRiskTrigger)
        XCTAssertEqual(analysis.steps[1].command, "rm -rf /tmp/demo")
        XCTAssertTrue(analysis.steps[1].isRiskTrigger)
        XCTAssertEqual(analysis.steps[1].connector, "&&")
        XCTAssertEqual(analysis.localizedReason, "命中高危命令 rm（删除文件或目录），需人工确认")
    }

    func testPreservesExistingChineseReason() {
        let analysis = ApprovalCommandInspector.analyze(
            command: "systemctl restart nginx",
            reason: "生产环境变更需要管理员确认",
            risk: "controlled",
            matchedRule: "tier:prod"
        )
        XCTAssertEqual(analysis.localizedReason, "生产环境变更需要管理员确认")
    }

    func testLocalizesMutatingFirewallCommandReason() {
        let analysis = ApprovalCommandInspector.analyze(
            command: "nft flush ruleset",
            reason: "high-risk command 'nft' modifies firewall rules and requires explicit confirmation",
            risk: "high_risk",
            matchedRule: "tier:dev"
        )
        XCTAssertEqual(analysis.triggerKeyword, "nft")
        XCTAssertEqual(analysis.localizedReason, "命中高危命令 nft（修改防火墙规则），需人工确认")
    }

    func testNormalizesAntigravityClientAndDecodesProvenance() throws {
        XCTAssertEqual(AiApprovalAgentPresentation.displayName(for: "antigravity-client"), "Antigravity")
        XCTAssertEqual(
            AiApprovalAgentPresentation.displayName(for: "mcp", agentKind: "antigravity"),
            "Antigravity"
        )

        let json = """
        {
          "id": "apr-1",
          "host_name": "macmini",
          "command": "chmod +x ./runner && launchctl bootstrap gui/501 ~/Library/LaunchAgents/org.gitea.runner.plist",
          "risk": "high_risk",
          "reason": "high-risk command 'chmod' requires explicit confirmation",
          "source": "antigravity-client",
          "task": "在 macmini 上注册并启动 gitea-runner",
          "session_id": "ai_731edb07",
          "agent_kind": "antigravity",
          "session_label": "#731edb",
          "caller_project": "music-ios",
          "recent_context": [
            {
              "action": "remote.cp",
              "summary": "传输文件 gitea-runner",
              "host": "macmini",
              "timestamp": "2026-12-23T13:21:03Z"
            },
            {
              "action": "fs_write",
              "summary": "Write gitea-runner config.yaml on macmini",
              "host": "macmini",
              "timestamp": "2026-12-23T13:21:04Z"
            }
          ],
          "state": "pending",
          "created_at": "2026-12-23T13:21:16Z",
          "host_tier": "dev",
          "effect": "ask",
          "matched_rule": "tier:dev",
          "requires_touch_id": false
        }
        """

        let rec = try JSONDecoder().decode(ExtendedApprovalRecord.self, from: Data(json.utf8))
        XCTAssertEqual(rec.session_id, "ai_731edb07")
        XCTAssertEqual(rec.agent_kind, "antigravity")
        XCTAssertEqual(rec.caller_project, "music-ios")
        XCTAssertEqual(rec.callerContextBadgeLabel, "music-ios")
        XCTAssertEqual(rec.recent_context.count, 2)
        XCTAssertEqual(rec.recent_context[0].actionBadgeLabel, "传输")
        XCTAssertEqual(rec.recent_context[0].shortTimeLabel, "13:21:03")

        // Legacy payload without new provenance fields must still decode cleanly.
        let legacyJson = """
        {
          "id": "apr-legacy",
          "host_name": "macmini",
          "command": "echo hi",
          "risk": "controlled",
          "reason": "policy",
          "state": "pending",
          "created_at": "2026-12-23T13:21:16Z"
        }
        """
        let legacyRec = try JSONDecoder().decode(ExtendedApprovalRecord.self, from: Data(legacyJson.utf8))
        XCTAssertNil(legacyRec.session_id)
        XCTAssertNil(legacyRec.callerContextBadgeLabel)
        XCTAssertTrue(legacyRec.recent_context.isEmpty)
    }

    @MainActor
    func testRendersUpgradedLongCommandApprovalCardSnapshot() throws {
        let cmd = """
        chmod +x /opt/gitea-runner/gitea-runner && mkdir -p /opt/gitea-runner/work && cd /opt/gitea-runner && ./gitea-runner --version && TOKEN=$(docker exec -u git gitea gitea actions generate-runner-token) && ./gitea-runner register --no-interactive --instance http://127.0.0.1:3000 --token "$TOKEN" --name host-runner --labels "host-runner:host,macos-arm64:host" --config /opt/gitea-runner/config.yaml && launchctl bootout gui/$(id -u) /Library/LaunchAgents/org.gitea.runner.plist 2>/dev/null || true; launchctl bootstrap gui/$(id -u) /Library/LaunchAgents/org.gitea.runner.plist && sleep 3 && launchctl print gui/$(id -u)/org.gitea.runner | grep -E "state =|pid =" && tail -n 15 /opt/gitea-runner/runner.log /opt/gitea-runner/runner.err.log 2>/dev/null || true
        """
        let record = ExtendedApprovalRecord(
            id: "apr-gitea",
            host_name: "macmini",
            command: cmd,
            risk: "high_risk",
            reason: "high-risk command 'chmod' requires explicit confirmation",
            source: "antigravity-client",
            task: "在 macmini 上注册 gitea-runner 并启动 LaunchAgent 后台服务",
            session_id: "ai_731edb07",
            agent_kind: "antigravity",
            session_label: "#731edb",
            caller_project: "music-ios",
            recent_context: [
                ApprovalContextStepModel(action: "remote.cp", summary: "传输文件 gitea-runner", host: "macmini", timestamp: "2026-12-23T13:21:03Z"),
                ApprovalContextStepModel(action: "fs_write", summary: "写入 gitea-runner config.yaml", host: "macmini", timestamp: "2026-12-23T13:21:03Z"),
                ApprovalContextStepModel(action: "fs_write", summary: "写入 org.gitea.runner.plist", host: "macmini", timestamp: "2026-12-23T13:21:04Z"),
            ],
            state: "pending",
            created_at: "2026-12-23T13:21:16Z",
            host_tier: .dev,
            effect: .ask,
            matched_rule: "tier:dev",
            requires_touch_id: false
        )
        let spec = ApprovalHudActionSpec.resolve(
            record: record,
            hostTouchIdSudoEnabled: false,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        let card = AiApprovalCountdownCard(
            record: record,
            hostAddress: "10.0.4.18",
            queuePositionText: nil,
            actionSpec: spec,
            biometricDescriptor: TouchIdDescriptor(icon: "touchid", shortLabel: "Touch ID", methodLabel: "Touch ID", isBiometricAvailable: true),
            isBusy: false,
            inlineError: nil,
            onSwitchTier: { _ in },
            onDismiss: {},
            onReject: {},
            onApprove: {},
            onApproveWithJit15m: {},
            onApproveSudoWithTouchId: {},
            onApproveSudoWithPassword: {},
            onHandoverTerminal: {},
            sudoPassword: .constant(""),
            saveSudoForTouchId: .constant(true)
        )
        .padding(14)
        .background(PorticoTheme.workspaceBg)
        .environment(\.colorScheme, .dark)

        let host = NSHostingView(rootView: card)
        host.frame = NSRect(origin: .zero, size: NSSize(width: 548, height: 470))
        host.appearance = NSAppearance(named: .darkAqua)
        host.layoutSubtreeIfNeeded()
        guard let rep = host.bitmapImageRepForCachingDisplay(in: host.bounds) else {
            XCTFail("Failed to create bitmap rep")
            return
        }
        host.cacheDisplay(in: host.bounds, to: rep)
        guard let png = rep.representation(using: .png, properties: [:]) else {
            XCTFail("Failed to encode PNG")
            return
        }
        XCTAssertGreaterThan(png.count, 1000)

        if let outDir = ProcessInfo.processInfo.environment["PORTICO_HUD_SNAPSHOT_DIR"], !outDir.isEmpty {
            let dirUrl = URL(fileURLWithPath: outDir, isDirectory: true)
            try FileManager.default.createDirectory(at: dirUrl, withIntermediateDirectories: true)
            try png.write(to: dirUrl.appendingPathComponent("upgraded-long-command-hud.png"))
        }
    }
}
