import Foundation
import ObjectiveC

/// Associated per-`AppStore` container for Wave 0 security policy, JIT, KBI, watcher, and Touch ID state.
/// Kept outside `AppStore.swift` to avoid bloating the >1200-line legacy facade file.
@MainActor
final class SecurityPolicyStoreState: ObservableObject {
    @Published var hostSecurityById: [String: HostSecurityMetadata] = [:]
    @Published var extendedPolicyRules: [ExtendedPolicyRuleModel] = []
    @Published var extendedApprovals: [ExtendedApprovalRecord] = []
    @Published var activeJitGrants: [JitGrantModel] = []
    @Published var pendingKbiChallenges: [KbiChallengeModel] = []
    @Published var watcherStatus: WatcherStatusResponse?
    var lastWatcherHeartbeatAt: Date?
    @Published var sudoCredentialStatuses: [String: SudoCredentialStatusModel] = [:]
    @Published var isAgentOnlyMode: Bool = false
    @Published var watcherId: String = "macos-app-\(ProcessInfo.processInfo.processIdentifier)"
    @Published var approvalFatigueTracker = ApprovalFatigueTracker()

    /// Injectable Touch ID verifier (defaults to live `LocalAuthentication`).
    var touchIdAuthenticator: any TouchIdAuthenticating = LocalTouchIdAuthenticator()

    /// Optional unit-test RPC interceptor returning encoded JSON `result` payload.
    var rpcInterceptor: ((_ method: String, _ params: [String: Any]) async throws -> Data)?

    var watcherHeartbeatTask: Task<Void, Never>?
    var agentOnlyBootstrapped = false
}

private enum SecurityPolicyAssociatedKeys {
    nonisolated(unsafe) static var state: UInt8 = 0
}

extension AppStore {
    var securityPolicyState: SecurityPolicyStoreState {
        withUnsafePointer(to: &SecurityPolicyAssociatedKeys.state) { keyPtr in
            if let existing = objc_getAssociatedObject(self, keyPtr) as? SecurityPolicyStoreState {
                return existing
            }
            let created = SecurityPolicyStoreState()
            objc_setAssociatedObject(self, keyPtr, created, .OBJC_ASSOCIATION_RETAIN_NONATOMIC)
            return created
        }
    }

    /// Dispatches a JSON-RPC call through `DaemonClient` (or the test interceptor when injected).
    func callSecurityRpc<R: Decodable & Sendable>(_ method: String, params: [String: Any] = [:]) async throws -> R {
        if let interceptor = securityPolicyState.rpcInterceptor {
            let data = try await interceptor(method, params)
            return try JSONDecoder().decode(R.self, from: data)
        }
        return try await client.call(method, params: params)
    }

    private func notifySecurityPolicyChanged() {
        objectWillChange.send()
    }

    // MARK: - Bootstrap for `--agent-only` Menu Bar Mode

    /// Lightweight daemon + policy + approval + watcher bootstrap used when launching without a main window.
    func bootstrapAgentOnly() async {
        let state = securityPolicyState
        state.isAgentOnlyMode = true
        AiApprovalWindowController.shared.bind(store: self)
        notifySecurityPolicyChanged()
        guard !state.agentOnlyBootstrapped else { return }
        state.agentOnlyBootstrapped = true

        do {
            try await client.ensureRunning()
            await reloadAll()
            await ensureVaultAutoReady()
            await loadAiApprovalMode()
            await refreshSecurityPolicySnapshot()
            startApprovalPolling()
            startWatcherHeartbeatLoop(kind: "macos-menubar", ttlSecs: 15)
            installSystemObserversIfNeeded()
            ClientLogger.shared.info("lifecycle", "agent_only.bootstrap_ok", detail: "hosts=\(hosts.count)")
        } catch {
            state.agentOnlyBootstrapped = false
            ClientLogger.shared.error(
                "lifecycle",
                "agent_only.bootstrap_failed",
                detail: error.localizedDescription,
                errorCode: "bootstrap_failed"
            )
            errorMessage = error.localizedDescription
        }
    }

    // MARK: - Host Security Metadata & Tier Policy

    func hostSecurityMetadata(for hostId: String) -> HostSecurityMetadata {
        securityPolicyState.hostSecurityById[hostId] ?? HostSecurityMetadata(id: hostId)
    }

    func hostTier(for hostId: String) -> HostTier {
        hostSecurityMetadata(for: hostId).tier
    }

    func refreshHostSecurityMetadata() async {
        guard let list: [HostSecurityMetadata] = try? await callSecurityRpc("host.list") else {
            return
        }
        let nextMap = Dictionary(uniqueKeysWithValues: list.map { ($0.id, $0) })
        guard nextMap != securityPolicyState.hostSecurityById else { return }
        securityPolicyState.hostSecurityById = nextMap
        notifySecurityPolicyChanged()
    }

    @discardableResult
    func updateHostSecurityPolicy(
        host: String,
        tier: HostTier? = nil,
        allowedWritePaths: [String]? = nil,
        denyPaths: [String]? = nil,
        touchIdSudoEnabled: Bool? = nil,
        countdownSecs: UInt64?? = nil
    ) async throws -> HostSecurityMetadata {
        var params: [String: Any] = ["host": host]
        if let tier {
            params["tier"] = tier.rawValue
        }
        if let allowedWritePaths {
            params["allowed_write_paths"] = allowedWritePaths
        }
        if let denyPaths {
            params["deny_paths"] = denyPaths
        }
        if let touchIdSudoEnabled {
            params["touch_id_sudo_enabled"] = touchIdSudoEnabled
        }
        if let countdownSecs {
            if let value = countdownSecs {
                params["countdown_secs"] = value
            } else {
                params["countdown_secs"] = NSNull()
            }
        }
        let updated: HostSecurityMetadata = try await callSecurityRpc("host.security_policy.set", params: params)
        securityPolicyState.hostSecurityById[updated.id] = updated
        notifySecurityPolicyChanged()
        return updated
    }

    // MARK: - Scoped Policy Rules

    func refreshExtendedPolicyRules() async {
        guard let rules: [ExtendedPolicyRuleModel] = try? await callSecurityRpc("cmd.policy_list") else {
            return
        }
        let legacyRules = rules.map(\.asLegacyRule)
        var changed = false
        if rules != securityPolicyState.extendedPolicyRules {
            securityPolicyState.extendedPolicyRules = rules
            changed = true
        }
        if legacyRules != policyRules {
            policyRules = legacyRules
            changed = true
        }
        if changed {
            notifySecurityPolicyChanged()
        }
    }

    @discardableResult
    func addScopedPolicyRule(
        pattern: String,
        riskLevel: String,
        reason: String? = nil,
        scope: PolicyScope = .global,
        effect: PolicyEffect? = nil
    ) async throws -> ExtendedPolicyRuleModel {
        let cleaned = pattern.trimmingCharacters(in: .whitespacesAndNewlines)
        var params: [String: Any] = [
            "pattern": cleaned,
            "risk_level": riskLevel,
            "scope": scope.jsonDictionary
        ]
        if let reason = reason?.trimmingCharacters(in: .whitespacesAndNewlines), !reason.isEmpty {
            params["reason"] = reason
        }
        if let effect {
            params["effect"] = effect.rawValue
        }
        let rule: ExtendedPolicyRuleModel = try await callSecurityRpc("cmd.policy_add", params: params)
        await refreshExtendedPolicyRules()
        return rule
    }

    // MARK: - Extended Approvals & JIT Grants

    func applyExtendedApprovals(_ fetched: [ExtendedApprovalRecord]) {
        guard fetched != securityPolicyState.extendedApprovals else { return }
        securityPolicyState.extendedApprovals = fetched
        notifySecurityPolicyChanged()
    }

    func refreshExtendedApprovals(onlyPending: Bool = true) async {
        guard let fetched: [ExtendedApprovalRecord] = try? await callSecurityRpc(
            "approval.list",
            params: ["only_pending": onlyPending]
        ) else {
            return
        }
        applyExtendedApprovals(fetched)
    }

    func refreshJitGrants(includeInactive: Bool = false) async {
        guard let grants: [JitGrantModel] = try? await callSecurityRpc(
            "jit.list",
            params: ["include_inactive": includeInactive]
        ) else {
            return
        }
        let nextGrants = grants.filter { includeInactive || $0.isActive() }
        guard nextGrants != securityPolicyState.activeJitGrants else { return }
        securityPolicyState.activeJitGrants = nextGrants
        notifySecurityPolicyChanged()
    }

    @discardableResult
    func grantJit(
        scope: PolicyScope = .global,
        ttlSecs: Int = JitGrantModel.defaultTtlSecs,
        allowedPaths: [String] = [],
        commandPrefixes: [String] = [],
        reason: String? = nil,
        maxWritesPerMin: UInt32? = nil,
        sessionId: String? = nil
    ) async throws -> JitGrantModel {
        var params: [String: Any] = [
            "scope": scope.jsonDictionary,
            "ttl_secs": ttlSecs,
            "allowed_paths": allowedPaths,
            "command_prefixes": commandPrefixes,
            "source": "macos-app"
        ]
        if let reason, !reason.isEmpty { params["reason"] = reason }
        if let maxWritesPerMin { params["max_writes_per_min"] = maxWritesPerMin }
        if let sessionId, !sessionId.isEmpty { params["session_id"] = sessionId }
        let grant: JitGrantModel = try await callSecurityRpc("jit.grant", params: params)
        await refreshJitGrants()
        return grant
    }

    @discardableResult
    func decideApprovalWithJit(
        _ record: ExtendedApprovalRecord,
        ttlSecs: Int = JitGrantModel.defaultTtlSecs,
        scope: PolicyScope? = nil,
        allowedPaths: [String] = [],
        commandPrefixes: [String] = [],
        maxWritesPerMin: UInt32? = nil,
        reason: String? = nil
    ) async throws -> DecideWithJitResponse {
        guard record.canGrantJit else {
            throw DaemonError.rpcError(
                code: "jit_forbidden",
                message: "L3 高危、sudo、只读主机或仅终端接管操作禁止授予 JIT 免批"
            )
        }
        let targetScope = scope ?? .host(record.host_name)
        var params: [String: Any] = [
            "id": record.id,
            "approve": true,
            "ttl_secs": ttlSecs,
            "scope": targetScope.jsonDictionary,
            "allowed_paths": allowedPaths,
            "command_prefixes": commandPrefixes
        ]
        if let maxWritesPerMin { params["max_writes_per_min"] = maxWritesPerMin }
        if let reason, !reason.isEmpty { params["reason"] = reason }
        let response: DecideWithJitResponse = try await callSecurityRpc("approval.decide_with_jit", params: params)
        removeResolvedApproval(id: record.id)
        for autoId in response.auto_approved_ids ?? [] {
            removeResolvedApproval(id: autoId)
        }
        if let grant = response.jit_grant {
            securityPolicyState.activeJitGrants.append(grant)
        }
        securityPolicyState.approvalFatigueTracker.dismissBanner(for: record.host_name)
        notifySecurityPolicyChanged()
        return response
    }

    /// Batch approves eligible L2 approvals or batch rejects any set of pending approvals in one RPC.
    @discardableResult
    func decideApprovalsBatch(ids: [String], approve: Bool) async throws -> DecideBatchResponse {
        guard !ids.isEmpty else {
            return DecideBatchResponse(approved_ids: [], rejected_ids: [], skipped: [])
        }
        let response: DecideBatchResponse = try await callSecurityRpc(
            "approval.decide_batch",
            params: [
                "ids": ids,
                "approve": approve
            ]
        )
        for id in response.approved_ids + response.rejected_ids {
            removeResolvedApproval(id: id)
        }
        notifySecurityPolicyChanged()
        return response
    }

    @discardableResult
    func revokeJit(id: String) async throws -> JitRevokeResponse {
        let res: JitRevokeResponse = try await callSecurityRpc("jit.revoke", params: ["id": id])
        if res.revoked {
            securityPolicyState.activeJitGrants.removeAll { $0.id == id }
            notifySecurityPolicyChanged()
        }
        return res
    }

    /// Emergency kill switch: revokes every active JIT exemption on `porticod`.
    @discardableResult
    func revokeAllJitGrants() async -> Int {
        do {
            let res: JitRevokeAllResponse = try await callSecurityRpc("jit.revoke_all")
            securityPolicyState.activeJitGrants.removeAll()
            notifySecurityPolicyChanged()
            showToast(res.revoked_count > 0 ? "已急停撤销 \(res.revoked_count) 项活跃 JIT 免批" : "当前无活跃 JIT 免批")
            return res.revoked_count
        } catch {
            errorMessage = error.localizedDescription
            return 0
        }
    }

    // MARK: - Touch ID Controlled Sudo Approval & Credentials

    /// Verifies policy eligibility and macOS Touch ID before calling `approval.approve_sudo_touchid`.
    /// Never calls the daemon RPC if local authentication fails, is cancelled, or is unavailable.
    func approveSudoWithTouchId(_ record: ExtendedApprovalRecord) async -> SudoTouchIdApprovalOutcome {
        guard record.isSudo || record.requires_touch_id else {
            return .notSudoCommand
        }
        guard record.host_tier != .readOnly else {
            return .deniedReadOnly
        }

        if let host = hostMatchingName(record.host_name),
           let meta = securityPolicyState.hostSecurityById[host.id],
           !meta.security_policy.touch_id_sudo_enabled
        {
            return .disabledForHost
        }

        let reason = "使用 Touch ID 授权在「\(record.host_name)」上受控执行 sudo 操作"
        let authResult = await securityPolicyState.touchIdAuthenticator.authenticate(
            reason: reason,
            allowDeviceOwnerFallback: true
        )
        guard authResult.isAuthenticated else {
            if case .cancelled = authResult {
                showToast("Touch ID 验证已取消，sudo 操作保持待审批")
            }
            return .authFailed(authResult)
        }

        do {
            let response: SudoTouchIdApprovalResponse = try await callSecurityRpc(
                "approval.approve_sudo_touchid",
                params: [
                    "id": record.id,
                    "touch_id_verified": true
                ]
            )
            removeResolvedApproval(id: record.id)
            notifySecurityPolicyChanged()
            showToast("Touch ID 验证通过，已批准受控 sudo 执行（\(record.host_name)）")
            return .approved(response)
        } catch {
            return .rpcFailed(error.localizedDescription)
        }
    }

    /// Approves a sudo command with a one-shot inline password (never exposed to AI or logs),
    /// optionally saving the credential to the local Vault and enabling Touch ID sudo for future runs.
    func approveSudoWithPassword(
        _ record: ExtendedApprovalRecord,
        password: String,
        saveForTouchId: Bool
    ) async -> SudoPasswordApprovalOutcome {
        guard !password.isEmpty else {
            return .emptyPassword
        }
        guard record.isSudo || record.requires_touch_id else {
            return .notSudoCommand
        }
        guard record.host_tier != .readOnly else {
            return .deniedReadOnly
        }

        do {
            let response: SudoPasswordApprovalResponse = try await callSecurityRpc(
                "approval.approve_sudo_password",
                params: [
                    "id": record.id,
                    "password": password,
                    "save_for_touch_id": saveForTouchId
                ]
            )
            removeResolvedApproval(id: record.id)
            if response.saved_for_touch_id {
                await refreshHostSecurityMetadata()
                _ = await refreshSudoCredentialStatus(for: record.host_name)
                showToast("已受控执行 sudo，并已为「\(record.host_name)」开启 Touch ID 快捷提权")
            } else {
                showToast("已通过一次性密码受控执行 sudo（\(record.host_name)）")
            }
            notifySecurityPolicyChanged()
            return .approved(response)
        } catch {
            return .rpcFailed(error.localizedDescription)
        }
    }

    func refreshSudoCredentialStatus(for hostIdOrName: String) async -> SudoCredentialStatusModel? {
        guard let status: SudoCredentialStatusModel = try? await callSecurityRpc(
            "host.sudo_credential.status",
            params: ["host": hostIdOrName]
        ) else {
            return nil
        }
        if securityPolicyState.sudoCredentialStatuses[status.host_id] != status {
            securityPolicyState.sudoCredentialStatuses[status.host_id] = status
            notifySecurityPolicyChanged()
        }
        return status
    }

    @discardableResult
    func setSudoCredential(for hostIdOrName: String, password: String) async throws -> SudoCredentialStatusModel {
        let status: SudoCredentialStatusModel = try await callSecurityRpc(
            "host.sudo_credential.set",
            params: [
                "host": hostIdOrName,
                "password": password
            ]
        )
        securityPolicyState.sudoCredentialStatuses[status.host_id] = status
        notifySecurityPolicyChanged()
        return status
    }

    func deleteSudoCredential(for hostIdOrName: String) async throws {
        struct DeleteResult: Decodable, Sendable {
            let host_id: String
        }
        let res: DeleteResult = try await callSecurityRpc(
            "host.sudo_credential.delete",
            params: ["host": hostIdOrName]
        )
        securityPolicyState.sudoCredentialStatuses.removeValue(forKey: res.host_id)
        notifySecurityPolicyChanged()
    }

    // MARK: - Keyboard-Interactive (2FA / OTP) Challenges

    func refreshKbiChallenges() async {
        guard let challenges: [KbiChallengeModel] = try? await callSecurityRpc("kbi.list") else {
            return
        }
        let active = challenges.filter { !$0.isExpired() }
        guard active != securityPolicyState.pendingKbiChallenges else { return }
        securityPolicyState.pendingKbiChallenges = active
        notifySecurityPolicyChanged()
    }

    @discardableResult
    func respondToKbiChallenge(
        challengeId: String,
        responses: [String],
        cancelled: Bool = false
    ) async throws -> KbiRespondResponse {
        let payload = KbiChallengeReplyModel(
            challenge_id: challengeId,
            responses: cancelled ? [] : responses,
            cancelled: cancelled
        )
        let res: KbiRespondResponse = try await callSecurityRpc(
            "kbi.respond",
            params: [
                "challenge_id": payload.challenge_id,
                "responses": payload.responses,
                "cancelled": payload.cancelled
            ]
        )
        securityPolicyState.pendingKbiChallenges.removeAll { $0.challenge_id == challengeId }
        notifySecurityPolicyChanged()
        return res
    }

    func cancelKbiChallenge(challengeId: String) async throws {
        let _: KbiRespondResponse = try await callSecurityRpc(
            "kbi.cancel",
            params: ["challenge_id": challengeId]
        )
        securityPolicyState.pendingKbiChallenges.removeAll { $0.challenge_id == challengeId }
        notifySecurityPolicyChanged()
    }

    // MARK: - Approval Watcher Heartbeat (L2 Countdown Safety Floor)

    @discardableResult
    func sendWatcherHeartbeat(
        kind: String = "macos-menubar",
        ttlSecs: UInt64 = 15
    ) async -> WatcherHeartbeatResponse? {
        let state = securityPolicyState
        let pid = UInt32(max(0, ProcessInfo.processInfo.processIdentifier))
        do {
            let res: WatcherHeartbeatResponse = try await callSecurityRpc(
                "approval.watcher_heartbeat",
                params: [
                    "watcher_id": state.watcherId,
                    "kind": kind,
                    "pid": pid,
                    "ttl_secs": ttlSecs
                ]
            )
            state.lastWatcherHeartbeatAt = Date()
            let prevWatchers = state.watcherStatus?.watchers ?? []
            let nextStatus = WatcherStatusResponse(
                active_watchers: res.active_watchers,
                watchers: prevWatchers
            )
            if nextStatus != state.watcherStatus {
                state.watcherStatus = nextStatus
                notifySecurityPolicyChanged()
            }
            return res
        } catch {
            // Log watcher heartbeat failure only when transitioning from previously healthy state to avoid spam.
            if state.lastWatcherHeartbeatAt != nil {
                state.lastWatcherHeartbeatAt = nil
                ClientLogger.shared.warn(
                    "watcher",
                    "watcher.heartbeat_failed",
                    detail: "watcher_id=\(state.watcherId) error=\(error.localizedDescription)"
                )
            }
            return nil
        }
    }

    func unregisterWatcher() async {
        let _: WatcherUnregisterResponse? = try? await callSecurityRpc(
            "approval.watcher_unregister",
            params: ["watcher_id": securityPolicyState.watcherId]
        )
    }

    func refreshWatcherStatus() async {
        guard let status: WatcherStatusResponse = try? await callSecurityRpc("approval.watcher_status") else {
            return
        }
        guard status != securityPolicyState.watcherStatus else { return }
        securityPolicyState.watcherStatus = status
        notifySecurityPolicyChanged()
    }

    /// Performs one watcher heartbeat tick and refreshes lightweight runtime policy state so
    /// `--agent-only` / `.accessory` menu bar counts never freeze at launch values.
    @discardableResult
    func performWatcherHeartbeatTick(
        kind: String = "macos-menubar",
        ttlSecs: UInt64 = 15,
        refreshHostSnapshots: Bool? = nil
    ) async -> WatcherHeartbeatResponse? {
        let hb = await sendWatcherHeartbeat(kind: kind, ttlSecs: ttlSecs)
        await refreshMenuBarLiveState(includeHosts: refreshHostSnapshots ?? securityPolicyState.isAgentOnlyMode)
        return hb
    }

    func refreshMenuBarLiveState(includeHosts: Bool? = nil) async {
        let shouldRefreshHosts = includeHosts ?? securityPolicyState.isAgentOnlyMode
        async let jitTask: Void = refreshJitGrants(includeInactive: false)
        async let kbiTask: Void = refreshKbiChallenges()
        async let approvalsTask: Void = refreshExtendedApprovals(onlyPending: true)
        if shouldRefreshHosts {
            async let hostTask: Void = refreshAgentOnlyHostStatus()
            _ = await (jitTask, kbiTask, approvalsTask, hostTask)
        } else {
            _ = await (jitTask, kbiTask, approvalsTask)
        }
    }

    func refreshAgentOnlyHostStatus() async {
        let fetchedHosts: [PorticoHost]?
        let fetchedSnapshots: [HostSnapshot]?
        if let interceptor = securityPolicyState.rpcInterceptor {
            fetchedHosts = (try? await interceptor("host.list", [:]))
                .flatMap { try? JSONDecoder().decode([PorticoHost].self, from: $0) }
            fetchedSnapshots = (try? await interceptor("host.snapshots", [:]))
                .flatMap { try? JSONDecoder().decode([HostSnapshot].self, from: $0) }
        } else {
            fetchedHosts = try? await client.call("host.list")
            fetchedSnapshots = try? await client.call("host.snapshots")
        }

        var changed = false
        if let fetchedHosts, fetchedHosts != hosts {
            hosts = fetchedHosts
            changed = true
        }
        if let fetchedSnapshots {
            let nextMap = Dictionary(uniqueKeysWithValues: fetchedSnapshots.map { ($0.host_id, $0) })
            if nextMap != snapshots {
                snapshots = nextMap
                changed = true
            }
        }
        if changed {
            notifySecurityPolicyChanged()
        }
    }

    func startWatcherHeartbeatLoop(kind: String = "macos-menubar", ttlSecs: UInt64 = 15) {
        stopWatcherHeartbeatLoop()
        let heartbeatIntervalSecs = TimeInterval(ApprovalPollingSchedule.heartbeatIntervalSecs(forTtl: ttlSecs))
        let pollIntervalNs = ApprovalPollingSchedule.activeIntervalNs
        securityPolicyState.watcherHeartbeatTask = Task { [weak self] in
            var lastHeartbeatAt: TimeInterval?
            while !Task.isCancelled {
                guard let self else { break }
                let now = ProcessInfo.processInfo.systemUptime
                if let last = lastHeartbeatAt, now - last < heartbeatIntervalSecs {
                    if self.approvalPollTask == nil || self.approvalPollTask?.isCancelled == true {
                        await self.pollPendingApprovals(includeActivity: false)
                    }
                } else {
                    _ = await self.performWatcherHeartbeatTick(kind: kind, ttlSecs: ttlSecs)
                    lastHeartbeatAt = ProcessInfo.processInfo.systemUptime
                }
                try? await Task.sleep(nanoseconds: pollIntervalNs)
            }
        }
    }

    func stopWatcherHeartbeatLoop() {
        securityPolicyState.watcherHeartbeatTask?.cancel()
        securityPolicyState.watcherHeartbeatTask = nil
    }

    // MARK: - Combined Snapshot & Menu Bar Summary

    func refreshSecurityPolicySnapshot() async {
        async let hostsTask: Void = refreshHostSecurityMetadata()
        async let rulesTask: Void = refreshExtendedPolicyRules()
        async let approvalsTask: Void = refreshExtendedApprovals(onlyPending: true)
        async let jitTask: Void = refreshJitGrants(includeInactive: false)
        async let kbiTask: Void = refreshKbiChallenges()
        async let watcherTask: Void = refreshWatcherStatus()
        _ = await (hostsTask, rulesTask, approvalsTask, jitTask, kbiTask, watcherTask)
    }

    func makeMenuBarStatusSummary(now: Date = Date()) -> MenuBarStatusSummary {
        let knownHostIds = Set(hosts.map(\.id))
        let onlineCount = knownHostIds.filter { snapshots[$0]?.reachable == true }.count

        let pendingIds = Set(pendingApprovals.map(\.id)).union(
            securityPolicyState.extendedApprovals
                .filter { $0.state == "pending" }
                .map(\.id)
        )
        let pendingKbiCount = securityPolicyState.pendingKbiChallenges
            .filter { !$0.isExpired(at: now) }
            .count
        let activeJitCount = securityPolicyState.activeJitGrants
            .filter { $0.isActive(at: now) }
            .count

        return MenuBarStatusSummary(
            onlineHostCount: onlineCount,
            totalHostCount: hosts.count,
            pendingApprovalCount: pendingIds.count,
            pendingKbiCount: pendingKbiCount,
            activeJitCount: activeJitCount,
            activeWatcherCount: securityPolicyState.watcherStatus?.active_watchers ?? 0,
            isAgentOnlyMode: securityPolicyState.isAgentOnlyMode
        )
    }

    private func removeResolvedApproval(id: String) {
        pendingApprovals.removeAll { $0.id == id }
        seenApprovalIds.remove(id)
        securityPolicyState.extendedApprovals.removeAll { $0.id == id }
        if activeApproval?.id == id {
            activeApproval = pendingApprovals.first
        }
    }
}
