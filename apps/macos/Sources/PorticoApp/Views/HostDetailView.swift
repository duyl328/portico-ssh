import AppKit
import SwiftUI

/// Full-width Host Detail pane with:
/// - Clean integrated draggable/double-click-zoom header, compact HostTier badge & IP copy button
/// - Collapsible click-to-copy Server Specs (`HostSystemSpecsCard`) + horizontal semantic telemetry (`HostTelemetrySection`)
/// - Embedded per-host AI permission bar (`HostSecurityPolicySection` + `HostSecurityPolicySheet`)
/// - Bottom-docked resizable embedded SwiftTerm drawer (with expand-to-fullscreen button)
/// - Styled destructive Delete button with native confirmation dialog
struct HostDetailPaneView: View {
    @ObservedObject var store: AppStore
    @ObservedObject var nav: WindowNavigationState
    @Environment(\.openWindow) private var openWindow
    let host: Host
    var leadingTopInset: CGFloat = 0

    private struct DetailViewportFlags: Equatable {
        var canSideBySideOverview: Bool = true
        var canSideBySideFiles: Bool = true
        var canStackVertically: Bool = true
        var isWideOverview: Bool = true
        var isCompactStackedOverview: Bool = false

        func canShowSideBySide(for tab: HostDetailTab) -> Bool {
            tab == .files ? canSideBySideFiles : canSideBySideOverview
        }
    }

    private static let savedTerminalHeightKey = "portico.dockedTerminalHeight"

    @State private var dockedTerminalHeight: CGFloat = {
        let saved = UserDefaults.standard.double(forKey: "portico.dockedTerminalHeight")
        return saved > 100 ? CGFloat(saved).rounded() : 320
    }()
    @State private var viewportFlags = DetailViewportFlags()
    @State private var bottomDragStartHeight: CGFloat?
    @State private var bottomDividerHovered = false
    @State private var showMoreMenu = false
    @State private var showDeleteConfirm = false
    @State private var runningDiagnostic = false
    @State private var diagnosticReport: HostDiagnosticReport?
    @State private var expandedContainerKey: String?
    @State private var containerSearchQuery = ""

    private var snapshot: HostSnapshot? { store.snapshots[host.id] }
    private var selection: EndpointSelection? { store.endpointSelections[host.id] }
    private var isProbing: Bool { store.probingHostIds.contains(host.id) }

    private var isAuthenticatedOnline: Bool {
        guard let snap = snapshot else { return false }
        return snap.reachable && snap.auth_guidance == nil && (snap.error?.isEmpty ?? true)
    }

    private var hasServiceOrContainerAlert: Bool {
        if let s = store.hostServices[host.id]?.summary, s.starting > 0 || s.failed > 0 || s.auto_start_inactive > 0 {
            return true
        }
        if let containers = snapshot?.containers, containers.contains(where: { $0.state != "running" }) {
            return true
        }
        return false
    }

    private var hasDockerInfo: Bool {
        !(snapshot?.containers.isEmpty ?? true) || !(snapshot?.docker_error?.isEmpty ?? true)
    }

    private var primaryAddress: String {
        snapshot?.active_endpoint?.address ?? host.endpoints.first?.address ?? ""
    }

    private var primaryPort: UInt16 {
        snapshot?.active_endpoint?.port ?? host.endpoints.first?.port ?? 22
    }

    private var hostTerminalSessions: [TerminalSession] {
        store.dockedSessions(for: host.id)
    }

    private var activeDockedTerminal: TerminalSession? {
        store.activeDockedTerminal(for: host.id)
    }

    var body: some View {
        VStack(spacing: 0) {
            // Pane Header (integrated draggable & double-click-zoomable top band)
            HStack(alignment: .center, spacing: 12) {
                if leadingTopInset > 0 {
                    Spacer().frame(width: leadingTopInset)
                }

                VStack(alignment: .leading, spacing: 3) {
                    HStack(spacing: 8) {
                        OsBadgeIcon(kind: DetectedOsKind.detect(host: host, snapshot: snapshot), size: 16)

                        Text(host.name)
                            .font(.system(size: 15.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .lineLimit(1)
                            .textSelection(.enabled)

                        HostTierBadge(tier: store.hostTier(for: host.id), compact: true)

                        if let group = host.displayGroup {
                            Text(group)
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .padding(.horizontal, 8)
                                .padding(.vertical, 2)
                                .background(PorticoTheme.subBg, in: Capsule())
                                .fixedSize()
                        }

                        ForEach(host.tags.filter { $0.lowercased() != "ssh-config" }, id: \.self) { tag in
                            Text("#\(tag)")
                                .font(.system(size: 10.5, weight: .medium))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .padding(.horizontal, 7)
                                .padding(.vertical, 2)
                                .background(PorticoTheme.subBg, in: Capsule())
                                .fixedSize()
                        }
                    }

                    HStack(spacing: 4) {
                        Text("\(host.username)@\(primaryAddress.isEmpty ? "-" : primaryAddress):\(String(primaryPort)) · \(host.auth.displayLabel)")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .lineLimit(1)
                            .truncationMode(.middle)
                            .textSelection(.enabled)

                        if !primaryAddress.isEmpty {
                            InlineCopyButton(
                                text: primaryAddress,
                                helpText: "复制地址 \(primaryAddress)（右键可复制完整 SSH 命令）",
                                onCopied: { store.showToast("已复制地址 \(primaryAddress)") }
                            )
                        }
                    }
                    .nativeContextMenu {
                        guard !primaryAddress.isEmpty else { return [] }
                        return [
                            .section("复制"),
                            .action(title: "复制 IP / 地址", symbol: "doc.on.doc") {
                                store.copyText(primaryAddress, toast: "已复制地址 \(primaryAddress)")
                            },
                            .action(title: "复制完整 SSH 命令", symbol: "terminal") {
                                let cmd = store.sshCommand(for: host)
                                store.copyText(cmd, toast: "已复制 \(cmd)")
                            }
                        ]
                    }
                }
                .layoutPriority(0)

                Spacer(minLength: 8)

                HStack(spacing: 8) {
                    // Primary 2-mode switcher: Overview | Files
                    HStack(spacing: 2) {
                        ForEach(HostDetailTab.allCases) { tab in
                            let active = nav.hostDetailTab == tab
                            Button {
                                guard nav.hostDetailTab != tab else { return }
                                withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                                    nav.hostDetailTab = tab
                                    store.hostDetailTab = tab
                                }
                            } label: {
                                HStack(spacing: 5) {
                                    Image(systemName: tab.symbol)
                                        .font(.system(size: 11.5, weight: active ? .semibold : .regular))
                                    Text(tab.title)
                                        .font(.system(size: 12, weight: active ? .semibold : .regular))
                                        .fixedSize()
                                }
                                .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                .padding(.horizontal, 10)
                                .frame(height: 26)
                                .background(
                                    active ? PorticoTheme.cardBg : Color.clear,
                                    in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                                )
                                .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
                            }
                            .buttonStyle(.plain)
                            .focusEffectDisabled()
                            .accessibilityIdentifier(tab == .overview ? "portico-detail-tab-overview" : "portico-detail-tab-files")
                        }
                    }
                    .padding(2)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 8, style: .continuous)
                            .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                    )
                    .fixedSize()

                    // Independent Right Companion Pane: Services tab trigger (does not change left Overview/Files tab)
                    let servicesActiveInHeader = nav.isRightPaneOpen && nav.rightPaneTab == .services
                    Button {
                        withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                            if servicesActiveInHeader {
                                nav.closeRightPane()
                            } else {
                                nav.openRightPane(.services)
                            }
                        }
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: "sidebar.trailing")
                                .font(.system(size: 11.5, weight: servicesActiveInHeader ? .semibold : .regular))
                            Text("服务")
                                .font(.system(size: 12, weight: servicesActiveInHeader ? .semibold : .regular))
                                .fixedSize()
                            if hasServiceOrContainerAlert {
                                Circle()
                                    .fill(
                                        (store.hostServices[host.id]?.summary.failed ?? 0) > 0
                                            ? PorticoTheme.danger
                                            : PorticoTheme.warn
                                    )
                                    .frame(width: 5.5, height: 5.5)
                            }
                        }
                        .foregroundStyle(servicesActiveInHeader ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                        .padding(.horizontal, 10)
                        .frame(height: 28)
                        .background(
                            servicesActiveInHeader ? PorticoTheme.cardBg : PorticoTheme.secondaryBtnBg,
                            in: RoundedRectangle(cornerRadius: 8, style: .continuous)
                        )
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(
                                    servicesActiveInHeader ? PorticoTheme.textTertiary.opacity(0.45) : PorticoTheme.secondaryBtnBorder,
                                    lineWidth: 1
                                )
                        )
                        .contentShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .focusEffectDisabled()
                    .fixedSize()
                    .help(servicesActiveInHeader ? "收起右侧工作区面板" : "在右侧工作区打开「服务」标签（左侧保持当前概览/文件不变）")
                    .accessibilityIdentifier("portico-detail-services-toggle")

                    Button {
                        store.editingHost = host
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "slider.horizontal.3").font(.system(size: 11))
                            Text("编辑").fixedSize()
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .fixedSize()

                    Button {
                        Task { await store.probeHost(host) }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "arrow.clockwise")
                                .font(.system(size: 11))
                            Text(isProbing ? "刷新中" : "刷新").fixedSize()
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .fixedSize()
                    .disabled(isProbing)

                    Button {
                        withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                            nav.openRightPane(.terminal)
                        }
                        Task {
                            await store.launchTerminal(
                                for: host,
                                workingDir: host.profile.work_dir,
                                docked: true
                            )
                        }
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: "apple.terminal")
                                .font(.system(size: 11.5))
                            Text(
                                (nav.isRightPaneOpen && nav.rightPaneTab == .terminal && activeDockedTerminal != nil)
                                    ? "聚焦终端"
                                    : (hostTerminalSessions.isEmpty ? "打开终端" : "展开终端")
                            )
                            .fixedSize()
                        }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                    .fixedSize()
                    .keyboardShortcut(.return, modifiers: [.command])

                    Button {
                        showMoreMenu.toggle()
                    } label: {
                        Image(systemName: "ellipsis")
                            .font(.system(size: 12, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(width: 28, height: 28)
                            .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 8, style: .continuous)
                                    .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                            )
                    }
                    .buttonStyle(.plain)
                    .focusEffectDisabled()
                    .help("更多操作（外部终端、自动建钥、设备画像、删除主机）")
                    .popover(isPresented: $showMoreMenu, arrowEdge: .bottom) {
                        VStack(alignment: .leading, spacing: 2) {
                            HostDetailMenuRow(
                                title: "在外部终端中打开",
                                symbol: "arrow.up.forward.square",
                                iconColor: PorticoTheme.gpuRingFill
                            ) {
                                showMoreMenu = false
                                Task {
                                    await store.launchExternalTerminal(for: host, workingDir: host.profile.work_dir)
                                }
                            }

                            HostDetailMenuRow(
                                title: "端口映射 / 内网共享",
                                symbol: "network",
                                iconColor: PorticoTheme.healthy
                            ) {
                                showMoreMenu = false
                                store.portForwardDraft = PortForwardDraft(
                                    sourceHost: host,
                                    remoteTargetHost: "127.0.0.1",
                                    remotePort: nil,
                                    serviceLabel: host.name
                                )
                            }

                            HostDetailMenuRow(
                                title: "首次自动建钥",
                                symbol: "key.fill",
                                iconColor: PorticoTheme.warn
                            ) {
                                showMoreMenu = false
                                store.selectedHostId = host.id
                                store.showEnrollKeySheet = true
                            }

                            HostDetailMenuRow(
                                title: "编辑设备画像",
                                symbol: "person.text.rectangle",
                                iconColor: Color(red: 0.38, green: 0.43, blue: 0.86)
                            ) {
                                showMoreMenu = false
                                store.selectedHostId = host.id
                                store.showProfileSheet = true
                            }

                            Rectangle()
                                .fill(PorticoTheme.divider)
                                .frame(height: 1)
                                .padding(.vertical, 4)
                                .padding(.horizontal, 6)

                            HostDetailMenuRow(
                                title: "删除主机",
                                symbol: "trash",
                                iconColor: PorticoTheme.danger,
                                isDestructive: true
                            ) {
                                showMoreMenu = false
                                showDeleteConfirm = true
                            }
                        }
                        .padding(6)
                        .frame(width: 186)
                        .background(PorticoTheme.modalBg)
                    }

                    Button {
                        nav.closeInspector()
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(width: 28, height: 28)
                            .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 8, style: .continuous)
                                    .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                            )
                            .contentShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .focusEffectDisabled()
                    .help("关闭详情并返回主机列表 (Esc)")
                    .accessibilityIdentifier("portico-detail-back")
                }
                .layoutPriority(1)
            }
            .padding(.horizontal, 22)
            .frame(height: 54)
            .background(TitlebarDragArea())

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            // Independent Left (`概览 | 文件`) + Right (`终端 | 服务`) Split Workspace.
            // Uses discrete `onGeometryChange` breakpoints + `HostDetailSplitPaneLayout` so window resize
            // and divider dragging do ZERO per-pixel `HostDetailPaneView.body` re-evaluations.
            let rightPaneVisible = nav.isRightPaneOpen && store.fullScreenTerminalSessionId == nil
            let canSideBySide = viewportFlags.canShowSideBySide(for: nav.hostDetailTab)
            let clampedBottomHeight = min(560, max(180, dockedTerminalHeight))

            Group {
                if !rightPaneVisible {
                    leftPaneContent(isCompactOverview: false)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else if canSideBySide {
                    HostDetailSplitContainer(
                        leftTab: nav.hostDetailTab,
                        left: leftPaneContent(isCompactOverview: nav.hostDetailTab == .overview),
                        right: rightCompanionWorkspacePane
                    )
                } else if viewportFlags.canStackVertically {
                    // Narrow viewport fallback: keep both panes above their minimum widths by stacking vertically
                    VStack(spacing: 0) {
                        leftPaneContent(isCompactOverview: viewportFlags.isCompactStackedOverview)
                            .frame(maxWidth: .infinity, maxHeight: .infinity)

                        horizontalSplitDivider(
                            currentHeight: clampedBottomHeight,
                            maxHeight: 560
                        )

                        rightCompanionWorkspacePane
                            .frame(height: clampedBottomHeight)
                            .frame(maxWidth: .infinity)
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    // Very compact viewport fallback: show right workspace full-frame with close button
                    rightCompanionWorkspacePane
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            }
            .animation(.spring(response: 0.28, dampingFraction: 0.88), value: nav.hostDetailTab)
            .animation(.spring(response: 0.28, dampingFraction: 0.88), value: nav.isRightPaneOpen)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .onGeometryChange(for: DetailViewportFlags.self) { proxy in
                let w = proxy.size.width
                let h = proxy.size.height
                return DetailViewportFlags(
                    canSideBySideOverview: HostDetailSplitLayoutPolicy.canShowSideBySide(containerWidth: w, leftTab: .overview),
                    canSideBySideFiles: HostDetailSplitLayoutPolicy.canShowSideBySide(containerWidth: w, leftTab: .files),
                    canStackVertically: h >= 480,
                    isWideOverview: w >= 760,
                    isCompactStackedOverview: w < 520
                )
            } action: { newFlags in
                viewportFlags = newFlags
            }
        }
        .background(PorticoTheme.workspaceBg)
        .accessibilityIdentifier("portico-page-host-detail")
        .onChange(of: host.id) { _, _ in
            diagnosticReport = nil
            runningDiagnostic = false
        }
        .onChange(of: store.dockedTerminalByHost[host.id]) { _, newSessionId in
            if newSessionId != nil {
                withAnimation(.easeOut(duration: 0.16)) {
                    nav.openRightPane(.terminal)
                }
            }
        }
        .confirmationDialog(
            "确定移除主机「\(host.name)」？",
            isPresented: $showDeleteConfirm,
            titleVisibility: .visible
        ) {
            Button("移除主机", role: .destructive) {
                Task { await store.removeHost(host) }
            }
            Button("取消", role: .cancel) {}
        } message: {
            Text("此操作仅从 Portico 托管列表中移除，不会改动远端服务器或你本机的 ~/.ssh/config。")
        }
    }

    @ViewBuilder
    private func leftPaneContent(isCompactOverview: Bool) -> some View {
        if nav.hostDetailTab == .files {
            RemoteFilesView(
                store: store,
                coordinator: RemoteFilesCoordinator.shared,
                host: host,
                initialPath: nav.initialFilePath,
                onOpenNewWindow: { hostId, dir in
                    openWindow(
                        id: "portico-window",
                        value: PorticoWindowRequest(
                            section: .status,
                            hostId: hostId,
                            hostTab: .files,
                            initialFilePath: dir
                        )
                    )
                }
            )
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else if isCompactOverview {
            ScrollView {
                VStack(alignment: .leading, spacing: 10) {
                    alertBanners

                    if let snap = snapshot {
                        HostSystemSpecsCard(snapshot: snap, compact: true) { text, toast in
                            store.copyText(text, toast: toast)
                        }
                        HostTelemetrySection(snapshot: snap, compactColumn: true)
                    }

                    ActivePortForwardsStrip(store: store, filterHostId: host.id)
                    HostSecurityPolicySection(store: store, host: host, compact: true)
                    HostEndpointsOverviewCard(
                        store: store,
                        host: host,
                        snapshot: snapshot,
                        selection: selection
                    )
                    HostProfileOverviewCard(store: store, host: host, isWide: false)
                }
                .padding(14)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else {
            ScrollView {
                IntegerCenteredColumnLayout(maxWidth: 1020, minHorizontalPadding: 20) {
                    VStack(alignment: .leading, spacing: 12) {
                        alertBanners

                        if let snap = snapshot {
                            HostSystemSpecsCard(snapshot: snap) { text, toast in
                                store.copyText(text, toast: toast)
                            }
                            HostTelemetrySection(snapshot: snap)
                        }

                        ActivePortForwardsStrip(store: store, filterHostId: host.id)

                        HostProfileOverviewCard(
                            store: store,
                            host: host,
                            isWide: viewportFlags.isWideOverview
                        )

                        if viewportFlags.isWideOverview {
                            HStack(alignment: .top, spacing: 12) {
                                HostEndpointsOverviewCard(
                                    store: store,
                                    host: host,
                                    snapshot: snapshot,
                                    selection: selection
                                )
                                .frame(maxWidth: .infinity, alignment: .topLeading)
                                HostSecurityPolicySection(store: store, host: host, compact: true)
                                    .frame(maxWidth: .infinity, alignment: .topLeading)
                            }
                        } else {
                            HostEndpointsOverviewCard(
                                store: store,
                                host: host,
                                snapshot: snapshot,
                                selection: selection
                            )
                            HostSecurityPolicySection(store: store, host: host)
                        }

                        if !nav.isRightPaneOpen {
                            HostOverviewServicesPreviewSection(
                                store: store,
                                host: host,
                                snapshot: snapshot,
                                isWide: viewportFlags.isWideOverview,
                                onOpenServices: { sub in
                                    withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                                        nav.servicesSubTab = sub
                                        nav.openRightPane(.services)
                                    }
                                }
                            )
                        }
                    }
                    .padding(.vertical, 16)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    private func horizontalSplitDivider(currentHeight: CGFloat, maxHeight: CGFloat) -> some View {
        ZStack {
            Rectangle()
                .fill(bottomDividerHovered || bottomDragStartHeight != nil
                    ? PorticoTheme.textTertiary.opacity(0.45)
                    : PorticoTheme.divider)
                .frame(height: bottomDividerHovered || bottomDragStartHeight != nil ? 2 : 1)
        }
        .frame(height: 7)
        .frame(maxWidth: .infinity)
        .contentShape(Rectangle())
        .onHover { hovering in
            bottomDividerHovered = hovering
            if hovering {
                NSCursor.resizeUpDown.push()
            } else {
                NSCursor.pop()
            }
        }
        .gesture(
            DragGesture(minimumDistance: 1, coordinateSpace: .global)
                .onChanged { value in
                    let start = bottomDragStartHeight ?? currentHeight
                    if bottomDragStartHeight == nil {
                        bottomDragStartHeight = start
                    }
                    dockedTerminalHeight = min(maxHeight, max(180, (start - value.translation.height).rounded()))
                }
                .onEnded { _ in
                    bottomDragStartHeight = nil
                    UserDefaults.standard.set(Double(dockedTerminalHeight), forKey: Self.savedTerminalHeightKey)
                }
        )
        .help("拖动调整上下高度")
    }

    private var rightCompanionWorkspacePane: some View {
        VStack(spacing: 0) {
            HostDetailRightWorkspaceTabBar(
                activeTab: $nav.rightPaneTab,
                terminalSessionCount: hostTerminalSessions.count,
                hasServiceAlert: hasServiceOrContainerAlert,
                hasServiceFailure: (store.hostServices[host.id]?.summary.failed ?? 0) > 0,
                onSelectTab: { tab in
                    withAnimation(.easeOut(duration: 0.16)) {
                        nav.rightPaneTab = tab
                    }
                    if tab == .terminal {
                        if let active = activeDockedTerminal {
                            active.focus()
                        } else {
                            Task {
                                await store.launchTerminal(
                                    for: host,
                                    workingDir: host.profile.work_dir,
                                    docked: true
                                )
                            }
                        }
                    }
                },
                onClose: {
                    withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                        nav.closeRightPane()
                    }
                }
            )

            // Mount ONLY the active right tab so SwiftTerm and HostServicesPaneView never both
            // re-layout simultaneously during live resizing (TerminalSession owns its live NSView PTY).
            Group {
                if nav.rightPaneTab == .terminal {
                    if let dockedSession = activeDockedTerminal {
                        RightDockedHostTerminalView(
                            store: store,
                            host: host,
                            sessions: hostTerminalSessions,
                            activeSession: dockedSession,
                            showCloseButton: false
                        )
                    } else {
                        VStack(spacing: 12) {
                            Image(systemName: "apple.terminal")
                                .font(.system(size: 26, weight: .light))
                                .foregroundStyle(PorticoTheme.textTertiary)
                            Text("尚未连接「\(host.name)」的内嵌终端")
                                .font(.system(size: 13, weight: .medium))
                                .foregroundStyle(PorticoTheme.textSecondary)
                            Button {
                                Task {
                                    await store.launchTerminal(
                                        for: host,
                                        workingDir: host.profile.work_dir,
                                        docked: true
                                    )
                                }
                            } label: {
                                HStack(spacing: 5) {
                                    Image(systemName: "apple.terminal").font(.system(size: 11.5))
                                    Text("打开终端")
                                }
                            }
                            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                        }
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                        .background(PorticoTheme.workspaceBg)
                    }
                } else {
                    servicesWorkspaceTab(showCloseButton: false)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    @ViewBuilder
    private var alertBanners: some View {
        if let guidance = snapshot?.auth_guidance {
            AuthGuidanceCard(store: store, host: host, guidance: guidance)
                .id(host.id)
        } else if let err = snapshot?.error, !err.isEmpty {
            if let mismatch = FingerprintMismatchInfo.parse(from: err) {
                FingerprintConflictCard(
                    store: store,
                    nav: nav,
                    host: host,
                    primaryAddress: primaryAddress,
                    mismatch: mismatch
                )
                .id(host.id)
            } else {
                HostConnectionDiagnosticCard(
                    store: store,
                    host: host,
                    primaryAddress: primaryAddress,
                    primaryPort: primaryPort,
                    errorMessage: err,
                    runningDiagnostic: $runningDiagnostic,
                    diagnosticReport: $diagnosticReport
                )
            }
        } else if snapshot?.reachable == true,
                  let upgradeReason = store.nonDedicatedAuthReason(for: host),
                  !store.isUpgradeBannerDismissed(for: host)
        {
            DedicatedKeyUpgradeBanner(
                store: store,
                host: host,
                reason: upgradeReason
            )
        }
    }

    private func servicesWorkspaceTab(showCloseButton: Bool) -> some View {
        let activeSub: HostServicesSubTab = hasDockerInfo ? nav.servicesSubTab : .hostServices
        let svcSummary = store.hostServices[host.id]?.summary
        let svcLoading = store.loadingServicesHostIds.contains(host.id)
        let containers = snapshot?.containers ?? []
        let runningContainers = containers.filter { $0.state == "running" }.count

        return ScrollView {
            VStack(alignment: .leading, spacing: 11) {
                HStack(spacing: 8) {
                    if hasDockerInfo {
                        HStack(spacing: 2) {
                            ForEach(HostServicesSubTab.allCases) { sub in
                                let selected = activeSub == sub
                                Button {
                                    withAnimation(.easeOut(duration: 0.16)) {
                                        nav.servicesSubTab = sub
                                    }
                                } label: {
                                    HStack(spacing: 5) {
                                        Image(systemName: sub == .hostServices ? "server.rack" : "shippingbox")
                                            .font(.system(size: 11, weight: selected ? .semibold : .regular))
                                        Text(sub.title)
                                            .font(.system(size: 12, weight: selected ? .semibold : .regular))
                                        if sub == .hostServices, let s = svcSummary {
                                            Text("\(s.running)/\(s.auto_start_enabled)自启")
                                                .font(.system(size: 10, design: .monospaced))
                                                .foregroundStyle(PorticoTheme.textTertiary)
                                        } else if sub == .containers && !containers.isEmpty {
                                            Text("\(runningContainers)/\(containers.count)")
                                                .font(.system(size: 10, design: .monospaced))
                                                .foregroundStyle(PorticoTheme.textTertiary)
                                        }
                                    }
                                    .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                    .padding(.horizontal, 9)
                                    .frame(height: 26)
                                    .background(
                                        selected ? PorticoTheme.cardBg : Color.clear,
                                        in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                                    )
                                }
                                .buttonStyle(.plain)
                                .focusEffectDisabled()
                            }
                        }
                        .padding(2)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                    } else {
                        HStack(spacing: 8) {
                            Text("主机服务与自启动")
                                .font(.system(size: 13, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textPrimary)
                            if let mgrs = store.hostServices[host.id]?.managers, !mgrs.isEmpty {
                                Text(mgrs.joined(separator: " · "))
                                    .font(.system(size: 10.5, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                        }
                    }

                    Spacer(minLength: 6)

                    if activeSub == .hostServices {
                        Button {
                            Task { await store.fetchHostServices(for: host) }
                        } label: {
                            HStack(spacing: 4) {
                                if svcLoading {
                                    ProgressView().controlSize(.mini)
                                } else {
                                    Image(systemName: "arrow.clockwise").font(.system(size: 10.5))
                                }
                                Text(store.hostServices[host.id] == nil ? "检测" : "刷新")
                            }
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        .disabled(svcLoading || !isAuthenticatedOnline)
                    } else {
                        Button {
                            Task { await store.probeHost(host, includeDockerStats: true) }
                        } label: {
                            HStack(spacing: 4) {
                                Image(systemName: "arrow.clockwise").font(.system(size: 10.5))
                                Text("刷新统计")
                            }
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        .disabled(isProbing)
                    }

                    if showCloseButton {
                        Button {
                            withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                                nav.isServicesInspectorOpen = false
                            }
                        } label: {
                            Image(systemName: "xmark")
                                .font(.system(size: 10.5, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .frame(width: 24, height: 24)
                                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                        }
                        .buttonStyle(.plain)
                        .focusEffectDisabled()
                        .help("收起右侧服务面板")
                    }
                }

                if activeSub == .hostServices {
                    HostServicesPaneView(
                        store: store,
                        host: host,
                        isReachable: isAuthenticatedOnline,
                        needsAuth: snapshot?.auth_guidance != nil,
                        onOpenDirectory: { dir in
                            withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                                nav.initialFilePath = dir
                                nav.hostDetailTab = .files
                                store.hostDetailTab = .files
                            }
                        }
                    )
                } else if !containers.isEmpty {
                    HostContainersSectionView(
                        store: store,
                        host: host,
                        primaryAddress: primaryAddress,
                        containers: containers,
                        expandedContainerKey: $expandedContainerKey,
                        searchQuery: $containerSearchQuery
                    )
                } else if let dockerErr = snapshot?.docker_error, !dockerErr.isEmpty {
                    HostDockerDiagnosticCard(username: host.username, rawError: dockerErr)
                }
            }
            .padding(14)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }
}
