import Combine
import Foundation
import XCTest
@testable import PorticoApp

@MainActor
final class ApprovalWatcherPollingLatencyTests: XCTestCase {
    private var activeStores: [AppStore] = []

    override func tearDown() {
        for store in activeStores {
            store.stopApprovalPolling()
            store.stopWatcherHeartbeatLoop()
        }
        activeStores.removeAll()
        AiApprovalWindowController.shared.resetForTesting()
        super.tearDown()
    }

    private func makeStore() -> AppStore {
        let store = AppStore()
        store.aiApprovalPopupEnabled = true
        activeStores.append(store)
        return store
    }

    // MARK: - 1. Active Polling Interval Policy

    func testActiveListeningIntervalIsAtMostOneSecond() {
        XCTAssertLessThanOrEqual(
            ApprovalPollingSchedule.activeIntervalNs,
            1_000_000_000,
            "Active approval/KBI polling must be <= 1.0s so 5s STAGING L2 countdown and 2FA surface promptly"
        )
        XCTAssertLessThan(
            ApprovalPollingSchedule.activeIntervalNs,
            5_000_000_000,
            "Active polling must be strictly faster than the default 5s L2 countdown window"
        )
        XCTAssertLessThan(
            ApprovalPollingSchedule.idleIntervalNs,
            5_000_000_000,
            "Fallback idle polling must also remain faster than the 5s L2 countdown window"
        )

        let store = makeStore()
        XCTAssertFalse(store.isApprovalWatcherActive)
        XCTAssertEqual(store.currentApprovalPollIntervalNs(), ApprovalPollingSchedule.idleIntervalNs)

        // Agent-only menu bar mode counts as active listening.
        store.securityPolicyState.isAgentOnlyMode = true
        XCTAssertTrue(store.isApprovalWatcherActive)
        XCTAssertLessThanOrEqual(store.currentApprovalPollIntervalNs(), 1_000_000_000)
        store.securityPolicyState.isAgentOnlyMode = false

        // Active AI session counts as active listening.
        store.aiActivity = AiActivitySnapshotModel(
            active_sessions: [
                AiClientSessionModel(
                    session_id: "sess-1",
                    client_name: "codex",
                    client_version: nil,
                    transport: "stdio",
                    pid: nil,
                    connected_at: "2026-12-22T08:00:00Z",
                    last_seen_at: "2026-12-22T08:00:00Z",
                    last_host: "staging-api",
                    call_count: 1
                )
            ],
            recent_events: [],
            total_calls: 1
        )
        XCTAssertTrue(store.isApprovalWatcherActive)
        XCTAssertLessThanOrEqual(store.currentApprovalPollIntervalNs(), 1_000_000_000)
        store.aiActivity = .empty

        // Pending KBI challenge counts as active listening.
        store.securityPolicyState.pendingKbiChallenges = [
            KbiChallengeModel(
                challenge_id: "kbi-active",
                host_name: "bastion-1",
                created_at: "2026-12-22T08:00:00Z",
                expires_at: "2099-01-01T00:05:00Z"
            )
        ]
        XCTAssertTrue(store.isApprovalWatcherActive)
        XCTAssertLessThanOrEqual(store.currentApprovalPollIntervalNs(), 1_000_000_000)
        store.securityPolicyState.pendingKbiChallenges = []

        // Running watcher heartbeat task counts as active listening even with empty queues/sessions.
        store.securityPolicyState.rpcInterceptor = { method, params in
            switch method {
            case "approval.watcher_heartbeat":
                let payload: [String: Any] = [
                    "ok": true,
                    "watcher_id": params["watcher_id"] as? String ?? "",
                    "active_watchers": 1,
                    "expires_at": "2099-01-01T00:00:15Z"
                ]
                return try JSONSerialization.data(withJSONObject: payload)
            case "jit.list", "kbi.list", "approval.list", "host.list", "host.snapshots":
                return Data("[]".utf8)
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }
        store.startWatcherHeartbeatLoop(kind: "macos-menubar", ttlSecs: 15)
        XCTAssertTrue(store.isApprovalWatcherActive)
        XCTAssertLessThanOrEqual(store.currentApprovalPollIntervalNs(), 1_000_000_000)
        store.stopWatcherHeartbeatLoop()
        XCTAssertFalse(store.isApprovalWatcherActive)
    }

    // MARK: - 2. Single-Tick Extended Approval Decode & Concurrent KBI Refresh

    func testSingleApprovalPollPopulatesExtendedMetadataAndKbiChallengesImmediately() async throws {
        let store = makeStore()
        AiApprovalWindowController.shared.bind(store: store)

        let stagingPayload = """
        [
          {
            "id": "ap-staging-countdown",
            "host_name": "staging-api",
            "command": "systemctl reload nginx",
            "risk": "controlled",
            "reason": "staging L2 reload",
            "host_cautions": ["Reloads edge workers"],
            "source": "mcp",
            "state": "pending",
            "created_at": "2026-12-22T08:00:00Z",
            "host_tier": "staging",
            "effect": "countdown_auto",
            "countdown_secs": 5,
            "matched_rule": "staging_l2_countdown",
            "requires_touch_id": false
          },
          {
            "id": "ap-prod-sudo",
            "host_name": "prod-db",
            "command": "sudo systemctl restart postgresql",
            "risk": "high_risk",
            "reason": "sudo escalation",
            "host_cautions": [],
            "source": "mcp",
            "state": "pending",
            "created_at": "2026-12-22T08:00:01Z",
            "host_tier": "prod",
            "effect": "ask",
            "countdown_secs": null,
            "matched_rule": "prod_l3_sudo",
            "requires_touch_id": true
          }
        ]
        """

        let kbiPayload = """
        [
          {
            "challenge_id": "kbi-live-2fa",
            "host_name": "bastion-prod",
            "username": "ops",
            "name": "MFA",
            "instructions": "Enter 6-digit OTP",
            "prompts": [{"prompt": "OTP:", "echo": false}],
            "created_at": "2026-12-22T08:00:00Z",
            "expires_at": "2099-01-01T00:05:00Z"
          },
          {
            "challenge_id": "kbi-expired",
            "host_name": "bastion-old",
            "username": "ops",
            "prompts": [{"prompt": "OTP:", "echo": false}],
            "created_at": "2020-01-01T00:00:00Z",
            "expires_at": "2020-01-01T00:01:00Z"
          }
        ]
        """

        var approvalListCalls = 0
        var kbiListCalls = 0
        var hostListCalls = 0
        store.securityPolicyState.rpcInterceptor = { method, _ in
            switch method {
            case "approval.list":
                approvalListCalls += 1
                return Data(stagingPayload.utf8)
            case "kbi.list":
                kbiListCalls += 1
                return Data(kbiPayload.utf8)
            case "ai.activity":
                return Data("""
                {"active_sessions":[],"recent_events":[],"total_calls":0}
                """.utf8)
            case "host.list":
                hostListCalls += 1
                return Data("[]".utf8)
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        await store.pollPendingApprovals()
        try await Task.sleep(nanoseconds: 50_000_000)

        // Exactly one approval.list and one kbi.list in a single polling tick.
        XCTAssertEqual(approvalListCalls, 1)
        XCTAssertEqual(kbiListCalls, 1)

        // Extended metadata is populated immediately on first tick.
        XCTAssertEqual(store.securityPolicyState.extendedApprovals.count, 2)
        let stagingExt = try XCTUnwrap(
            store.securityPolicyState.extendedApprovals.first(where: { $0.id == "ap-staging-countdown" })
        )
        XCTAssertEqual(stagingExt.host_tier, .staging)
        XCTAssertEqual(stagingExt.effect, .countdownAuto)
        XCTAssertEqual(stagingExt.countdown_secs, 5)
        XCTAssertEqual(stagingExt.matched_rule, "staging_l2_countdown")
        XCTAssertFalse(stagingExt.requires_touch_id)

        let prodExt = try XCTUnwrap(
            store.securityPolicyState.extendedApprovals.first(where: { $0.id == "ap-prod-sudo" })
        )
        XCTAssertEqual(prodExt.host_tier, .prod)
        XCTAssertEqual(prodExt.effect, .ask)
        XCTAssertNil(prodExt.countdown_secs)
        XCTAssertTrue(prodExt.requires_touch_id)

        // First-frame HUD resolution uses the decoded extended metadata with no extra RPC.
        let active = try XCTUnwrap(store.activeApproval)
        XCTAssertEqual(active.id, "ap-staging-countdown")
        let resolvedForHud = ApprovalHudResolver.resolveExtendedRecord(
            from: active,
            extendedApprovals: store.securityPolicyState.extendedApprovals,
            hostSecurity: nil
        )
        XCTAssertEqual(resolvedForHud.host_tier, .staging)
        XCTAssertEqual(resolvedForHud.effect, .countdownAuto)
        XCTAssertEqual(resolvedForHud.countdown_secs, 5)
        XCTAssertTrue(resolvedForHud.isCountdownAllowed)

        let hudActions = ApprovalHudActionSpec.resolve(
            record: resolvedForHud,
            hostTouchIdSudoEnabled: nil,
            hasMatchedHost: false,
            globalBiometricRequired: false
        )
        XCTAssertTrue(hudActions.showCountdownBar, "First HUD frame must show the L2 countdown bar directly")

        // Guard confirms no secondary approval.list RPC is needed for the surfaced approval.
        await AiApprovalWindowController.shared.refreshMissingMetadataIfNeeded(for: active, store: store)
        XCTAssertEqual(approvalListCalls, 1)
        XCTAssertEqual(hostListCalls, 1)

        // Pending KBI challenges refreshed and expired challenges filtered out in the same tick.
        XCTAssertEqual(store.securityPolicyState.pendingKbiChallenges.map(\.challenge_id), ["kbi-live-2fa"])
        XCTAssertEqual(AiApprovalWindowController.shared.activeKbiChallenge?.challenge_id, "kbi-live-2fa")
    }

    func testLegacyApprovalListJsonStillDecodesInSinglePollTick() async throws {
        let store = makeStore()
        let legacyJson = """
        [
          {
            "id": "ap-legacy-1",
            "host_name": "legacy-host",
            "command": "docker ps",
            "risk": "controlled",
            "reason": "legacy daemon response",
            "state": "pending",
            "created_at": "2026-12-22T08:00:00Z"
          }
        ]
        """
        store.securityPolicyState.rpcInterceptor = { method, _ in
            switch method {
            case "approval.list":
                return Data(legacyJson.utf8)
            case "kbi.list":
                return Data("[]".utf8)
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        await store.pollPendingApprovals(includeActivity: false)
        let ext = try XCTUnwrap(store.securityPolicyState.extendedApprovals.first)
        XCTAssertEqual(ext.id, "ap-legacy-1")
        XCTAssertEqual(ext.host_tier, .dev)
        XCTAssertEqual(ext.effect, .ask)
        XCTAssertNil(ext.countdown_secs)
        XCTAssertFalse(ext.requires_touch_id)
        XCTAssertEqual(store.activeApproval?.id, "ap-legacy-1")
    }

    // MARK: - 3. Real Loop Sub-Second Cadence (No 5s/7s Stall)

    func testWatcherHeartbeatLoopSubPollsApprovalsAndKbiUnderOneSecondWithoutHeartbeatSpam() async throws {
        let store = makeStore()
        AiApprovalWindowController.shared.bind(store: store)

        let stagingJson = """
        [
          {
            "id": "ap-fast-staging",
            "host_name": "staging-web",
            "command": "systemctl reload nginx",
            "risk": "controlled",
            "reason": "fast popup check",
            "host_cautions": [],
            "source": "mcp",
            "state": "pending",
            "created_at": "2026-12-22T08:00:00Z",
            "host_tier": "staging",
            "effect": "countdown_auto",
            "countdown_secs": 5,
            "matched_rule": "staging_l2_countdown",
            "requires_touch_id": false
          }
        ]
        """
        let kbiJson = """
        [
          {
            "challenge_id": "kbi-fast-2fa",
            "host_name": "bastion-fast",
            "username": "ops",
            "prompts": [{"prompt": "OTP:", "echo": false}],
            "created_at": "2026-12-22T08:00:00Z",
            "expires_at": "2099-01-01T00:05:00Z"
          }
        ]
        """

        var heartbeatCalls = 0
        var approvalCalls = 0
        var kbiCalls = 0
        var serveNewItems = false
        var approvalTimestamps: [TimeInterval] = []

        store.securityPolicyState.rpcInterceptor = { method, params in
            switch method {
            case "approval.watcher_heartbeat":
                heartbeatCalls += 1
                let payload: [String: Any] = [
                    "ok": true,
                    "watcher_id": params["watcher_id"] as? String ?? "",
                    "active_watchers": 1,
                    "expires_at": "2099-01-01T00:00:15Z"
                ]
                return try JSONSerialization.data(withJSONObject: payload)
            case "approval.list":
                approvalCalls += 1
                approvalTimestamps.append(ProcessInfo.processInfo.systemUptime)
                return Data((serveNewItems ? stagingJson : "[]").utf8)
            case "kbi.list":
                kbiCalls += 1
                return Data((serveNewItems ? kbiJson : "[]").utf8)
            case "jit.list", "host.list", "host.snapshots":
                return Data("[]".utf8)
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        store.startWatcherHeartbeatLoop(kind: "macos-menubar", ttlSecs: 15)

        // Wait for the initial t=0 heartbeat tick to settle.
        let initialDeadline = ProcessInfo.processInfo.systemUptime + 1.0
        while (heartbeatCalls < 1 || approvalCalls < 1 || kbiCalls < 1)
                && ProcessInfo.processInfo.systemUptime < initialDeadline {
            try await Task.sleep(nanoseconds: 20_000_000)
        }
        XCTAssertEqual(heartbeatCalls, 1)

        // Flip daemon state after t=0 and verify both approval and 2FA arrive within ~1s (not 7s).
        serveNewItems = true
        let injectedAt = ProcessInfo.processInfo.systemUptime
        let arrivalDeadline = injectedAt + 1.5
        while (store.activeApproval == nil || store.securityPolicyState.pendingKbiChallenges.isEmpty)
                && ProcessInfo.processInfo.systemUptime < arrivalDeadline {
            try await Task.sleep(nanoseconds: 25_000_000)
        }
        let elapsed = ProcessInfo.processInfo.systemUptime - injectedAt

        store.stopWatcherHeartbeatLoop()

        XCTAssertLessThan(elapsed, 1.5, "Approval and 2FA must surface far faster than the 7s heartbeat cycle")
        XCTAssertEqual(heartbeatCalls, 1, "Daemon watcher heartbeat must stay on the 7s cadence, not spam every 0.8s")
        XCTAssertGreaterThanOrEqual(approvalCalls, 2)
        XCTAssertGreaterThanOrEqual(kbiCalls, 2)

        if approvalTimestamps.count >= 2 {
            let delta = approvalTimestamps[1] - approvalTimestamps[0]
            XCTAssertLessThanOrEqual(delta, 1.2, "Sub-poll cadence should be ~0.8s (strictly <= 1.2s with scheduler jitter)")
        }

        XCTAssertEqual(store.activeApproval?.id, "ap-fast-staging")
        let ext = try XCTUnwrap(store.securityPolicyState.extendedApprovals.first(where: { $0.id == "ap-fast-staging" }))
        XCTAssertEqual(ext.countdown_secs, 5)
        XCTAssertEqual(ext.effect, .countdownAuto)
        XCTAssertEqual(ext.host_tier, .staging)
        XCTAssertEqual(store.securityPolicyState.pendingKbiChallenges.map(\.challenge_id), ["kbi-fast-2fa"])
    }

    func testApprovalPollingLoopRunsSubSecondWhenWatcherIsActiveEvenWithEmptyQueues() async throws {
        let store = makeStore()
        var approvalTimestamps: [TimeInterval] = []
        var activityCalls = 0
        var approvalCalls = 0
        var kbiCalls = 0

        store.securityPolicyState.rpcInterceptor = { method, params in
            switch method {
            case "approval.watcher_heartbeat":
                let payload: [String: Any] = [
                    "ok": true,
                    "watcher_id": params["watcher_id"] as? String ?? "",
                    "active_watchers": 1,
                    "expires_at": "2099-01-01T00:00:15Z"
                ]
                return try JSONSerialization.data(withJSONObject: payload)
            case "approval.list":
                approvalCalls += 1
                approvalTimestamps.append(ProcessInfo.processInfo.systemUptime)
                return Data("[]".utf8)
            case "kbi.list":
                kbiCalls += 1
                return Data("[]".utf8)
            case "ai.activity":
                activityCalls += 1
                return Data("""
                {"active_sessions":[],"recent_events":[],"total_calls":0}
                """.utf8)
            case "jit.list", "host.list", "host.snapshots":
                return Data("[]".utf8)
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        store.startWatcherHeartbeatLoop(kind: "macos-menubar", ttlSecs: 15)
        store.startApprovalPolling()

        // T=0 heartbeat tick (1 each) + 2 approval poll ticks (2 each) = 3, proving the approval loop
        // itself wakes every ~0.8s (not 5s) when queues are empty while throttling heavy ai.activity.
        let deadline = ProcessInfo.processInfo.systemUptime + 1.5
        while (approvalCalls < 3 || kbiCalls < 3)
                && ProcessInfo.processInfo.systemUptime < deadline {
            try await Task.sleep(nanoseconds: 25_000_000)
        }

        store.stopApprovalPolling()
        store.stopWatcherHeartbeatLoop()

        XCTAssertEqual(approvalCalls, 3, "Watcher sub-ticks must not duplicate approval.list while approvalPollTask runs")
        XCTAssertEqual(kbiCalls, 3, "Watcher sub-ticks must not duplicate kbi.list while approvalPollTask runs")
        XCTAssertEqual(activityCalls, 1, "Background ai.activity should run on initial tick and throttle on subsequent idle ticks")
        if approvalTimestamps.count >= 3 {
            let delta = approvalTimestamps[2] - approvalTimestamps[1]
            XCTAssertLessThanOrEqual(delta, 1.2, "Approval poll loop interval should be ~0.8s (strictly <= 1.2s with jitter)")
        }
    }

    // MARK: - 4. Idle CPU Regression Guards (Zero Redundant objectWillChange & Activity Throttling)

    func testBackgroundActivityPollScheduleThrottlesWithoutSlowingApprovals() {
        XCTAssertTrue(ApprovalPollingSchedule.shouldIncludeActivity(tick: 0, isAppActive: false, isViewingAi: false, isAgentOnly: true))
        XCTAssertFalse(ApprovalPollingSchedule.shouldIncludeActivity(tick: 1, isAppActive: false, isViewingAi: false, isAgentOnly: true))
        XCTAssertTrue(ApprovalPollingSchedule.shouldIncludeActivity(tick: 10, isAppActive: false, isViewingAi: false, isAgentOnly: true))

        XCTAssertFalse(ApprovalPollingSchedule.shouldIncludeActivity(tick: 1, isAppActive: false, isViewingAi: true, isAgentOnly: false))
        XCTAssertTrue(ApprovalPollingSchedule.shouldIncludeActivity(tick: 6, isAppActive: false, isViewingAi: true, isAgentOnly: false))

        XCTAssertTrue(ApprovalPollingSchedule.shouldIncludeActivity(tick: 1, isAppActive: true, isViewingAi: true, isAgentOnly: false))
        XCTAssertFalse(ApprovalPollingSchedule.shouldIncludeActivity(tick: 1, isAppActive: true, isViewingAi: false, isAgentOnly: false))
        XCTAssertTrue(ApprovalPollingSchedule.shouldIncludeActivity(tick: 2, isAppActive: true, isViewingAi: false, isAgentOnly: false))
    }

    func testIdleApprovalPollAndHeartbeatEmitZeroRedundantObjectWillChangeEvents() async {
        let store = makeStore()
        let emptyActivity = Data("""
        {"active_sessions":[],"recent_events":[],"total_calls":0}
        """.utf8)
        let sudoStatusJson = Data("""
        {"host_id":"h1","host_name":"dev-box","touch_id_sudo_enabled":false,"has_stored_password":false}
        """.utf8)

        store.securityPolicyState.rpcInterceptor = { method, params in
            switch method {
            case "approval.list", "kbi.list", "jit.list", "cmd.policy_list":
                return Data("[]".utf8)
            case "ai.activity":
                return emptyActivity
            case "approval.watcher_heartbeat":
                let payload: [String: Any] = [
                    "ok": true,
                    "watcher_id": params["watcher_id"] as? String ?? "",
                    "active_watchers": 1,
                    "expires_at": "2099-01-01T00:00:15Z"
                ]
                return try JSONSerialization.data(withJSONObject: payload)
            case "approval.watcher_status":
                return Data("""
                {"active_watchers":1,"watchers":[]}
                """.utf8)
            case "host.sudo_credential.status":
                return sudoStatusJson
            default:
                throw DaemonError.rpcError(code: "unexpected", message: method)
            }
        }

        // Prime initial steady state.
        await store.pollPendingApprovals(includeActivity: true)
        _ = await store.sendWatcherHeartbeat(kind: "macos-menubar", ttlSecs: 15)
        await store.refreshJitGrants(includeInactive: false)
        await store.refreshExtendedPolicyRules()
        await store.refreshWatcherStatus()
        _ = await store.refreshSudoCredentialStatus(for: "h1")

        // Subscribe after steady state: repeated unchanged idle polls MUST emit zero notifications.
        var storeChangeCount = 0
        var policyStateChangeCount = 0
        var cancellables: Set<AnyCancellable> = []
        store.objectWillChange
            .sink { storeChangeCount += 1 }
            .store(in: &cancellables)
        store.securityPolicyState.objectWillChange
            .sink { policyStateChangeCount += 1 }
            .store(in: &cancellables)

        for _ in 0..<5 {
            await store.pollPendingApprovals(includeActivity: true)
            _ = await store.sendWatcherHeartbeat(kind: "macos-menubar", ttlSecs: 15)
            await store.refreshJitGrants(includeInactive: false)
            await store.refreshExtendedPolicyRules()
            await store.refreshWatcherStatus()
            _ = await store.refreshSudoCredentialStatus(for: "h1")
        }

        XCTAssertEqual(storeChangeCount, 0, "Unchanged idle polls must never emit AppStore.objectWillChange")
        XCTAssertEqual(policyStateChangeCount, 0, "Unchanged idle polls/heartbeats must never emit SecurityPolicyStoreState.objectWillChange")
    }
}
