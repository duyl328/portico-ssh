import AppKit
import Foundation
import SwiftUI

/// Shared cadence policy for approval and 2FA/OTP polling so L2 countdown cards
/// (default 5s on STAGING) and KBI prompts always surface within 1 second.
enum ApprovalPollingSchedule {
    static let activeIntervalNs: UInt64 = 800_000_000   // 0.8s (<= 1.0s, strictly < 5s L2 countdown)
    static let idleIntervalNs: UInt64 = 2_500_000_000   // 2.5s fallback when no watcher or session is active
    static let maxActiveLatencySecs: TimeInterval = 1.0

    static func heartbeatIntervalSecs(forTtl ttlSecs: UInt64) -> UInt64 {
        max(3, ttlSecs / 2)
    }

    static func pollIntervalNs(isWatching: Bool) -> UInt64 {
        isWatching ? activeIntervalNs : idleIntervalNs
    }

    /// Throttles heavy `ai.activity` (60-entry JSON) refreshes when the user isn't actively
    /// looking at the AI/Commands views or when the app is backgrounded / menu-bar-only,
    /// while keeping `approval.list` + `kbi.list` on the sub-second watcher cadence.
    static func shouldIncludeActivity(
        tick: UInt64,
        isAppActive: Bool,
        isViewingAi: Bool,
        isAgentOnly: Bool
    ) -> Bool {
        if tick == 0 { return true }
        if isAgentOnly { return tick % 10 == 0 }
        if !isAppActive { return tick % 6 == 0 }
        return isViewingAi ? true : (tick % 2 == 0)
    }

    /// Returns true when newly observed AI activity could have mutated `atomic_commands`,
    /// `playbooks`, `policy_rules`, or `command_suggestions` (including `exec` / `exec_poll`
    /// outcomes distilled by the Self-Evolving Command Dictionary).
    static func shouldRefreshCommands(
        previousTotalCalls: UInt64,
        newTotalCalls: UInt64,
        newEvents: [AiActivityEntryModel]
    ) -> Bool {
        if previousTotalCalls == 0 && newTotalCalls > 0 {
            return true
        }
        return newEvents.contains { ev in
            let act = ev.action.lowercased()
            return act == "exec"
                || act == "exec_poll"
                || act == "exec_start"
                || act.contains("cmd")
                || act.contains("save_command")
                || act.contains("policy")
                || act.contains("playbook")
                || act.contains("run_atomic")
        }
    }
}

/// Live AI approval queue polling, 3-mode approval delegation, macOS Touch ID gate, and terminal handover.
extension AppStore {
    func loadAiApprovalMode() async {
        if let cfg: AiApprovalPolicyConfigModel = try? await client.call("config.ai_approval.get") {
            aiApprovalMode = cfg.mode
        }
    }

    func refreshAtomicCommands() async {
        await refreshCommandsAndPolicies()
    }

    func refreshCommandsAndPolicies() async {
        if let cmds: [AtomicCommandModel] = try? await client.call("cmd.list"), cmds != atomicCommands {
            atomicCommands = cmds
        }
        if let pbs: [PlaybookModel] = try? await client.call("cmd.playbook_list"), pbs != playbooks {
            playbooks = pbs
        }
        if let rules: [PolicyRuleModel] = try? await client.call("cmd.policy_list"), rules != policyRules {
            policyRules = rules
        }
        await refreshCommandSuggestions()
    }

    func saveAtomicCommand(
        editingQuery: String? = nil,
        name: String,
        description: String,
        riskLevel: String,
        template: String,
        params: [AtomicParamSpecModel],
        tags: [String]
    ) async -> String? {
        let paramPayloads: [[String: Any]] = params.map { p in
            var dict: [String: Any] = [
                "name": p.name,
                "description": p.description,
                "required": p.required
            ]
            if let def = p.default_value, !def.isEmpty {
                dict["default_value"] = def
            }
            return dict
        }
        var payload: [String: Any] = [
            "name": name,
            "description": description,
            "risk_level": riskLevel,
            "command_template": template,
            "params": paramPayloads,
            "target_tags": tags
        ]
        let method: String
        if let query = editingQuery {
            method = "cmd.update"
            payload["query"] = query
        } else {
            method = "cmd.add"
        }
        do {
            let saved: AtomicCommandModel = try await client.call(method, params: payload)
            await refreshCommandsAndPolicies()
            showToast(editingQuery == nil ? "已保存原子指令「\(saved.name)」" : "已更新原子指令「\(saved.name)」")
            return nil
        } catch {
            return error.localizedDescription
        }
    }

    func removeAtomicCommand(_ query: String) async {
        do {
            let removed: AtomicCommandModel = try await client.call("cmd.remove", params: ["query": query])
            await refreshCommandsAndPolicies()
            showToast("已删除原子指令「\(removed.name)」")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func savePlaybook(
        editingQuery: String? = nil,
        name: String,
        description: String,
        steps: [String],
        tags: [String]
    ) async -> String? {
        var payload: [String: Any] = [
            "name": name,
            "description": description,
            "steps": steps,
            "target_tags": tags
        ]
        let method: String
        if let query = editingQuery {
            method = "cmd.playbook_update"
            payload["query"] = query
        } else {
            method = "cmd.playbook_add"
        }
        do {
            let saved: PlaybookModel = try await client.call(method, params: payload)
            await refreshCommandsAndPolicies()
            showToast(editingQuery == nil ? "已创建组合流程「\(saved.name)」" : "已更新组合流程「\(saved.name)」")
            return nil
        } catch {
            return error.localizedDescription
        }
    }

    func removePlaybook(_ query: String) async {
        do {
            let removed: PlaybookModel = try await client.call("cmd.playbook_remove", params: ["query": query])
            await refreshCommandsAndPolicies()
            showToast("已删除组合流程「\(removed.name)」")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func runAtomicCommand(_ cmd: AtomicCommandModel, on host: Host, params: [String: String] = [:]) async {
        await runAtomicOrPlaybook(name: cmd.name, on: host, params: params)
    }

    func runAtomicOrPlaybook(name: String, on host: Host, params: [String: String] = [:]) async {
        struct ExecBrief: Decodable {
            let status: String
            let summary: String?
            let lines: [String]?
            let reason: String?
        }
        do {
            let res: ExecBrief = try await client.call(
                "ai.run_atomic",
                params: [
                    "host": host.id,
                    "command": name,
                    "params": params,
                    "source": "macos-app"
                ]
            )
            let detail = res.summary ?? res.reason ?? res.lines?.first ?? res.status
            showToast("\(name) @ \(host.name): \(detail)")
            await pollPendingApprovals()
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func updateAiApprovalMode(_ mode: AiApprovalModeModel) async {
        aiApprovalMode = mode
        do {
            let saved: AiApprovalPolicyConfigModel = try await client.call(
                "config.ai_approval.set",
                params: ["mode": mode.rawValue]
            )
            aiApprovalMode = saved.mode
            showToast("AI 审批模式已切换为「\(saved.mode.title)」")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    var isApprovalWatcherActive: Bool {
        if let heartbeatTask = securityPolicyState.watcherHeartbeatTask, !heartbeatTask.isCancelled {
            return true
        }
        return securityPolicyState.isAgentOnlyMode
            || !pendingApprovals.isEmpty
            || !securityPolicyState.extendedApprovals.isEmpty
            || !securityPolicyState.pendingKbiChallenges.isEmpty
            || !aiActivity.active_sessions.isEmpty
    }

    func currentApprovalPollIntervalNs() -> UInt64 {
        ApprovalPollingSchedule.pollIntervalNs(isWatching: isApprovalWatcherActive)
    }

    func startApprovalPolling() {
        approvalPollTask?.cancel()
        approvalPollTask = Task { [weak self] in
            var tick: UInt64 = 0
            while !Task.isCancelled {
                guard let self else { break }
                let isAppActive = NSApp?.isActive ?? false
                let isViewingAi = self.activeSection == .ai || self.activeSection == .snippets
                let includeActivity = ApprovalPollingSchedule.shouldIncludeActivity(
                    tick: tick,
                    isAppActive: isAppActive,
                    isViewingAi: isViewingAi,
                    isAgentOnly: self.securityPolicyState.isAgentOnlyMode
                )
                await self.pollPendingApprovals(includeActivity: includeActivity)
                tick &+= 1
                let intervalNs = self.currentApprovalPollIntervalNs()
                try? await Task.sleep(nanoseconds: intervalNs)
            }
        }
    }

    func stopApprovalPolling() {
        approvalPollTask?.cancel()
        approvalPollTask = nil
    }

    func pollPendingApprovals(includeActivity: Bool = true) async {
        // Refresh pending KBI 2FA/OTP challenges concurrently in the same lightweight tick
        // so 2FA popups never wait on the 7s watcher heartbeat cycle.
        async let kbiTask: Void = refreshKbiChallenges()

        // Also refresh live AI connections & recent audited activity in the same lightweight tick.
        if includeActivity {
            let activitySnap: AiActivitySnapshotModel?
            if let interceptor = securityPolicyState.rpcInterceptor {
                activitySnap = (try? await interceptor("ai.activity", ["limit": 60]))
                    .flatMap { try? JSONDecoder().decode(AiActivitySnapshotModel.self, from: $0) }
            } else {
                activitySnap = try? await client.call("ai.activity", params: ["limit": 60])
            }
            if let activitySnap {
                let prevEventIds = Set(aiActivity.recent_events.map(\.id))
                let newEvents = activitySnap.recent_events.filter { !prevEventIds.contains($0.id) }
                let needsCommandRefresh = ApprovalPollingSchedule.shouldRefreshCommands(
                    previousTotalCalls: aiActivity.total_calls,
                    newTotalCalls: activitySnap.total_calls,
                    newEvents: newEvents
                )
                if activitySnap != aiActivity {
                    aiActivity = activitySnap
                }
                if needsCommandRefresh {
                    await refreshCommandsAndPolicies()
                }
            }
        }

        let fetchedExtended: [ExtendedApprovalRecord]
        do {
            fetchedExtended = try await callSecurityRpc(
                "approval.list",
                params: ["only_pending": true]
            )
        } catch {
            await kbiTask
            trackUiEvent(
                kind: "ui_error",
                name: "approval.list_failed",
                detail: error.localizedDescription
            )
            return
        }

        await kbiTask

        // Populate ExtendedApprovalRecord BEFORE updating activeApproval so the first HUD frame
        // already has countdown_secs, host_tier, effect, and requires_touch_id with no extra RPC.
        applyExtendedApprovals(fetchedExtended)

        let fetched = fetchedExtended.map(\.asLegacyRecord)
        let previousIds = Set(pendingApprovals.map(\.id))
        let currentIds = Set(fetched.map(\.id))
        if fetched != pendingApprovals {
            pendingApprovals = fetched
        }

        // Prune IDs that were resolved externally (e.g. via CLI or expired).
        let prunedSeenIds = seenApprovalIds.intersection(currentIds)
        if prunedSeenIds != seenApprovalIds {
            seenApprovalIds = prunedSeenIds
        }

        if let current = activeApproval, !currentIds.contains(current.id) {
            activeApproval = fetched.first
        }

        let newlyArrived = fetched.filter { !seenApprovalIds.contains($0.id) }
        guard !newlyArrived.isEmpty else { return }

        for item in newlyArrived {
            seenApprovalIds.insert(item.id)
        }

        guard aiApprovalPopupEnabled else { return }

        if activeApproval == nil {
            activeApproval = newlyArrived.first ?? fetched.first
        }

        // Only surface the standalone floating approval panel when a genuinely new request enters the queue.
        if !currentIds.isSubset(of: previousIds), let active = activeApproval {
            AiApprovalWindowController.shared.sync(store: self, record: active, forceFront: true)
        }
    }

    func openPendingApprovalSheet() {
        if activeApproval == nil {
            activeApproval = pendingApprovals.first
        }
        if let active = activeApproval {
            AiApprovalWindowController.shared.sync(store: self, record: active, forceFront: true)
        }
    }

    func dismissActiveApprovalTemporarily() {
        activeApproval = nil
    }

    func decideApproval(_ record: AiApprovalRecord, approve: Bool) async {
        guard !isDecidingApproval else { return }
        isDecidingApproval = true
        defer { isDecidingApproval = false }

        if approve && aiApprovalBiometricPolicy.requiresBiometric(forRisk: record.risk) {
            let reason = "验证身份以批准 AI 在「\(record.host_name)」上执行远程操作"
            let verified = await LocalDeviceKeyStore.authenticateOwner(reason: reason)
            if !verified {
                showToast("身份验证已取消，操作仍保持待审批")
                return
            }
        }

        do {
            let _: AiApprovalRecord = try await client.call(
                "approval.decide",
                params: [
                    "id": record.id,
                    "approve": approve
                ]
            )
            pendingApprovals.removeAll { $0.id == record.id }
            seenApprovalIds.remove(record.id)
            activeApproval = pendingApprovals.first
            trackUiEvent(
                kind: "ui_action",
                name: approve ? "approval.approved" : "approval.rejected",
                detail: "host=\(record.host_name) risk=\(record.risk)"
            )
            showToast(
                approve
                    ? "已批准 AI 在「\(record.host_name)」上执行操作"
                    : "已拒绝 AI 对「\(record.host_name)」的执行请求"
            )
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    /// Hands the pending AI request over to the human user's native SSH terminal so they can run
    /// `sudo` or enter passwords directly without ever exposing secrets to the AI agent.
    func takeOverApprovalInTerminal(_ record: AiApprovalRecord) async {
        guard !isDecidingApproval else { return }
        isDecidingApproval = true
        defer { isDecidingApproval = false }

        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(record.command, forType: .string)

        if let res: ApprovalHandoverResultModel = try? await client.call(
            "approval.handover",
            params: [
                "id": record.id,
                "terminal": terminalPreference.rawValue
            ]
        ) {
            pendingApprovals.removeAll { $0.id == record.id }
            seenApprovalIds.remove(record.id)
            activeApproval = pendingApprovals.first
            trackUiEvent(
                kind: "ui_action",
                name: "approval.handover",
                detail: "host=\(res.host_name) terminal=\(res.terminal_used)"
            )
            showToast("已在 \(res.terminal_used) 中接管「\(res.host_name)」，跑完后将自动把结果交还 AI（不打断对话）")
            return
        }

        // Legacy daemon fallback: reject AI request, copy command, and open host terminal.
        let _: AiApprovalRecord? = try? await client.call(
            "approval.decide",
            params: [
                "id": record.id,
                "approve": false
            ]
        )
        pendingApprovals.removeAll { $0.id == record.id }
        seenApprovalIds.remove(record.id)
        activeApproval = pendingApprovals.first
        trackUiEvent(kind: "ui_action", name: "approval.handover_fallback", detail: "host=\(record.host_name)")

        if let targetHost = hostMatchingApproval(record) {
            await launchExternalTerminal(for: targetHost)
            showToast("已拒绝 AI 执行并打开「\(targetHost.name)」终端（命令已复制到剪贴板）")
        } else {
            showToast("已拒绝 AI 执行，命令已复制到剪贴板")
        }
    }

    func hostMatchingApproval(_ record: AiApprovalRecord) -> Host? {
        hosts.first {
            $0.name.caseInsensitiveCompare(record.host_name) == .orderedSame
                || ($0.alias?.caseInsensitiveCompare(record.host_name) == .orderedSame)
        }
    }

    var hasActiveAiConnection: Bool {
        !aiActivity.active_sessions.isEmpty
    }

    var aiSidebarTitle: String {
        if let first = aiActivity.active_sessions.first {
            let short = first.client_name
                .replacingOccurrences(of: "-mcp-client", with: "")
                .replacingOccurrences(of: "_mcp_client", with: "")
            return "AI · \(short)"
        }
        return "AI 桥接"
    }

    var aiSidebarBadge: String? {
        if !pendingApprovals.isEmpty {
            return "\(pendingApprovals.count)"
        }
        if !aiActivity.active_sessions.isEmpty {
            return "\(aiActivity.active_sessions.count)"
        }
        if aiActivity.total_calls > 0 {
            return "\(aiActivity.total_calls)"
        }
        return nil
    }

    func refreshDetectedAgents() async {
        if let list: [DetectedAgentModel] = try? await client.call("agent.detect") {
            detectedAgents = list
        }
    }

    func installAgentIntegration(_ agentId: String) async {
        busyAgentIds.insert(agentId)
        defer { busyAgentIds.remove(agentId) }
        do {
            let _: AgentInstallReportModel = try await client.call(
                "agent.install",
                params: ["targets": [agentId], "include_mcp": true]
            )
            await refreshDetectedAgents()
            showToast("已完成 \(agentId) 的增量接入（Skill + MCP）")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func uninstallAgentIntegration(_ agentId: String) async {
        busyAgentIds.insert(agentId)
        defer { busyAgentIds.remove(agentId) }
        do {
            let _: AgentInstallReportModel = try await client.call(
                "agent.uninstall",
                params: ["targets": [agentId]]
            )
            await refreshDetectedAgents()
            showToast("已移除 \(agentId) 中的 Portico 配置")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func clearAiActivityLog() async {
        let _: SimpleOkResult? = try? await client.call("ai.activity_clear")
        aiActivity = AiActivitySnapshotModel(
            active_sessions: aiActivity.active_sessions,
            recent_events: [],
            total_calls: aiActivity.total_calls
        )
    }

    func addAiPolicyRule(pattern: String, riskLevel: String, reason: String) async {
        let cleaned = pattern.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleaned.isEmpty else { return }
        do {
            var payload: [String: Any] = [
                "pattern": cleaned,
                "risk_level": riskLevel
            ]
            let cleanReason = reason.trimmingCharacters(in: .whitespacesAndNewlines)
            if !cleanReason.isEmpty {
                payload["reason"] = cleanReason
            }
            let _: PolicyRuleModel = try await client.call("cmd.policy_add", params: payload)
            await refreshCommandsAndPolicies()
            showToast("已将「\(cleaned)」加入 \(riskLevel == "high_risk" ? "L3 高危拦截" : "策略") 规则")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func removePolicyRule(_ id: String) async {
        do {
            let removed: PolicyRuleModel = try await client.call("cmd.policy_remove", params: ["id": id])
            await refreshCommandsAndPolicies()
            showToast("已删除安全策略规则「\(removed.pattern)」")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func hostMatchingName(_ name: String?) -> Host? {
        guard let name, !name.isEmpty else { return nil }
        return hosts.first {
            $0.name.caseInsensitiveCompare(name) == .orderedSame
                || ($0.alias?.caseInsensitiveCompare(name) == .orderedSame)
        }
    }
}
