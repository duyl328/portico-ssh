import SwiftUI

/// Normalizes raw MCP/CLI `source` labels into concise, recognizable Agent names.
enum AiApprovalAgentPresentation {
    static func displayName(for rawSource: String?, agentKind: String? = nil) -> String {
        let candidate: String? = {
            if let kind = agentKind?.trimmingCharacters(in: .whitespacesAndNewlines),
               !kind.isEmpty,
               kind.lowercased() != "mcp",
               kind.lowercased() != "cli"
            {
                return kind
            }
            return rawSource?.trimmingCharacters(in: .whitespacesAndNewlines)
        }()
        guard let raw = candidate, !raw.isEmpty else {
            return "AI Agent"
        }
        let cleaned = raw
            .replacingOccurrences(of: "-mcp-client", with: "")
            .replacingOccurrences(of: "_mcp_client", with: "")
            .replacingOccurrences(of: "-client", with: "")
            .replacingOccurrences(of: "_client", with: "")
        switch cleaned.lowercased() {
        case "antigravity": return "Antigravity"
        case "claude-code", "claude_code", "claude": return "Claude Code"
        case "codex", "openai-codex": return "Codex"
        case "cursor": return "Cursor"
        case "opencode": return "OpenCode"
        case "mcp": return "MCP Agent"
        case "cli", "cli-ai": return "Portico CLI"
        default: return cleaned
        }
    }
}

/// Compact pill identifying which AI Agent (and optional project/session) initiated the request.
struct AiApprovalAgentBadge: View {
    let source: String?
    var agentKind: String? = nil
    var contextLabel: String? = nil

    private var labelText: String {
        let agent = AiApprovalAgentPresentation.displayName(for: source, agentKind: agentKind)
        if let ctx = contextLabel?.trimmingCharacters(in: .whitespacesAndNewlines), !ctx.isEmpty {
            return "\(agent) · \(ctx)"
        }
        return agent
    }

    var body: some View {
        HStack(spacing: 3.5) {
            Image(systemName: "sparkles")
                .font(.system(size: 8.5, weight: .semibold))
            Text(labelText)
                .font(.system(size: 10, weight: .medium))
                .lineLimit(1)
                .truncationMode(.tail)
        }
        .foregroundStyle(PorticoTheme.gpuRingFill)
        .padding(.horizontal, 6)
        .padding(.vertical, 2)
        .background(PorticoTheme.gpuRingFill.opacity(0.11), in: Capsule())
        .frame(maxWidth: 200, alignment: .leading)
    }
}

/// Clickable host AI permission tier pill (`宽松 / 平衡 / 严格 / 只读 ▾`) embedded in the HUD header.
struct AiApprovalHeaderTierMenu: View {
    let currentTier: HostTier
    let hostName: String
    let disabled: Bool
    let onSelectTier: (HostTier) -> Void

    private var label: String {
        switch currentTier {
        case .dev: return "宽松"
        case .staging: return "平衡"
        case .prod: return "严格"
        case .hardware: return "真机严格"
        case .readOnly: return "只读"
        }
    }

    private var accent: Color {
        switch currentTier {
        case .dev: return PorticoTheme.healthy
        case .staging: return PorticoTheme.gpuRingFill
        case .prod: return PorticoTheme.warn
        case .hardware: return PorticoTheme.danger
        case .readOnly: return PorticoTheme.textSecondary
        }
    }

    private var softBg: Color {
        switch currentTier {
        case .dev: return PorticoTheme.healthy.opacity(0.12)
        case .staging: return PorticoTheme.gpuRingFill.opacity(0.12)
        case .prod: return PorticoTheme.warnSoft
        case .hardware: return PorticoTheme.dangerSoft
        case .readOnly: return PorticoTheme.subBg
        }
    }

    var body: some View {
        Menu {
            Text("调整「\(hostName)」AI 权限等级")
            Divider()
            tierItem(title: "宽松 · 常规改动免批", tier: .dev, isSelected: currentTier == .dev)
            tierItem(title: "平衡 · 5 秒后自动放行", tier: .staging, isSelected: currentTier == .staging)
            tierItem(
                title: currentTier == .hardware ? "严格 · 物理真机保护" : "严格 · 改动需确认",
                tier: currentTier == .hardware ? .hardware : .prod,
                isSelected: currentTier == .prod || currentTier == .hardware
            )
            tierItem(title: "只读 · 禁止一切写入", tier: .readOnly, isSelected: currentTier == .readOnly)
        } label: {
            HStack(spacing: 4) {
                Circle().fill(accent).frame(width: 5.5, height: 5.5)
                Text(label)
                    .font(.system(size: 10.5, weight: .semibold))
                Image(systemName: "chevron.down")
                    .font(.system(size: 8, weight: .semibold))
                    .opacity(0.75)
            }
            .foregroundStyle(accent)
            .padding(.horizontal, 7.5)
            .padding(.vertical, 3)
            .background(softBg, in: Capsule())
            .fixedSize()
        }
        .menuStyle(.button)
        .buttonStyle(.plain)
        .menuIndicator(.hidden)
        .fixedSize()
        .disabled(disabled)
        .help("点击直接调整「\(hostName)」的 AI 权限等级")
    }

    @ViewBuilder
    private func tierItem(title: String, tier: HostTier, isSelected: Bool) -> some View {
        Button {
            guard currentTier != tier else { return }
            onSelectTier(tier)
        } label: {
            if isSelected {
                Label(title, systemImage: "checkmark")
            } else {
                Text(title)
            }
        }
    }
}

/// Subtle fatigue-reduction bar surfaced ONLY when the same host triggers >=3 L2 popups within 2 minutes.
struct AiApprovalFatigueBanner: View {
    let hostName: String
    let recentCount: Int
    let currentTier: HostTier
    let isBusy: Bool
    let onGrantJit15m: () -> Void
    let onSwitchBalanced: () -> Void
    let onDismiss: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack(alignment: .top, spacing: 6) {
                Image(systemName: "sparkles.rectangle.stack")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                    .padding(.top, 1)

                Text("审批较频繁：「\(hostName)」2 分钟内已连续弹出 \(recentCount) 次常规变更")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .fixedSize(horizontal: false, vertical: true)

                Spacer(minLength: 4)

                Button(action: onDismiss) {
                    Image(systemName: "xmark")
                        .font(.system(size: 9.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .frame(width: 18, height: 18)
                }
                .buttonStyle(.plain)
                .help("本次不再提示")
            }

            HStack(spacing: 6) {
                Button("15 分钟免批（推荐）", action: onGrantJit15m)
                    .buttonStyle(.plain)
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                    .padding(.horizontal, 8.5)
                    .padding(.vertical, 4)
                    .background(PorticoTheme.gpuRingFill.opacity(0.13), in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                    .disabled(isBusy)

                if currentTier == .prod {
                    Button("改为平衡 (5s 自动)", action: onSwitchBalanced)
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        .disabled(isBusy)
                }
                Spacer(minLength: 0)
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 9)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 9, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }
}

/// Multi-command batch approval list card surfaced automatically when `pendingApprovals.count >= 2`.
/// Enforces hard L3/sudo isolation: only L2 Controlled non-sudo rows can be batch-approved.
struct AiApprovalBatchCard: View {
    let records: [ExtendedApprovalRecord]
    let primaryHostName: String?
    let primaryHostTier: HostTier?
    let fatigueCount: Int?
    let isBusy: Bool
    let inlineError: String?
    @Binding var selectedIds: Set<String>
    let onDismiss: () -> Void
    let onSwitchTier: ((HostTier) -> Void)?
    let onInspectSingle: (ExtendedApprovalRecord) -> Void
    let onDecideSingle: (ExtendedApprovalRecord, Bool) -> Void
    let onApproveBatchSelected: ([String]) -> Void
    let onRejectAll: ([String]) -> Void
    let onApproveWithJit15m: (ExtendedApprovalRecord) -> Void
    let onDismissFatigue: () -> Void

    private var eligibleRecords: [ExtendedApprovalRecord] {
        records.filter(\.isBatchApproveEligible)
    }

    private var dangerRecords: [ExtendedApprovalRecord] {
        records.filter { !$0.isBatchApproveEligible }
    }

    private var selectedEligibleIds: [String] {
        eligibleRecords.map(\.id).filter { selectedIds.contains($0) }
    }

    private var allEligibleSelected: Bool {
        !eligibleRecords.isEmpty && selectedEligibleIds.count == eligibleRecords.count
    }

    private var uniqueHostNames: Set<String> {
        Set(records.map { $0.host_name.lowercased() })
    }

    private var isMultiHost: Bool {
        uniqueHostNames.count > 1
    }

    private var distinctAgents: [String] {
        Array(Set(records.map { AiApprovalAgentPresentation.displayName(for: $0.source) })).sorted()
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            headerRow
            selectionToolbar
            commandList
            if let inlineError, !inlineError.isEmpty {
                errorBanner(inlineError)
            }
            footerRow
            if let fatigueCount,
               let hostName = primaryHostName,
               let hostTier = primaryHostTier,
               let firstEligible = eligibleRecords.first
            {
                AiApprovalFatigueBanner(
                    hostName: hostName,
                    recentCount: fatigueCount,
                    currentTier: hostTier,
                    isBusy: isBusy,
                    onGrantJit15m: { onApproveWithJit15m(firstEligible) },
                    onSwitchBalanced: { onSwitchTier?(.staging) },
                    onDismiss: onDismissFatigue
                )
            }
        }
        .padding(14)
        .frame(width: 460)
        .background(PorticoTheme.modalBg, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 14, style: .continuous)
                .strokeBorder(
                    dangerRecords.isEmpty ? PorticoTheme.cardBorder : PorticoTheme.danger.opacity(0.35),
                    lineWidth: 1
                )
        )
    }

    private var headerRow: some View {
        HStack(spacing: 7) {
            Text("待审批队列 (\(records.count))")
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)
                .fixedSize()

            if !isMultiHost, let hostName = primaryHostName {
                Text(hostName)
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .lineLimit(1)
            } else {
                Text("\(uniqueHostNames.count) 台主机")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }

            if distinctAgents.count == 1, let first = records.first {
                AiApprovalAgentBadge(
                    source: first.source,
                    agentKind: first.agent_kind,
                    contextLabel: first.callerContextBadgeLabel
                )
            }

            Spacer(minLength: 4)

            if !isMultiHost,
               let hostName = primaryHostName,
               let hostTier = primaryHostTier,
               let onSwitchTier
            {
                AiApprovalHeaderTierMenu(
                    currentTier: hostTier,
                    hostName: hostName,
                    disabled: isBusy,
                    onSelectTier: onSwitchTier
                )
            }

            Button(action: onDismiss) {
                Image(systemName: "xmark")
                    .font(.system(size: 10, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 22, height: 22)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("暂时收起")
        }
    }

    private var selectionToolbar: some View {
        HStack(spacing: 8) {
            if !eligibleRecords.isEmpty {
                Button {
                    if allEligibleSelected {
                        for item in eligibleRecords { selectedIds.remove(item.id) }
                    } else {
                        for item in eligibleRecords { selectedIds.insert(item.id) }
                    }
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: allEligibleSelected ? "checkmark.square.fill" : "square")
                            .font(.system(size: 12))
                            .foregroundStyle(allEligibleSelected ? PorticoTheme.gpuRingFill : PorticoTheme.textTertiary)
                        Text("全选常规变更 (\(eligibleRecords.count))")
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                    }
                }
                .buttonStyle(.plain)
                .disabled(isBusy)
            }

            Spacer(minLength: 4)

            if !dangerRecords.isEmpty {
                Text("\(dangerRecords.count) 条高危 / sudo 需单独确认")
                    .font(.system(size: 10.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.danger)
            } else {
                Text("均为 L2 常规变更")
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    @ViewBuilder
    private var commandList: some View {
        if records.count > 4 {
            ScrollView {
                VStack(spacing: 6) {
                    ForEach(records) { item in
                        batchRow(item)
                    }
                }
            }
            .frame(height: 268)
        } else {
            VStack(spacing: 6) {
                ForEach(records) { item in
                    batchRow(item)
                }
            }
        }
    }

    private func batchRow(_ item: ExtendedApprovalRecord) -> some View {
        let canBatch = item.isBatchApproveEligible
        let checked = selectedIds.contains(item.id)

        return HStack(alignment: .top, spacing: 8) {
            // Leading checkbox or L3/sudo lock
            if canBatch {
                Button {
                    if checked { selectedIds.remove(item.id) } else { selectedIds.insert(item.id) }
                } label: {
                    Image(systemName: checked ? "checkmark.square.fill" : "square")
                        .font(.system(size: 13))
                        .foregroundStyle(checked ? PorticoTheme.gpuRingFill : PorticoTheme.textTertiary)
                        .padding(.top, 2)
                }
                .buttonStyle(.plain)
                .disabled(isBusy)
            } else {
                Image(systemName: "lock.fill")
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.danger)
                    .frame(width: 16, height: 16)
                    .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 4, style: .continuous))
                    .padding(.top, 1)
                    .help("高危或 sudo 指令禁止批量放行，请单独确认")
            }

            // Center: Risk + Agent/Host + Task + Command
            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 5) {
                    Text(item.isSudo ? "sudo" : (item.isHighRisk ? "L3 高危" : "L2"))
                        .font(.system(size: 9.5, weight: .bold))
                        .foregroundStyle(canBatch ? PorticoTheme.warn : PorticoTheme.danger)
                        .padding(.horizontal, 5)
                        .padding(.vertical, 1.5)
                        .background(
                            canBatch ? PorticoTheme.warnSoft : PorticoTheme.dangerSoft,
                            in: RoundedRectangle(cornerRadius: 4, style: .continuous)
                        )
                        .fixedSize()

                    if isMultiHost {
                        Text(item.host_name)
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .lineLimit(1)
                    }

                    if distinctAgents.count > 1 {
                        AiApprovalAgentBadge(
                            source: item.source,
                            agentKind: item.agent_kind,
                            contextLabel: item.callerContextBadgeLabel
                        )
                    }

                    if let task = item.displayTask {
                        Text(task)
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .lineLimit(1)
                    }
                }

                Text(item.command)
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(2)
                    .truncationMode(.tail)
                    .frame(maxWidth: .infinity, alignment: .leading)

                if item.displayTask == nil && !item.reason.isEmpty {
                    Text(item.reason)
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
            }
            .contentShape(Rectangle())
            .onTapGesture {
                if canBatch {
                    if checked { selectedIds.remove(item.id) } else { selectedIds.insert(item.id) }
                } else {
                    onInspectSingle(item)
                }
            }

            // Trailing per-row action
            if canBatch {
                HStack(spacing: 4) {
                    Button {
                        onDecideSingle(item, true)
                    } label: {
                        Image(systemName: "checkmark")
                            .font(.system(size: 10, weight: .bold))
                            .foregroundStyle(PorticoTheme.healthy)
                            .frame(width: 22, height: 22)
                            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 5, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                    }
                    .buttonStyle(.plain)
                    .disabled(isBusy)
                    .help("仅放行此条")

                    Button {
                        onDecideSingle(item, false)
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 10, weight: .bold))
                            .foregroundStyle(PorticoTheme.danger)
                            .frame(width: 22, height: 22)
                            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 5, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                    }
                    .buttonStyle(.plain)
                    .disabled(isBusy)
                    .help("拒绝此条")
                }
            } else {
                Button {
                    onInspectSingle(item)
                } label: {
                    HStack(spacing: 2) {
                        Text("单独处理")
                            .font(.system(size: 10.5, weight: .semibold))
                        Image(systemName: "chevron.right")
                            .font(.system(size: 8.5, weight: .semibold))
                    }
                    .foregroundStyle(PorticoTheme.danger)
                    .padding(.horizontal, 7)
                    .padding(.vertical, 4)
                    .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                    .fixedSize()
                }
                .buttonStyle(.plain)
                .disabled(isBusy)
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 8)
        .background(
            canBatch ? PorticoTheme.subBg.opacity(0.65) : PorticoTheme.dangerSoft.opacity(0.35),
            in: RoundedRectangle(cornerRadius: 8, style: .continuous)
        )
        .overlay(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(canBatch ? PorticoTheme.cardBorder : PorticoTheme.danger.opacity(0.25), lineWidth: 1)
        )
    }

    private var footerRow: some View {
        HStack(spacing: 7) {
            Button("全部拒绝") {
                onRejectAll(records.map(\.id))
            }
            .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
            .disabled(isBusy)

            Spacer(minLength: 4)

            if let firstEligible = eligibleRecords.first, !isMultiHost {
                Button("15 分钟免批") {
                    onApproveWithJit15m(firstEligible)
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(isBusy)
                .help("授予 15 分钟本机 L2 免批，并顺带放行队列中全部本机常规变更")
            }

            if !eligibleRecords.isEmpty {
                Button("批量放行 (\(selectedEligibleIds.count))") {
                    onApproveBatchSelected(selectedEligibleIds)
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                .disabled(isBusy || selectedEligibleIds.isEmpty)
                .opacity(selectedEligibleIds.isEmpty ? 0.45 : 1)
            }
        }
    }

    private func errorBanner(_ message: String) -> some View {
        HStack(alignment: .top, spacing: 6) {
            Image(systemName: "xmark.octagon.fill")
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.danger)
                .padding(.top, 1)
            Text(message)
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.danger)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 4)
        }
        .padding(8)
        .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
    }
}
