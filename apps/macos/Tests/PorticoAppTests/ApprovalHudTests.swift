import AppKit
import Foundation
import SwiftUI
import XCTest
@testable import PorticoApp

private final class HudMockTouchIdAuthenticator: TouchIdAuthenticating {
    var stubDescriptor = TouchIdDescriptor(
        icon: "touchid",
        shortLabel: "Touch ID 批准",
        methodLabel: "Touch ID",
        isBiometricAvailable: true
    )
    var nextResult: TouchIdAuthResult = .authenticated(method: .biometrics)
    private(set) var callCount = 0
    private(set) var lastReason: String?

    func descriptor() -> TouchIdDescriptor {
        stubDescriptor
    }

    func authenticate(reason: String, allowDeviceOwnerFallback: Bool) async -> TouchIdAuthResult {
        callCount += 1
        lastReason = reason
        return nextResult
    }
}

@MainActor
final class ApprovalHudTests: XCTestCase {
    override func tearDown() {
        AiApprovalWindowController.shared.resetForTesting()
        super.tearDown()
    }

    private func makeHost(id: String, name: String) -> PorticoHost {
        PorticoHost(
            id: id,
            name: name,
            alias: nil,
            group: nil,
            tags: [],
            profile: HostProfile(),
            endpoints: [
                Endpoint(
                    id: "ep-\(id)",
                    label: "LAN",
                    address: "10.10.0.10",
                    port: 22,
                    priority: 0,
                    locked: false
                )
            ],
            username: "ops",
            auth: AuthRef(type: "agent_or_default", secret_id: nil, path: nil),
            proxy_jump: nil,
            fingerprint: nil,
            probe_policy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: false, collect_gpu: false),
            created_at: "2026-12-22T08:00:00Z",
            updated_at: "2026-12-22T08:00:00Z"
        )
    }

    // MARK: - 1. Host Security Tier Color & Badge Mapping

    func testHostTierBadgesCoverAllFiveSecurityTiers() {
        let expected: [(HostTier, String)] = [
            (.dev, "DEV"),
            (.staging, "STAGING"),
            (.prod, "PROD"),
            (.hardware, "HW"),
            (.readOnly, "RO")
        ]

        var seenIcons = Set<String>()
        for (tier, shortLabel) in expected {
            let style = HostTierBadgeStyle.style(for: tier)
            XCTAssertEqual(style.tier, tier)
            XCTAssertEqual(style.shortLabel, shortLabel)
            XCTAssertFalse(style.fullLabel.isEmpty)
            XCTAssertFalse(style.icon.isEmpty)
            seenIcons.insert(style.icon)
        }
        XCTAssertEqual(seenIcons.count, 5, "Each host tier must have a distinct semantic icon")
    }

    // MARK: - 2. Countdown State Machine

    func testCountdownStateMachineProgressExpirationAndCancellation() throws {
        let start = try XCTUnwrap(SecurityPolicyDateParser.parse("2026-12-22T08:00:00Z"))
        let record = ExtendedApprovalRecord(
            id: "cd-1",
            host_name: "staging-api",
            command: "systemctl reload nginx",
            risk: "controlled",
            reason: "staging L2 reload",
            host_cautions: ["Reloads active edge workers"],
            source: "mcp",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .staging,
            effect: .countdownAuto,
            countdown_secs: 10,
            matched_rule: "staging_l2_countdown"
        )

        var machine = ApprovalCountdownStateMachine(record: record, now: start)
        XCTAssertTrue(machine.isAllowed)
        XCTAssertTrue(machine.phase.isRunning)
        XCTAssertEqual(machine.phase.displayRemainingSeconds, 10)
        XCTAssertEqual(machine.phase.progressFraction, 1.0, accuracy: 0.001)

        // Smooth fractional tick at 2.5s elapsed -> 7.5s remaining -> 0.75 progress, display 8s.
        let t2_5 = start.addingTimeInterval(2.5)
        let p2_5 = machine.tick(now: t2_5)
        XCTAssertTrue(p2_5.isRunning)
        XCTAssertEqual(p2_5.displayRemainingSeconds, 8)
        XCTAssertEqual(p2_5.progressFraction, 0.75, accuracy: 0.001)

        // Smooth fractional tick at 9.8s elapsed -> 0.2s remaining -> display 1s.
        let t9_8 = start.addingTimeInterval(9.8)
        let p9_8 = machine.tick(now: t9_8)
        XCTAssertTrue(p9_8.isRunning)
        XCTAssertEqual(p9_8.displayRemainingSeconds, 1)
        XCTAssertEqual(p9_8.progressFraction, 0.02, accuracy: 0.005)

        // Expiration at 10.0s.
        let t10 = start.addingTimeInterval(10.0)
        XCTAssertEqual(machine.tick(now: t10), .expired)
        XCTAssertEqual(machine.phase.displayRemainingSeconds, 0)
        XCTAssertEqual(machine.phase.progressFraction, 0.0, accuracy: 0.001)

        // 1-second cancel immediately freezes into `.cancelled` even if ticked again.
        var cancellable = ApprovalCountdownStateMachine(record: record, now: t2_5)
        XCTAssertTrue(cancellable.phase.isRunning)
        cancellable.cancel()
        XCTAssertEqual(cancellable.phase, .cancelled)
        XCTAssertEqual(cancellable.tick(now: t9_8), .cancelled)
        XCTAssertEqual(cancellable.tick(now: t10), .cancelled)
    }

    func testCountdownStateMachineForbidsHighRiskSudoAndReadOnly() throws {
        let now = try XCTUnwrap(SecurityPolicyDateParser.parse("2026-12-22T08:00:02Z"))

        let l3Forced = ExtendedApprovalRecord(
            id: "cd-l3",
            host_name: "staging-01",
            command: "rm -rf /var/lib/app",
            risk: "high_risk",
            reason: "destructive",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .staging,
            effect: .countdownAuto,
            countdown_secs: 15
        )
        let l3Machine = ApprovalCountdownStateMachine(record: l3Forced, now: now)
        XCTAssertFalse(l3Machine.isAllowed)
        XCTAssertEqual(l3Machine.phase, .disabled)

        let sudoForced = ExtendedApprovalRecord(
            id: "cd-sudo",
            host_name: "staging-01",
            command: "sudo systemctl restart postgresql",
            risk: "controlled",
            reason: "sudo",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .staging,
            effect: .countdownAuto,
            countdown_secs: 15
        )
        let sudoMachine = ApprovalCountdownStateMachine(record: sudoForced, now: now)
        XCTAssertFalse(sudoMachine.isAllowed)
        XCTAssertEqual(sudoMachine.phase, .disabled)

        let roForced = ExtendedApprovalRecord(
            id: "cd-ro",
            host_name: "ro-monitor",
            command: "touch /tmp/ping",
            risk: "controlled",
            reason: "ro write",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .readOnly,
            effect: .countdownAuto,
            countdown_secs: 10
        )
        let roMachine = ApprovalCountdownStateMachine(record: roForced, now: now)
        XCTAssertFalse(roMachine.isAllowed)
        XCTAssertEqual(roMachine.phase, .disabled)

        let zeroSecs = ExtendedApprovalRecord(
            id: "cd-zero",
            host_name: "staging-01",
            command: "npm run build",
            risk: "controlled",
            reason: "zero",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .staging,
            effect: .countdownAuto,
            countdown_secs: 0
        )
        let zeroMachine = ApprovalCountdownStateMachine(record: zeroSecs, now: now)
        XCTAssertFalse(zeroMachine.isAllowed)
        XCTAssertEqual(zeroMachine.phase, .disabled)
    }

    // MARK: - 3. Action Visibility Matrix (L3 / sudo Invariants)

    func testApprovalHudActionVisibilityEnforcesL3SudoJitAndTouchIdInvariants() {
        // Case A: Staging L2 CountdownAuto -> shows countdown + 1s cancel + handover, NO JIT, NO Touch ID sudo.
        let stagingCountdown = ExtendedApprovalRecord(
            id: "vis-1",
            host_name: "staging-01",
            command: "docker compose restart web",
            risk: "controlled",
            reason: "staging L2",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .staging,
            effect: .countdownAuto,
            countdown_secs: 12
        )
        let specA = ApprovalHudActionSpec.resolve(
            record: stagingCountdown,
            hostTouchIdSudoEnabled: false,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertTrue(specA.showCountdownBar)
        XCTAssertTrue(specA.showCancelCountdownButton)
        XCTAssertTrue(specA.showSecondaryHandoverButton)
        XCTAssertFalse(specA.showJit15mButton)
        XCTAssertFalse(specA.showTouchIdSudoButton)
        XCTAssertEqual(specA.primaryAction, .approveNow(requiresGlobalBiometric: false))

        // Case B: Prod L2 Ask (non-sudo) -> shows 15m JIT button, NO countdown, NO Touch ID sudo.
        let prodL2Ask = ExtendedApprovalRecord(
            id: "vis-2",
            host_name: "prod-web",
            command: "systemctl reload nginx",
            risk: "controlled",
            reason: "prod L2 ask",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .prod,
            effect: .ask
        )
        let specB = ApprovalHudActionSpec.resolve(
            record: prodL2Ask,
            hostTouchIdSudoEnabled: true,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertFalse(specB.showCountdownBar)
        XCTAssertTrue(specB.showJit15mButton)
        XCTAssertEqual(specB.jitButtonTitle, "15 分钟免批")
        XCTAssertFalse(specB.showTouchIdSudoButton)
        XCTAssertEqual(specB.primaryAction, .approveNow(requiresGlobalBiometric: false))

        // Case C: L3 HighRisk Ask (even if someone forces countdownAuto) -> NEVER shows countdown or JIT.
        let l3Ask = ExtendedApprovalRecord(
            id: "vis-3",
            host_name: "prod-db",
            command: "reboot",
            risk: "high_risk",
            reason: "reboot prod",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .prod,
            effect: .ask
        )
        let specC = ApprovalHudActionSpec.resolve(
            record: l3Ask,
            hostTouchIdSudoEnabled: true,
            hasMatchedHost: true,
            globalBiometricRequired: true
        )
        XCTAssertFalse(specC.showCountdownBar)
        XCTAssertFalse(specC.showCancelCountdownButton)
        XCTAssertFalse(specC.showJit15mButton, "L3 HighRisk MUST NEVER display the 15m JIT button")
        XCTAssertFalse(specC.showTouchIdSudoButton)
        XCTAssertEqual(specC.primaryAction, .approveNow(requiresGlobalBiometric: true))

        let l3ForcedCountdown = ExtendedApprovalRecord(
            id: "vis-3b",
            host_name: "staging-01",
            command: "mkfs.ext4 /dev/sdb",
            risk: "high_risk",
            reason: "format disk",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .staging,
            effect: .countdownAuto,
            countdown_secs: 10
        )
        let specC2 = ApprovalHudActionSpec.resolve(
            record: l3ForcedCountdown,
            hostTouchIdSudoEnabled: false,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertFalse(specC2.showCountdownBar, "L3 HighRisk MUST NEVER display a countdown bar")
        XCTAssertFalse(specC2.showJit15mButton, "L3 HighRisk MUST NEVER display JIT")

        // Case D: sudo + host Touch ID enabled -> primary action is Touch ID sudo; NEVER countdown or JIT.
        let sudoTouchId = ExtendedApprovalRecord(
            id: "vis-4",
            host_name: "prod-api",
            command: "sudo systemctl restart nginx",
            risk: "controlled",
            reason: "sudo ask",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .prod,
            effect: .ask,
            requires_touch_id: true
        )
        let specD = ApprovalHudActionSpec.resolve(
            record: sudoTouchId,
            hostTouchIdSudoEnabled: true,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertFalse(specD.showCountdownBar, "sudo MUST NEVER display a countdown bar")
        XCTAssertFalse(specD.showJit15mButton, "sudo MUST NEVER display the 15m JIT button")
        XCTAssertTrue(specD.showTouchIdSudoButton)
        XCTAssertEqual(specD.primaryAction, .touchIdSudo)
        XCTAssertEqual(specD.touchIdPrimaryTitle, "指纹批准执行")
        XCTAssertTrue(specD.showSecondaryHandoverButton)

        // Case E: sudo + host Touch ID disabled -> shows inline password box + primary inlineSudoPassword, NO Touch ID/JIT/countdown.
        let specE = ApprovalHudActionSpec.resolve(
            record: sudoTouchId,
            hostTouchIdSudoEnabled: false,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertFalse(specE.showCountdownBar)
        XCTAssertFalse(specE.showJit15mButton)
        XCTAssertFalse(specE.showTouchIdSudoButton)
        XCTAssertTrue(specE.showInlineSudoPasswordBox)
        XCTAssertEqual(specE.primaryAction, .inlineSudoPassword)
        XCTAssertTrue(specE.showSecondaryHandoverButton)
        XCTAssertTrue(FloatingHudPanelPolicy.approvalCardWithInput.canBecomeKey)
        XCTAssertTrue(FloatingHudPanelPolicy.approvalCardWithInput.becomesKeyOnlyIfNeeded)

        // Case F: Hardware L3 HandoverOnly -> primary action is terminal handover, NO JIT/countdown/Touch ID.
        let hwHandover = ExtendedApprovalRecord(
            id: "vis-5",
            host_name: "robot-orin",
            command: "ros2 launch arm_control move.py",
            risk: "high_risk",
            reason: "hardware actuator",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .hardware,
            effect: .handoverOnly
        )
        let specF = ApprovalHudActionSpec.resolve(
            record: hwHandover,
            hostTouchIdSudoEnabled: true,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertFalse(specF.showCountdownBar)
        XCTAssertFalse(specF.showJit15mButton)
        XCTAssertFalse(specF.showTouchIdSudoButton)
        XCTAssertEqual(specF.primaryAction, .handoverTerminal)
        XCTAssertFalse(specF.showSecondaryHandoverButton)

        // Case G: ReadOnly host -> NO countdown, NO JIT, NO Touch ID sudo even when sudo flag is set.
        let roSudo = ExtendedApprovalRecord(
            id: "vis-6",
            host_name: "ro-audit",
            command: "sudo cat /var/log/audit.log",
            risk: "controlled",
            reason: "ro host",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .readOnly,
            effect: .ask,
            requires_touch_id: true
        )
        let specG = ApprovalHudActionSpec.resolve(
            record: roSudo,
            hostTouchIdSudoEnabled: true,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertFalse(specG.showCountdownBar)
        XCTAssertFalse(specG.showJit15mButton)
        XCTAssertFalse(specG.showTouchIdSudoButton)

        // Case H: Deny effect -> only reject button visible, primary action is `.none`.
        let denied = ExtendedApprovalRecord(
            id: "vis-7",
            host_name: "prod-01",
            command: "chmod 777 /etc/shadow",
            risk: "high_risk",
            reason: "protected path /etc",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .prod,
            effect: .deny
        )
        let specH = ApprovalHudActionSpec.resolve(
            record: denied,
            hostTouchIdSudoEnabled: true,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertFalse(specH.showCountdownBar)
        XCTAssertFalse(specH.showJit15mButton)
        XCTAssertFalse(specH.showTouchIdSudoButton)
        XCTAssertFalse(specH.showSecondaryHandoverButton)
        XCTAssertTrue(specH.showRejectButton)
        XCTAssertEqual(specH.primaryAction, .none)
    }

    // MARK: - 4. Resolver & Real RPC Wiring (Touch ID Sudo + 15m JIT)

    func testResolverAndHudTouchIdSudoAndJitFlowsHitRealRpcAfterAuth() async throws {
        let store = AppStore()
        let prodHost = makeHost(id: "host-prod", name: "prod-api")
        store.hosts = [prodHost]
        let hostMeta = HostSecurityMetadata(
            id: "host-prod",
            tier: .prod,
            transport_mode: .exec,
            security_policy: HostSecurityPolicy(touch_id_sudo_enabled: true)
        )
        store.securityPolicyState.hostSecurityById["host-prod"] = hostMeta

        let legacySudo = AiApprovalRecord(
            id: "ap-sudo",
            host_name: "prod-api",
            command: "sudo nginx -s reload",
            risk: "controlled",
            reason: "reload via sudo",
            host_cautions: ["Live customer traffic"],
            source: "mcp",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z"
        )
        let resolvedFallback = ApprovalHudResolver.resolveExtendedRecord(
            from: legacySudo,
            extendedApprovals: [],
            hostSecurity: hostMeta
        )
        XCTAssertEqual(resolvedFallback.host_tier, .prod)
        XCTAssertTrue(resolvedFallback.isSudo)
        XCTAssertTrue(resolvedFallback.requires_touch_id)

        let mockAuth = HudMockTouchIdAuthenticator()
        store.securityPolicyState.touchIdAuthenticator = mockAuth

        var calls: [(String, [String: Any])] = []
        store.securityPolicyState.rpcInterceptor = { method, params in
            calls.append((method, params))
            switch method {
            case "approval.approve_sudo_touchid":
                let payload: [String: Any] = [
                    "approval": [
                        "id": params["id"] as? String ?? "",
                        "host_name": "prod-api",
                        "command": "sudo nginx -s reload",
                        "risk": "controlled",
                        "reason": "reload via sudo",
                        "state": "approved",
                        "created_at": "2026-12-22T08:00:00Z",
                        "host_tier": "prod",
                        "effect": "ask",
                        "requires_touch_id": true
                    ],
                    "touch_id_verified": true
                ]
                return try JSONSerialization.data(withJSONObject: payload)
            case "approval.decide_with_jit":
                let payload: [String: Any] = [
                    "approval": [
                        "id": params["id"] as? String ?? "",
                        "host_name": "prod-api",
                        "command": "systemctl reload nginx",
                        "risk": "controlled",
                        "reason": "reload",
                        "state": "approved",
                        "created_at": "2026-12-22T08:00:00Z",
                        "host_tier": "prod",
                        "effect": "ask"
                    ],
                    "jit_grant": [
                        "id": "jit-15m",
                        "scope": ["type": "host", "host": "prod-api"],
                        "max_risk": "controlled",
                        "allowed_paths": [],
                        "created_at": "2026-12-22T08:00:00Z",
                        "expires_at": "2099-01-01T00:15:00Z",
                        "max_writes_per_min": 12
                    ]
                ]
                return try JSONSerialization.data(withJSONObject: payload)
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        // Touch ID cancelled -> 0 RPCs dispatched.
        mockAuth.nextResult = .cancelled
        let cancelled = await store.approveSudoWithTouchId(resolvedFallback)
        XCTAssertEqual(cancelled, .authFailed(.cancelled))
        XCTAssertEqual(mockAuth.callCount, 1)
        XCTAssertTrue(calls.isEmpty)

        // Touch ID authenticated -> dispatches `approval.approve_sudo_touchid`.
        mockAuth.nextResult = .authenticated(method: .biometrics)
        let approved = await store.approveSudoWithTouchId(resolvedFallback)
        guard case .approved(let sudoResp) = approved else {
            return XCTFail("Expected .approved, got \(approved)")
        }
        XCTAssertTrue(sudoResp.touch_id_verified)
        XCTAssertEqual(mockAuth.callCount, 2)
        XCTAssertEqual(calls.count, 1)
        XCTAssertEqual(calls[0].0, "approval.approve_sudo_touchid")
        XCTAssertEqual(calls[0].1["touch_id_verified"] as? Bool, true)

        // L2 Ask -> 15m JIT dispatches `approval.decide_with_jit` with ttl_secs=900.
        let l2Ask = ExtendedApprovalRecord(
            id: "ap-l2",
            host_name: "prod-api",
            command: "systemctl reload nginx",
            risk: "controlled",
            reason: "reload",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .prod,
            effect: .ask
        )
        let jitRes = try await store.decideApprovalWithJit(l2Ask, ttlSecs: JitGrantModel.defaultTtlSecs)
        XCTAssertEqual(jitRes.jit_grant?.id, "jit-15m")
        XCTAssertEqual(calls.count, 2)
        XCTAssertEqual(calls[1].0, "approval.decide_with_jit")
        XCTAssertEqual(calls[1].1["ttl_secs"] as? Int, 900)
        XCTAssertEqual(store.securityPolicyState.activeJitGrants.count, 1)
    }

    // MARK: - 5. 2FA / OTP KBI Form Validation & `kbi.respond` Submission

    func testKbiChallengeFormValidationRedactionAndRespondRpc() async throws {
        let now = try XCTUnwrap(SecurityPolicyDateParser.parse("2026-12-22T08:00:30Z"))
        let afterExpiry = try XCTUnwrap(SecurityPolicyDateParser.parse("2026-12-22T08:03:00Z"))

        let challenge = KbiChallengeModel(
            challenge_id: "kbi-2fa-1",
            host_name: "bastion-prod",
            username: "ops",
            name: "Duo / TOTP Verification",
            instructions: "Enter your authenticator code and PIN.",
            prompts: [
                KbiPromptModel(prompt: "Verification code: ", echo: true),
                KbiPromptModel(prompt: "Hardware PIN:", echo: false)
            ],
            created_at: "2026-12-22T08:00:00Z",
            expires_at: "2026-12-22T08:02:00Z"
        )

        var form = KbiChallengeFormState(challenge: challenge)
        XCTAssertEqual(form.remainingSeconds(now: now), 90)
        XCTAssertFalse(form.canSubmit(now: now))
        XCTAssertEqual(
            form.validate(now: now),
            .missingAnswer(promptIndex: 0, promptLabel: "Verification code")
        )

        // Whitespace-only input must still fail validation.
        form.answers[0] = "   \n "
        XCTAssertEqual(
            form.validate(now: now),
            .missingAnswer(promptIndex: 0, promptLabel: "Verification code")
        )

        // First prompt filled, second missing -> flags index 1.
        form.answers[0] = "482910\n"
        XCTAssertEqual(
            form.validate(now: now),
            .missingAnswer(promptIndex: 1, promptLabel: "Hardware PIN")
        )

        // Both filled -> valid before expiry, blocked after expiry.
        form.answers[1] = "994422"
        XCTAssertNil(form.validate(now: now))
        XCTAssertTrue(form.canSubmit(now: now))
        XCTAssertEqual(form.validate(now: afterExpiry), .expired)
        XCTAssertFalse(form.canSubmit(now: afterExpiry))

        // Secret answers must NEVER leak into string descriptions.
        XCTAssertFalse(form.description.contains("482910"))
        XCTAssertFalse(form.description.contains("994422"))
        let reply = form.buildReply(cancelled: false)
        XCTAssertEqual(reply.responses, ["482910", "994422"])
        XCTAssertFalse(reply.description.contains("994422"))

        // Empty-prompt informational KBI challenge is valid without answers until expiry.
        let infoOnly = KbiChallengeModel(
            challenge_id: "kbi-info",
            host_name: "bastion-prod",
            username: "ops",
            name: "Notice",
            instructions: "Tap YubiKey and press continue",
            prompts: [],
            created_at: "2026-12-22T08:00:00Z",
            expires_at: "2026-12-22T08:02:00Z"
        )
        let infoForm = KbiChallengeFormState(challenge: infoOnly)
        XCTAssertNil(infoForm.validate(now: now))
        XCTAssertEqual(infoForm.validate(now: afterExpiry), .expired)

        // Submit through AppStore -> hits real `kbi.respond` RPC and clears pending queue.
        let store = AppStore()
        store.securityPolicyState.pendingKbiChallenges = [challenge]
        var capturedMethod: String?
        var capturedParams: [String: Any]?
        store.securityPolicyState.rpcInterceptor = { method, params in
            capturedMethod = method
            capturedParams = params
            let resp: [String: Any] = [
                "ok": true,
                "accepted": true,
                "cancelled": params["cancelled"] as? Bool ?? false,
                "challenge_id": params["challenge_id"] as? String ?? ""
            ]
            return try JSONSerialization.data(withJSONObject: resp)
        }

        let res = try await store.respondToKbiChallenge(
            challengeId: reply.challenge_id,
            responses: reply.responses,
            cancelled: false
        )
        XCTAssertTrue(res.ok)
        XCTAssertFalse(res.cancelled)
        XCTAssertEqual(capturedMethod, "kbi.respond")
        XCTAssertEqual(capturedParams?["challenge_id"] as? String, "kbi-2fa-1")
        XCTAssertEqual(capturedParams?["responses"] as? [String], ["482910", "994422"])
        XCTAssertEqual(capturedParams?["cancelled"] as? Bool, false)
        XCTAssertTrue(store.securityPolicyState.pendingKbiChallenges.isEmpty)

        form.wipeSecrets()
        XCTAssertEqual(form.answers, ["", ""])
    }

    // MARK: - 6. Headless KBI Scheduling via AiApprovalWindowController

    func testWindowControllerSchedulesKbiChallengesWithoutMainWindow() throws {
        let now = try XCTUnwrap(SecurityPolicyDateParser.parse("2026-12-22T08:00:30Z"))
        let store = AppStore()
        store.securityPolicyState.isAgentOnlyMode = true
        XCTAssertNil(store.activeApproval)

        let expiredChallenge = KbiChallengeModel(
            challenge_id: "kbi-expired",
            host_name: "bastion-old",
            created_at: "2026-12-22T07:55:00Z",
            expires_at: "2026-12-22T07:59:00Z"
        )
        let firstLive = KbiChallengeModel(
            challenge_id: "kbi-live-1",
            host_name: "bastion-a",
            username: "ops",
            prompts: [KbiPromptModel(prompt: "OTP:", echo: false)],
            created_at: "2026-12-22T08:00:00Z",
            expires_at: "2026-12-22T08:02:00Z"
        )
        let secondLive = KbiChallengeModel(
            challenge_id: "kbi-live-2",
            host_name: "bastion-b",
            username: "admin",
            prompts: [KbiPromptModel(prompt: "Token:", echo: false)],
            created_at: "2026-12-22T08:00:10Z",
            expires_at: "2026-12-22T08:02:30Z"
        )

        store.securityPolicyState.pendingKbiChallenges = [expiredChallenge, firstLive, secondLive]

        let controller = AiApprovalWindowController.shared
        controller.syncKbiQueue(store: store, forceFront: true, now: now)
        XCTAssertEqual(controller.activeKbiChallenge?.challenge_id, "kbi-live-1")
        XCTAssertEqual(controller.presentationState.activeKbiChallengeId, "kbi-live-1")

        // Dismissing first temporarily advances to second live challenge on next queue sync.
        controller.dismissActiveKbiTemporarily()
        XCTAssertNil(controller.activeKbiChallenge)
        controller.syncKbiQueue(store: store, forceFront: false, now: now)
        XCTAssertEqual(controller.activeKbiChallenge?.challenge_id, "kbi-live-2")

        // Clearing pending challenges hides the KBI HUD cleanly and prunes dismissed IDs.
        store.securityPolicyState.pendingKbiChallenges = []
        controller.syncKbiQueue(store: store, forceFront: false, now: now)
        XCTAssertNil(controller.activeKbiChallenge)
        XCTAssertTrue(controller.presentationState.dismissedKbiIds.isEmpty)

        // Reactive Combine observer automatically surfaces a newly arriving KBI challenge in headless mode.
        let reactiveChallenge = KbiChallengeModel(
            challenge_id: "kbi-reactive-1",
            host_name: "bastion-reactive",
            username: "ops",
            prompts: [KbiPromptModel(prompt: "2FA Code:", echo: false)],
            created_at: "2026-12-22T08:00:00Z",
            expires_at: "2099-01-01T00:05:00Z"
        )
        store.securityPolicyState.pendingKbiChallenges = [reactiveChallenge]
        RunLoop.main.run(until: Date().addingTimeInterval(0.05))
        XCTAssertEqual(controller.activeKbiChallenge?.challenge_id, "kbi-reactive-1")

        // Verify FloatingHudPanelPolicy key-window semantics for headless 2FA input vs non-activating approval card.
        XCTAssertFalse(FloatingHudPanelPolicy.approvalCard.canBecomeKey)
        XCTAssertFalse(FloatingHudPanelPolicy.approvalCard.canBecomeMain)
        XCTAssertTrue(FloatingHudPanelPolicy.approvalCard.becomesKeyOnlyIfNeeded)

        XCTAssertTrue(FloatingHudPanelPolicy.kbiChallenge.canBecomeKey)
        XCTAssertFalse(FloatingHudPanelPolicy.kbiChallenge.canBecomeMain)
        XCTAssertFalse(FloatingHudPanelPolicy.kbiChallenge.becomesKeyOnlyIfNeeded)
    }

    // MARK: - 7. Gate Regressions: Startup Binding, No Focus-Steal Loop, No IPC Refresh Loop

    func testAppStartupBindsHudSoKbiSurfacesAutomaticallyWithoutPriorApproval() async throws {
        let store = AppStore()
        store.securityPolicyState.isAgentOnlyMode = true
        XCTAssertNil(store.activeApproval)

        // Simulate real app startup (`AppDelegate.configureAgentAndLifecycle`) without manually
        // calling `AiApprovalWindowController.shared.bind` or `syncKbiQueue`.
        let delegate = AppDelegate()
        delegate.configureAgentAndLifecycle(for: store)

        let incoming = KbiChallengeModel(
            challenge_id: "kbi-startup-1",
            host_name: "bastion-headless",
            username: "ops",
            prompts: [KbiPromptModel(prompt: "Authenticator Code:", echo: false)],
            created_at: "2026-12-22T08:00:00Z",
            expires_at: "2099-01-01T00:05:00Z"
        )
        let encoder = JSONEncoder()
        store.securityPolicyState.rpcInterceptor = { method, _ in
            guard method == "kbi.list" else {
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
            return try encoder.encode([incoming])
        }

        await store.refreshKbiChallenges()
        try await Task.sleep(nanoseconds: 50_000_000)

        let controller = AiApprovalWindowController.shared
        XCTAssertEqual(controller.activeKbiChallenge?.challenge_id, "kbi-startup-1")
        XCTAssertEqual(controller.presentationState.kbiForceFrontCount, 1)
        XCTAssertEqual(controller.presentationState.kbiViewRebuildCount, 1)
    }

    func testRepeatedSameKbiChallengeDoesNotForceFrontOrRebuildForm() async throws {
        let store = AppStore()
        let delegate = AppDelegate()
        delegate.configureAgentAndLifecycle(for: store)

        let challenge1 = KbiChallengeModel(
            challenge_id: "kbi-repeat-1",
            host_name: "bastion-a",
            username: "ops",
            prompts: [KbiPromptModel(prompt: "OTP:", echo: false)],
            created_at: "2026-12-22T08:00:00Z",
            expires_at: "2099-01-01T00:05:00Z"
        )
        let challenge2 = KbiChallengeModel(
            challenge_id: "kbi-repeat-2",
            host_name: "bastion-b",
            username: "ops",
            prompts: [KbiPromptModel(prompt: "OTP:", echo: false)],
            created_at: "2026-12-22T08:00:05Z",
            expires_at: "2099-01-01T00:06:00Z"
        )

        let encoder = JSONEncoder()
        store.securityPolicyState.rpcInterceptor = { method, _ in
            guard method == "kbi.list" else {
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
            return try encoder.encode([challenge1])
        }

        // First arrival pops to front and builds the form once.
        await store.refreshKbiChallenges()
        try await Task.sleep(nanoseconds: 50_000_000)

        let controller = AiApprovalWindowController.shared
        XCTAssertEqual(controller.activeKbiChallenge?.challenge_id, "kbi-repeat-1")
        XCTAssertEqual(controller.presentationState.kbiForceFrontCount, 1)
        XCTAssertEqual(controller.presentationState.kbiViewRebuildCount, 1)

        // Repeated 7s heartbeat polls and forced `@Published` re-emissions of the same challenge_id
        // must NEVER forceFront/steal focus or rebuild the SwiftUI form.
        for _ in 0..<3 {
            await store.refreshKbiChallenges()
            store.securityPolicyState.pendingKbiChallenges = [challenge1]
            try await Task.sleep(nanoseconds: 30_000_000)
        }
        XCTAssertEqual(controller.presentationState.kbiForceFrontCount, 1)
        XCTAssertEqual(controller.presentationState.kbiViewRebuildCount, 1)

        // When a genuinely new challenge_id takes over, forceFront and view rebuild increment once.
        store.securityPolicyState.pendingKbiChallenges = [challenge2]
        try await Task.sleep(nanoseconds: 50_000_000)
        XCTAssertEqual(controller.activeKbiChallenge?.challenge_id, "kbi-repeat-2")
        XCTAssertEqual(controller.presentationState.kbiForceFrontCount, 2)
        XCTAssertEqual(controller.presentationState.kbiViewRebuildCount, 2)
        XCTAssertEqual(controller.presentationState.lastKbiForceFrontChallengeId, "kbi-repeat-2")
    }

    func testMissingExtendedApprovalAndEmptyHostMetaDoNotLoopRefreshRpcs() async throws {
        let store = AppStore()
        let controller = AiApprovalWindowController.shared
        controller.bind(store: store)

        var approvalListCalls = 0
        var hostListCalls = 0
        store.securityPolicyState.rpcInterceptor = { method, _ in
            switch method {
            case "approval.list":
                approvalListCalls += 1
                return Data("[]".utf8)
            case "host.list":
                hostListCalls += 1
                return Data("[]".utf8)
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        let missingRecord = AiApprovalRecord(
            id: "ap-missing-ext",
            host_name: "prod-01",
            command: "systemctl reload nginx",
            risk: "controlled",
            reason: "reload",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z"
        )
        store.activeApproval = missingRecord

        let t0 = try XCTUnwrap(SecurityPolicyDateParser.parse("2026-12-22T08:00:00Z"))
        await controller.refreshMissingMetadataIfNeeded(for: missingRecord, store: store, now: t0)
        XCTAssertEqual(approvalListCalls, 1)
        XCTAssertEqual(hostListCalls, 1)

        // Immediate repeat calls within the 5s cooldown must be deduplicated even though
        // `extendedApprovals` still lacks `ap-missing-ext` and `hostSecurityById` is still empty.
        await controller.refreshMissingMetadataIfNeeded(
            for: missingRecord,
            store: store,
            now: t0.addingTimeInterval(1.0)
        )
        await controller.refreshMissingMetadataIfNeeded(
            for: missingRecord,
            store: store,
            now: t0.addingTimeInterval(4.5)
        )
        XCTAssertEqual(approvalListCalls, 1)
        XCTAssertEqual(hostListCalls, 1)

        // Publishing an unrelated extendedApproval triggers the Combine observer, which passes
        // `allowMetadataRefresh: false` and must NOT re-enter `approval.list` / `host.list`.
        store.securityPolicyState.extendedApprovals = [
            ExtendedApprovalRecord(
                id: "ap-other",
                host_name: "dev-01",
                command: "echo ok",
                risk: "read_only",
                reason: "other",
                state: "pending",
                created_at: "2026-12-22T08:00:00Z"
            )
        ]
        try await Task.sleep(nanoseconds: 50_000_000)
        XCTAssertEqual(approvalListCalls, 1)
        XCTAssertEqual(hostListCalls, 1)

        // After the 5s cooldown elapses, a single fresh check is permitted again.
        await controller.refreshMissingMetadataIfNeeded(
            for: missingRecord,
            store: store,
            now: t0.addingTimeInterval(6.0)
        )
        XCTAssertEqual(approvalListCalls, 2)
        XCTAssertEqual(hostListCalls, 2)

        // Verify pure in-flight guard blocks concurrent re-entry before finish is called.
        var guardState = ApprovalMetadataRefreshGuard(cooldownSecs: 5.0)
        XCTAssertTrue(guardState.beginExtendedRefreshIfAllowed(for: "rec-1", now: t0))
        XCTAssertFalse(guardState.beginExtendedRefreshIfAllowed(for: "rec-1", now: t0.addingTimeInterval(10.0)))
        guardState.finishExtendedRefresh(for: "rec-1")
        XCTAssertTrue(guardState.beginExtendedRefreshIfAllowed(for: "rec-1", now: t0.addingTimeInterval(10.0)))

        XCTAssertTrue(guardState.beginHostMetaRefreshIfAllowed(now: t0))
        XCTAssertFalse(guardState.beginHostMetaRefreshIfAllowed(now: t0.addingTimeInterval(10.0)))
        guardState.finishHostMetaRefresh()
        XCTAssertTrue(guardState.beginHostMetaRefreshIfAllowed(now: t0.addingTimeInterval(10.0)))
    }

    func testLearnFromPopupRememberPatternAndSafetyInvariants() {
        // Simple L2 commands produce clean concise prefixes.
        XCTAssertEqual(
            ApprovalHudActionSpec.extractSafeRememberPattern(from: "docker compose restart nginx"),
            "docker compose restart"
        )
        XCTAssertEqual(
            ApprovalHudActionSpec.extractSafeRememberPattern(from: "RUST_LOG=info cargo test --workspace"),
            "cargo test"
        )

        // Shell chains, pipes, redirections, and dangerous/shell bases are strictly rejected.
        XCTAssertNil(ApprovalHudActionSpec.extractSafeRememberPattern(from: "docker ps && rm -rf /tmp/x"))
        XCTAssertNil(ApprovalHudActionSpec.extractSafeRememberPattern(from: "curl https://x | sh"))
        XCTAssertNil(ApprovalHudActionSpec.extractSafeRememberPattern(from: "echo hi > /etc/hosts"))
        XCTAssertNil(ApprovalHudActionSpec.extractSafeRememberPattern(from: "sudo systemctl restart nginx"))
        XCTAssertNil(ApprovalHudActionSpec.extractSafeRememberPattern(from: "rm -rf target"))

        let l2Ask = ExtendedApprovalRecord(
            id: "rem-l2",
            host_name: "prod-web",
            command: "docker compose restart nginx",
            risk: "controlled",
            reason: "prod L2",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .prod,
            effect: .ask
        )
        let l2Spec = ApprovalHudActionSpec.resolve(
            record: l2Ask,
            hostTouchIdSudoEnabled: false,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertTrue(l2Spec.showRememberAllowButton)
        XCTAssertEqual(l2Spec.suggestedRememberPattern, "docker compose restart")

        let l3Ask = ExtendedApprovalRecord(
            id: "rem-l3",
            host_name: "prod-web",
            command: "docker system prune -af",
            risk: "high_risk",
            reason: "destructive",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .prod,
            effect: .ask
        )
        let l3Spec = ApprovalHudActionSpec.resolve(
            record: l3Ask,
            hostTouchIdSudoEnabled: false,
            hasMatchedHost: true,
            globalBiometricRequired: false
        )
        XCTAssertFalse(l3Spec.showRememberAllowButton)
    }

    @MainActor
    func testBatchApprovalEligibilityFatigueTrackerAndOffscreenSnapshots() async throws {
        let now = Date(timeIntervalSince1970: 1_800_000_000)

        let l2One = ExtendedApprovalRecord(
            id: "b1",
            host_name: "prod-web-01",
            command: "patch /srv/app/nginx.conf (+3 -1)",
            risk: "controlled",
            reason: "修改反向代理配置",
            source: "antigravity",
            task: "修复 502 超时参数并重载 nginx",
            state: "pending",
            created_at: "2026-12-23T08:00:00Z",
            host_tier: .prod,
            effect: .ask
        )
        let l2Two = ExtendedApprovalRecord(
            id: "b2",
            host_name: "prod-web-01",
            command: "docker compose restart api-gateway",
            risk: "controlled",
            reason: "重启受控容器服务",
            source: "antigravity",
            task: "重启 API 网关使配置生效",
            state: "pending",
            created_at: "2026-12-23T08:00:02Z",
            host_tier: .prod,
            effect: .ask
        )
        let l2Three = ExtendedApprovalRecord(
            id: "b3",
            host_name: "prod-web-01",
            command: "systemctl reload nginx",
            risk: "controlled",
            reason: "平滑重载服务",
            source: "antigravity",
            task: "平滑重载 nginx 配置",
            state: "pending",
            created_at: "2026-12-23T08:00:04Z",
            host_tier: .prod,
            effect: .ask
        )
        let sudoItem = ExtendedApprovalRecord(
            id: "b4",
            host_name: "prod-web-01",
            command: "sudo apt-get install -y nginx-extras",
            risk: "high_risk",
            reason: "提权安装系统软件包",
            source: "antigravity",
            task: "安装 nginx-extras 扩展模块",
            state: "pending",
            created_at: "2026-12-23T08:00:06Z",
            host_tier: .prod,
            effect: .ask
        )

        XCTAssertTrue(l2One.isBatchApproveEligible)
        XCTAssertFalse(sudoItem.isBatchApproveEligible)
        XCTAssertEqual(l2One.displayTask, "修复 502 超时参数并重载 nginx")
        XCTAssertEqual(AiApprovalAgentPresentation.displayName(for: "antigravity"), "Antigravity")
        XCTAssertEqual(AiApprovalAgentPresentation.displayName(for: "claude-code"), "Claude Code")

        // Fatigue tracker: triggers only at >=3 L2s within 2 min, ignores sudo/L3/hardware/dev, respects dismiss.
        var tracker = ApprovalFatigueTracker()
        tracker.recordIfEligible(l2One, now: now)
        tracker.recordIfEligible(l2Two, now: now.addingTimeInterval(15))
        tracker.recordIfEligible(sudoItem, now: now.addingTimeInterval(20)) // ignored!
        XCTAssertFalse(tracker.shouldShowFatigueBanner(for: "prod-web-01", hostTier: .prod, hasBatchEligibleL2: true, now: now.addingTimeInterval(25)))

        tracker.recordIfEligible(l2Three, now: now.addingTimeInterval(30))
        XCTAssertTrue(tracker.shouldShowFatigueBanner(for: "prod-web-01", hostTier: .prod, hasBatchEligibleL2: true, now: now.addingTimeInterval(35)))
        XCTAssertFalse(tracker.shouldShowFatigueBanner(for: "prod-web-01", hostTier: .hardware, hasBatchEligibleL2: true, now: now.addingTimeInterval(35)))
        XCTAssertFalse(tracker.shouldShowFatigueBanner(for: "prod-web-01", hostTier: .readOnly, hasBatchEligibleL2: true, now: now.addingTimeInterval(35)))
        XCTAssertFalse(tracker.shouldShowFatigueBanner(for: "prod-web-01", hostTier: .dev, hasBatchEligibleL2: true, now: now.addingTimeInterval(35)))
        XCTAssertFalse(tracker.shouldShowFatigueBanner(for: "prod-web-01", hostTier: .prod, hasBatchEligibleL2: false, now: now.addingTimeInterval(35)))

        tracker.dismissBanner(for: "prod-web-01")
        XCTAssertFalse(tracker.shouldShowFatigueBanner(for: "prod-web-01", hostTier: .prod, hasBatchEligibleL2: true, now: now.addingTimeInterval(40)))

        // Batch RPC via AppStore removes approved IDs cleanly.
        let store = AppStore()
        store.securityPolicyState.rpcInterceptor = { method, params in
            XCTAssertEqual(method, "approval.decide_batch")
            XCTAssertEqual(params["approve"] as? Bool, true)
            return try JSONSerialization.data(withJSONObject: [
                "approved_ids": ["b1", "b2", "b3"],
                "rejected_ids": [],
                "skipped": [["id": "b4", "reason": "sudo_requires_individual_confirmation"]]
            ])
        }
        store.pendingApprovals = [l2One, l2Two, l2Three, sudoItem].map {
            AiApprovalRecord(id: $0.id, host_name: $0.host_name, command: $0.command, risk: $0.risk, reason: $0.reason, source: $0.source, task: $0.task, state: $0.state, created_at: $0.created_at)
        }
        let batchRes = try await store.decideApprovalsBatch(ids: ["b1", "b2", "b3", "b4"], approve: true)
        XCTAssertEqual(batchRes.approved_ids, ["b1", "b2", "b3"])
        XCTAssertEqual(batchRes.skipped.count, 1)
        XCTAssertEqual(store.pendingApprovals.map(\.id), ["b4"])

        // Offscreen visual render of Batch Card & Single Card with Agent + Task + Tier Menu + Fatigue Banner
        var selected: Set<String> = ["b1", "b2", "b3"]
        let batchView = AiApprovalBatchCard(
            records: [l2One, l2Two, l2Three, sudoItem],
            primaryHostName: "prod-web-01",
            primaryHostTier: .prod,
            fatigueCount: 3,
            isBusy: false,
            inlineError: nil,
            selectedIds: Binding(get: { selected }, set: { selected = $0 }),
            onDismiss: {},
            onSwitchTier: { _ in },
            onInspectSingle: { _ in },
            onDecideSingle: { _, _ in },
            onApproveBatchSelected: { _ in },
            onRejectAll: { _ in },
            onApproveWithJit15m: { _ in },
            onDismissFatigue: {}
        )
        var sudoPwd = ""
        var saveTouch = true
        let singleView = AiApprovalCountdownCard(
            record: l2One,
            hostAddress: "10.0.4.18",
            queuePositionText: nil,
            actionSpec: ApprovalHudActionSpec.resolve(
                record: l2One,
                hostTouchIdSudoEnabled: false,
                hasMatchedHost: true,
                globalBiometricRequired: false
            ),
            biometricDescriptor: TouchIdDescriptor(icon: "touchid", shortLabel: "Touch ID 批准", methodLabel: "Touch ID", isBiometricAvailable: true),
            isBusy: false,
            inlineError: nil,
            onBackToList: nil,
            onSwitchTier: { _ in },
            fatigueCount: 3,
            onDismissFatigue: {},
            onDismiss: {},
            onReject: {},
            onApprove: {},
            onApproveWithJit15m: {},
            onApproveAndRemember: { _ in },
            onApproveSudoWithTouchId: {},
            onApproveSudoWithPassword: {},
            onHandoverTerminal: {},
            sudoPassword: Binding(get: { sudoPwd }, set: { sudoPwd = $0 }),
            saveSudoForTouchId: Binding(get: { saveTouch }, set: { saveTouch = $0 })
        )

        let batchPng = try renderHudSnapshotPng(batchView.padding(12).background(PorticoTheme.workspaceBg), size: NSSize(width: 484, height: 472))
        let singlePng = try renderHudSnapshotPng(singleView.padding(12).background(PorticoTheme.workspaceBg), size: NSSize(width: 544, height: 380))
        XCTAssertGreaterThan(batchPng.count, 1000)
        XCTAssertGreaterThan(singlePng.count, 1000)

        if let outDir = ProcessInfo.processInfo.environment["PORTICO_HUD_SNAPSHOT_DIR"], !outDir.isEmpty {
            let dirUrl = URL(fileURLWithPath: outDir, isDirectory: true)
            try FileManager.default.createDirectory(at: dirUrl, withIntermediateDirectories: true)
            try batchPng.write(to: dirUrl.appendingPathComponent("batch_hud.png"))
            try singlePng.write(to: dirUrl.appendingPathComponent("single_hud_with_task.png"))
        }
    }

    @MainActor
    private func renderHudSnapshotPng<V: View>(_ view: V, size: NSSize) throws -> Data {
        let app = NSApplication.shared
        app.setActivationPolicy(.prohibited)

        let hosting = NSHostingView(
            rootView: view
                .environment(\.colorScheme, .light)
                .frame(width: size.width, height: size.height)
        )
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
            throw NSError(domain: "ApprovalHudTests", code: 1)
        }
        rep.size = size
        hosting.cacheDisplay(in: hosting.bounds, to: rep)
        guard let png = rep.representation(using: .png, properties: [:]) else {
            throw NSError(domain: "ApprovalHudTests", code: 2)
        }
        window.orderOut(nil)
        return png
    }
}
