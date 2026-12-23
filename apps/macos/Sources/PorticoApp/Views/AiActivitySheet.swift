import AppKit
import SwiftUI

/// Live AI Bridge observability panel:
/// 1. Shows currently connected MCP AI clients (Codex / Claude Code / Cursor / etc.)
/// 2. Chronological audit timeline showing both what AI invoked AND the exact output it received
/// 3. Inline policy controls (switch 3-mode approval policy, promote risky commands to L3 rule, open host terminal)
/// 4. One-click incremental Skill + MCP installer for detected local Agents
struct AiActivitySheet: View {
    @ObservedObject var store: AppStore
    var isEmbeddedPage: Bool = false
    @Environment(\.dismiss) private var dismiss

    enum Tab: String, CaseIterable {
        case activity = "调用记录"
        case commands = "指令与策略"
        case agents = "本机 Agent"
    }

    private var visibleTabs: [Tab] {
        isEmbeddedPage ? [.activity, .agents] : Tab.allCases
    }

    @State private var activeTab: Tab = .activity
    @State private var selectedEventId: String?
    @State private var prefillCommandTemplate: String?
    @State private var selectedSessionKey: String?
    @State private var selectedHost: String?
    @State private var feedMode: AiActivityFeedMode = .groupedBySession
    @State private var collapsedGroupKeys: Set<String> = []

    private var organized: AiActivityOrganizedResult {
        AiActivityOrganizer.organize(
            snapshot: store.aiActivity,
            selectedSessionKey: selectedSessionKey,
            selectedHost: selectedHost
        )
    }

    private var selectedEvent: AiActivityEntryModel? {
        let visibleEvents = organized.timelineItems.map(\.primary)
        if let id = selectedEventId,
           let found = visibleEvents.first(where: { $0.id == id })
        {
            return found
        }
        return visibleEvents.first
    }

    var body: some View {
        VStack(spacing: 0) {
            headerBar
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            if activeTab == .activity {
                activityContent
            } else if activeTab == .commands {
                commandsContent
            } else {
                agentsContent
            }
        }
        .frame(
            minWidth: isEmbeddedPage ? nil : 820,
            maxWidth: isEmbeddedPage ? .infinity : 820,
            minHeight: isEmbeddedPage ? nil : 560,
            maxHeight: isEmbeddedPage ? .infinity : 560
        )
        .background(isEmbeddedPage ? PorticoTheme.workspaceBg : PorticoTheme.modalBg)
        .accessibilityIdentifier("portico-page-ai")
        .task {
            await store.pollPendingApprovals()
            await store.refreshDetectedAgents()
            await store.refreshCommandsAndPolicies()
        }
    }

    private var headerBar: some View {
        HStack(spacing: 12) {
            if !isEmbeddedPage {
                HStack(spacing: 8) {
                    Circle()
                        .fill(store.hasActiveAiConnection ? PorticoTheme.healthy : PorticoTheme.textTertiary.opacity(0.45))
                        .frame(width: 8, height: 8)
                    Text("AI 桥接与实时调用")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                }
            }

            Picker("", selection: $activeTab) {
                ForEach(visibleTabs, id: \.self) { tab in
                    Text(tab.rawValue).tag(tab)
                }
            }
            .labelsHidden()
            .pickerStyle(.segmented)
            .frame(width: isEmbeddedPage ? 196 : 244)

            Spacer()

            Picker("", selection: Binding(
                get: { store.aiApprovalMode },
                set: { newMode in
                    Task { await store.updateAiApprovalMode(newMode) }
                }
            )) {
                ForEach(AiApprovalModeModel.allCases) { mode in
                    Text(mode.title).tag(mode)
                }
            }
            .labelsHidden()
            .pickerStyle(.menu)
            .frame(width: 170)

            if !isEmbeddedPage {
                Button("完成") {
                    dismiss()
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
        }
        .padding(.horizontal, 20)
        .padding(.vertical, isEmbeddedPage ? 10 : 14)
    }

    // MARK: - Tab 2: Atomic Commands, Playbooks & Safety Policy Rules
    private var commandsContent: some View {
        AiCommandsRegistryView(store: store, prefillTemplate: $prefillCommandTemplate)
    }

    // MARK: - Tab 1: Active Sessions + Attributed Activity Inspector
    private var activityContent: some View {
        let result = organized
        return VStack(spacing: 0) {
            AiSessionFilterBar(
                sessions: result.sessions,
                hosts: result.hosts,
                totalCalls: store.aiActivity.recent_events.count,
                selectedSessionKey: $selectedSessionKey,
                selectedHost: $selectedHost,
                feedMode: $feedMode,
                pendingCount: store.pendingApprovals.count,
                hasEvents: !store.aiActivity.recent_events.isEmpty,
                onOpenApprovals: {
                    if !isEmbeddedPage { dismiss() }
                    store.openPendingApprovalSheet()
                },
                onClearLog: {
                    Task { await store.clearAiActivityLog() }
                }
            )
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            if store.aiActivity.recent_events.isEmpty {
                VStack(spacing: 10) {
                    Image(systemName: "waveform.path.ecg")
                        .font(.system(size: 28, weight: .light))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    Text("暂无 AI 调用记录")
                        .font(.system(size: 14, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Text("当 Codex、Claude Code、Cursor 或 Antigravity 通过 Portico MCP / CLI 查询或操作主机时，会按 Agent 与会话自动归因并呈现在这里。")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .multilineTextAlignment(.center)
                        .frame(maxWidth: 440)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if result.timelineItems.isEmpty {
                VStack(spacing: 8) {
                    Text("当前筛选条件下暂无调用记录")
                        .font(.system(size: 13, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Button("重置筛选") {
                        selectedSessionKey = nil
                        selectedHost = nil
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                HStack(spacing: 0) {
                    eventListColumn(result: result)
                        .frame(width: 340)
                    Rectangle().fill(PorticoTheme.divider).frame(width: 1)
                    eventDetailColumn
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            }
        }
    }

    private func eventListColumn(result: AiActivityOrganizedResult) -> some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 6) {
                if feedMode == .groupedBySession {
                    ForEach(result.groups) { group in
                        let isCollapsed = collapsedGroupKeys.contains(group.id)
                        VStack(alignment: .leading, spacing: 4) {
                            sessionGroupHeader(group: group, isCollapsed: isCollapsed)
                            if !isCollapsed {
                                ForEach(group.items) { displayItem in
                                    AiActivityRowCard(
                                        displayItem: displayItem,
                                        isSelected: selectedEvent?.id == displayItem.primary.id,
                                        showAgentBadge: false,
                                        statusColor: statusColor(for: displayItem.primary),
                                        timeText: shortTime(displayItem.primary.timestamp),
                                        onSelect: { selectedEventId = displayItem.primary.id }
                                    )
                                }
                            }
                        }
                        .padding(.bottom, 6)
                    }
                } else {
                    ForEach(result.timelineItems) { displayItem in
                        AiActivityRowCard(
                            displayItem: displayItem,
                            isSelected: selectedEvent?.id == displayItem.primary.id,
                            showAgentBadge: true,
                            statusColor: statusColor(for: displayItem.primary),
                            timeText: shortTime(displayItem.primary.timestamp),
                            onSelect: { selectedEventId = displayItem.primary.id }
                        )
                    }
                }
            }
            .padding(10)
        }
    }

    private func sessionGroupHeader(group: AiActivitySessionGroup, isCollapsed: Bool) -> some View {
        Button {
            if isCollapsed {
                collapsedGroupKeys.remove(group.id)
            } else {
                collapsedGroupKeys.insert(group.id)
            }
        } label: {
            HStack(spacing: 6) {
                Image(systemName: isCollapsed ? "chevron.right" : "chevron.down")
                    .font(.system(size: 9, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 10)
                AiAgentBadgePill(
                    agentKind: group.summary.agentKind,
                    displayName: group.summary.displayName,
                    sessionLabel: group.summary.sessionLabel,
                    isOnline: group.summary.isOnline,
                    compact: true
                )
                if let host = group.summary.lastHost {
                    Text(host)
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
                Spacer()
                Text("\(group.items.count) 条")
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
            .padding(.horizontal, 6)
            .padding(.vertical, 5)
            .background(PorticoTheme.subBg.opacity(0.75), in: RoundedRectangle(cornerRadius: 7, style: .continuous))
            .contentShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
        }
        .buttonStyle(.plain)
    }

    private var eventDetailColumn: some View {
        Group {
            if let item = selectedEvent {
                VStack(alignment: .leading, spacing: 14) {
                    // Attribution + Metadata strip
                    HStack(spacing: 8) {
                        AiAgentBadgePill(
                            agentKind: item.resolvedAgentKind,
                            displayName: item.agentDisplayName,
                            sessionLabel: item.resolvedSessionTag,
                            compact: false
                        )

                        Text(item.riskLabel)
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundStyle(riskColor(for: item))
                            .padding(.horizontal, 7)
                            .padding(.vertical, 3)
                            .background(riskColor(for: item).opacity(0.12), in: RoundedRectangle(cornerRadius: 5, style: .continuous))

                        Text(item.statusLabel)
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundStyle(statusColor(for: item))
                            .padding(.horizontal, 7)
                            .padding(.vertical, 3)
                            .background(statusColor(for: item).opacity(0.12), in: RoundedRectangle(cornerRadius: 5, style: .continuous))

                        if let host = item.host {
                            Text("主机：\(host)")
                                .font(.system(size: 12, weight: .medium))
                                .foregroundStyle(PorticoTheme.textPrimary)
                        }

                        Spacer()

                        Text("\(shortTime(item.timestamp)) · \(item.duration_ms)ms")
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }

                    if let task = item.cleanTask {
                        HStack(spacing: 6) {
                            Image(systemName: "text.quote")
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textSecondary)
                            Text("任务意图：\(task)")
                                .font(.system(size: 12, weight: .medium))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .textSelection(.enabled)
                            Spacer()
                            if let sid = item.session_id {
                                Text(sid)
                                    .font(.system(size: 10, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                        }
                        .padding(.horizontal, 10)
                        .padding(.vertical, 7)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 7, style: .continuous)
                                .strokeBorder(PorticoTheme.divider, lineWidth: 1)
                        )
                    }

                    // Invoked command
                    VStack(alignment: .leading, spacing: 5) {
                        Text("AI 调用指令（\(item.action)）")
                            .font(.system(size: 11.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                        Text(item.command)
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .textSelection(.enabled)
                            .padding(10)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 8, style: .continuous)
                                    .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
                            )
                    }

                    // What the AI actually received back
                    VStack(alignment: .leading, spacing: 5) {
                        HStack {
                            Text("AI 收到的返回结果")
                                .font(.system(size: 11.5, weight: .medium))
                                .foregroundStyle(PorticoTheme.textSecondary)
                            Spacer()
                            Text(item.result_summary)
                                .font(.system(size: 11, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .lineLimit(1)
                        }

                        ScrollView {
                            Text(
                                item.previewLines.isEmpty
                                    ? item.result_summary
                                    : item.previewLines.joined(separator: "\n")
                            )
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .textSelection(.enabled)
                            .frame(maxWidth: .infinity, alignment: .leading)
                        }
                        .padding(10)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(PorticoTheme.divider, lineWidth: 1)
                        )
                    }

                    // Quick adjustment & verification actions
                    HStack(spacing: 8) {
                        Button("复制指令") {
                            NSPasteboard.general.clearContents()
                            NSPasteboard.general.setString(item.command, forType: .string)
                            store.showToast("已复制指令到剪贴板")
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                        if let hostObj = store.hostMatchingName(item.host) {
                            Button {
                                if !isEmbeddedPage { dismiss() }
                                Task { await store.launchExternalTerminal(for: hostObj) }
                            } label: {
                                HStack(spacing: 4) {
                                    Image(systemName: "terminal")
                                        .font(.system(size: 11))
                                    Text("在主机终端查看")
                                }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }

                        Spacer()

                        if item.action == "exec" {
                            Button("一键收藏片段") {
                                if isEmbeddedPage {
                                    let autoName = Self.deriveSnippetName(from: item.command)
                                    Task {
                                        _ = await store.saveAtomicCommand(
                                            name: autoName,
                                            description: AiCommandPurposeFormatter.resolve(
                                                command: item.command,
                                                explicit: item.cleanTask
                                            ),
                                            riskLevel: item.risk,
                                            template: item.command,
                                            params: [],
                                            tags: []
                                        )
                                    }
                                } else {
                                    prefillCommandTemplate = item.command
                                    activeTab = .commands
                                }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }

                        if (item.action == "exec" || item.action == "exec.run" || item.action == "ai.exec") && !item.isHighRisk {
                            let token = item.command
                                .split(separator: " ")
                                .first
                                .map(String.init) ?? item.command
                            Button {
                                Task {
                                    await store.addAiPolicyRule(
                                        pattern: token,
                                        riskLevel: "high_risk",
                                        reason: "用户从 AI 调用审计面板加入 L3 高危拦截"
                                    )
                                }
                            } label: {
                                HStack(spacing: 4) {
                                    Image(systemName: "shield.lefthalf.filled")
                                        .font(.system(size: 11))
                                    Text("将「\(token)」标为 L3 高危")
                                }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }
                    }
                }
                .padding(18)
            }
        }
    }

    // MARK: - Tab 2: Detected Local Agents (One-Click Incremental Install/Uninstall)
    private var agentsContent: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) {
                Text("自动扫描本机已安装的 Coding Agent。接入采用严格增量与幂等写入，不会覆盖你原有的 MCP 或其他 Skill。")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .padding(.bottom, 4)

                ForEach(store.detectedAgents) { agent in
                    HStack(spacing: 12) {
                        Circle()
                            .fill(agent.detected ? PorticoTheme.healthy : PorticoTheme.textTertiary.opacity(0.35))
                            .frame(width: 8, height: 8)

                        VStack(alignment: .leading, spacing: 3) {
                            HStack(spacing: 6) {
                                Text(agent.display_name)
                                    .font(.system(size: 13, weight: .semibold))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                if !agent.detected {
                                    Text("未检测到目录")
                                        .font(.system(size: 10.5))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                }
                            }
                            HStack(spacing: 8) {
                                statusChip("Skill", active: agent.skill_installed)
                                if agent.mcp_config_path != nil {
                                    statusChip("MCP", active: agent.mcp_installed)
                                }
                                Text(agent.base_dir)
                                    .font(.system(size: 10.5, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                                    .lineLimit(1)
                            }
                        }

                        Spacer()

                        let isBusy = store.busyAgentIds.contains(agent.id)
                        if agent.skill_installed || agent.mcp_installed {
                            Button("同步更新") {
                                Task { await store.installAgentIntegration(agent.id) }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .disabled(isBusy)

                            Button("移除") {
                                Task { await store.uninstallAgentIntegration(agent.id) }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .disabled(isBusy)
                        } else if agent.detected {
                            Button("一键接入") {
                                Task { await store.installAgentIntegration(agent.id) }
                            }
                            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                            .disabled(isBusy)
                        }
                    }
                    .padding(12)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 10, style: .continuous)
                            .strokeBorder(PorticoTheme.divider, lineWidth: 1)
                    )
                }
            }
            .frame(maxWidth: 920, alignment: .leading)
            .padding(20)
            .frame(maxWidth: .infinity, alignment: .center)
        }
    }

    static func deriveSnippetName(from command: String) -> String {
        let tokens = command
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .split(whereSeparator: { $0.isWhitespace })
            .prefix(2)
            .map { tok -> String in
                let cleaned = tok.lowercased().filter { $0.isLetter || $0.isNumber || $0 == "-" || $0 == "_" }
                return cleaned
            }
            .filter { !$0.isEmpty }
        let base = tokens.isEmpty ? "cmd" : tokens.joined(separator: "-")
        let suffix = String(UUID().uuidString.prefix(4)).lowercased()
        return "\(String(base.prefix(22)))-\(suffix)"
    }

    private func statusChip(_ label: String, active: Bool) -> some View {
        Text(active ? "\(label) 已接入" : "\(label) 未接入")
            .font(.system(size: 10, weight: .medium))
            .foregroundStyle(active ? PorticoTheme.healthy : PorticoTheme.textTertiary)
            .padding(.horizontal, 6)
            .padding(.vertical, 2)
            .background(
                active ? PorticoTheme.healthy.opacity(0.12) : PorticoTheme.cardBg,
                in: RoundedRectangle(cornerRadius: 4, style: .continuous)
            )
    }

    private func statusColor(for item: AiActivityEntryModel) -> Color {
        switch item.status {
        case "ok": return PorticoTheme.healthy
        case "pending_approval": return PorticoTheme.warn
        case "handed_over": return PorticoTheme.gpuRingFill
        default: return PorticoTheme.danger
        }
    }

    private func riskColor(for item: AiActivityEntryModel) -> Color {
        switch item.risk {
        case "high_risk": return PorticoTheme.danger
        case "controlled": return PorticoTheme.warn
        default: return PorticoTheme.textSecondary
        }
    }

    private func shortTime(_ iso: String) -> String {
        if let tIdx = iso.firstIndex(of: "T") {
            let after = iso[iso.index(after: tIdx)...]
            if after.count >= 8 {
                return String(after.prefix(8))
            }
        }
        return iso
    }
}
