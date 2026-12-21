import AppKit
import SwiftUI

/// Live AI Bridge observability panel:
/// 1. Shows currently connected MCP AI clients (Codex / Claude Code / Cursor / etc.)
/// 2. Chronological audit timeline showing both what AI invoked AND the exact output it received
/// 3. Inline policy controls (switch 3-mode approval policy, promote risky commands to L3 rule, open host terminal)
/// 4. One-click incremental Skill + MCP installer for detected local Agents
struct AiActivitySheet: View {
    @ObservedObject var store: AppStore
    @Environment(\.dismiss) private var dismiss

    enum Tab: String, CaseIterable {
        case activity = "调用记录"
        case commands = "原子指令"
        case agents = "本机 Agent"
    }

    @State private var activeTab: Tab = .activity
    @State private var selectedEventId: String?
    @State private var selectedCommandHostId: String?

    private var selectedEvent: AiActivityEntryModel? {
        if let id = selectedEventId,
           let found = store.aiActivity.recent_events.first(where: { $0.id == id })
        {
            return found
        }
        return store.aiActivity.recent_events.first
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
        .frame(width: 820, height: 560)
        .background(PorticoTheme.modalBg)
        .task {
            await store.pollPendingApprovals()
            await store.refreshDetectedAgents()
            await store.refreshAtomicCommands()
            if selectedCommandHostId == nil {
                selectedCommandHostId = store.selectedHostId ?? store.hosts.first?.id
            }
        }
    }

    private var headerBar: some View {
        HStack(spacing: 12) {
            HStack(spacing: 8) {
                Circle()
                    .fill(store.hasActiveAiConnection ? PorticoTheme.healthy : PorticoTheme.textTertiary.opacity(0.45))
                    .frame(width: 8, height: 8)
                Text("AI 桥接与实时调用")
                    .font(.system(size: 15, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
            }

            Picker("", selection: $activeTab) {
                ForEach(Tab.allCases, id: \.self) { tab in
                    Text(tab.rawValue).tag(tab)
                }
            }
            .labelsHidden()
            .pickerStyle(.segmented)
            .frame(width: 244)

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

            Button("完成") {
                dismiss()
            }
            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
        }
        .padding(.horizontal, 20)
        .padding(.vertical, 14)
    }

    // MARK: - Tab 2: Saved Atomic Commands Registry
    private var commandsContent: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                Text("目标主机")
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
                Picker("", selection: Binding(
                    get: { selectedCommandHostId ?? store.hosts.first?.id ?? "" },
                    set: { selectedCommandHostId = $0 }
                )) {
                    ForEach(store.hosts) { h in
                        Text(h.name).tag(h.id)
                    }
                }
                .labelsHidden()
                .frame(width: 200)
                Spacer()
                Text("共 \(store.atomicCommands.count) 条原子指令（人机共享）")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 10)
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            if store.atomicCommands.isEmpty {
                VStack(spacing: 8) {
                    Image(systemName: "command")
                        .font(.system(size: 26, weight: .light))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    Text("尚未沉淀原子指令")
                        .font(.system(size: 14, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Text("可通过 `portico cmd add` 保存高频排障命令，桌面端与 AI Agent 会自动共享同一套指令库。")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                ScrollView {
                    VStack(spacing: 8) {
                        ForEach(store.atomicCommands) { cmd in
                            HStack(spacing: 12) {
                                VStack(alignment: .leading, spacing: 3) {
                                    HStack(spacing: 6) {
                                        Text(cmd.name)
                                            .font(.system(size: 13, weight: .semibold))
                                            .foregroundStyle(PorticoTheme.textPrimary)
                                        Text(cmd.risk_level.uppercased())
                                            .font(.system(size: 10, weight: .semibold))
                                            .padding(.horizontal, 6)
                                            .padding(.vertical, 2)
                                            .background(PorticoTheme.subBg, in: Capsule())
                                            .foregroundStyle(PorticoTheme.textSecondary)
                                    }
                                    Text(cmd.description.isEmpty ? cmd.command_template : cmd.description)
                                        .font(.system(size: 12))
                                        .foregroundStyle(PorticoTheme.textSecondary)
                                    Text(cmd.command_template)
                                        .font(.system(size: 11, design: .monospaced))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                        .lineLimit(1)
                                }
                                Spacer()
                                Button("执行") {
                                    if let hid = selectedCommandHostId ?? store.hosts.first?.id,
                                       let target = store.hosts.first(where: { $0.id == hid })
                                    {
                                        Task { await store.runAtomicCommand(cmd, on: target) }
                                    }
                                }
                                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                .disabled(store.hosts.isEmpty)
                            }
                            .padding(12)
                            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 10, style: .continuous)
                                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                            )
                        }
                    }
                    .padding(18)
                }
            }
        }
    }

    // MARK: - Tab 1: Active Sessions + Chronological Activity Inspector
    private var activityContent: some View {
        VStack(spacing: 0) {
            activeSessionsStrip
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            if store.aiActivity.recent_events.isEmpty {
                VStack(spacing: 10) {
                    Image(systemName: "waveform.path.ecg")
                        .font(.system(size: 28, weight: .light))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    Text("暂无 AI 调用记录")
                        .font(.system(size: 14, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Text("当 Codex、Claude Code 或 Antigravity 通过 Portico MCP / CLI 查询或操作主机时，指令与返回摘要会实时呈现在这里。")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .multilineTextAlignment(.center)
                        .frame(maxWidth: 420)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                HStack(spacing: 0) {
                    eventListColumn
                        .frame(width: 310)
                    Rectangle().fill(PorticoTheme.divider).frame(width: 1)
                    eventDetailColumn
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            }
        }
    }

    private var activeSessionsStrip: some View {
        HStack(spacing: 10) {
            if store.aiActivity.active_sessions.isEmpty {
                HStack(spacing: 6) {
                    Circle()
                        .fill(PorticoTheme.textTertiary.opacity(0.45))
                        .frame(width: 6, height: 6)
                    Text("当前无常驻 MCP 连接（CLI 一次性调用仍会自动记录）")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
            } else {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 8) {
                        ForEach(store.aiActivity.active_sessions) { sess in
                            HStack(spacing: 6) {
                                Circle()
                                    .fill(PorticoTheme.healthy)
                                    .frame(width: 6.5, height: 6.5)
                                Text(sess.client_name)
                                    .font(.system(size: 11.5, weight: .semibold))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                if let ver = sess.client_version {
                                    Text(ver)
                                        .font(.system(size: 10.5, design: .monospaced))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                }
                                if let host = sess.last_host {
                                    Text("· \(host)")
                                        .font(.system(size: 11))
                                        .foregroundStyle(PorticoTheme.textSecondary)
                                }
                                Text("\(sess.call_count) 次")
                                    .font(.system(size: 10.5, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                            .padding(.horizontal, 10)
                            .padding(.vertical, 5)
                            .background(PorticoTheme.subBg, in: Capsule())
                            .overlay(Capsule().strokeBorder(PorticoTheme.healthy.opacity(0.35), lineWidth: 1))
                        }
                    }
                }
            }

            Spacer()

            if !store.pendingApprovals.isEmpty {
                Button {
                    dismiss()
                    store.openPendingApprovalSheet()
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: LocalDeviceKeyStore.biometricDescriptor().icon)
                            .font(.system(size: 11))
                        Text("处理待审批 (\(store.pendingApprovals.count))")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            }

            if !store.aiActivity.recent_events.isEmpty {
                Button("清空") {
                    Task { await store.clearAiActivityLog() }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
        }
        .padding(.horizontal, 20)
        .padding(.vertical, 10)
        .background(PorticoTheme.subBg.opacity(0.55))
    }

    private var eventListColumn: some View {
        ScrollView {
            LazyVStack(spacing: 4) {
                ForEach(store.aiActivity.recent_events) { item in
                    let isSelected = selectedEvent?.id == item.id
                    Button {
                        selectedEventId = item.id
                    } label: {
                        VStack(alignment: .leading, spacing: 4) {
                            HStack(spacing: 6) {
                                Circle()
                                    .fill(statusColor(for: item))
                                    .frame(width: 6.5, height: 6.5)
                                Text(item.action)
                                    .font(.system(size: 11, weight: .semibold, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                if let host = item.host {
                                    Text(host)
                                        .font(.system(size: 11, weight: .medium))
                                        .foregroundStyle(PorticoTheme.textSecondary)
                                        .lineLimit(1)
                                }
                                Spacer()
                                Text("\(item.duration_ms)ms")
                                    .font(.system(size: 10, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }

                            Text(item.command)
                                .font(.system(size: 11.5, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .lineLimit(1)

                            HStack {
                                Text(item.source)
                                    .font(.system(size: 10.5))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                                Spacer()
                                Text(shortTime(item.timestamp))
                                    .font(.system(size: 10, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                        }
                        .padding(.horizontal, 10)
                        .padding(.vertical, 8)
                        .background(
                            isSelected ? PorticoTheme.navActive : Color.clear,
                            in: RoundedRectangle(cornerRadius: 8, style: .continuous)
                        )
                        .contentShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(10)
        }
    }

    private var eventDetailColumn: some View {
        Group {
            if let item = selectedEvent {
                VStack(alignment: .leading, spacing: 14) {
                    // Metadata strip
                    HStack(spacing: 8) {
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

                        Text("\(item.source) · \(shortTime(item.timestamp)) · \(item.duration_ms)ms")
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textTertiary)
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
                                dismiss()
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

                        if item.action == "exec" && !item.isHighRisk {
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
            .padding(20)
        }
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
