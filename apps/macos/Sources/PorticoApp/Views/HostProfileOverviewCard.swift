import SwiftUI

/// Parsed display representation of a `key_services` entry (e.g. `"caddy (:18443 proxy)"` -> name + detail).
struct DossierServiceChipItem: Equatable, Hashable {
    let raw: String
    let name: String
    let detail: String?

    static func parse(_ raw: String) -> DossierServiceChipItem {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            return DossierServiceChipItem(raw: raw, name: raw, detail: nil)
        }
        // Split on first `(` / `（` so the service identifier stays crisp and metadata sits in muted secondary text.
        if let openIdx = trimmed.firstIndex(where: { $0 == "(" || $0 == "（" }) {
            let prefix = trimmed[..<openIdx].trimmingCharacters(in: .whitespaces)
            var rest = String(trimmed[trimmed.index(after: openIdx)...]).trimmingCharacters(in: .whitespaces)
            if rest.hasSuffix(")") || rest.hasSuffix("）") {
                rest.removeLast()
                rest = rest.trimmingCharacters(in: .whitespaces)
            }
            if !prefix.isEmpty {
                return DossierServiceChipItem(
                    raw: trimmed,
                    name: prefix,
                    detail: rest.isEmpty ? nil : rest
                )
            }
        }
        return DossierServiceChipItem(raw: trimmed, name: trimmed, detail: nil)
    }
}

/// Summary-vs-detail presentation model for `HostProfileOverviewCard`, kept pure for unit testing.
struct HostProfileCardMetrics: Equatable {
    static let collapsedServiceLimit = 6
    static let collapsedCautionLimit = 2

    let visibleServices: [DossierServiceChipItem]
    let hiddenServiceCount: Int
    let visibleCautions: [String]
    let hiddenCautionCount: Int
    let hasArchitecture: Bool
    let hasNotes: Bool
    let hasHiddenWorkspaces: Bool

    var hasExpandableDetails: Bool {
        hasArchitecture || hasNotes || hiddenServiceCount > 0 || hiddenCautionCount > 0 || hasHiddenWorkspaces
    }

    static func build(for profile: HostProfile, expanded: Bool) -> HostProfileCardMetrics {
        let allServices = profile.key_services.map(DossierServiceChipItem.parse)
        let visibleServices = expanded ? allServices : Array(allServices.prefix(collapsedServiceLimit))
        let hiddenServiceCount = max(0, allServices.count - visibleServices.count)

        let visibleCautions = expanded ? profile.cautions : Array(profile.cautions.prefix(collapsedCautionLimit))
        let hiddenCautionCount = max(0, profile.cautions.count - visibleCautions.count)

        let hasArch = !(profile.architecture?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true)
        let hasNotes = !(profile.notes?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true)
        let hasHiddenWorkspaces = !expanded && profile.workspaces.count > 2

        return HostProfileCardMetrics(
            visibleServices: visibleServices,
            hiddenServiceCount: hiddenServiceCount,
            visibleCautions: visibleCautions,
            hiddenCautionCount: hiddenCautionCount,
            hasArchitecture: hasArch,
            hasNotes: hasNotes,
            hasHiddenWorkspaces: hasHiddenWorkspaces
        )
    }
}

/// Lightweight wrapping flow layout for service tags and metadata chips.
struct DossierFlowLayout: Layout {
    var horizontalSpacing: CGFloat = 6
    var verticalSpacing: CGFloat = 6

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let maxWidth = proposal.width ?? .infinity
        var x: CGFloat = 0
        var y: CGFloat = 0
        var rowHeight: CGFloat = 0
        var usedWidth: CGFloat = 0

        for subview in subviews {
            let size = subview.sizeThatFits(ProposedViewSize(width: maxWidth.isFinite ? maxWidth : nil, height: nil))
            if x > 0 && x + size.width > maxWidth {
                x = 0
                y += rowHeight + verticalSpacing
                rowHeight = 0
            }
            usedWidth = max(usedWidth, x + size.width)
            rowHeight = max(rowHeight, size.height)
            x += size.width + horizontalSpacing
        }
        return CGSize(width: maxWidth.isFinite ? maxWidth : usedWidth, height: y + rowHeight)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        var x = bounds.minX
        var y = bounds.minY
        var rowHeight: CGFloat = 0

        for subview in subviews {
            let size = subview.sizeThatFits(ProposedViewSize(width: bounds.width, height: nil))
            if x > bounds.minX && x + size.width > bounds.maxX + 0.5 {
                x = bounds.minX
                y += rowHeight + verticalSpacing
                rowHeight = 0
            }
            subview.place(
                at: CGPoint(x: x, y: y),
                anchor: .topLeading,
                proposal: ProposedViewSize(width: min(size.width, bounds.width), height: size.height)
            )
            rowHeight = max(rowHeight, size.height)
            x += size.width + horizontalSpacing
        }
    }
}

/// Full-width, scannable human & AI host dossier card:
/// - Default collapsed view stays compact (~140–185pt): headline purpose, flow service chips, top cautions
/// - Detailed architecture topology, notes, and overflow entries expand cleanly on demand
struct HostProfileOverviewCard: View {
    @ObservedObject var store: AppStore
    let host: Host
    var isWide: Bool = true

    @State private var isExpanded = false

    private var profile: HostProfile { host.profile }

    private var isBlank: Bool {
        profile.purpose == nil
            && profile.architecture == nil
            && profile.hardware == nil
            && profile.work_dir == nil
            && profile.notes == nil
            && profile.key_services.isEmpty
            && profile.cautions.isEmpty
            && profile.workspaces.isEmpty
    }

    private var hasPrimarySummary: Bool {
        !(profile.purpose?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true)
            || !profile.key_services.isEmpty
            || !profile.cautions.isEmpty
            || !(profile.hardware?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true)
            || !(profile.work_dir?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true)
    }

    var body: some View {
        let metrics = HostProfileCardMetrics.build(for: profile, expanded: isExpanded)

        VStack(alignment: .leading, spacing: 10) {
            headerRow(metrics: metrics)

            if isBlank {
                Text("AI 在探索或变更这台主机时会自动沉淀定位、架构链路、项目路径与硬件红线；也可点“编辑”手动设定（人工编辑项受保护）。")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .fixedSize(horizontal: false, vertical: true)
                    .lineSpacing(2)
            } else {
                primarySummarySection(metrics: metrics)

                if !hasPrimarySummary && !isExpanded {
                    fallbackPreviewSection
                }

                if !profile.workspaces.isEmpty {
                    let visibleWorkspaces = isExpanded ? profile.workspaces : Array(profile.workspaces.prefix(2))
                    workspacesSection(workspaces: visibleWorkspaces, totalCount: profile.workspaces.count)
                }

                if isExpanded && (metrics.hasArchitecture || metrics.hasNotes) {
                    expandedDetailsSection(metrics: metrics)
                }
            }
        }
        .padding(14)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
        .onChange(of: host.id) { _, _ in
            isExpanded = false
        }
    }

    // MARK: - Header

    private func headerRow(metrics: HostProfileCardMetrics) -> some View {
        HStack(spacing: 8) {
            Text("设备画像")
                .font(.system(size: 12.5, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)

            Text(dossierSourceLabel(for: profile))
                .font(.system(size: 10, weight: .medium))
                .foregroundStyle(PorticoTheme.textTertiary)
                .padding(.horizontal, 6.5)
                .padding(.vertical, 2)
                .background(PorticoTheme.subBg, in: Capsule())

            if let hw = profile.hardware, !hw.isEmpty {
                metaBadge(icon: "cpu", text: hw, mono: false)
            }

            if let dir = profile.work_dir, !dir.isEmpty {
                metaBadge(icon: "folder", text: dir, mono: true)
            }

            Spacer(minLength: 8)

            if metrics.hasExpandableDetails {
                Button {
                    withAnimation(.easeOut(duration: 0.18)) {
                        isExpanded.toggle()
                    }
                } label: {
                    HStack(spacing: 4) {
                        Text(isExpanded ? "收起详情" : expandDetailsLabel(metrics: metrics))
                            .font(.system(size: 11.5, weight: .medium))
                        Image(systemName: isExpanded ? "chevron.up" : "chevron.down")
                            .font(.system(size: 9, weight: .semibold))
                    }
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .padding(.horizontal, 8)
                    .padding(.vertical, 3.5)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                }
                .buttonStyle(.plain)
            }

            Button("编辑") {
                store.selectedHostId = host.id
                store.showProfileSheet = true
            }
            .buttonStyle(.plain)
            .font(.system(size: 11.5, weight: .medium))
            .foregroundStyle(PorticoTheme.textSecondary)
            .padding(.horizontal, 7)
            .padding(.vertical, 3.5)
            .background(PorticoTheme.subBg.opacity(0.65), in: RoundedRectangle(cornerRadius: 6, style: .continuous))
        }
    }

    private func expandDetailsLabel(metrics: HostProfileCardMetrics) -> String {
        var parts: [String] = []
        if metrics.hasArchitecture { parts.append("架构") }
        if metrics.hasNotes { parts.append("备注") }
        if parts.isEmpty {
            return "展开全部"
        }
        return "查看\(parts.joined(separator: "与"))"
    }

    private func metaBadge(icon: String, text: String, mono: Bool) -> some View {
        HStack(spacing: 4) {
            Image(systemName: icon)
                .font(.system(size: 9.5))
                .foregroundStyle(PorticoTheme.textTertiary)
            Text(text)
                .font(mono ? .system(size: 10.5, design: .monospaced) : .system(size: 10.5))
                .foregroundStyle(PorticoTheme.textSecondary)
                .lineLimit(1)
                .truncationMode(.middle)
        }
        .padding(.horizontal, 7)
        .padding(.vertical, 2)
        .background(PorticoTheme.subBg.opacity(0.75), in: Capsule())
        .frame(maxWidth: 220, alignment: .leading)
        .help(text)
    }

    // MARK: - Primary Summary

    @ViewBuilder
    private func primarySummarySection(metrics: HostProfileCardMetrics) -> some View {
        if let purpose = profile.purpose?.trimmingCharacters(in: .whitespacesAndNewlines), !purpose.isEmpty {
            Text(purpose)
                .font(.system(size: 12.5, weight: .medium))
                .foregroundStyle(PorticoTheme.textPrimary)
                .lineSpacing(2.5)
                .lineLimit(isExpanded ? nil : 2)
                .fixedSize(horizontal: false, vertical: true)
                .textSelection(.enabled)
        }

        if !metrics.visibleServices.isEmpty {
            DossierFlowLayout(horizontalSpacing: 6, verticalSpacing: 6) {
                ForEach(metrics.visibleServices, id: \.raw) { svc in
                    serviceChip(svc)
                }
                if metrics.hiddenServiceCount > 0 {
                    Button {
                        withAnimation(.easeOut(duration: 0.18)) { isExpanded = true }
                    } label: {
                        Text("+\(metrics.hiddenServiceCount) 项服务")
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .padding(.horizontal, 8)
                            .padding(.vertical, 4)
                            .background(PorticoTheme.subBg.opacity(0.55), in: Capsule())
                            .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 0.8))
                    }
                    .buttonStyle(.plain)
                }
            }
        }

        if !metrics.visibleCautions.isEmpty {
            VStack(alignment: .leading, spacing: 4) {
                ForEach(metrics.visibleCautions, id: \.self) { caution in
                    HStack(alignment: .top, spacing: 6) {
                        Image(systemName: "shield.lefthalf.filled")
                            .font(.system(size: 10.5))
                            .padding(.top, 2)
                        Text(caution)
                            .font(.system(size: 11.5))
                            .lineLimit(isExpanded ? nil : 2)
                            .fixedSize(horizontal: false, vertical: true)
                            .textSelection(.enabled)
                    }
                    .foregroundStyle(PorticoTheme.warn)
                    .frame(maxWidth: .infinity, alignment: .leading)
                }

                if metrics.hiddenCautionCount > 0 {
                    Button {
                        withAnimation(.easeOut(duration: 0.18)) { isExpanded = true }
                    } label: {
                        Text("还有 \(metrics.hiddenCautionCount) 条注意事项 · 展开")
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(PorticoTheme.warn.opacity(0.88))
                            .padding(.leading, 16)
                            .padding(.top, 1)
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(PorticoTheme.warnSoft.opacity(0.55), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        }
    }

    private func serviceChip(_ item: DossierServiceChipItem) -> some View {
        HStack(spacing: 4) {
            Circle()
                .fill(PorticoTheme.healthy.opacity(0.8))
                .frame(width: 5, height: 5)
            Text(item.name)
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)
                .lineLimit(1)
            if let detail = item.detail {
                Text(detail)
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(1)
                    .truncationMode(.tail)
            }
        }
        .padding(.horizontal, 8.5)
        .padding(.vertical, 4)
        .frame(maxWidth: isExpanded ? 460 : 280, alignment: .leading)
        .background(PorticoTheme.subBg.opacity(0.85), in: RoundedRectangle(cornerRadius: 7, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 7, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 0.8)
        )
        .help(item.raw)
    }

    /// Shown only when a host has architecture/notes without purpose/services/cautions so the card never looks empty.
    private var fallbackPreviewSection: some View {
        let preview = [profile.architecture, profile.notes]
            .compactMap { $0?.trimmingCharacters(in: .whitespacesAndNewlines) }
            .first(where: { !$0.isEmpty }) ?? ""
        return Text(preview)
            .font(.system(size: 12))
            .foregroundStyle(PorticoTheme.textSecondary)
            .lineLimit(2)
            .lineSpacing(2.5)
            .fixedSize(horizontal: false, vertical: true)
    }

    // MARK: - Expanded Details (Architecture & Notes)

    private func expandedDetailsSection(metrics: HostProfileCardMetrics) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            if isWide && metrics.hasArchitecture && metrics.hasNotes {
                HStack(alignment: .top, spacing: 10) {
                    if let arch = profile.architecture?.trimmingCharacters(in: .whitespacesAndNewlines), !arch.isEmpty {
                        detailBlock(title: "架构链路与设计备忘", content: arch)
                            .frame(maxWidth: .infinity, alignment: .topLeading)
                    }
                    if let notes = profile.notes?.trimmingCharacters(in: .whitespacesAndNewlines), !notes.isEmpty {
                        detailBlock(title: "备注", content: notes)
                            .frame(maxWidth: .infinity, alignment: .topLeading)
                    }
                }
            } else {
                if let arch = profile.architecture?.trimmingCharacters(in: .whitespacesAndNewlines), !arch.isEmpty {
                    detailBlock(title: "架构链路与设计备忘", content: arch)
                }
                if let notes = profile.notes?.trimmingCharacters(in: .whitespacesAndNewlines), !notes.isEmpty {
                    detailBlock(title: "备注", content: notes)
                }
            }
        }
    }

    private func detailBlock(title: String, content: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(title)
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(PorticoTheme.textTertiary)
            Text(content)
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textPrimary)
                .lineSpacing(3)
                .fixedSize(horizontal: false, vertical: true)
                .textSelection(.enabled)
        }
        .padding(10)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.subBg.opacity(0.55), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    // MARK: - Workspaces

    private func workspacesSection(workspaces: [WorkspaceProfile], totalCount: Int) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
            HStack {
                Text("远程研发工作区")
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                if !isExpanded && totalCount > workspaces.count {
                    Text("(\(workspaces.count)/\(totalCount))")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                Spacer()
            }
            ForEach(workspaces) { ws in
                HStack(spacing: 8) {
                    Image(systemName: "folder.badge.gearshape")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    VStack(alignment: .leading, spacing: 1) {
                        Text(ws.name)
                            .font(.system(size: 12, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Text(ws.root + (ws.build_cmd.map { " · build: \($0)" } ?? ""))
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .lineLimit(1)
                            .truncationMode(.middle)
                    }
                    Spacer()
                    Button("终端") {
                        Task {
                            await store.launchTerminal(for: host, workingDir: ws.root, docked: true)
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
            }
        }
    }

    private func dossierSourceLabel(for profile: HostProfile) -> String {
        guard let by = profile.dossier_updated_by?.trimmingCharacters(in: .whitespacesAndNewlines),
              !by.isEmpty
        else { return "AI 活体档案" }
        if by == "human" { return "人工维护" }
        if by.hasPrefix("agent:") {
            let name = String(by.dropFirst("agent:".count))
            return name.isEmpty ? "AI 维护" : "AI 维护 · \(name)"
        }
        return "AI 维护"
    }
}
