import Foundation
import XCTest
@testable import PorticoApp

private final class MockTouchIdAuthenticator: TouchIdAuthenticating {
    var stubDescriptor = TouchIdDescriptor(
        icon: "touchid",
        shortLabel: "Touch ID 批准",
        methodLabel: "Touch ID",
        isBiometricAvailable: true
    )
    var nextResult: TouchIdAuthResult = .authenticated(method: .biometrics)
    private(set) var callCount = 0
    private(set) var lastReason: String?
    private(set) var lastAllowFallback: Bool?

    func descriptor() -> TouchIdDescriptor {
        stubDescriptor
    }

    func authenticate(reason: String, allowDeviceOwnerFallback: Bool) async -> TouchIdAuthResult {
        callCount += 1
        lastReason = reason
        lastAllowFallback = allowDeviceOwnerFallback
        return nextResult
    }
}

@MainActor
final class MenuBarAndPolicyModelTests: XCTestCase {
    private func makeHost(
        id: String,
        name: String,
        reachable: Bool = false
    ) -> (PorticoHost, HostSnapshot) {
        let host = PorticoHost(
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
                    address: "10.0.0.1",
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
            created_at: "2026-12-22T00:00:00Z",
            updated_at: "2026-12-22T00:00:00Z"
        )
        let snapshot = HostSnapshot(
            host_id: id,
            reachable: reachable,
            active_endpoint: nil,
            system_info: nil,
            cpu_percent: nil,
            memory: nil,
            disks: [],
            gpus: [],
            network: nil,
            containers: [],
            docker_error: nil,
            error: nil,
            auth_guidance: nil,
            auto_bound_label: nil,
            sampled_at: "2026-12-22T00:00:00Z"
        )
        return (host, snapshot)
    }

    func testLegacyHostAndPolicyJsonDecodeWithBackwardCompatibleDefaults() throws {
        let legacyHostJson = """
        {
          "id": "11111111-1111-1111-1111-111111111111",
          "name": "legacy-box"
        }
        """
        let meta = try JSONDecoder().decode(HostSecurityMetadata.self, from: Data(legacyHostJson.utf8))
        XCTAssertEqual(meta.tier, .dev)
        XCTAssertEqual(meta.transport_mode, .exec)
        XCTAssertEqual(meta.security_policy, HostSecurityPolicy())
        XCTAssertFalse(meta.security_policy.touch_id_sudo_enabled)

        let legacyRuleJson = """
        {
          "id": "22222222-2222-2222-2222-222222222222",
          "pattern": "systemctl restart",
          "risk_level": "controlled"
        }
        """
        let rule = try JSONDecoder().decode(ExtendedPolicyRuleModel.self, from: Data(legacyRuleJson.utf8))
        XCTAssertEqual(rule.scope, .global)
        XCTAssertNil(rule.effect)

        let legacyApprovalJson = """
        {
          "id": "33333333-3333-3333-3333-333333333333",
          "host_name": "prod-01",
          "command": "systemctl restart nginx",
          "risk": "controlled",
          "reason": "service mutation",
          "state": "pending",
          "created_at": "2026-12-22T08:00:00Z"
        }
        """
        let approval = try JSONDecoder().decode(ExtendedApprovalRecord.self, from: Data(legacyApprovalJson.utf8))
        XCTAssertEqual(approval.host_tier, .dev)
        XCTAssertEqual(approval.effect, .ask)
        XCTAssertNil(approval.countdown_secs)
        XCTAssertNil(approval.matched_rule)
        XCTAssertFalse(approval.requires_touch_id)
        XCTAssertTrue(approval.host_cautions.isEmpty)
    }

    func testNewProtocolTypesRoundTripMatchesRustSerdeSchema() throws {
        let encoder = JSONEncoder()
        let decoder = JSONDecoder()

        // TransportMode::BastionShell
        let transport = TransportMode.bastionShell(
            steps: [BastionStep(expect: "Select target:", send: "2", send_newline: true, timeout_ms: 8_000)],
            readyPrompt: "$ "
        )
        let transportData = try encoder.encode(transport)
        let transportObj = try JSONSerialization.jsonObject(with: transportData) as? [String: Any]
        XCTAssertEqual(transportObj?["type"] as? String, "bastion_shell")
        XCTAssertEqual(try decoder.decode(TransportMode.self, from: transportData), transport)

        // PolicyScope variants
        let scopes: [PolicyScope] = [
            .global,
            .tier(.prod),
            .group("infra"),
            .tag("gpu"),
            .host("prod-api")
        ]
        XCTAssertEqual(scopes.map(\.specificity), [0, 1, 2, 3, 4])
        for scope in scopes {
            let encoded = try encoder.encode(scope)
            XCTAssertEqual(try decoder.decode(PolicyScope.self, from: encoded), scope)
        }

        // Scoped PolicyRule with PolicyEffect
        let scopedRule = ExtendedPolicyRuleModel(
            id: "rule-1",
            pattern: "rm -rf",
            risk_level: "high_risk",
            reason: "destructive",
            scope: .tier(.prod),
            effect: .deny
        )
        let ruleData = try encoder.encode(scopedRule)
        XCTAssertEqual(try decoder.decode(ExtendedPolicyRuleModel.self, from: ruleData), scopedRule)

        // JitGrant invariant: NEVER allows high_risk even if max_risk is forced
        let jitJson = """
        {
          "id": "jit-1",
          "scope": { "type": "host", "host": "staging-01" },
          "max_risk": "high_risk",
          "allowed_paths": ["/srv/app"],
          "created_at": "2026-12-22T07:50:00Z",
          "expires_at": "2026-12-22T08:05:00Z",
          "max_writes_per_min": 12
        }
        """
        let grant = try decoder.decode(JitGrantModel.self, from: Data(jitJson.utf8))
        let insideWindow = try XCTUnwrap(SecurityPolicyDateParser.parse("2026-12-22T08:00:00Z"))
        let afterWindow = try XCTUnwrap(SecurityPolicyDateParser.parse("2026-12-22T08:06:00Z"))
        XCTAssertTrue(grant.isActive(at: insideWindow))
        XCTAssertFalse(grant.isActive(at: afterWindow))
        XCTAssertEqual(grant.remainingSeconds(at: insideWindow), 300)
        XCTAssertTrue(grant.allowsRisk("controlled"))
        XCTAssertFalse(grant.allowsRisk("high_risk"))

        // KbiChallenge & redacted reply
        let kbi = KbiChallengeModel(
            challenge_id: "kbi-1",
            host_name: "bastion",
            username: "ops",
            name: "2FA",
            instructions: "Enter OTP",
            prompts: [KbiPromptModel(prompt: "Code: ", echo: false)],
            created_at: "2026-12-22T08:00:00Z",
            expires_at: "2026-12-22T08:02:00Z"
        )
        let kbiData = try encoder.encode(kbi)
        XCTAssertEqual(try decoder.decode(KbiChallengeModel.self, from: kbiData), kbi)

        let reply = KbiChallengeReplyModel(challenge_id: "kbi-1", responses: ["998877"], cancelled: false)
        XCTAssertFalse(reply.description.contains("998877"))
        XCTAssertFalse(reply.debugDescription.contains("998877"))
    }

    func testCountdownAndJitSafetyInvariantsBlockHighRiskAndSudo() {
        let now = SecurityPolicyDateParser.parse("2026-12-22T08:00:10Z")!

        let l2Staging = ExtendedApprovalRecord(
            id: "a1",
            host_name: "staging-01",
            command: "systemctl reload nginx",
            risk: "controlled",
            reason: "reload",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .staging,
            effect: .countdownAuto,
            countdown_secs: 30
        )
        XCTAssertTrue(l2Staging.isCountdownAllowed)
        XCTAssertEqual(l2Staging.remainingCountdownSecs(now: now), 20)
        XCTAssertTrue(l2Staging.canGrantJit)

        let l3ForcedCountdown = ExtendedApprovalRecord(
            id: "a2",
            host_name: "prod-01",
            command: "reboot",
            risk: "high_risk",
            reason: "reboot",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .prod,
            effect: .countdownAuto,
            countdown_secs: 15
        )
        XCTAssertFalse(l3ForcedCountdown.isCountdownAllowed)
        XCTAssertNil(l3ForcedCountdown.remainingCountdownSecs(now: now))
        XCTAssertFalse(l3ForcedCountdown.canGrantJit)

        let sudoForcedCountdown = ExtendedApprovalRecord(
            id: "a3",
            host_name: "staging-01",
            command: "FOO=1 /usr/bin/sudo systemctl restart postgres",
            risk: "controlled",
            reason: "sudo",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .staging,
            effect: .countdownAuto,
            countdown_secs: 20
        )
        XCTAssertTrue(sudoForcedCountdown.isSudo)
        XCTAssertFalse(sudoForcedCountdown.isCountdownAllowed)
        XCTAssertFalse(sudoForcedCountdown.canGrantJit)

        let readOnlyWrite = ExtendedApprovalRecord(
            id: "a4",
            host_name: "ro-box",
            command: "touch /tmp/test",
            risk: "controlled",
            reason: "write",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .readOnly,
            effect: .ask
        )
        XCTAssertFalse(readOnlyWrite.canGrantJit)
        XCTAssertFalse(SudoCommandInspector.requiresSudo("echo 'sudo is just text here'"))
    }

    func testMenuBarStatusSummaryAndLaunchModeResolution() {
        XCTAssertTrue(PorticoLaunchMode.isAgentOnly(arguments: ["PorticoApp", "--agent-only"]))
        XCTAssertFalse(PorticoLaunchMode.isAgentOnly(arguments: ["PorticoApp"]))
        XCTAssertEqual(
            PorticoLaunchMode.activationPolicy(agentOnly: true, hasVisibleWorkbenchWindow: false),
            .accessory
        )
        XCTAssertEqual(
            PorticoLaunchMode.activationPolicy(agentOnly: false, hasVisibleWorkbenchWindow: false),
            .accessory
        )
        XCTAssertEqual(
            PorticoLaunchMode.activationPolicy(agentOnly: false, hasVisibleWorkbenchWindow: true),
            .regular
        )

        let store = AppStore()
        let (h1, s1) = makeHost(id: "h1", name: "dev-1", reachable: true)
        let (h2, s2) = makeHost(id: "h2", name: "prod-1", reachable: true)
        let (h3, s3) = makeHost(id: "h3", name: "edge-1", reachable: false)
        store.hosts = [h1, h2, h3]
        store.snapshots = ["h1": s1, "h2": s2, "h3": s3]
        // Orphaned snapshot for deleted host must not inflate online host count.
        let (_, orphan) = makeHost(id: "deleted", name: "gone", reachable: true)
        store.snapshots["deleted"] = orphan

        store.pendingApprovals = [
            AiApprovalRecord(
                id: "ap-1",
                host_name: "prod-1",
                command: "systemctl restart nginx",
                risk: "controlled",
                reason: "restart",
                state: "pending",
                created_at: "2026-12-22T08:00:00Z"
            )
        ]
        store.securityPolicyState.extendedApprovals = [
            ExtendedApprovalRecord(
                id: "ap-1",
                host_name: "prod-1",
                command: "systemctl restart nginx",
                risk: "controlled",
                reason: "restart",
                state: "pending",
                created_at: "2026-12-22T08:00:00Z"
            ),
            ExtendedApprovalRecord(
                id: "ap-2",
                host_name: "dev-1",
                command: "npm run build",
                risk: "controlled",
                reason: "build",
                state: "pending",
                created_at: "2026-12-22T08:00:01Z"
            )
        ]
        store.securityPolicyState.activeJitGrants = [
            JitGrantModel(
                id: "jit-active",
                created_at: "2026-12-22T07:55:00Z",
                expires_at: "2026-12-22T08:10:00Z"
            ),
            JitGrantModel(
                id: "jit-expired",
                created_at: "2026-12-22T07:00:00Z",
                expires_at: "2026-12-22T07:15:00Z"
            )
        ]
        store.securityPolicyState.pendingKbiChallenges = [
            KbiChallengeModel(
                challenge_id: "kbi-1",
                host_name: "bastion",
                created_at: "2026-12-22T07:59:00Z",
                expires_at: "2026-12-22T08:02:00Z"
            )
        ]
        store.securityPolicyState.watcherStatus = WatcherStatusResponse(active_watchers: 2, watchers: [])
        store.securityPolicyState.isAgentOnlyMode = true

        let now = SecurityPolicyDateParser.parse("2026-12-22T08:00:00Z")!
        let summary = store.makeMenuBarStatusSummary(now: now)
        XCTAssertEqual(summary.onlineHostCount, 2)
        XCTAssertEqual(summary.totalHostCount, 3)
        XCTAssertEqual(summary.pendingApprovalCount, 2)
        XCTAssertEqual(summary.pendingKbiCount, 1)
        XCTAssertEqual(summary.activeJitCount, 1)
        XCTAssertEqual(summary.activeWatcherCount, 2)
        XCTAssertEqual(summary.attentionCount, 3)
        XCTAssertEqual(summary.statusBarSymbol, "exclamationmark.shield.fill")

        let menu = MenuBarMenuSnapshot.build(from: summary)
        XCTAssertEqual(menu.modeHeader, "Portico · 伴侣常驻模式")
        XCTAssertEqual(menu.onlineHostsLine, "在线主机：2 / 3")
        XCTAssertEqual(menu.pendingApprovalsLine, "待审批操作：2（点击处理）")
        XCTAssertEqual(menu.pendingKbiLine, "待输入 2FA/OTP：1")
        XCTAssertEqual(menu.activeJitLine, "活跃 JIT 免批：1")
        XCTAssertEqual(menu.revokeAllJitTitle, "急停：撤销全部 JIT 免批（1）")
        XCTAssertTrue(menu.openApprovalsEnabled)
    }

    func testTouchIdSudoApprovalDecisionsAndWatcherHeartbeatRpc() async throws {
        let store = AppStore()
        let (prodHost, _) = makeHost(id: "prod-id", name: "prod-01")
        store.hosts = [prodHost]
        store.securityPolicyState.hostSecurityById["prod-id"] = HostSecurityMetadata(
            id: "prod-id",
            tier: .prod,
            transport_mode: .exec,
            security_policy: HostSecurityPolicy(touch_id_sudo_enabled: true)
        )

        let mockAuth = MockTouchIdAuthenticator()
        store.securityPolicyState.touchIdAuthenticator = mockAuth

        var recordedCalls: [(String, [String: Any])] = []
        store.securityPolicyState.rpcInterceptor = { method, params in
            recordedCalls.append((method, params))
            switch method {
            case "approval.approve_sudo_touchid":
                let payload: [String: Any] = [
                    "approval": [
                        "id": params["id"] as? String ?? "",
                        "host_name": "prod-01",
                        "command": "sudo systemctl reload nginx",
                        "risk": "controlled",
                        "reason": "sudo reload",
                        "state": "approved",
                        "created_at": "2026-12-22T08:00:00Z",
                        "host_tier": "prod",
                        "effect": "ask",
                        "requires_touch_id": true
                    ],
                    "touch_id_verified": true
                ]
                return try JSONSerialization.data(withJSONObject: payload)
            case "approval.watcher_heartbeat":
                let payload: [String: Any] = [
                    "ok": true,
                    "watcher_id": params["watcher_id"] as? String ?? "",
                    "active_watchers": 1,
                    "expires_at": "2026-12-22T08:00:15Z"
                ]
                return try JSONSerialization.data(withJSONObject: payload)
            case "jit.revoke_all":
                return try JSONSerialization.data(withJSONObject: ["revoked_count": 2])
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        let sudoRecord = ExtendedApprovalRecord(
            id: "sudo-1",
            host_name: "prod-01",
            command: "sudo systemctl reload nginx",
            risk: "controlled",
            reason: "sudo reload",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .prod,
            effect: .ask,
            requires_touch_id: true
        )

        // 1. Read-only host must hard-deny before Touch ID or RPC.
        let roRecord = ExtendedApprovalRecord(
            id: "sudo-ro",
            host_name: "ro-01",
            command: "sudo rm /tmp/x",
            risk: "high_risk",
            reason: "ro",
            state: "pending",
            created_at: "2026-12-22T08:00:00Z",
            host_tier: .readOnly,
            effect: .deny,
            requires_touch_id: true
        )
        let roOutcome = await store.approveSudoWithTouchId(roRecord)
        XCTAssertEqual(roOutcome, .deniedReadOnly)
        XCTAssertEqual(mockAuth.callCount, 0)
        XCTAssertTrue(recordedCalls.isEmpty)

        // 2. Host with touch_id_sudo_enabled == false refuses Touch ID flow.
        store.securityPolicyState.hostSecurityById["prod-id"]?.security_policy.touch_id_sudo_enabled = false
        let disabledOutcome = await store.approveSudoWithTouchId(sudoRecord)
        XCTAssertEqual(disabledOutcome, .disabledForHost)
        XCTAssertEqual(mockAuth.callCount, 0)
        XCTAssertTrue(recordedCalls.isEmpty)

        // 3. Cancelled Touch ID must never call the daemon RPC.
        store.securityPolicyState.hostSecurityById["prod-id"]?.security_policy.touch_id_sudo_enabled = true
        mockAuth.nextResult = .cancelled
        let cancelledOutcome = await store.approveSudoWithTouchId(sudoRecord)
        XCTAssertEqual(cancelledOutcome, .authFailed(.cancelled))
        XCTAssertEqual(mockAuth.callCount, 1)
        XCTAssertTrue(recordedCalls.isEmpty)

        // 4. Successful Touch ID approves via `approval.approve_sudo_touchid` with touch_id_verified=true.
        store.securityPolicyState.extendedApprovals = [sudoRecord]
        mockAuth.nextResult = .authenticated(method: .biometrics)
        let approvedOutcome = await store.approveSudoWithTouchId(sudoRecord)
        guard case .approved(let res) = approvedOutcome else {
            return XCTFail("Expected approved outcome, got \(approvedOutcome)")
        }
        XCTAssertTrue(res.touch_id_verified)
        XCTAssertEqual(recordedCalls.first?.0, "approval.approve_sudo_touchid")
        XCTAssertEqual(recordedCalls.first?.1["touch_id_verified"] as? Bool, true)
        XCTAssertTrue(store.securityPolicyState.extendedApprovals.isEmpty)

        // 5. JIT decision guard refuses sudo/L3 locally without issuing RPC.
        do {
            _ = try await store.decideApprovalWithJit(sudoRecord)
            XCTFail("Expected JIT grant on sudo record to throw")
        } catch {
            XCTAssertEqual(recordedCalls.count, 1)
        }

        // 6. Watcher heartbeat & emergency JIT revoke-all hit exact daemon methods.
        let hb = await store.sendWatcherHeartbeat(kind: "macos-menubar", ttlSecs: 15)
        XCTAssertEqual(hb?.active_watchers, 1)
        XCTAssertEqual(recordedCalls.last?.0, "approval.watcher_heartbeat")
        XCTAssertEqual(recordedCalls.last?.1["kind"] as? String, "macos-menubar")

        let revoked = await store.revokeAllJitGrants()
        XCTAssertEqual(revoked, 2)
        XCTAssertEqual(recordedCalls.last?.0, "jit.revoke_all")
    }

    func testWatcherHeartbeatTickRefreshesLiveJitKbiApprovalsAndHosts() async throws {
        let store = AppStore()
        store.securityPolicyState.isAgentOnlyMode = true

        let (h1, s1Offline) = makeHost(id: "h1", name: "dev-1", reachable: false)
        let (h2, s2Online) = makeHost(id: "h2", name: "prod-1", reachable: true)
        let (_, s1Online) = makeHost(id: "h1", name: "dev-1", reachable: true)
        store.hosts = [h1, h2]
        store.snapshots = ["h1": s1Offline, "h2": s2Online]

        let encoder = JSONEncoder()
        var currentGrants: [JitGrantModel] = []
        var currentKbi: [KbiChallengeModel] = []
        var currentApprovals: [ExtendedApprovalRecord] = []
        var currentSnapshots: [HostSnapshot] = [s1Offline, s2Online]
        var heartbeatCount = 0

        store.securityPolicyState.rpcInterceptor = { method, params in
            switch method {
            case "approval.watcher_heartbeat":
                heartbeatCount += 1
                let payload: [String: Any] = [
                    "ok": true,
                    "watcher_id": params["watcher_id"] as? String ?? "",
                    "active_watchers": 1,
                    "expires_at": "2099-01-01T00:00:15Z"
                ]
                return try JSONSerialization.data(withJSONObject: payload)
            case "jit.list":
                return try encoder.encode(currentGrants)
            case "kbi.list":
                return try encoder.encode(currentKbi)
            case "approval.list":
                return try encoder.encode(currentApprovals)
            case "host.list":
                return try encoder.encode([h1, h2])
            case "host.snapshots":
                return try encoder.encode(currentSnapshots)
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        // Tick 1: initial empty state (1/2 online)
        let hb1 = await store.performWatcherHeartbeatTick(kind: "macos-menubar", ttlSecs: 15)
        XCTAssertEqual(hb1?.active_watchers, 1)
        let initial = store.makeMenuBarStatusSummary()
        XCTAssertEqual(initial.onlineHostCount, 1)
        XCTAssertEqual(initial.totalHostCount, 2)
        XCTAssertEqual(initial.activeJitCount, 0)
        XCTAssertEqual(initial.pendingKbiCount, 0)
        XCTAssertEqual(initial.pendingApprovalCount, 0)

        // Simulate external CLI JIT grant, new 2FA challenge, pending approval, and host coming online.
        currentGrants = [
            JitGrantModel(
                id: "jit-live-1",
                created_at: "2026-12-22T08:00:00Z",
                expires_at: "2099-01-01T00:15:00Z"
            )
        ]
        currentKbi = [
            KbiChallengeModel(
                challenge_id: "kbi-live-1",
                host_name: "prod-1",
                created_at: "2026-12-22T08:00:00Z",
                expires_at: "2099-01-01T00:02:00Z"
            )
        ]
        currentApprovals = [
            ExtendedApprovalRecord(
                id: "ap-live-1",
                host_name: "prod-1",
                command: "systemctl restart nginx",
                risk: "controlled",
                reason: "restart",
                state: "pending",
                created_at: "2026-12-22T08:00:00Z"
            )
        ]
        currentSnapshots = [s1Online, s2Online]

        // Tick 2: live state updates without opening the full workbench.
        _ = await store.performWatcherHeartbeatTick(kind: "macos-menubar", ttlSecs: 15)
        XCTAssertEqual(heartbeatCount, 2)
        XCTAssertEqual(store.securityPolicyState.activeJitGrants.count, 1)
        XCTAssertEqual(store.securityPolicyState.pendingKbiChallenges.count, 1)
        let updated = store.makeMenuBarStatusSummary()
        XCTAssertEqual(updated.onlineHostCount, 2)
        XCTAssertEqual(updated.activeJitCount, 1)
        XCTAssertEqual(updated.pendingKbiCount, 1)
        XCTAssertEqual(updated.pendingApprovalCount, 1)
        XCTAssertEqual(updated.attentionCount, 2)

        // Tick 3: external revocation / resolution clears counts back to 0.
        currentGrants = []
        currentKbi = []
        currentApprovals = []
        _ = await store.performWatcherHeartbeatTick(kind: "macos-menubar", ttlSecs: 15)
        XCTAssertEqual(heartbeatCount, 3)
        let cleared = store.makeMenuBarStatusSummary()
        XCTAssertEqual(cleared.activeJitCount, 0)
        XCTAssertEqual(cleared.pendingKbiCount, 0)
        XCTAssertEqual(cleared.pendingApprovalCount, 0)
        XCTAssertFalse(cleared.hasUrgentAttention)
    }
}
