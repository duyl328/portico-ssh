import AppKit
import Foundation
import SwiftUI
import XCTest
@testable import PorticoApp

@MainActor
final class SecurityPolicyViewTests: XCTestCase {
    private func makeHost(
        id: String = "host-1",
        name: String = "prod-api",
        alias: String? = "papi"
    ) -> PorticoHost {
        PorticoHost(
            id: id,
            name: name,
            alias: alias,
            group: "core",
            tags: ["linux", "prod"],
            profile: HostProfile(purpose: "API gateway"),
            endpoints: [
                Endpoint(id: "ep-1", label: "LAN", address: "10.0.0.10", port: 22, priority: 0, locked: false)
            ],
            username: "ops",
            auth: AuthRef(type: "vault_secret", secret_id: "sec-1", path: nil),
            proxy_jump: nil,
            fingerprint: nil,
            probe_policy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: false, collect_gpu: false),
            created_at: "2026-12-22T00:00:00Z",
            updated_at: "2026-12-22T00:00:00Z"
        )
    }

    func testHostTierCompactCodesMatchBadgeSpec() {
        XCTAssertEqual(HostTier.dev.compactCode, "DEV")
        XCTAssertEqual(HostTier.staging.compactCode, "STG")
        XCTAssertEqual(HostTier.prod.compactCode, "PROD")
        XCTAssertEqual(HostTier.hardware.compactCode, "HW")
        XCTAssertEqual(HostTier.readOnly.compactCode, "RO")

        // Ensure every tier exposes a non-empty policy summary for tooltips & detail editor.
        for tier in HostTier.allCases {
            XCTAssertFalse(tier.shortPolicySummary.isEmpty)
        }
    }

    func testPathCountdownAndRuleValidatorsEnforceSafetyInvariants() {
        // Path validation
        XCTAssertEqual(HostSecurityPolicyValidator.validatePath("  /srv/app  "), .success("/srv/app"))
        XCTAssertEqual(HostSecurityPolicyValidator.validatePath("   "), .failure(.emptyPath))
        XCTAssertEqual(HostSecurityPolicyValidator.validatePath("/srv/\0bad"), .failure(.invalidPathNul))

        // Countdown parsing (matches Rust Core 1..=60s clamp)
        XCTAssertEqual(HostSecurityPolicyValidator.parseCountdownSecs(""), .success(nil))
        XCTAssertEqual(HostSecurityPolicyValidator.parseCountdownSecs("1"), .success(1))
        XCTAssertEqual(HostSecurityPolicyValidator.parseCountdownSecs("15"), .success(15))
        XCTAssertEqual(HostSecurityPolicyValidator.parseCountdownSecs("60"), .success(60))
        XCTAssertEqual(HostSecurityPolicyValidator.parseCountdownSecs("0"), .failure(.invalidCountdown("0")))
        XCTAssertEqual(HostSecurityPolicyValidator.parseCountdownSecs("61"), .failure(.invalidCountdown("61")))
        XCTAssertEqual(HostSecurityPolicyValidator.parseCountdownSecs("120"), .failure(.invalidCountdown("120")))
        XCTAssertEqual(HostSecurityPolicyValidator.parseCountdownSecs("abc"), .failure(.invalidCountdown("abc")))

        // L3 high-risk rules NEVER allow silent allow or countdown auto-approval.
        let highRiskEffects = HostSecurityPolicyValidator.allowedEffects(forRisk: "high_risk")
        XCTAssertFalse(highRiskEffects.contains(.allow))
        XCTAssertFalse(highRiskEffects.contains(.countdownAuto))
        XCTAssertTrue(highRiskEffects.contains(.deny))
        XCTAssertEqual(
            HostSecurityPolicyValidator.validateRule(pattern: "reboot", riskLevel: "high_risk", effect: .allow),
            .failure(.highRiskAutoAllowForbidden)
        )
        XCTAssertEqual(
            HostSecurityPolicyValidator.validateRule(pattern: "reboot", riskLevel: "high_risk", effect: .countdownAuto),
            .failure(.highRiskAutoAllowForbidden)
        )
        XCTAssertEqual(
            HostSecurityPolicyValidator.validateRule(pattern: "  reboot  ", riskLevel: "high_risk", effect: .deny),
            .success("reboot")
        )
    }

    func testBastionStepValidatorRejectsPlaintextSecretsOtpAndOverflowWithoutLeakingValues() {
        let validSteps = [
            BastionStep(expect: "Select target:", send: "2", send_newline: true, timeout_ms: 8_000),
            BastionStep(expect: "Opt>", send: "prod-web-01", send_newline: true, timeout_ms: 10_000)
        ]
        XCTAssertEqual(HostSecurityPolicyValidator.validateBastionSteps(validSteps), .success(validSteps))

        // Secret in send payload must be rejected and error message must NEVER echo the secret.
        let secretSend = [
            BastionStep(expect: "Menu>", send: "password=SuperSecretValue999", send_newline: true, timeout_ms: 5_000)
        ]
        let sendResult = HostSecurityPolicyValidator.validateBastionSteps(secretSend)
        XCTAssertEqual(sendResult, .failure(.bastionSecretForbidden(stepIndex: 1)))
        if case .failure(let err) = sendResult {
            XCTAssertFalse(err.localizedDescription.contains("SuperSecretValue999"))
        }

        // OTP prompt in expect must also be rejected.
        let otpExpect = [
            BastionStep(expect: "Enter Verification Code:", send: "123456", send_newline: true, timeout_ms: 5_000)
        ]
        XCTAssertEqual(
            HostSecurityPolicyValidator.validateBastionSteps(otpExpect),
            .failure(.bastionSecretForbidden(stepIndex: 1))
        )

        // > 20 steps rejected.
        let tooMany = (0..<21).map { BastionStep(expect: "step-\($0)>", send: "\($0)") }
        XCTAssertEqual(
            HostSecurityPolicyValidator.validateBastionSteps(tooMany),
            .failure(.tooManyBastionSteps(21))
        )
    }

    func testHostScopedRuleFilteringMatchesByNameIdAndAliasOnly() {
        let host = makeHost(id: "uuid-prod", name: "prod-api", alias: "papi")
        let rules = [
            ExtendedPolicyRuleModel(id: "r1", pattern: "global-cmd", risk_level: "controlled", scope: .global, effect: .ask),
            ExtendedPolicyRuleModel(id: "r2", pattern: "tier-cmd", risk_level: "high_risk", scope: .tier(.prod), effect: .deny),
            ExtendedPolicyRuleModel(id: "r3", pattern: "docker compose restart", risk_level: "controlled", scope: .host("prod-api"), effect: .allow),
            ExtendedPolicyRuleModel(id: "r4", pattern: "reset_motor", risk_level: "high_risk", scope: .host("uuid-prod"), effect: .deny),
            ExtendedPolicyRuleModel(id: "r5", pattern: "tail -f", risk_level: "read_only", scope: .host("papi"), effect: .allow),
            ExtendedPolicyRuleModel(id: "r6", pattern: "other-cmd", risk_level: "high_risk", scope: .host("staging-01"), effect: .deny)
        ]

        let scoped = HostSecurityPolicyValidator.hostScopedRules(from: rules, for: host)
        XCTAssertEqual(scoped.map(\.id), ["r3", "r4", "r5"])
    }

    func testDraftChangeDetectionAndStoreRpcPersistenceForPolicyBastionRulesAndSudoVault() async throws {
        let store = AppStore()
        let host = makeHost(id: "h-prod", name: "prod-api")
        store.hosts = [host]

        let initialMeta = HostSecurityMetadata(
            id: host.id,
            tier: .dev,
            transport_mode: .exec,
            security_policy: HostSecurityPolicy()
        )
        store.securityPolicyState.hostSecurityById[host.id] = initialMeta

        var draft = HostSecurityPolicyDraft(from: initialMeta)
        XCTAssertFalse(draft.hasAnyChanges(comparedTo: initialMeta))

        draft.tier = .prod
        draft.allowedWritePaths = ["/srv/app"]
        draft.denyPaths = ["/srv/app/.env"]
        draft.touchIdSudoEnabled = true
        draft.isBastionMode = true
        draft.bastionReadyPrompt = "$ "
        draft.bastionSteps = [BastionStepDraft(expect: "Select target:", send: "2", sendNewline: true, timeoutMsText: "8000")]
        XCTAssertTrue(draft.hasPolicyChanges(comparedTo: initialMeta))
        XCTAssertTrue(draft.hasTransportChanges(comparedTo: initialMeta))

        var recordedMethods: [String] = []
        var storedRules: [ExtendedPolicyRuleModel] = []
        var latestMeta = initialMeta
        let encoder = JSONEncoder()

        store.securityPolicyState.rpcInterceptor = { method, params in
            recordedMethods.append(method)
            if !params.isEmpty {
                XCTAssertTrue(
                    JSONSerialization.isValidJSONObject(params),
                    "RPC params for \(method) must be a valid JSONSerialization object"
                )
                _ = try JSONSerialization.data(withJSONObject: params, options: [])
            }
            switch method {
            case "host.security_policy.set":
                let tierRaw = params["tier"] as? String ?? latestMeta.tier.rawValue
                let allowed = params["allowed_write_paths"] as? [String] ?? latestMeta.security_policy.allowed_write_paths
                let denied = params["deny_paths"] as? [String] ?? latestMeta.security_policy.deny_paths
                let touchId = params["touch_id_sudo_enabled"] as? Bool ?? latestMeta.security_policy.touch_id_sudo_enabled
                let nextCountdown: UInt64?
                if let rawCountdown = params["countdown_secs"] {
                    if rawCountdown is NSNull {
                        nextCountdown = nil
                    } else if let u = rawCountdown as? UInt64 {
                        nextCountdown = u
                    } else if let n = rawCountdown as? NSNumber {
                        nextCountdown = n.uint64Value
                    } else {
                        nextCountdown = latestMeta.security_policy.countdown_secs
                    }
                } else {
                    nextCountdown = latestMeta.security_policy.countdown_secs
                }
                latestMeta = HostSecurityMetadata(
                    id: host.id,
                    tier: HostTier(rawValue: tierRaw) ?? .dev,
                    transport_mode: latestMeta.transport_mode,
                    security_policy: HostSecurityPolicy(
                        allowed_write_paths: allowed,
                        deny_paths: denied,
                        touch_id_sudo_enabled: touchId,
                        countdown_secs: nextCountdown
                    )
                )
                return try encoder.encode(latestMeta)
            case "host.update":
                let tmDict = try XCTUnwrap(params["transport_mode"] as? [String: Any])
                let tmData = try JSONSerialization.data(withJSONObject: tmDict)
                let decodedMode = try JSONDecoder().decode(TransportMode.self, from: tmData)
                latestMeta = HostSecurityMetadata(
                    id: host.id,
                    tier: latestMeta.tier,
                    transport_mode: decodedMode,
                    security_policy: latestMeta.security_policy
                )
                return try encoder.encode(latestMeta)
            case "cmd.policy_add":
                let pattern = try XCTUnwrap(params["pattern"] as? String)
                let risk = try XCTUnwrap(params["risk_level"] as? String)
                let scopeDict = try XCTUnwrap(params["scope"] as? [String: Any])
                let scopeData = try JSONSerialization.data(withJSONObject: scopeDict)
                let scope = try JSONDecoder().decode(PolicyScope.self, from: scopeData)
                let effect = (params["effect"] as? String).flatMap(PolicyEffect.init(rawValue:))
                let rule = ExtendedPolicyRuleModel(
                    id: "rule-\(storedRules.count + 1)",
                    pattern: pattern,
                    risk_level: risk,
                    reason: params["reason"] as? String,
                    scope: scope,
                    effect: effect
                )
                storedRules.append(rule)
                return try encoder.encode(rule)
            case "cmd.policy_list":
                return try encoder.encode(storedRules)
            case "cmd.policy_remove":
                let id = try XCTUnwrap(params["id"] as? String)
                let removed = try XCTUnwrap(storedRules.first(where: { $0.id == id }))
                storedRules.removeAll { $0.id == id }
                return try encoder.encode(removed)
            case "host.sudo_credential.set":
                return try encoder.encode(
                    SudoCredentialStatusModel(
                        host_id: host.id,
                        host_name: host.name,
                        touch_id_sudo_enabled: latestMeta.security_policy.touch_id_sudo_enabled,
                        has_stored_password: true
                    )
                )
            case "host.sudo_credential.delete":
                return try JSONSerialization.data(withJSONObject: ["ok": true, "host_id": host.id, "deleted": true])
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        // 1. Persist HostTier, paths, Touch ID sudo toggle & countdownSecs: .some(nil) (DEV/PROD/clear STG).
        let updatedPolicy = try await store.updateHostSecurityPolicy(
            host: host.id,
            tier: draft.tier,
            allowedWritePaths: draft.allowedWritePaths,
            denyPaths: draft.denyPaths,
            touchIdSudoEnabled: draft.touchIdSudoEnabled,
            countdownSecs: .some(nil)
        )
        XCTAssertEqual(updatedPolicy.tier, .prod)
        XCTAssertEqual(updatedPolicy.security_policy.allowed_write_paths, ["/srv/app"])
        XCTAssertEqual(updatedPolicy.security_policy.deny_paths, ["/srv/app/.env"])
        XCTAssertTrue(updatedPolicy.security_policy.touch_id_sudo_enabled)
        XCTAssertNil(updatedPolicy.security_policy.countdown_secs)

        // 1b. Setting explicit STG countdown (25s) and clearing it back to nil via .some(nil)
        // must both produce valid JSONSerialization payloads (NSNull instead of _SwiftValue).
        let withCountdown = try await store.updateHostSecurityPolicy(
            host: host.id,
            tier: .staging,
            countdownSecs: .some(25)
        )
        XCTAssertEqual(withCountdown.security_policy.countdown_secs, 25)

        let clearedCountdown = try await store.updateHostSecurityPolicy(
            host: host.id,
            tier: .prod,
            countdownSecs: .some(nil)
        )
        XCTAssertEqual(clearedCountdown.tier, .prod)
        XCTAssertNil(clearedCountdown.security_policy.countdown_secs)

        // 2. Persist BastionShell transport mode via host.update.
        let updatedTransport = try await store.updateHostTransportMode(
            host: host.id,
            transportMode: draft.toTransportMode()
        )
        XCTAssertEqual(
            updatedTransport.transport_mode,
            .bastionShell(
                steps: [BastionStep(expect: "Select target:", send: "2", send_newline: true, timeout_ms: 8_000)],
                readyPrompt: "$ "
            )
        )

        // 3. Reject secret-containing BastionShell before issuing any RPC.
        let callCountBeforeInvalid = recordedMethods.count
        do {
            _ = try await store.updateHostTransportMode(
                host: host.id,
                transportMode: .bastionShell(
                    steps: [BastionStep(expect: "Password:", send: "secret123")],
                    readyPrompt: nil
                )
            )
            XCTFail("Expected invalid bastion step with password to throw")
        } catch let err as HostSecurityValidationError {
            XCTAssertEqual(err, .bastionSecretForbidden(stepIndex: 1))
            XCTAssertEqual(recordedMethods.count, callCountBeforeInvalid)
        }

        // 4. Add & remove per-host scoped command rule.
        let addedRule = try await store.addScopedPolicyRule(
            pattern: "systemctl reload api",
            riskLevel: "controlled",
            reason: "allow hot reload",
            scope: .host(host.name),
            effect: .allow
        )
        XCTAssertEqual(addedRule.scope, .host(host.name))
        XCTAssertEqual(addedRule.effect, .allow)
        XCTAssertEqual(
            HostSecurityPolicyValidator.hostScopedRules(from: store.securityPolicyState.extendedPolicyRules, for: host).count,
            1
        )

        try await store.removeScopedPolicyRule(id: addedRule.id)
        XCTAssertTrue(
            HostSecurityPolicyValidator.hostScopedRules(from: store.securityPolicyState.extendedPolicyRules, for: host).isEmpty
        )

        // 5. Store & delete per-host sudo password in Vault.
        let statusAfterSet = try await store.setSudoCredential(for: host.id, password: "vault-only-password")
        XCTAssertTrue(statusAfterSet.has_stored_password)
        XCTAssertEqual(store.securityPolicyState.sudoCredentialStatuses[host.id]?.has_stored_password, true)

        try await store.deleteSudoCredential(for: host.id)
        XCTAssertNil(store.securityPolicyState.sudoCredentialStatuses[host.id])
    }

    func testStatusGridViewAndCardsPropagateHostTierBadgesAcrossCardAndListModes() async throws {
        let store = AppStore()
        let nav = WindowNavigationState()
        let hosts: [(PorticoHost, HostTier)] = [
            (makeHost(id: "h-dev", name: "dev-box", alias: nil), .dev),
            (makeHost(id: "h-stg", name: "stg-box", alias: nil), .staging),
            (makeHost(id: "h-prod", name: "prod-box", alias: nil), .prod),
            (makeHost(id: "h-hw", name: "jetson-orin", alias: nil), .hardware),
            (makeHost(id: "h-ro", name: "audit-ro", alias: nil), .readOnly)
        ]
        store.hosts = hosts.map(\.0)

        let payload: [[String: Any]] = hosts.map { host, tier in
            [
                "id": host.id,
                "tier": tier.rawValue,
                "transport_mode": ["type": "exec"],
                "security_policy": [
                    "allowed_write_paths": [],
                    "deny_paths": [],
                    "touch_id_sudo_enabled": false
                ]
            ]
        }
        store.securityPolicyState.rpcInterceptor = { method, _ in
            guard method == "host.list" else {
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
            return try JSONSerialization.data(withJSONObject: payload)
        }

        await store.refreshHostSecurityMetadata()

        for (host, expectedTier) in hosts {
            let resolved = store.hostTier(for: host.id)
            XCTAssertEqual(resolved, expectedTier)

            let card = StatusHostCard(
                host: host,
                tier: resolved,
                snapshot: nil,
                isProbing: false,
                onSelect: {},
                onOpenFiles: {},
                onOpenFilesNewWindow: {},
                onConnect: {},
                onExternalConnect: {},
                onProbe: {},
                onEnrollKey: {},
                onEdit: {},
                onCopyAddress: {},
                onCopySshCommand: {},
                onRemove: {}
            )
            XCTAssertEqual(card.tier, expectedTier)
            XCTAssertEqual(card.tier.compactCode, expectedTier.compactCode)
        }

        // Verify both Card and List modes of StatusGridView host cleanly with populated tiers.
        store.hostsDisplayMode = .card
        let cardHostView = NSHostingView(rootView: StatusGridView(store: store, nav: nav))
        cardHostView.frame = NSRect(x: 0, y: 0, width: 960, height: 640)
        cardHostView.layoutSubtreeIfNeeded()
        XCTAssertGreaterThan(cardHostView.fittingSize.height, 0)

        store.hostsDisplayMode = .list
        let listHostView = NSHostingView(rootView: StatusGridView(store: store, nav: nav))
        listHostView.frame = NSRect(x: 0, y: 0, width: 960, height: 640)
        listHostView.layoutSubtreeIfNeeded()
        XCTAssertGreaterThan(listHostView.fittingSize.height, 0)
    }

    func testHostDetailViewStaysWithinLineBudget() throws {
        let testFileUrl = URL(fileURLWithPath: #filePath)
        let macosRoot = testFileUrl
            .deletingLastPathComponent() // PorticoAppTests
            .deletingLastPathComponent() // Tests
            .deletingLastPathComponent() // apps/macos
        let viewsDir = macosRoot.appendingPathComponent("Sources/PorticoApp/Views")

        let hostDetailLines = try String(contentsOf: viewsDir.appendingPathComponent("HostDetailView.swift"), encoding: .utf8)
            .split(omittingEmptySubsequences: false, whereSeparator: \.isNewline).count
        XCTAssertLessThanOrEqual(hostDetailLines, 1050, "HostDetailView.swift must stay <= 1050 lines")

        let overviewLines = try String(contentsOf: viewsDir.appendingPathComponent("HostDetailOverviewSections.swift"), encoding: .utf8)
            .split(omittingEmptySubsequences: false, whereSeparator: \.isNewline).count
        XCTAssertLessThanOrEqual(overviewLines, 800, "HostDetailOverviewSections.swift should remain concise")

        let policySectionLines = try String(contentsOf: viewsDir.appendingPathComponent("HostSecurityPolicySection.swift"), encoding: .utf8)
            .split(omittingEmptySubsequences: false, whereSeparator: \.isNewline).count
        XCTAssertLessThanOrEqual(policySectionLines, 600, "HostSecurityPolicySection.swift should remain concise")

        let policySheetLines = try String(contentsOf: viewsDir.appendingPathComponent("HostSecurityPolicySheet.swift"), encoding: .utf8)
            .split(omittingEmptySubsequences: false, whereSeparator: \.isNewline).count
        XCTAssertLessThanOrEqual(policySheetLines, 600, "HostSecurityPolicySheet.swift should remain concise")
    }

    @MainActor
    func testPlanASecurityPolicySectionAndSheetRenderCleanly() throws {
        let store = AppStore()
        store.securityPolicyState.rpcInterceptor = { method, _ in
            throw DaemonError.rpcError(code: "test_offline", message: method)
        }
        let host = makeHost(id: "host-plan-a", name: "prod-web-01")
        store.hosts = [host]
        store.securityPolicyState.hostSecurityById[host.id] = HostSecurityMetadata(
            id: host.id,
            tier: .readOnly,
            transport_mode: .exec,
            security_policy: HostSecurityPolicy(
                allowed_write_paths: ["/srv/app"],
                deny_paths: ["/srv/app/.env"],
                touch_id_sudo_enabled: false
            )
        )
        store.securityPolicyState.extendedPolicyRules = [
            ExtendedPolicyRuleModel(
                id: "rule-1",
                pattern: "docker compose restart",
                risk_level: "controlled",
                reason: "审批自动记住",
                scope: .host("prod-web-01"),
                effect: .allow
            )
        ]

        let wideCard = HostSecurityPolicySection(store: store, host: host, compact: false)
        let compactCard = HostSecurityPolicySection(store: store, host: host, compact: true)

        var draft = HostSecurityPolicyDraft(from: store.hostSecurityMetadata(for: host.id))
        draft.tier = .prod
        draft.touchIdSudoEnabled = true
        var validationError: String?
        var isSaving = false
        let sheet = HostSecurityPolicySheet(
            store: store,
            host: host,
            draft: Binding(get: { draft }, set: { draft = $0 }),
            validationError: Binding(get: { validationError }, set: { validationError = $0 }),
            isSavingPolicy: Binding(get: { isSaving }, set: { isSaving = $0 }),
            onSavePolicy: { _ in }
        )

        let widePng = try renderPolicySnapshotPng(wideCard.padding(16).background(PorticoTheme.workspaceBg), size: NSSize(width: 780, height: 118))
        let compactPng = try renderPolicySnapshotPng(compactCard.padding(12).background(PorticoTheme.workspaceBg), size: NSSize(width: 340, height: 146))
        let sheetPng = try renderPolicySnapshotPng(sheet, size: NSSize(width: 520, height: 540))

        XCTAssertGreaterThan(widePng.count, 500)
        XCTAssertGreaterThan(compactPng.count, 500)
        XCTAssertGreaterThan(sheetPng.count, 1000)

        if let outDir = ProcessInfo.processInfo.environment["PORTICO_POLICY_SNAPSHOT_DIR"], !outDir.isEmpty {
            let dirUrl = URL(fileURLWithPath: outDir, isDirectory: true)
            try FileManager.default.createDirectory(at: dirUrl, withIntermediateDirectories: true)
            try widePng.write(to: dirUrl.appendingPathComponent("plan_a_wide.png"))
            try compactPng.write(to: dirUrl.appendingPathComponent("plan_a_compact.png"))
            try sheetPng.write(to: dirUrl.appendingPathComponent("plan_a_sheet.png"))
        }
    }

    @MainActor
    private func renderPolicySnapshotPng<V: View>(_ view: V, size: NSSize) throws -> Data {
        let app = NSApplication.shared
        app.setActivationPolicy(.prohibited)

        let root = view
            .environment(\.colorScheme, .light)
            .frame(width: size.width, height: size.height)
        let hosting = NSHostingView(rootView: root)
        hosting.appearance = NSAppearance(named: .aqua)
        hosting.frame = NSRect(origin: .zero, size: size)

        let window = NSWindow(
            contentRect: NSRect(origin: NSPoint(x: -10000, y: -10000), size: size),
            styleMask: [.borderless],
            backing: .buffered,
            defer: false
        )
        window.appearance = NSAppearance(named: .aqua)
        window.backgroundColor = .clear
        window.isOpaque = false
        window.contentView = hosting
        window.displayIfNeeded()

        hosting.layoutSubtreeIfNeeded()
        RunLoop.current.run(until: Date().addingTimeInterval(0.08))
        hosting.layoutSubtreeIfNeeded()

        let scale: CGFloat = 2.0
        guard let rep = NSBitmapImageRep(
            bitmapDataPlanes: nil,
            pixelsWide: Int(size.width * scale),
            pixelsHigh: Int(size.height * scale),
            bitsPerSample: 8,
            samplesPerPixel: 4,
            hasAlpha: true,
            isPlanar: false,
            colorSpaceName: .deviceRGB,
            bytesPerRow: 0,
            bitsPerPixel: 0
        ) else {
            throw NSError(domain: "SecurityPolicyViewTests", code: 1)
        }
        rep.size = size
        hosting.cacheDisplay(in: hosting.bounds, to: rep)
        guard let png = rep.representation(using: .png, properties: [:]) else {
            throw NSError(domain: "SecurityPolicyViewTests", code: 2)
        }
        window.orderOut(nil)
        return png
    }
}
