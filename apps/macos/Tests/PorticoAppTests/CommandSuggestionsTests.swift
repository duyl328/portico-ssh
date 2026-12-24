import AppKit
import Foundation
import SwiftUI
import UniformTypeIdentifiers
import XCTest
@testable import PorticoApp

@MainActor
final class CommandSuggestionsTests: XCTestCase {
    private func sampleSuggestionJson(
        id: String = "11111111-1111-1111-1111-111111111111",
        status: String = "pending"
    ) -> String {
        """
        {
          "id": "\(id)",
          "skeleton_hash": "abcd1234ef567890",
          "suggested_name": "cmd-swift-build",
          "description": "编译 macOS Release 客户端",
          "host_name": "mac-studio",
          "os_family": "macos",
          "skeleton_template": "swift build --configuration {{config}}",
          "inferred_params": [
            {
              "name": "config",
              "description": "构建配置/Profile",
              "required": true,
              "default_value": "release",
              "sample_values": ["release", "debug"]
            }
          ],
          "inferred_risk": "controlled",
          "success_count": 3,
          "prevented_retries": 2,
          "shell_friction_bonus": 4,
          "friction_score": 13,
          "sample_commands": ["swift build --configuration release"],
          "last_seen_at": "2026-12-23T08:00:00Z",
          "status": "\(status)"
        }
        """
    }

    func testCommandSuggestionModelDecodesRustPayloadWithSkippedOptionalFields() throws {
        let data = Data(sampleSuggestionJson().utf8)
        let decoded = try JSONDecoder().decode(CommandSuggestionModel.self, from: data)
        XCTAssertEqual(decoded.suggested_name, "cmd-swift-build")
        XCTAssertEqual(decoded.description, "编译 macOS Release 客户端")
        XCTAssertEqual(
            CommandSuggestionsBannerView.initialAcceptDescription(for: decoded),
            "编译 macOS Release 客户端"
        )
        XCTAssertEqual(decoded.host_name, "mac-studio")
        XCTAssertNil(decoded.host_id)
        XCTAssertNil(decoded.workspace)
        XCTAssertNil(decoded.accepted_command_id)
        XCTAssertEqual(decoded.inferred_params.count, 1)
        XCTAssertEqual(decoded.inferred_params[0].default_value, "release")
        XCTAssertEqual(decoded.friction_score, 13)
        XCTAssertEqual(decoded.prevented_retries, 2)
        XCTAssertEqual(
            AiCommandPurposeFormatter.resolve(command: "docker ps -a", explicit: "自动沉淀（AI 已成功执行 3 次）"),
            "查看 Docker 容器运行状态"
        )
        XCTAssertEqual(
            AiCommandPurposeFormatter.resolve(command: "docker ps -a", explicit: "排查线上掉线容器"),
            "排查线上掉线容器"
        )
    }

    func testPollingScheduleTriggersCommandRefreshOnExecAndExecPoll() {
        let execEvent = AiActivityEntryModel(
            id: "ev-1",
            timestamp: "2026-12-23T08:01:00Z",
            session_id: "sess-1",
            source: "mcp",
            host: "mac-studio",
            action: "exec",
            command: "swift build -c release",
            risk: "controlled",
            status: "ok",
            duration_ms: 420,
            result_summary: "exit=0",
            result_preview: [],
            output_ref: nil
        )
        let pollEvent = AiActivityEntryModel(
            id: "ev-2",
            timestamp: "2026-12-23T08:02:00Z",
            session_id: "sess-1",
            source: "mcp",
            host: "mac-studio",
            action: "exec_poll",
            command: "poll job_1234",
            risk: "controlled",
            status: "ok",
            duration_ms: 15,
            result_summary: "ok",
            result_preview: [],
            output_ref: nil
        )
        let readEvent = AiActivityEntryModel(
            id: "ev-3",
            timestamp: "2026-12-23T08:03:00Z",
            session_id: "sess-1",
            source: "mcp",
            host: "mac-studio",
            action: "overview",
            command: "overview",
            risk: "read_only",
            status: "ok",
            duration_ms: 10,
            result_summary: "1/1 online",
            result_preview: [],
            output_ref: nil
        )

        XCTAssertTrue(
            ApprovalPollingSchedule.shouldRefreshCommands(
                previousTotalCalls: 5,
                newTotalCalls: 6,
                newEvents: [execEvent]
            ),
            "exec events must trigger live refresh of atomicCommands & commandSuggestions"
        )
        XCTAssertTrue(
            ApprovalPollingSchedule.shouldRefreshCommands(
                previousTotalCalls: 6,
                newTotalCalls: 7,
                newEvents: [pollEvent]
            ),
            "exec_poll events must trigger live refresh when async jobs complete"
        )
        XCTAssertFalse(
            ApprovalPollingSchedule.shouldRefreshCommands(
                previousTotalCalls: 7,
                newTotalCalls: 8,
                newEvents: [readEvent]
            ),
            "unrelated overview polls should not spam command refreshes"
        )
    }

    func testSyncDetectedParamsTracksTemplateEditsAndIgnoresGoTemplates() {
        let initial = [
            AtomicParamSpecModel(name: "config", description: "构建配置", required: true, default_value: "release"),
            AtomicParamSpecModel(name: "old_slot", description: "旧槽位", required: false, default_value: "x")
        ]
        let synced = CommandSuggestionsBannerView.syncDetectedParams(
            from: "docker ps --format '{{.Names}}' && swift build -c {{config}} --target {{target}}",
            existing: initial
        )
        XCTAssertEqual(synced.map(\.name), ["config", "target"])
        XCTAssertEqual(synced[0].default_value, "release", "existing param default must be preserved")
        XCTAssertEqual(synced[0].description, "构建配置", "existing param description must be preserved")
        XCTAssertTrue(synced[1].required)
        XCTAssertNil(synced[1].default_value)
    }

    func testSavePanelPreservesShAndPs1ExtensionsWithoutForcingPlainText() {
        let ps1Export = CommandSuggestionExportResultModel(
            suggestion_id: "s-1",
            shell: "ps1",
            filename: "scripts/win-build.ps1",
            script_content: "$ErrorActionPreference = 'Stop'\ndotnet build -c Release\n",
            atomic_command: CreateAtomicCommandPayloadModel(
                name: "win-build",
                description: "Windows build",
                risk_level: "controlled",
                command_template: "powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/win-build.ps1",
                params: [],
                target_tags: ["windows"]
            )
        )
        let psPanel = NSSavePanel()
        CommandSuggestionsBannerView.configureSavePanel(psPanel, for: ps1Export)
        XCTAssertEqual(psPanel.nameFieldStringValue, "win-build.ps1")
        XCTAssertTrue(psPanel.allowsOtherFileTypes)
        XCTAssertFalse(psPanel.isExtensionHidden)
        XCTAssertFalse(
            psPanel.allowedContentTypes.contains(.plainText),
            "NSSavePanel must never force .plainText (.txt) when saving .ps1 scripts"
        )

        let shExport = CommandSuggestionExportResultModel(
            suggestion_id: "s-2",
            shell: "sh",
            filename: "scripts/deploy.sh",
            script_content: "#!/usr/bin/env bash\nset -euo pipefail\n",
            atomic_command: CreateAtomicCommandPayloadModel(
                name: "deploy",
                description: "Deploy",
                risk_level: "controlled",
                command_template: "bash ./scripts/deploy.sh",
                params: [],
                target_tags: ["linux"]
            )
        )
        let shPanel = NSSavePanel()
        CommandSuggestionsBannerView.configureSavePanel(shPanel, for: shExport)
        XCTAssertEqual(shPanel.nameFieldStringValue, "deploy.sh")
        XCTAssertTrue(shPanel.allowsOtherFileTypes)
        XCTAssertFalse(shPanel.allowedContentTypes.contains(.plainText))
    }

    func testStoreSuggestionRpcLifecycleAndOffscreenBannerRendering() async throws {
        let store = AppStore()
        var recordedMethods: [String] = []
        let sugId = "11111111-1111-1111-1111-111111111111"
        var pendingAlive = true

        store.securityPolicyState.rpcInterceptor = { method, _ in
            recordedMethods.append(method)
            switch method {
            case "cmd.suggestion_list":
                let body = pendingAlive ? "[\(self.sampleSuggestionJson(id: sugId))]" : "[]"
                return Data(body.utf8)
            case "cmd.suggestion_export_script":
                let body = """
                {
                  "suggestion_id": "\(sugId)",
                  "shell": "sh",
                  "filename": "scripts/cmd-swift-build.sh",
                  "script_content": "#!/usr/bin/env bash\\nset -euo pipefail\\nswift build\\n",
                  "atomic_command": {
                    "name": "cmd-swift-build",
                    "description": "脚本封装",
                    "risk_level": "controlled",
                    "command_template": "bash ./scripts/cmd-swift-build.sh",
                    "params": [],
                    "target_tags": ["macos"]
                  }
                }
                """
                return Data(body.utf8)
            case "cmd.suggestion_accept":
                pendingAlive = false
                let body = """
                {
                  "suggestion": \(self.sampleSuggestionJson(id: sugId, status: "accepted")),
                  "command": {
                    "id": "22222222-2222-2222-2222-222222222222",
                    "name": "swift-release-build",
                    "description": "构建 Release",
                    "risk_level": "controlled",
                    "command_template": "swift build --configuration {{config}}",
                    "params": [{"name": "config", "description": "构建配置", "required": true, "default_value": "release"}],
                    "target_tags": ["macos"]
                  }
                }
                """
                return Data(body.utf8)
            case "cmd.suggestion_dismiss":
                pendingAlive = false
                return Data(self.sampleSuggestionJson(id: sugId, status: "dismissed").utf8)
            default:
                return Data("[]".utf8)
            }
        }

        await store.refreshCommandSuggestions()
        XCTAssertEqual(store.commandSuggestions.count, 1)
        XCTAssertEqual(store.commandSuggestions[0].suggested_name, "cmd-swift-build")

        // Render CommandSuggestionsBannerView & AiCommandsRegistryView offscreen to verify layout integrity
        let bannerHost = NSHostingView(rootView: CommandSuggestionsBannerView(store: store))
        bannerHost.frame = NSRect(x: 0, y: 0, width: 820, height: 260)
        bannerHost.layoutSubtreeIfNeeded()
        XCTAssertGreaterThan(bannerHost.fittingSize.height, 40)

        let registryHost = NSHostingView(rootView: AiCommandsRegistryView(store: store))
        registryHost.frame = NSRect(x: 0, y: 0, width: 920, height: 640)
        registryHost.layoutSubtreeIfNeeded()
        XCTAssertGreaterThan(registryHost.fittingSize.height, 40)

        // Export script RPC
        let exported = await store.exportCommandSuggestionScript(sugId)
        XCTAssertEqual(exported?.shell, "sh")
        XCTAssertEqual(exported?.filename, "scripts/cmd-swift-build.sh")

        // Accept RPC clears pending suggestion
        let err = await store.acceptCommandSuggestion(
            id: sugId,
            name: "swift-release-build",
            description: "构建 Release",
            riskLevel: "controlled",
            template: "swift build --configuration {{config}}",
            params: [AtomicParamSpecModel(name: "config", description: "构建配置", required: true, default_value: "release")],
            tags: ["macos"]
        )
        XCTAssertNil(err)
        XCTAssertTrue(store.commandSuggestions.isEmpty)
        XCTAssertTrue(recordedMethods.contains("cmd.suggestion_list"))
        XCTAssertTrue(recordedMethods.contains("cmd.suggestion_export_script"))
        XCTAssertTrue(recordedMethods.contains("cmd.suggestion_accept"))
    }

    func testHostProfileLivingDossierDecodingAndOverviewCardRendering() throws {
        // 1. Decode new Living Host Dossier fields
        let dossierJson = """
        {
          "purpose": "US ingress gateway",
          "architecture": "Nginx:443 SNI -> Caddy -> 3x-ui:2053",
          "hardware": "2 vCPU · 2GB RAM",
          "key_services": ["nginx", "caddy", "x-ui"],
          "cautions": ["Run nginx -t before reload"],
          "dossier_updated_at": "2026-12-23T09:00:00Z",
          "dossier_updated_by": "agent",
          "human_locked_fields": ["purpose"]
        }
        """
        let decoded = try JSONDecoder().decode(HostProfile.self, from: Data(dossierJson.utf8))
        XCTAssertEqual(decoded.purpose, "US ingress gateway")
        XCTAssertEqual(decoded.architecture, "Nginx:443 SNI -> Caddy -> 3x-ui:2053")
        XCTAssertEqual(decoded.dossier_updated_by, "agent")
        XCTAssertEqual(decoded.human_locked_fields, ["purpose"])

        // 2. Backwards-compatible decoding of legacy minimal HostProfile JSON
        let legacy = try JSONDecoder().decode(HostProfile.self, from: Data("{}".utf8))
        XCTAssertNil(legacy.architecture)
        XCTAssertNil(legacy.dossier_updated_by)
        XCTAssertTrue(legacy.human_locked_fields.isEmpty)

        // 3. Offscreen render HostProfileOverviewCard with architecture & AI source pill
        let store = AppStore()
        var host = TestFixtures.host(id: "host-vps-1", name: "us-vps-1")
        host.profile = decoded
        let cardHost = NSHostingView(rootView: HostProfileOverviewCard(store: store, host: host))
        cardHost.frame = NSRect(x: 0, y: 0, width: 720, height: 320)
        cardHost.layoutSubtreeIfNeeded()
        XCTAssertGreaterThan(cardHost.fittingSize.height, 80)
    }
}
