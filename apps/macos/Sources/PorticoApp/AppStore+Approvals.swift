import AppKit
import Foundation
import SwiftUI

/// Live AI approval queue polling, 3-mode approval delegation, macOS Touch ID gate, and terminal handover.
extension AppStore {
    func loadAiApprovalMode() async {
        if let cfg: AiApprovalPolicyConfigModel = try? await client.call("config.ai_approval.get") {
            aiApprovalMode = cfg.mode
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

    func startApprovalPolling() {
        approvalPollTask?.cancel()
        approvalPollTask = Task { [weak self] in
            while !Task.isCancelled {
                if let self {
                    await self.pollPendingApprovals()
                }
                try? await Task.sleep(nanoseconds: 1_200_000_000)
            }
        }
    }

    func stopApprovalPolling() {
        approvalPollTask?.cancel()
        approvalPollTask = nil
    }

    func pollPendingApprovals() async {
        // Also refresh live AI connections & recent audited activity in the same lightweight tick.
        if let activitySnap: AiActivitySnapshotModel = try? await client.call(
            "ai.activity",
            params: ["limit": 60]
        ) {
            if activitySnap != aiActivity {
                aiActivity = activitySnap
            }
        }

        guard let fetched: [AiApprovalRecord] = try? await client.call(
            "approval.list",
            params: ["only_pending": true]
        ) else {
            return
        }

        let previousIds = Set(pendingApprovals.map(\.id))
        let currentIds = Set(fetched.map(\.id))
        pendingApprovals = fetched

        // Prune IDs that were resolved externally (e.g. via CLI or expired).
        seenApprovalIds = seenApprovalIds.intersection(currentIds)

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

        // Only surface the Portico window when a genuinely new request enters the queue.
        if !currentIds.isSubset(of: previousIds) {
            bringMainWindowForwardForApproval()
        }
    }

    func openPendingApprovalSheet() {
        if activeApproval == nil {
            activeApproval = pendingApprovals.first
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
            showToast(
                approve
                    ? "已批准 AI 在「\(record.host_name)」上执行操作"
                    : "已拒绝 AI 对「\(record.host_name)」的执行请求"
            )
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    /// Rejects the AI execution cleanly, copies the requested command to clipboard, and opens a
    /// native terminal on the target host so the user can inspect or run it manually.
    func takeOverApprovalInTerminal(_ record: AiApprovalRecord) async {
        guard !isDecidingApproval else { return }
        isDecidingApproval = true
        defer { isDecidingApproval = false }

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

        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(record.command, forType: .string)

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
            let _: [String: String]? = try? await client.call(
                "cmd.policy_add",
                params: [
                    "pattern": cleaned,
                    "risk_level": riskLevel,
                    "reason": reason
                ]
            )
            showToast("已将「\(cleaned)」加入 \(riskLevel == "high_risk" ? "L3 高危拦截" : "策略") 规则")
        }
    }

    func hostMatchingName(_ name: String?) -> Host? {
        guard let name, !name.isEmpty else { return nil }
        return hosts.first {
            $0.name.caseInsensitiveCompare(name) == .orderedSame
                || ($0.alias?.caseInsensitiveCompare(name) == .orderedSame)
        }
    }

    private func bringMainWindowForwardForApproval() {
        let window = mainWindowProvider?()
            ?? NSApp.windows.first(where: { $0.canBecomeKey && !($0 is NSPanel) })
            ?? NSApp.mainWindow

        NSApp.unhide(nil)
        if let window {
            if window.isMiniaturized {
                window.deminiaturize(nil)
            }
            window.makeKeyAndOrderFront(nil)
        }
        NSApp.activate(ignoringOtherApps: true)
    }
}
