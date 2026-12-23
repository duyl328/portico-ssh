import SwiftUI

/// Balanced 2-column bottom preview shown on the unexpanded Overview tab so the screen feels
/// alive and immediately useful without turning into an infinite scroll:
/// - If host has Docker containers: Left = Host Services & Auto-Start (Top 6), Right = Docker Containers (Top 6)
/// - Otherwise: Left = Active / Starting Services (Top 6), Right = Boot/Login Auto-Start Services (Top 6)
struct HostOverviewServicesPreviewSection: View {
    @ObservedObject var store: AppStore
    let host: Host
    let snapshot: HostSnapshot?
    let isWide: Bool
    let onOpenServices: (HostServicesSubTab) -> Void

    private var report: HostServicesReportModel? { store.hostServices[host.id] }
    private var isLoading: Bool { store.loadingServicesHostIds.contains(host.id) }
    private var loadError: String? { store.hostServicesErrors[host.id] }
    private var isReachable: Bool {
        guard let snap = snapshot else { return false }
        return snap.reachable && snap.auth_guidance == nil && (snap.error?.isEmpty ?? true)
    }
    private var needsAuth: Bool { snapshot?.auth_guidance != nil }
    private var containers: [ContainerSummary] { snapshot?.containers ?? [] }
    private var hasContainers: Bool { !containers.isEmpty }

    private var activeServicesPreview: [HostServiceEntryModel] {
        guard let report else { return [] }
        let items = report.filtered(mode: .active, includeSystem: false, query: "")
        if !items.isEmpty { return Array(items.prefix(6)) }
        return Array(report.filtered(mode: .active, includeSystem: true, query: "").prefix(6))
    }

    private var autostartServicesPreview: [HostServiceEntryModel] {
        guard let report else { return [] }
        let items = report.filtered(mode: .autostart, includeSystem: false, query: "")
        if !items.isEmpty { return Array(items.prefix(6)) }
        return Array(report.filtered(mode: .autostart, includeSystem: true, query: "").prefix(6))
    }

    private var combinedServicesPreview: [HostServiceEntryModel] {
        guard let report else { return [] }
        let items = report.filtered(mode: .all, includeSystem: false, query: "")
        if !items.isEmpty { return Array(items.prefix(6)) }
        return Array(report.services.prefix(6))
    }

    private var sortedContainersPreview: [ContainerSummary] {
        let sorted = containers.sorted { lhs, rhs in
            let lBad = lhs.state != "running"
            let rBad = rhs.state != "running"
            if lBad != rBad { return lBad }
            return lhs.name.localizedCaseInsensitiveCompare(rhs.name) == .orderedAscending
        }
        return Array(sorted.prefix(6))
    }

    var body: some View {
        Group {
            if isWide {
                HStack(alignment: .top, spacing: 12) {
                    leftCard
                        .frame(maxWidth: .infinity, alignment: .topLeading)
                    rightCard
                        .frame(maxWidth: .infinity, alignment: .topLeading)
                }
            } else {
                VStack(spacing: 12) {
                    leftCard
                    rightCard
                }
            }
        }
        .task(id: "\(host.id)-\(isReachable)") {
            guard isReachable, store.hostServices[host.id] == nil else { return }
            await store.fetchHostServices(for: host, silent: true)
        }
    }

    private var leftCard: some View {
        let title = hasContainers ? "主机服务与自启动" : "正在启动 / 运行服务"
        let items = hasContainers ? combinedServicesPreview : activeServicesPreview
        return previewCard(
            title: title,
            symbol: "server.rack",
            accent: servicesAccentColor,
            badges: leftBadges,
            actionTitle: "右侧展开",
            onAction: { onOpenServices(.hostServices) }
        ) {
            servicePreviewBody(
                items: items,
                emptyText: isReachable
                    ? "当前无运行中的应用服务（点击右侧展开可查看全部系统服务）"
                    : (needsAuth ? "完成身份验证后自动检测主机服务" : "主机当前离线，连通后自动检测主机服务")
            )
        }
    }

    @ViewBuilder
    private var rightCard: some View {
        if hasContainers {
            let running = containers.filter { $0.state == "running" }.count
            previewCard(
                title: "Docker 容器",
                symbol: "shippingbox",
                accent: running == containers.count ? PorticoTheme.healthy : PorticoTheme.warn,
                badges: [
                    ("\(running)/\(containers.count) 运行", running == containers.count ? PorticoTheme.healthy : PorticoTheme.warn, PorticoTheme.subBg)
                ],
                actionTitle: "右侧展开",
                onAction: { onOpenServices(.containers) }
            ) {
                VStack(spacing: 0) {
                    ForEach(Array(sortedContainersPreview.enumerated()), id: \.element.id) { idx, c in
                        if idx > 0 {
                            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                        }
                        ContainerPreviewRow(container: c) {
                            onOpenServices(.containers)
                        }
                    }
                }
            }
        } else {
            previewCard(
                title: "开机自启动列表",
                symbol: "power.circle",
                accent: (report?.summary.auto_start_inactive ?? 0) > 0 ? PorticoTheme.warn : PorticoTheme.gpuRingFill,
                badges: autostartBadges,
                actionTitle: "右侧展开",
                onAction: { onOpenServices(.hostServices) }
            ) {
                servicePreviewBody(
                    items: autostartServicesPreview,
                    emptyText: isReachable
                        ? "未检测到非系统开机自启动项（点击右侧展开可查看全部）"
                        : (needsAuth ? "完成身份验证后自动检测自启动列表" : "主机当前离线，连通后自动检测自启动列表")
                )
            }
        }
    }

    private var leftBadges: [(String, Color, Color)] {
        guard let s = report?.summary else { return [] }
        var out: [(String, Color, Color)] = []
        if s.starting > 0 { out.append(("启动中 \(s.starting)", PorticoTheme.warn, PorticoTheme.warnSoft)) }
        if s.failed > 0 { out.append(("异常 \(s.failed)", PorticoTheme.danger, PorticoTheme.dangerSoft)) }
        out.append(("运行 \(s.running)", PorticoTheme.healthy, PorticoTheme.subBg))
        if hasContainers {
            out.append(("自启 \(s.auto_start_enabled)", PorticoTheme.textSecondary, PorticoTheme.subBg))
        }
        return out
    }

    private var autostartBadges: [(String, Color, Color)] {
        guard let s = report?.summary else { return [] }
        var out: [(String, Color, Color)] = [
            ("共 \(s.auto_start_enabled) 项", PorticoTheme.textSecondary, PorticoTheme.subBg)
        ]
        if s.auto_start_inactive > 0 {
            out.append(("\(s.auto_start_inactive) 未运行", PorticoTheme.warn, PorticoTheme.warnSoft))
        }
        return out
    }

    private var servicesAccentColor: Color {
        guard let s = report?.summary else { return PorticoTheme.textTertiary }
        if s.failed > 0 { return PorticoTheme.danger }
        if s.starting > 0 || s.auto_start_inactive > 0 { return PorticoTheme.warn }
        return PorticoTheme.healthy
    }

    @ViewBuilder
    private func servicePreviewBody(items: [HostServiceEntryModel], emptyText: String) -> some View {
        if isLoading && report == nil {
            HStack(spacing: 8) {
                ProgressView().controlSize(.small)
                Text("正在检测主机服务与自启动列表…")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                Spacer()
            }
            .frame(height: 44)
        } else if let err = loadError, report == nil {
            HStack(spacing: 6) {
                Image(systemName: "exclamationmark.triangle.fill")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.warn)
                Text(err)
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .lineLimit(1)
                Spacer()
                Button("重试") {
                    Task { await store.fetchHostServices(for: host) }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
            .frame(height: 44)
        } else if items.isEmpty {
            Text(emptyText)
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textTertiary)
                .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
        } else {
            VStack(spacing: 0) {
                ForEach(Array(items.enumerated()), id: \.element.id) { idx, svc in
                    if idx > 0 {
                        Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                    }
                    HostServiceCompactRow(
                        service: svc,
                        showManager: false,
                        onCopyName: {
                            store.copyText(svc.name, toast: "已复制服务名 \(svc.name)")
                        },
                        onViewLogs: svc.suggestedLogCommand.map { cmd in
                            { () -> Void in
                                _ = Task<Void, Never> {
                                    await store.launchTerminal(
                                        for: host,
                                        remoteCommand: cmd,
                                        titleOverride: "\(svc.name) · 服务日志",
                                        docked: true,
                                        forceNew: true
                                    )
                                }
                            }
                        }
                    )
                }
            }
        }
    }

    private func previewCard<Content: View>(
        title: String,
        symbol: String,
        accent: Color,
        badges: [(String, Color, Color)],
        actionTitle: String,
        onAction: @escaping () -> Void,
        @ViewBuilder content: () -> Content
    ) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 7) {
                Image(systemName: symbol)
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(accent)

                Text(title)
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(1)

                ForEach(Array(badges.enumerated()), id: \.offset) { _, b in
                    Text(b.0)
                        .font(.system(size: 10, weight: .medium))
                        .foregroundStyle(b.1)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 1.5)
                        .background(b.2, in: Capsule())
                        .fixedSize()
                }

                Spacer(minLength: 4)

                Button(action: onAction) {
                    HStack(spacing: 2) {
                        Text(actionTitle)
                            .font(.system(size: 11, weight: .medium))
                        Image(systemName: "chevron.right")
                            .font(.system(size: 9, weight: .semibold))
                    }
                    .foregroundStyle(PorticoTheme.textSecondary)
                }
                .buttonStyle(.plain)
                .focusEffectDisabled()
            }

            content()
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 12)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }
}

private struct ContainerPreviewRow: View {
    let container: ContainerSummary
    let onTap: () -> Void

    @State private var isHovered = false

    private var stateColor: Color {
        switch container.state {
        case "running": return PorticoTheme.healthy
        case "restarting", "created": return PorticoTheme.warn
        default: return PorticoTheme.textTertiary
        }
    }

    var body: some View {
        Button(action: onTap) {
            HStack(spacing: 8) {
                Circle()
                    .fill(stateColor)
                    .frame(width: 6.5, height: 6.5)

                Text(container.name)
                    .font(.system(size: 12, weight: .medium, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(1)
                    .truncationMode(.middle)

                Text(container.image)
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(1)
                    .truncationMode(.middle)

                Spacer(minLength: 6)

                if let cpu = container.cpu_percent, container.state == "running" {
                    Text(String(format: "%.1f%%", cpu))
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .fixedSize()
                }

                Text(container.state == "running" ? "运行中" : container.state)
                    .font(.system(size: 10, weight: .medium))
                    .foregroundStyle(stateColor)
                    .padding(.horizontal, 6.5)
                    .padding(.vertical, 2)
                    .background(PorticoTheme.subBg, in: Capsule())
                    .fixedSize()
            }
            .padding(.horizontal, 4)
            .frame(height: 32)
            .background(
                RoundedRectangle(cornerRadius: 6, style: .continuous)
                    .fill(isHovered ? PorticoTheme.navHover.opacity(0.6) : Color.clear)
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
    }
}

/// Full-height Host Services & Boot/Login Auto-Start operational pane used inside the right split pane.
struct HostServicesPaneView: View {
    @ObservedObject var store: AppStore
    let host: Host
    let isReachable: Bool
    var needsAuth: Bool = false
    var onOpenDirectory: ((String) -> Void)? = nil

    @State private var filter: HostServicesViewFilter = .active
    @State private var includeSystem = false
    @State private var sortByStartupTime = false
    @State private var searchQuery = ""
    @State private var expandedServiceId: String?

    private var report: HostServicesReportModel? { store.hostServices[host.id] }
    private var isLoading: Bool { store.loadingServicesHostIds.contains(host.id) }
    private var loadError: String? { store.hostServicesErrors[host.id] }
    private var hasBootTimings: Bool {
        report?.services.contains(where: { ($0.startup_duration_ms ?? 0) > 0 }) == true
    }

    private var filteredServices: [HostServiceEntryModel] {
        guard let report else { return [] }
        let items = report.filtered(mode: filter, includeSystem: includeSystem, query: searchQuery)
        if sortByStartupTime {
            return items.sorted { ($0.startup_duration_ms ?? 0) > ($1.startup_duration_ms ?? 0) }
        }
        return items
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            if let report {
                toolbar(for: report)
                alertStrip(for: report)
                servicesCard(filteredServices, totalInReport: report.services.count)
            } else if isLoading {
                HStack(spacing: 8) {
                    ProgressView().controlSize(.small)
                    Text("正在检测主机运行服务与开机自启动列表…")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Spacer()
                }
                .padding(16)
                .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            } else if let err = loadError {
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.warn)
                    Text("服务检测失败：\(err)")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .lineLimit(2)
                    Spacer()
                    Button("重试") {
                        Task { await store.fetchHostServices(for: host) }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
                .padding(14)
                .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            } else {
                HStack(spacing: 8) {
                    Image(systemName: "gearshape.2")
                        .font(.system(size: 12.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    Text(isReachable
                        ? "点击「刷新」检测正在启动/运行的服务及自启动列表。"
                        : (needsAuth
                            ? "请先在左侧完成身份验证，连通后将自动检测主机服务与自启动列表。"
                            : "主机当前离线，连通后可检测运行服务与自启动列表。"))
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    Spacer()
                }
                .padding(16)
                .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            }
        }
        .task(id: "\(host.id)-\(isReachable)") {
            guard isReachable, store.hostServices[host.id] == nil else { return }
            await store.fetchHostServices(for: host, silent: true)
        }
        .onChange(of: host.id) { _, _ in
            searchQuery = ""
            expandedServiceId = nil
        }
    }

    private func toolbar(for report: HostServicesReportModel) -> some View {
        // Compute all 4 tab counts in one single pass instead of scanning report.services 4 separate times.
        let tabCounts: [HostServicesViewFilter: Int] = {
            var starting = 0
            var autostart = 0
            var active = 0
            var all = 0
            for svc in report.services {
                if !includeSystem && svc.is_system && !svc.isStarting && !svc.isFailed && !svc.isAutoStartInactive {
                    continue
                }
                all += 1
                if svc.isStarting || svc.isFailed || svc.isAutoStartInactive { starting += 1 }
                if svc.auto_start { autostart += 1 }
                if svc.state == "running" || svc.state == "starting" { active += 1 }
            }
            return [.starting: starting, .autostart: autostart, .active: active, .all: all]
        }()

        return VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 2) {
                ForEach(HostServicesViewFilter.allCases) { tab in
                    let active = filter == tab
                    let count = tabCounts[tab] ?? 0
                    Button {
                        filter = tab
                    } label: {
                        HStack(spacing: 4) {
                            Text(tab.title)
                                .font(.system(size: 11.5, weight: active ? .semibold : .regular))
                                .fixedSize()
                            if count > 0 {
                                Text("\(count)")
                                    .font(.system(size: 10, weight: .medium, design: .monospaced))
                                    .foregroundStyle(
                                        tab == .starting && (report.summary.starting > 0 || report.summary.failed > 0)
                                            ? PorticoTheme.warn
                                            : (active ? PorticoTheme.textPrimary : PorticoTheme.textTertiary)
                                    )
                            }
                        }
                        .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                        .padding(.horizontal, 8)
                        .frame(maxWidth: .infinity)
                        .frame(height: 24)
                        .background(
                            active ? PorticoTheme.cardBg : Color.clear,
                            in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                        )
                        .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .focusEffectDisabled()
                }
            }
            .padding(2)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))

            HStack(spacing: 8) {
                HStack(spacing: 5) {
                    Image(systemName: "magnifyingglass")
                        .font(.system(size: 10))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    TextField("筛选服务名、描述或路径…", text: $searchQuery)
                        .textFieldStyle(.plain)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    if !searchQuery.isEmpty {
                        Button { searchQuery = "" } label: {
                            Image(systemName: "xmark.circle.fill")
                                .font(.system(size: 10.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                        .buttonStyle(.plain)
                    }
                }
                .padding(.horizontal, 8)
                .frame(height: 26)
                .frame(maxWidth: .infinity)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))

                if hasBootTimings {
                    Button {
                        sortByStartupTime.toggle()
                    } label: {
                        HStack(spacing: 3) {
                            Image(systemName: "timer")
                                .font(.system(size: 10))
                            Text(sortByStartupTime ? "按耗时" : "耗时排行")
                                .font(.system(size: 11, weight: .medium))
                        }
                        .foregroundStyle(sortByStartupTime ? PorticoTheme.gpuRingFill : PorticoTheme.textSecondary)
                        .padding(.horizontal, 8)
                        .frame(height: 26)
                        .background(
                            sortByStartupTime ? PorticoTheme.subBg : Color.clear,
                            in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                        )
                        .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                    }
                    .buttonStyle(.plain)
                    .focusEffectDisabled()
                    .fixedSize()
                    .help("按开机启动耗时（systemd-analyze blame）降序排列")
                }

                Button {
                    includeSystem.toggle()
                } label: {
                    Text(includeSystem ? "含系统服务" : "隐藏系统服务")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(includeSystem ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                        .padding(.horizontal, 9)
                        .frame(height: 26)
                        .background(
                            includeSystem ? PorticoTheme.subBg : Color.clear,
                            in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                        )
                        .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                }
                .buttonStyle(.plain)
                .focusEffectDisabled()
                .fixedSize()
                .help("切换是否显示操作系统底层内置服务（启动中与失败服务始终置顶可见）")
            }
        }
    }

    @ViewBuilder
    private func alertStrip(for report: HostServicesReportModel) -> some View {
        let s = report.summary
        if s.starting > 0 || s.failed > 0 || s.auto_start_inactive > 0 {
            HStack(spacing: 8) {
                Image(systemName: s.failed > 0 ? "exclamationmark.octagon.fill" : "clock.arrow.circlepath")
                    .font(.system(size: 11.5))
                    .foregroundStyle(s.failed > 0 ? PorticoTheme.danger : PorticoTheme.warn)

                let parts: [String] = [
                    s.starting > 0 ? "\(s.starting) 个服务正在启动" : nil,
                    s.failed > 0 ? "\(s.failed) 个服务启动失败" : nil,
                    s.auto_start_inactive > 0 ? "\(s.auto_start_inactive) 个自启动服务当前未运行" : nil
                ].compactMap { $0 }

                Text(parts.joined(separator: " · "))
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(s.failed > 0 ? PorticoTheme.danger : PorticoTheme.warn)

                Spacer()

                if filter != .starting && (s.starting > 0 || s.failed > 0) {
                    Button("仅看异常/启动中") {
                        filter = .starting
                    }
                    .buttonStyle(.plain)
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .underline()
                }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 7)
            .background(
                (s.failed > 0 ? PorticoTheme.dangerSoft : PorticoTheme.warnSoft),
                in: RoundedRectangle(cornerRadius: 8, style: .continuous)
            )
        }

        if let firstWarn = report.warnings.first, !firstWarn.isEmpty {
            Text(firstWarn)
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textTertiary)
        }
    }

    @ViewBuilder
    private func servicesCard(_ items: [HostServiceEntryModel], totalInReport: Int) -> some View {
        if items.isEmpty {
            let emptyText: String = {
                if !searchQuery.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    return "未找到匹配「\(searchQuery)」的服务"
                }
                switch filter {
                case .starting:
                    return "当前没有正在启动或启动失败的服务（共检测 \(totalInReport) 项）"
                case .autostart:
                    return includeSystem ? "未检测到开机自启动服务" : "未检测到非系统自启动服务，可切换「含系统服务」查看全部"
                case .active:
                    return includeSystem ? "未检测到运行中的服务" : "未检测到运行中的应用服务，可切换「含系统服务」查看"
                case .all:
                    return "暂无服务记录"
                }
            }()
            Text(emptyText)
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textTertiary)
                .padding(.vertical, 24)
                .frame(maxWidth: .infinity)
                .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
        } else {
            LazyVStack(spacing: 0) {
                ForEach(Array(items.enumerated()), id: \.element.id) { idx, svc in
                    let isExpanded = expandedServiceId == svc.id
                    if idx > 0 {
                        Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                    }
                    VStack(spacing: 0) {
                        HostServiceCompactRow(
                            service: svc,
                            showManager: true,
                            isExpanded: isExpanded,
                            onToggleExpand: {
                                withAnimation(.easeOut(duration: 0.14)) {
                                    expandedServiceId = isExpanded ? nil : svc.id
                                }
                                if !isExpanded {
                                    Task { await store.inspectHostService(host: host, service: svc) }
                                }
                            },
                            onQuickStart: (svc.isAutoStartInactive && svc.supportsLifecycleActions)
                                ? { Task { await store.runHostServiceAction(host: host, service: svc, action: .start) } }
                                : nil,
                            onCopyName: {
                                store.copyText(svc.name, toast: "已复制服务名 \(svc.name)")
                            },
                            onViewLogs: svc.suggestedLogCommand.map { cmd in
                                { () -> Void in
                                    _ = Task<Void, Never> {
                                        await store.launchTerminal(
                                            for: host,
                                            remoteCommand: cmd,
                                            titleOverride: "\(svc.name) · 服务日志",
                                            docked: true,
                                            forceNew: true
                                        )
                                    }
                                }
                            }
                        )

                        if isExpanded {
                            HostServiceDetailDrawer(
                                store: store,
                                host: host,
                                service: svc,
                                onOpenDirectory: onOpenDirectory
                            )
                            .transition(.opacity)
                        }
                    }
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 4)
            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
        }
    }
}

/// Fixed-height (`34pt`) scannable service row with zero vertical or horizontal layout shift on hover:
/// trailing quick actions fade in as a clean overlay pill over the rightmost area.
private struct HostServiceCompactRow: View {
    let service: HostServiceEntryModel
    var showManager: Bool = true
    var isExpanded: Bool = false
    var onToggleExpand: (() -> Void)? = nil
    var onQuickStart: (() -> Void)? = nil
    let onCopyName: () -> Void
    let onViewLogs: (() -> Void)?

    @State private var isHovered = false

    private var stateColor: Color {
        switch service.state {
        case "starting", "stopping": return PorticoTheme.warn
        case "running": return PorticoTheme.healthy
        case "failed": return PorticoTheme.danger
        case "exited": return PorticoTheme.gpuRingFill
        default: return PorticoTheme.textTertiary
        }
    }

    var body: some View {
        HStack(spacing: 8) {
            if onToggleExpand != nil {
                Image(systemName: isExpanded ? "chevron.down" : "chevron.right")
                    .font(.system(size: 8.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 9)
            }

            Circle()
                .fill(stateColor)
                .frame(width: 6.5, height: 6.5)

            Text(service.name)
                .font(.system(size: 12, weight: .medium, design: .monospaced))
                .foregroundStyle(PorticoTheme.textPrimary)
                .lineLimit(1)
                .truncationMode(.middle)
                .layoutPriority(2)

            if let pid = service.pid {
                Text("#\(pid)")
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .fixedSize()
            }

            if showManager, let dur = service.formattedStartupDuration {
                Text(dur)
                    .font(.system(size: 9.5, weight: .medium, design: .monospaced))
                    .foregroundStyle((service.startup_duration_ms ?? 0) >= 3000 ? PorticoTheme.warn : PorticoTheme.textTertiary)
                    .padding(.horizontal, 5)
                    .padding(.vertical, 1)
                    .background(PorticoTheme.subBg, in: Capsule())
                    .fixedSize()
                    .help("开机启动耗时")
            }

            if showManager, let detail = service.description ?? service.command_or_path, !detail.isEmpty {
                Text(detail)
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(1)
                    .truncationMode(.tail)
                    .layoutPriority(0)
            }

            Spacer(minLength: 6)

            Text(service.stateDisplayLabel)
                .font(.system(size: 10.5, weight: .medium))
                .foregroundStyle(stateColor)
                .padding(.horizontal, 7)
                .padding(.vertical, 2)
                .background(
                    (service.isStarting ? PorticoTheme.warnSoft : (service.isFailed ? PorticoTheme.dangerSoft : PorticoTheme.subBg)),
                    in: Capsule()
                )
                .fixedSize()

            if service.isAutoStartInactive {
                Text("自启未运行")
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.warn)
                    .padding(.horizontal, 7)
                    .padding(.vertical, 2)
                    .background(PorticoTheme.warnSoft, in: Capsule())
                    .fixedSize()
            } else if service.auto_start {
                Text(service.autoStartDisplayLabel)
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                    .padding(.horizontal, 7)
                    .padding(.vertical, 2)
                    .background(PorticoTheme.subBg, in: Capsule())
                    .fixedSize()
            } else if showManager {
                Text(service.autoStartDisplayLabel)
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(minWidth: 42, alignment: .center)
                    .fixedSize()
            }

            if showManager {
                Text(service.managerDisplayLabel)
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 72, alignment: .trailing)
                    .lineLimit(1)
                    .opacity(isHovered ? 0 : 1)
            }
        }
        .padding(.horizontal, 6)
        .frame(height: 34)
        .background(
            RoundedRectangle(cornerRadius: 6, style: .continuous)
                .fill(isHovered || isExpanded ? PorticoTheme.navHover.opacity(0.6) : Color.clear)
        )
        .overlay(alignment: .trailing) {
            HStack(spacing: 4) {
                if let onQuickStart {
                    Button(action: onQuickStart) {
                        Image(systemName: "play.fill")
                            .font(.system(size: 9.5))
                            .foregroundStyle(PorticoTheme.healthy)
                            .frame(width: 22, height: 22)
                            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 5, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                    }
                    .buttonStyle(.plain)
                    .help("一键启动该异常自启服务")
                }

                Button(action: onCopyName) {
                    Image(systemName: "doc.on.doc")
                        .font(.system(size: 10))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 22, height: 22)
                        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 5, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                }
                .buttonStyle(.plain)
                .help("复制服务名")

                if let onViewLogs {
                    Button(action: onViewLogs) {
                        Image(systemName: "doc.text.magnifyingglass")
                            .font(.system(size: 10))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(width: 22, height: 22)
                            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 5, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                    }
                    .buttonStyle(.plain)
                    .help("在终端中查看服务日志")
                }
            }
            .padding(.leading, 14)
            .padding(.trailing, 6)
            .frame(height: 30)
            .background(
                LinearGradient(
                    colors: [PorticoTheme.cardBg.opacity(0), PorticoTheme.cardBg.opacity(0.96), PorticoTheme.cardBg],
                    startPoint: .leading,
                    endPoint: .trailing
                )
                .clipShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
            )
            .opacity(isHovered ? 1 : 0)
            .allowsHitTesting(isHovered)
        }
        .contentShape(Rectangle())
        .onTapGesture {
            onToggleExpand?()
        }
        .onHover { isHovered = $0 }
        .help(service.description ?? service.command_or_path ?? service.name)
    }
}
