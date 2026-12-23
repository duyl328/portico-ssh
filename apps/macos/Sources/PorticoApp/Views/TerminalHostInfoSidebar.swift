import AppKit
import SwiftUI

// MARK: - Responsive Layout Policy (Wide -> Left/Right, Medium -> Top/Bottom, Compact -> Terminal Only)

/// Adaptive arrangement of host info alongside an active terminal workspace.
enum TerminalAdaptiveLayoutMode: Equatable, Sendable {
    /// Wide viewport: host info docked on the left, full-height terminal on the right.
    case sideBySide
    /// Narrower viewport with sufficient height: compact host info on top, full-width terminal below.
    case stackedTopBottom
    /// Very narrow/short viewport or user-collapsed: pure full-bleed terminal.
    case terminalOnly
}

/// Pure, unit-testable responsive sizing & breakpoint rules shared by `TerminalWorkspaceView`
/// and `HostDetailPaneView`.
enum TerminalSplitLayoutPolicy {
    static let sideBySideMinWidth: CGFloat = 900
    static let stackedMinWidth: CGFloat = 560
    static let stackedMinHeight: CGFloat = 460

    static let defaultInfoWidth: CGFloat = 312
    static let minInfoWidth: CGFloat = 250
    static let maxInfoWidth: CGFloat = 420
    static let minTerminalWidthForSideBySide: CGFloat = 460

    static let defaultTopInfoHeight: CGFloat = 200
    static let minTopInfoHeight: CGFloat = 140
    static let maxTopInfoHeight: CGFloat = 320
    static let minTerminalHeightForStacked: CGFloat = 220

    static func resolve(
        containerWidth: CGFloat,
        containerHeight: CGFloat,
        userInfoVisible: Bool
    ) -> TerminalAdaptiveLayoutMode {
        guard userInfoVisible else { return .terminalOnly }
        if containerWidth >= sideBySideMinWidth {
            return .sideBySide
        }
        if containerWidth >= stackedMinWidth && containerHeight >= stackedMinHeight {
            return .stackedTopBottom
        }
        return .terminalOnly
    }

    static func clampedInfoWidth(_ proposed: CGFloat, containerWidth: CGFloat) -> CGFloat {
        let upper = min(maxInfoWidth, max(minInfoWidth, containerWidth - minTerminalWidthForSideBySide))
        return min(upper, max(minInfoWidth, proposed))
    }

    static func clampedTopInfoHeight(_ proposed: CGFloat, containerHeight: CGFloat) -> CGFloat {
        let upper = min(maxTopInfoHeight, max(minTopInfoHeight, containerHeight - minTerminalHeightForStacked))
        return min(upper, max(minTopInfoHeight, proposed))
    }

    static func shouldDockDetailTerminalOnRight(
        containerWidth: CGFloat,
        isServicesInspectorOpen _: Bool,
        isFilesTab: Bool
    ) -> Bool {
        HostDetailSplitLayoutPolicy.canShowSideBySide(
            containerWidth: containerWidth,
            leftTab: isFilesTab ? .files : .overview
        )
    }
}

/// Pure, unit-testable split-pane geometry rules for `HostDetailPaneView`:
/// left pane (`Overview` / `Files`) and independent right companion pane (`Terminal` / `Services`)
/// each enforce their own minimum widths before falling back to stacked layout on narrow viewports.
enum HostDetailSplitLayoutPolicy {
    static let dividerWidth: CGFloat = 7
    static let minLeftOverviewWidth: CGFloat = 300
    static let defaultLeftOverviewWidth: CGFloat = 340
    static let minLeftFilesWidth: CGFloat = 420
    static let defaultLeftFilesWidth: CGFloat = 520
    static let minRightPaneWidth: CGFloat = 380

    static func minLeftWidth(for leftTab: HostDetailTab) -> CGFloat {
        switch leftTab {
        case .overview: return minLeftOverviewWidth
        case .files: return minLeftFilesWidth
        }
    }

    static func defaultLeftWidth(for leftTab: HostDetailTab) -> CGFloat {
        switch leftTab {
        case .overview: return defaultLeftOverviewWidth
        case .files: return defaultLeftFilesWidth
        }
    }

    static func canShowSideBySide(containerWidth: CGFloat, leftTab: HostDetailTab) -> Bool {
        containerWidth >= minLeftWidth(for: leftTab) + dividerWidth + minRightPaneWidth
    }

    static func clampedLeftWidth(
        _ proposed: CGFloat,
        containerWidth: CGFloat,
        leftTab: HostDetailTab
    ) -> CGFloat {
        let minLeft = minLeftWidth(for: leftTab)
        let maxLeft = max(minLeft, containerWidth - dividerWidth - minRightPaneWidth)
        return min(maxLeft, max(minLeft, proposed)).rounded()
    }
}

// MARK: - Compact Host Info Inspector for Terminal Workspace (Adapts to Vertical Left or Horizontal Top)

struct TerminalHostInfoSidebar: View {
    @ObservedObject var store: AppStore
    @ObservedObject var nav: WindowNavigationState
    let host: Host
    let chrome: TerminalChromePalette
    let isStackedHorizontal: Bool
    let onOpenFullDetail: () -> Void
    let onCollapse: () -> Void

    private var snapshot: HostSnapshot? { store.snapshots[host.id] }

    private var activeTier: HostTier {
        store.hostSecurityMetadata(for: host.id).tier
    }

    private var activeForwards: [ManagedPortForward] {
        store.portForwards.filter { $0.sourceHost.id == host.id && $0.state == .running }
    }

    private var containers: [ContainerSummary] {
        snapshot?.containers ?? []
    }

    var body: some View {
        ScrollView {
            if isStackedHorizontal {
                // Compact 2-column horizontal strip when viewport is medium-width (top info + bottom terminal)
                HStack(alignment: .top, spacing: 10) {
                    VStack(alignment: .leading, spacing: 8) {
                        headerRow
                        metricsCard
                    }
                    .frame(maxWidth: .infinity, alignment: .topLeading)

                    VStack(alignment: .leading, spacing: 8) {
                        aiPresetCard
                        portsAndContainersCard
                    }
                    .frame(maxWidth: .infinity, alignment: .topLeading)
                }
                .padding(11)
            } else {
                // Sleek vertical left column when viewport is wide (left info + right full-height terminal)
                VStack(alignment: .leading, spacing: 10) {
                    headerRow
                    metricsCard
                    aiPresetCard
                    portsAndContainersCard
                    endpointsCard
                }
                .padding(12)
            }
        }
        .background(chrome.drawerBg)
    }

    // MARK: - Header

    private var headerRow: some View {
        HStack(spacing: 6) {
            OsBadgeIcon(kind: DetectedOsKind.detect(host: host, snapshot: snapshot), size: 15)
            VStack(alignment: .leading, spacing: 1) {
                Text(host.name)
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(chrome.textPrimary)
                    .lineLimit(1)
                if let ep = snapshot?.active_endpoint {
                    Text("\(ep.address) · \(ep.rtt_ms)ms")
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(chrome.textMuted)
                        .lineLimit(1)
                } else if let first = host.endpoints.first {
                    Text("\(host.username)@\(first.address):\(first.port)")
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(chrome.textMuted)
                        .lineLimit(1)
                }
            }
            Spacer(minLength: 4)
            TerminalBorderlessIconButton(
                systemName: "info.circle",
                helpText: "切回完整主机详情页",
                chrome: chrome,
                size: 22,
                iconSize: 11,
                action: onOpenFullDetail
            )
            TerminalBorderlessIconButton(
                systemName: isStackedHorizontal ? "chevron.up" : "sidebar.left",
                helpText: "收起主机信息栏 (⌘I)",
                chrome: chrome,
                size: 22,
                iconSize: 10.5,
                action: onCollapse
            )
        }
    }

    // MARK: - Live Hardware Telemetry

    private var metricsCard: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack {
                Text("实时状态")
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(chrome.textPrimary)
                Spacer()
                if let snap = snapshot, snap.reachable {
                    HStack(spacing: 4) {
                        Circle()
                            .fill(SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51))
                            .frame(width: 5.5, height: 5.5)
                        Text(snap.system_info?.os_name ?? host.profile.os_hint ?? "在线")
                            .font(.system(size: 10, design: .monospaced))
                            .foregroundStyle(chrome.textMuted)
                            .lineLimit(1)
                    }
                } else {
                    Text("等待探测")
                        .font(.system(size: 10))
                        .foregroundStyle(chrome.textMuted)
                }
            }

            if let snap = snapshot, snap.reachable {
                if let cpu = snap.cpu_percent {
                    metricRow(label: "CPU", valueText: "\(Int(cpu.rounded()))%", fraction: Double(cpu) / 100.0, tint: chrome.activeAccentText)
                }
                if let mem = snap.memory, mem.total_bytes > 0 {
                    let frac = Double(mem.used_bytes) / Double(mem.total_bytes)
                    metricRow(
                        label: "内存",
                        valueText: "\(Int((frac * 100).rounded()))%",
                        fraction: frac,
                        tint: SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51)
                    )
                }
                if let gpu = snap.gpus.first, let util = gpu.utilization_percent {
                    let tempSuffix = gpu.temperature_celsius.map { " · \(Int($0.rounded()))°C" } ?? ""
                    metricRow(
                        label: "GPU",
                        valueText: "\(Int(util.rounded()))%\(tempSuffix)",
                        fraction: Double(util) / 100.0,
                        tint: chrome.warnText
                    )
                }
                if let rootDisk = snap.disks.first(where: { $0.mount_point == "/" }) ?? snap.disks.first,
                   rootDisk.total_bytes > 0
                {
                    let frac = Double(rootDisk.used_bytes) / Double(rootDisk.total_bytes)
                    metricRow(
                        label: "磁盘",
                        valueText: "\(Int((frac * 100).rounded()))%",
                        fraction: frac,
                        tint: chrome.textSecondary
                    )
                }
            } else {
                Text("连接建立后自动刷新硬件与容器指标。")
                    .font(.system(size: 10.5))
                    .foregroundStyle(chrome.textMuted)
            }
        }
        .padding(9)
        .background(chrome.headerBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 9, style: .continuous)
                .strokeBorder(chrome.border, lineWidth: 1)
        )
    }

    private func metricRow(label: String, valueText: String, fraction: Double, tint: SwiftUI.Color) -> some View {
        let clamped = min(1.0, max(0.0, fraction))
        return VStack(alignment: .leading, spacing: 3) {
            HStack {
                Text(label)
                    .font(.system(size: 10.5))
                    .foregroundStyle(chrome.textSecondary)
                Spacer()
                Text(valueText)
                    .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                    .foregroundStyle(chrome.textPrimary)
            }
            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    Capsule().fill(chrome.hoverBg)
                    Capsule()
                        .fill(clamped > 0.88 ? SwiftUI.Color(red: 0.94, green: 0.27, blue: 0.27) : tint)
                        .frame(width: max(3, geo.size.width * clamped))
                }
            }
            .frame(height: 4)
        }
    }

    // MARK: - Streamlined 3+1 AI Permission Switcher

    private var aiPresetCard: some View {
        let modeInfo = TerminalAiModePresentation.forTier(activeTier)
        let choices: [(label: String, tier: HostTier)] = [
            ("宽松", .dev),
            ("平衡", .staging),
            ("严格", activeTier == .hardware ? .hardware : .prod),
            ("只读", .readOnly)
        ]

        return VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 5) {
                Circle().fill(modeInfo.dotColor).frame(width: 6, height: 6)
                Text("AI 权限")
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(chrome.textPrimary)
                Spacer()
                Text(modeInfo.shortLabel)
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundStyle(modeInfo.dotColor)
            }

            HStack(spacing: 4) {
                ForEach(choices, id: \.label) { item in
                    let selected = (item.tier == activeTier)
                        || (item.label == "严格" && (activeTier == .prod || activeTier == .hardware))
                    Button {
                        guard activeTier != item.tier else { return }
                        Task {
                            let meta = store.hostSecurityMetadata(for: host.id)
                            _ = try? await store.updateHostSecurityPolicy(
                                host: host.id,
                                tier: item.tier,
                                allowedWritePaths: meta.security_policy.allowed_write_paths,
                                denyPaths: meta.security_policy.deny_paths,
                                touchIdSudoEnabled: item.tier == .readOnly ? false : meta.security_policy.touch_id_sudo_enabled,
                                countdownSecs: nil
                            )
                            store.showToast("「\(host.name)」AI 权限已切换为「\(item.label)」")
                        }
                    } label: {
                        Text(item.label)
                            .font(.system(size: 10.5, weight: selected ? .semibold : .regular))
                            .foregroundStyle(selected ? chrome.activeAccentText : chrome.textSecondary)
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 4.5)
                            .background(
                                selected ? chrome.activeAccentBg : chrome.hoverBg.opacity(0.5),
                                in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                            )
                    }
                    .buttonStyle(.plain)
                }
            }
        }
        .padding(9)
        .background(chrome.headerBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 9, style: .continuous)
                .strokeBorder(chrome.border, lineWidth: 1)
        )
    }

    // MARK: - Active Ports & Docker Glance

    private var portsAndContainersCard: some View {
        let runningCount = containers.filter { $0.state == "running" }.count
        return VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text("容器与转发")
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(chrome.textPrimary)
                Spacer()
                Text("\(runningCount)/\(containers.count) 容器 · \(activeForwards.count) 隧道")
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundStyle(chrome.textMuted)
            }

            if activeForwards.isEmpty && containers.isEmpty {
                Text("暂无活跃隧道或 Docker 容器")
                    .font(.system(size: 10.5))
                    .foregroundStyle(chrome.textMuted)
            } else {
                ForEach(activeForwards.prefix(3)) { fwd in
                    HStack(spacing: 5) {
                        Circle()
                            .fill(SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51))
                            .frame(width: 5, height: 5)
                        Text(":\(fwd.exposedPort) → :\(fwd.remotePort)")
                            .font(.system(size: 10.5, design: .monospaced))
                            .foregroundStyle(chrome.textPrimary)
                        Spacer()
                        Text("转发中")
                            .font(.system(size: 9.5))
                            .foregroundStyle(chrome.textMuted)
                    }
                }
                ForEach(containers.prefix(isStackedHorizontal ? 2 : 5)) { ctr in
                    let isUp = ctr.state == "running"
                    HStack(spacing: 5) {
                        Circle()
                            .fill(isUp ? SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51) : chrome.warnText)
                            .frame(width: 5, height: 5)
                        Text(ctr.name)
                            .font(.system(size: 10.5, design: .monospaced))
                            .foregroundStyle(chrome.textPrimary)
                            .lineLimit(1)
                            .truncationMode(.middle)
                        Spacer()
                        Text(isUp ? "运行中" : ctr.state)
                            .font(.system(size: 9.5))
                            .foregroundStyle(isUp ? chrome.textMuted : chrome.warnText)
                    }
                }
            }
        }
        .padding(9)
        .background(chrome.headerBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 9, style: .continuous)
                .strokeBorder(chrome.border, lineWidth: 1)
        )
    }

    // MARK: - Endpoints Summary (Vertical Sidebar Only)

    private var endpointsCard: some View {
        VStack(alignment: .leading, spacing: 5) {
            Text("连接入口")
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(chrome.textPrimary)
            ForEach(host.endpoints.prefix(4)) { ep in
                let isHit = snapshot?.active_endpoint?.address == ep.address && snapshot?.active_endpoint?.port == ep.port
                HStack(spacing: 5) {
                    Circle()
                        .fill(isHit ? SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51) : chrome.textMuted.opacity(0.4))
                        .frame(width: 5, height: 5)
                    Text(ep.label)
                        .font(.system(size: 10.5, weight: isHit ? .semibold : .regular))
                        .foregroundStyle(chrome.textPrimary)
                    Text("\(ep.address):\(ep.port)")
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(chrome.textMuted)
                        .lineLimit(1)
                        .truncationMode(.middle)
                    Spacer()
                }
            }
        }
        .padding(9)
        .background(chrome.headerBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 9, style: .continuous)
                .strokeBorder(chrome.border, lineWidth: 1)
        )
    }
}

// MARK: - Full-Height Right-Docked Terminal Panel (for Wide HostDetailPaneView)

struct RightDockedHostTerminalView: View {
    @ObservedObject var store: AppStore
    let host: Host
    let sessions: [TerminalSession]
    @ObservedObject var activeSession: TerminalSession
    var showCloseButton: Bool = true

    private var chrome: TerminalChromePalette {
        TerminalChromePalette.resolve(theme: store.terminalColorTheme, appearance: store.appearanceMode)
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 5) {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 4) {
                        ForEach(sessions) { session in
                            TerminalSessionTab(
                                session: session,
                                isActive: session.id == activeSession.id,
                                compact: true,
                                chrome: chrome,
                                onSelect: { store.selectDockedTerminal(session, for: host.id) },
                                onClose: { store.closeTerminalSession(session.id) }
                            )
                        }

                        TerminalBorderlessIconButton(
                            systemName: "plus",
                            helpText: "新建终端标签",
                            chrome: chrome,
                            size: 22,
                            iconSize: 10.5
                        ) {
                            Task {
                                await store.launchTerminal(
                                    for: host,
                                    workingDir: host.profile.work_dir,
                                    docked: true,
                                    forceNew: true
                                )
                            }
                        }
                    }
                    .padding(.vertical, 4)
                }

                Spacer(minLength: 4)

                TerminalBorderlessIconButton(
                    systemName: "arrow.up.left.and.arrow.down.right",
                    helpText: "展开为完整终端工作区（支持 ⌘D 分屏 / ⌘E 文件抽屉 / ⌘F 搜索）",
                    chrome: chrome,
                    size: 24,
                    iconSize: 11
                ) {
                    store.selectFullScreenTerminalSession(activeSession.id)
                }

                TerminalBorderlessIconButton(
                    systemName: "arrow.clockwise",
                    helpText: "重新连接",
                    chrome: chrome,
                    size: 24,
                    iconSize: 11
                ) {
                    Task { await store.reconnectTerminalSession(activeSession) }
                }

                if showCloseButton {
                    TerminalBorderlessIconButton(
                        systemName: "xmark",
                        helpText: "关闭右侧终端面板（会话仍保留或退出）",
                        chrome: chrome,
                        size: 24,
                        iconSize: 10.5
                    ) {
                        store.hideDockedTerminal(for: host.id)
                    }
                }
            }
            .padding(.horizontal, 10)
            .frame(height: 36)
            .background(chrome.headerBg)

            Rectangle().fill(chrome.border).frame(height: 1)

            EmbeddedTerminalHostView(session: activeSession)
                .id(activeSession.id)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .background(chrome.canvasBg)
    }
}

/// Unified peer-tab header (`终端 | 服务`) always shown at the top of the independent
/// right companion pane in `HostDetailPaneView`, independent of left `概览 | 文件` tabs.
struct HostDetailRightWorkspaceTabBar: View {
    @Binding var activeTab: HostDetailRightPaneTab
    let terminalSessionCount: Int
    let hasServiceAlert: Bool
    let hasServiceFailure: Bool
    let onSelectTab: (HostDetailRightPaneTab) -> Void
    let onClose: () -> Void

    var body: some View {
        HStack(spacing: 8) {
            HStack(spacing: 2) {
                ForEach(HostDetailRightPaneTab.allCases) { tab in
                    let selected = activeTab == tab
                    Button {
                        onSelectTab(tab)
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: tab.symbol)
                                .font(.system(size: 11, weight: selected ? .semibold : .regular))
                            Text(tab.title)
                                .font(.system(size: 12, weight: selected ? .semibold : .regular))
                                .fixedSize()

                            if tab == .terminal && terminalSessionCount > 0 {
                                Text("\(terminalSessionCount)")
                                    .font(.system(size: 10, weight: .medium, design: .monospaced))
                                    .foregroundStyle(selected ? PorticoTheme.textSecondary : PorticoTheme.textTertiary)
                                    .padding(.horizontal, 5)
                                    .padding(.vertical, 1)
                                    .background(PorticoTheme.subBg, in: Capsule())
                            } else if tab == .services && hasServiceAlert {
                                Circle()
                                    .fill(hasServiceFailure ? PorticoTheme.danger : PorticoTheme.warn)
                                    .frame(width: 5.5, height: 5.5)
                            }
                        }
                        .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                        .padding(.horizontal, 10)
                        .frame(height: 24)
                        .background(
                            selected ? PorticoTheme.cardBg : Color.clear,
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
            .overlay(
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
            )
            .fixedSize()

            Spacer(minLength: 8)

            Button(action: onClose) {
                Image(systemName: "xmark")
                    .font(.system(size: 10.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .frame(width: 24, height: 24)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .focusEffectDisabled()
            .help("收起右侧工作区面板")
        }
        .padding(.horizontal, 12)
        .frame(height: 36)
        .background(PorticoTheme.workspaceBg)
        .overlay(alignment: .bottom) {
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
        }
    }
}
