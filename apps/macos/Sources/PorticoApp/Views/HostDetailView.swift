import AppKit
import SwiftUI

/// Full-width Host Detail pane with:
/// - Clean integrated draggable/double-click-zoom header & single subtle IP copy button
/// - Collapsible click-to-copy Server Specs (`HostSystemSpecsCard`) + horizontal semantic telemetry (`HostTelemetrySection`)
/// - Bottom-docked resizable embedded SwiftTerm drawer (with expand-to-fullscreen button)
/// - Styled destructive Delete button with native confirmation dialog
struct HostDetailPaneView: View {
    @ObservedObject var store: AppStore
    @ObservedObject var nav: WindowNavigationState
    @Environment(\.openWindow) private var openWindow
    let host: Host
    var leadingTopInset: CGFloat = 0

    private static let savedTerminalHeightKey = "portico.dockedTerminalHeight"
    private static let savedLeftTelemetryWidthKey = "portico.detailLeftTelemetryWidth"
    private static let defaultLeftTelemetryWidth: CGFloat = 340

    @State private var dockedTerminalHeight: CGFloat = {
        let saved = UserDefaults.standard.double(forKey: "portico.dockedTerminalHeight")
        return saved > 100 ? CGFloat(saved) : 320
    }()
    @State private var leftTelemetryWidth: CGFloat = {
        let saved = UserDefaults.standard.double(forKey: "portico.detailLeftTelemetryWidth")
        return saved >= 280 ? min(460, max(280, CGFloat(saved))) : 340
    }()
    @State private var splitDragStartWidth: CGFloat?
    @State private var splitDividerHovered = false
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
                        }
                    }
                    .padding(2)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 8, style: .continuous)
                            .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                    )
                    .fixedSize()

                    // Right-side Services & Containers split-pane inspector toggle
                    let servicesOpen = nav.hostDetailTab == .overview && nav.isServicesInspectorOpen
                    Button {
                        withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                            if nav.hostDetailTab != .overview {
                                nav.hostDetailTab = .overview
                                store.hostDetailTab = .overview
                                nav.isServicesInspectorOpen = true
                            } else {
                                nav.isServicesInspectorOpen.toggle()
                            }
                        }
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: "sidebar.trailing")
                                .font(.system(size: 11.5, weight: servicesOpen ? .semibold : .regular))
                            Text("服务")
                                .font(.system(size: 12, weight: servicesOpen ? .semibold : .regular))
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
                        .foregroundStyle(servicesOpen ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                        .padding(.horizontal, 10)
                        .frame(height: 28)
                        .background(
                            servicesOpen ? PorticoTheme.cardBg : PorticoTheme.secondaryBtnBg,
                            in: RoundedRectangle(cornerRadius: 8, style: .continuous)
                        )
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(
                                    servicesOpen ? PorticoTheme.textTertiary.opacity(0.45) : PorticoTheme.secondaryBtnBorder,
                                    lineWidth: 1
                                )
                        )
                        .contentShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .focusEffectDisabled()
                    .fixedSize()
                    .help(servicesOpen ? "收起右侧服务面板" : "在右侧展开服务与容器面板（左侧保留实时资源）")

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
                                activeDockedTerminal != nil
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
                }
                .layoutPriority(1)
            }
            .padding(.horizontal, 22)
            .frame(height: 54)
            .background(TitlebarDragArea())

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            // Pane Body + Bottom-Docked Resizable Terminal (allows dragging up to ~92% of body height)
            GeometryReader { bodyGeo in
                let maxTerminalHeight = max(220, bodyGeo.size.height - 56)
                let clampedTerminalHeight = min(maxTerminalHeight, max(160, dockedTerminalHeight))
                let heightBinding = Binding<CGFloat>(
                    get: { clampedTerminalHeight },
                    set: { newHeight in
                        dockedTerminalHeight = newHeight
                    }
                )

                VStack(spacing: 0) {
                    ZStack {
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
                            .transition(.opacity.combined(with: .offset(y: 4)))
                        } else if nav.isServicesInspectorOpen && bodyGeo.size.width >= 680 {
                            // Split-pane live mode: LEFT = real-time telemetry & host context, RIGHT = full-height services & containers
                            let maxLeft = min(460, max(280, bodyGeo.size.width - 390))
                            let clampedLeft = min(maxLeft, max(280, leftTelemetryWidth))

                            HStack(spacing: 0) {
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
                                        endpointsSection
                                        profileSection
                                    }
                                    .padding(14)
                                }
                                .frame(width: clampedLeft)
                                .frame(maxHeight: .infinity)

                                // Subtle resizable split divider (drag to adjust, double-click resets)
                                ZStack {
                                    Rectangle()
                                        .fill(splitDividerHovered || splitDragStartWidth != nil
                                            ? PorticoTheme.textTertiary.opacity(0.45)
                                            : PorticoTheme.divider)
                                        .frame(width: splitDividerHovered || splitDragStartWidth != nil ? 2 : 1)
                                }
                                .frame(width: 7)
                                .frame(maxHeight: .infinity)
                                .contentShape(Rectangle())
                                .onHover { hovering in
                                    splitDividerHovered = hovering
                                    if hovering {
                                        NSCursor.resizeLeftRight.push()
                                    } else {
                                        NSCursor.pop()
                                    }
                                }
                                .gesture(
                                    DragGesture(minimumDistance: 1, coordinateSpace: .global)
                                        .onChanged { value in
                                            let start = splitDragStartWidth ?? clampedLeft
                                            if splitDragStartWidth == nil {
                                                splitDragStartWidth = start
                                            }
                                            leftTelemetryWidth = min(maxLeft, max(280, start + value.translation.width))
                                        }
                                        .onEnded { _ in
                                            splitDragStartWidth = nil
                                            UserDefaults.standard.set(Double(leftTelemetryWidth), forKey: Self.savedLeftTelemetryWidthKey)
                                        }
                                )
                                .onTapGesture(count: 2) {
                                    withAnimation(.easeOut(duration: 0.16)) {
                                        leftTelemetryWidth = Self.defaultLeftTelemetryWidth
                                    }
                                    UserDefaults.standard.set(Double(Self.defaultLeftTelemetryWidth), forKey: Self.savedLeftTelemetryWidthKey)
                                }
                                .help("拖动调整左右栏宽度（双击恢复默认）")

                                servicesWorkspaceTab(showCloseButton: true)
                                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                                    .transition(.move(edge: .trailing).combined(with: .opacity))
                            }
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                        } else if nav.isServicesInspectorOpen {
                            // Narrow window fallback: show services full-width with return button
                            servicesWorkspaceTab(showCloseButton: true)
                                .frame(maxWidth: .infinity, maxHeight: .infinity)
                                .transition(.opacity)
                        } else {
                            // Full-width Overview mode (when right Services pane is closed)
                            ScrollView {
                                VStack(alignment: .leading, spacing: 12) {
                                    alertBanners

                                    if let snap = snapshot {
                                        HostSystemSpecsCard(snapshot: snap) { text, toast in
                                            store.copyText(text, toast: toast)
                                        }
                                        HostTelemetrySection(snapshot: snap)
                                    }

                                    ActivePortForwardsStrip(store: store, filterHostId: host.id)

                                    if bodyGeo.size.width >= 720 {
                                        HStack(alignment: .top, spacing: 12) {
                                            profileSection
                                                .frame(maxWidth: .infinity, alignment: .topLeading)
                                            endpointsSection
                                                .frame(maxWidth: .infinity, alignment: .topLeading)
                                        }
                                    } else {
                                        profileSection
                                        endpointsSection
                                    }

                                    // Rich bottom 2-column live preview (Services & Auto-Start / Docker Containers)
                                    HostOverviewServicesPreviewSection(
                                        store: store,
                                        host: host,
                                        snapshot: snapshot,
                                        isWide: bodyGeo.size.width >= 720,
                                        onOpenServices: { sub in
                                            withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                                                nav.servicesSubTab = sub
                                                nav.isServicesInspectorOpen = true
                                            }
                                        }
                                    )
                                }
                                .frame(maxWidth: 1020, alignment: .leading)
                                .padding(.horizontal, 20)
                                .padding(.vertical, 16)
                                .frame(maxWidth: .infinity, alignment: .center)
                            }
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                            .transition(.opacity.combined(with: .offset(y: 4)))
                        }
                    }
                    .animation(.spring(response: 0.28, dampingFraction: 0.88), value: nav.hostDetailTab)
                    .animation(.spring(response: 0.28, dampingFraction: 0.88), value: nav.isServicesInspectorOpen)

                    if let dockedSession = activeDockedTerminal, store.fullScreenTerminalSessionId == nil {
                        DockedHostTerminalView(
                            store: store,
                            host: host,
                            sessions: hostTerminalSessions,
                            activeSession: dockedSession,
                            height: heightBinding,
                            maxHeight: maxTerminalHeight,
                            onCommitHeight: { committed in
                                UserDefaults.standard.set(Double(committed), forKey: Self.savedTerminalHeightKey)
                            }
                        )
                        .transition(.move(edge: .bottom).combined(with: .opacity))
                    }
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .background(PorticoTheme.workspaceBg)
        .onChange(of: host.id) { _, _ in
            diagnosticReport = nil
            runningDiagnostic = false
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

    private func connectionDiagnosticCard(_ err: String) -> some View {
        let lower = err.lowercased()
        let isLikelyLocalNet = ConnectionDiagnostics.isPrivateLanHost(primaryAddress)
            && (lower.contains("local network") || lower.contains("unreachable"))

        return VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 8) {
                Image(systemName: "exclamationmark.triangle.fill")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.warn)
                Text("连接诊断")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.warn)

                Spacer()

                if isLikelyLocalNet || (diagnosticReport?.likelyLocalNetworkBlocked == true) {
                    Button {
                        ConnectionDiagnostics.openLocalNetworkSettings()
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "gearshape").font(.system(size: 10.5))
                            Text("打开本地网络设置")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }

                Button {
                    guard !primaryAddress.isEmpty else { return }
                    runningDiagnostic = true
                    Task {
                        let report = await ConnectionDiagnostics.diagnose(address: primaryAddress, port: primaryPort)
                        diagnosticReport = report
                        runningDiagnostic = false
                        // Re-probe via daemon right after triggering permission/check
                        await store.probeHost(host)
                    }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "stethoscope").font(.system(size: 10.5))
                        Text(runningDiagnostic ? "排查中…" : "深度排查")
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(runningDiagnostic || primaryAddress.isEmpty)
            }

            Text(err)
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.warn)
                .fixedSize(horizontal: false, vertical: true)
                .textSelection(.enabled)

            if isLikelyLocalNet && diagnosticReport == nil {
                Text("提示：在 macOS 上访问局域网 IP（如 \(primaryAddress)）需要授予 Portico「本地网络」权限；如果终端可以 ping 通但这里提示不可达，请点击上方「打开本地网络设置」允许 Portico 访问后刷新。")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            if let report = diagnosticReport {
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                VStack(alignment: .leading, spacing: 6) {
                    ForEach(report.steps) { step in
                        HStack(alignment: .top, spacing: 8) {
                            Image(systemName: step.status == .pass ? "checkmark.circle.fill" : (step.status == .warn ? "exclamationmark.circle.fill" : "xmark.circle.fill"))
                                .font(.system(size: 11.5))
                                .foregroundStyle(step.status == .pass ? PorticoTheme.healthy : (step.status == .warn ? PorticoTheme.warn : PorticoTheme.danger))
                                .padding(.top, 1)

                            Text(step.stage)
                                .font(.system(size: 11.5, weight: .medium, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .frame(width: 118, alignment: .leading)

                            Text(step.detail)
                                .font(.system(size: 11.5))
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }

                    Text("诊断结论：\(report.summary)")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(.top, 4)
                }
            }
        }
        .padding(14)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
    }

    private var profileSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 6) {
                Text("设备画像")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Text("AI 共享")
                    .font(.system(size: 10, weight: .medium))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .padding(.horizontal, 6)
                    .padding(.vertical, 1.5)
                    .background(PorticoTheme.subBg, in: Capsule())
                Spacer()
                Button("编辑") {
                    store.selectedHostId = host.id
                    store.showProfileSheet = true
                }
                .buttonStyle(.plain)
                .font(.system(size: 11.5, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)
                .underline()
            }

            let p = host.profile
            if p.purpose == nil && p.hardware == nil && p.work_dir == nil && p.notes == nil && p.cautions.isEmpty && p.workspaces.isEmpty {
                Text("点“编辑”补充硬件、工作目录与安全禁忌，供人与 AI 共享。")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .fixedSize(horizontal: false, vertical: true)
                    .lineSpacing(2)
            } else {
                Grid(alignment: .leading, horizontalSpacing: 14, verticalSpacing: 6) {
                    if let hw = p.hardware {
                        profileRow("硬件", hw)
                    }
                    if let purpose = p.purpose {
                        profileRow("用途", purpose)
                    }
                    if let dir = p.work_dir {
                        profileRow("工作目录", dir, mono: true)
                    }
                    if !p.key_services.isEmpty {
                        profileRow("关键服务", p.key_services.joined(separator: ", "))
                    }
                    if let notes = p.notes {
                        profileRow("备注", notes)
                    }
                }

                if !p.cautions.isEmpty {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1).padding(.vertical, 4)
                    VStack(alignment: .leading, spacing: 5) {
                        ForEach(p.cautions, id: \.self) { caution in
                            HStack(alignment: .top, spacing: 6) {
                                Image(systemName: "shield.lefthalf.filled")
                                    .font(.system(size: 11))
                                    .padding(.top, 2)
                                Text(caution)
                                    .font(.system(size: 12))
                                    .fixedSize(horizontal: false, vertical: true)
                            }
                            .foregroundStyle(PorticoTheme.warn)
                        }
                    }
                }
                if !p.workspaces.isEmpty {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1).padding(.vertical, 4)
                    VStack(alignment: .leading, spacing: 6) {
                        Text("远程研发工作区 (Workspaces)")
                            .font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        ForEach(p.workspaces) { ws in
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
            }
        }
        .padding(14)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }

    private func profileRow(_ label: String, _ value: String, mono: Bool = false) -> some View {
        GridRow {
            Text(label)
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textTertiary)
                .frame(width: 60, alignment: .leading)
            Text(value)
                .font(mono ? PorticoTheme.monoSmall : .system(size: 12))
                .foregroundStyle(PorticoTheme.textPrimary)
                .fixedSize(horizontal: false, vertical: true)
                .textSelection(.enabled)
        }
    }

    private func dockerDiagnosticSection(_ rawError: String) -> some View {
        let parts = rawError.components(separatedBy: " | ")
        let statusLine: String

        if parts.count >= 2 {
            statusLine = parts[0]
        } else if rawError.contains("Docker Server") || rawError.contains("Docker Desktop") {
            statusLine = rawError
        } else {
            let lower = rawError.lowercased()
            if lower.contains("desktop/docker.sock") {
                statusLine = "Docker Desktop 未启动"
            } else if lower.contains("permission denied") {
                statusLine = "Docker 权限不足（当前用户 \(host.username) 无法访问 docker.sock）"
            } else if lower.contains("cannot connect") || lower.contains("failed to connect") || lower.contains("no such file") {
                statusLine = "Docker 未启动"
            } else {
                statusLine = rawError
            }
        }

        return VStack(alignment: .leading, spacing: 8) {
            Text("Docker 容器")
                .font(.system(size: 12, weight: .semibold))
                .foregroundStyle(PorticoTheme.textSecondary)

            HStack(spacing: 9) {
                Image(systemName: "shippingbox")
                    .font(.system(size: 12.5))
                    .foregroundStyle(PorticoTheme.textTertiary)

                Text(statusLine)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)

                Spacer()
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 12)
            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
        }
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
                connectionDiagnosticCard(err)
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
                    containersSection(containers)
                } else if let dockerErr = snapshot?.docker_error, !dockerErr.isEmpty {
                    dockerDiagnosticSection(dockerErr)
                }
            }
            .padding(14)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private var endpointsSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("多入口智能选路")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                if let fp = host.fingerprint {
                    Text(fp)
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .textSelection(.enabled)
                        .frame(maxWidth: 190, alignment: .trailing)
                }
            }

            VStack(spacing: 6) {
                ForEach(host.endpoints) { ep in
                    let probe = selection?.candidates.first(where: { $0.endpoint_id == ep.id })
                    let isActive = snapshot?.active_endpoint?.endpoint_id == ep.id
                    HStack(spacing: 7) {
                        Circle()
                            .fill(probe == nil ? PorticoTheme.textTertiary.opacity(0.4) : (probe!.reachable ? PorticoTheme.healthy : PorticoTheme.warn))
                            .frame(width: 6, height: 6)

                        Text(ep.label)
                            .font(.system(size: 11.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .fixedSize()

                        Text("\(ep.address):\(String(ep.port))")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .lineLimit(1)
                            .truncationMode(.middle)
                            .textSelection(.enabled)

                        InlineCopyButton(
                            text: ep.address,
                            helpText: "复制地址 \(ep.address)",
                            onCopied: { store.showToast("已复制地址 \(ep.address)") }
                        )

                        Spacer(minLength: 4)

                        if isActive, let rtt = snapshot?.active_endpoint?.rtt_ms {
                            Text("已命中 · \(rtt)ms")
                                .font(.system(size: 10, weight: .medium))
                                .foregroundStyle(PorticoTheme.latencyColor(for: rtt))
                                .padding(.horizontal, 7)
                                .padding(.vertical, 2)
                                .background(PorticoTheme.subBg, in: Capsule())
                                .fixedSize()
                                .help("延迟评级：\(PorticoTheme.latencyLevelLabel(for: rtt))")
                        } else if let p = probe {
                            if p.reachable {
                                Text("\(p.rtt_ms ?? 0)ms")
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            } else {
                                Text(p.error ?? "不可达")
                                    .font(.system(size: 10.5))
                                    .foregroundStyle(PorticoTheme.warn)
                                    .lineLimit(1)
                            }
                        }

                        Button(ep.locked ? "解锁" : "锁定") {
                            Task {
                                await store.lockEndpoint(host: host, label: ep.locked ? nil : ep.label)
                            }
                        }
                        .buttonStyle(.plain)
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .fixedSize()
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 7)
                    .background(PorticoTheme.subBg.opacity(0.65), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                }
            }
        }
        .padding(14)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }

    private func containersSection(_ containers: [ContainerSummary]) -> some View {
        let q = containerSearchQuery.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let filtered = q.isEmpty ? containers : containers.filter { c in
            c.name.lowercased().contains(q)
                || c.image.lowercased().contains(q)
                || c.status.lowercased().contains(q)
                || (c.ports?.lowercased().contains(q) ?? false)
        }

        return VStack(alignment: .leading, spacing: 10) {
            if containers.count > 4 {
                HStack(spacing: 5) {
                    Image(systemName: "magnifyingglass")
                        .font(.system(size: 10))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    TextField("筛选容器名、镜像或端口…", text: $containerSearchQuery)
                        .textFieldStyle(.plain)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .frame(maxWidth: 240)
                    if !containerSearchQuery.isEmpty {
                        Button { containerSearchQuery = "" } label: {
                            Image(systemName: "xmark.circle.fill")
                                .font(.system(size: 10.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                        .buttonStyle(.plain)
                    }
                    Spacer()
                }
                .padding(.horizontal, 10)
                .frame(height: 28)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
            }

            if filtered.isEmpty {
                Text("未找到匹配「\(containerSearchQuery)」的容器")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .padding(.vertical, 20)
                    .frame(maxWidth: .infinity)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            } else {
                VStack(spacing: 0) {
                    ForEach(Array(filtered.enumerated()), id: \.element.id) { idx, c in
                        let rowKey = "\(host.id):\(c.id)"
                        let isExpanded = expandedContainerKey == rowKey
                        if idx > 0 {
                            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                        }
                        ContainerExpandableRow(
                            store: store,
                            host: host,
                            hostAddress: primaryAddress,
                            container: c,
                            highlightQuery: containerSearchQuery.trimmingCharacters(in: .whitespacesAndNewlines),
                            isExpanded: isExpanded,
                            inspectInfo: store.containerInspects[rowKey],
                            isInspecting: store.inspectingContainerKeys.contains(rowKey),
                            isBusy: store.busyContainerKeys.contains(rowKey),
                            onToggleExpand: {
                                withAnimation(.easeOut(duration: 0.14)) {
                                    expandedContainerKey = isExpanded ? nil : rowKey
                                }
                                if !isExpanded {
                                    Task { await store.inspectContainer(host: host, containerId: c.id) }
                                }
                            },
                            onLaunchLogs: {
                                Task {
                                    await store.launchTerminal(
                                        for: host,
                                        remoteCommand: "docker logs --tail 100 -f \(c.id)",
                                        titleOverride: "\(c.name) · 日志",
                                        docked: true,
                                        forceNew: true
                                    )
                                }
                            },
                            onLaunchShell: {
                                Task {
                                    await store.launchTerminal(
                                        for: host,
                                        remoteCommand: "docker exec -it \(c.id) sh -c 'command -v bash >/dev/null 2>&1 && exec bash || exec sh'",
                                        titleOverride: "\(c.name) · Shell",
                                        docked: true,
                                        forceNew: true
                                    )
                                }
                            }
                        )
                    }
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 6)
                .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            }
        }
    }
}

/// Color-coded semantic menu row used inside the top-right Host Detail popover menu.
private struct HostDetailMenuRow: View {
    let title: String
    let symbol: String
    let iconColor: Color
    var isDestructive: Bool = false
    let action: () -> Void

    @State private var isHovered = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 9) {
                Image(systemName: symbol)
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(iconColor)
                    .frame(width: 16, alignment: .center)

                Text(title)
                    .font(.system(size: 12.5, weight: isDestructive ? .medium : .regular))
                    .foregroundStyle(isDestructive ? PorticoTheme.danger : PorticoTheme.textPrimary)

                Spacer(minLength: 4)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 7)
            .background(
                RoundedRectangle(cornerRadius: 6, style: .continuous)
                    .fill(isHovered ? (isDestructive ? PorticoTheme.dangerSoft : PorticoTheme.navHover) : Color.clear)
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
    }
}
