import AppKit
import SwiftTerm
import SwiftUI

enum TerminalSessionState: Equatable {
    case connecting
    case running
    case exited(Int32?)
    case failed(String)
}

@MainActor
final class TerminalSession: ObservableObject, Identifiable {
    let id = UUID()
    let host: Host
    let title: String
    let endpointLabel: String
    let endpointAddress: String
    let endpointPort: UInt16
    let rttMs: UInt32
    let workingDir: String?
    let remoteCommand: String?
    var tmuxSession: String?
    var autoReconnectAttempts: Int = 0

    @Published var state: TerminalSessionState = .connecting
    @Published var dynamicTitle: String?
    @Published var canvasBackgroundColor: NSColor = TerminalColorTheme.obsidian.staticPalette.background

    var onProcessExit: ((UUID, Int32?) -> Void)?

    let terminalView: LocalProcessTerminalView
    private var delegateProxy: TerminalDelegateProxy?

    init(
        host: Host,
        plan: ConnectPlan,
        title: String,
        workingDir: String?,
        remoteCommand: String?,
        porticoBin: String,
        dataDir: String,
        socketPath: String,
        onProcessExit: ((UUID, Int32?) -> Void)? = nil
    ) {
        self.host = host
        self.title = title
        self.endpointLabel = plan.endpoint.label
        self.endpointAddress = plan.endpoint.address
        self.endpointPort = plan.endpoint.port
        self.rttMs = plan.endpoint.rtt_ms ?? 0
        self.workingDir = workingDir
        self.remoteCommand = remoteCommand
        self.tmuxSession = plan.tmux_session
        self.onProcessExit = onProcessExit

        let tv = LocalProcessTerminalView(frame: NSRect(x: 0, y: 0, width: 800, height: 360))
        self.terminalView = tv

        let savedAppearance = AppAppearanceMode(
            rawValue: UserDefaults.standard.string(forKey: "portico.appearanceMode") ?? ""
        ) ?? .system
        self.applyAppearance(
            theme: TerminalColorTheme.currentFromDefaults(),
            appearance: savedAppearance,
            fontSize: TerminalColorTheme.currentFontSizeFromDefaults(),
            scrollback: TerminalColorTheme.currentScrollbackFromDefaults()
        )

        let proxy = TerminalDelegateProxy(session: self)
        self.delegateProxy = proxy
        tv.processDelegate = proxy

        startSshProcess(
            plan: plan,
            porticoBin: porticoBin,
            dataDir: dataDir,
            socketPath: socketPath
        )
    }

    /// Live-updates terminal color palette, font size, and scrollback capacity without interrupting the PTY.
    func applyAppearance(
        theme: TerminalColorTheme,
        appearance: AppAppearanceMode,
        fontSize: Int,
        scrollback: Int
    ) {
        let palette = theme.resolvedPalette(appearance: appearance)
        let fontPt: CGFloat = fontSize == 12 ? 12.5 : CGFloat(max(10, min(fontSize, 18)))
        terminalView.font = NSFont.monospacedSystemFont(ofSize: fontPt, weight: .regular)
        terminalView.nativeBackgroundColor = palette.background
        terminalView.nativeForegroundColor = palette.foreground
        terminalView.caretColor = palette.caret
        terminalView.selectedTextBackgroundColor = palette.selection
        terminalView.installColors(palette.ansi16)
        terminalView.optionAsMetaKey = true
        terminalView.changeScrollback(max(500, min(scrollback, 100_000)))
        canvasBackgroundColor = palette.background
        terminalView.needsDisplay = true
    }

    func startSshProcess(
        plan: ConnectPlan,
        porticoBin: String,
        dataDir: String,
        socketPath: String
    ) {
        var envMap = ProcessInfo.processInfo.environment
        envMap["TERM"] = "xterm-256color"
        envMap["COLORTERM"] = "truecolor"
        if envMap["LANG"] == nil {
            envMap["LANG"] = "en_US.UTF-8"
        }
        if let sock = plan.agent_socket, !sock.isEmpty {
            envMap["SSH_AUTH_SOCK"] = sock
        }
        if let token = plan.askpass_token, !token.isEmpty {
            envMap["PORTICO_ASKPASS_TOKEN"] = token
            envMap["PORTICO_DATA_DIR"] = dataDir
            envMap["PORTICO_SOCKET"] = socketPath
            envMap["SSH_ASKPASS"] = porticoBin
            envMap["SSH_ASKPASS_REQUIRE"] = "force"
            envMap["DISPLAY"] = "portico:0"
        }

        let envArray = envMap.map { "\($0.key)=\($0.value)" }
        if let ts = plan.tmux_session {
            self.tmuxSession = ts
        }
        state = .running
        ClientLogger.shared.info(
            "terminal",
            "pty.spawn",
            detail: "endpoint=\(plan.endpoint.label) addr=\(plan.endpoint.address):\(plan.endpoint.port) askpass=\(plan.askpass_token != nil)",
            host: host.name,
            durationMs: UInt64(plan.endpoint.rtt_ms ?? 0)
        )
        terminalView.startProcess(
            executable: "/usr/bin/ssh",
            args: plan.ssh_args,
            environment: envArray,
            execName: "ssh"
        )
    }

    func focus() {
        DispatchQueue.main.async { [weak tv = terminalView] in
            guard let tv, let window = tv.window else { return }
            window.makeFirstResponder(tv)
        }
    }

    func sendText(_ text: String) {
        let bytes = Array(text.utf8)
        guard !bytes.isEmpty else { return }
        terminalView.send(data: bytes[...])
    }

    func captureScrollbackText() -> String {
        let data = terminalView.getBufferAsData(kind: .active, encoding: .utf8)
        return String(data: data, encoding: .utf8) ?? ""
    }

    func scrollToBufferRow(_ row: Int) {
        terminalView.scrollTo(row: max(0, row), notifyAccessibility: true)
    }

    func terminate() {
        onProcessExit = nil
        if terminalView.process.running {
            ClientLogger.shared.info("terminal", "pty.terminate", host: host.name)
            terminalView.process.terminate()
        }
    }

    fileprivate func handleProcessTerminated(exitCode: Int32?) {
        state = .exited(exitCode)
        let codeStr = exitCode.map(String.init) ?? "nil"
        if let exitCode, exitCode != 0 {
            ClientLogger.shared.warn(
                "terminal",
                "pty.exit",
                detail: "exit_code=\(codeStr) endpoint=\(endpointLabel)",
                host: host.name,
                errorCode: "pty_nonzero_exit"
            )
        } else {
            ClientLogger.shared.info(
                "terminal",
                "pty.exit",
                detail: "exit_code=\(codeStr) endpoint=\(endpointLabel)",
                host: host.name
            )
        }
        onProcessExit?(id, exitCode)
    }
}

private final class TerminalDelegateProxy: NSObject, LocalProcessTerminalViewDelegate {
    weak var session: TerminalSession?

    init(session: TerminalSession) {
        self.session = session
    }

    func sizeChanged(source: LocalProcessTerminalView, newCols: Int, newRows: Int) {}

    func setTerminalTitle(source: LocalProcessTerminalView, title: String) {
        let trimmed = title.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        DispatchQueue.main.async { [weak self] in
            self?.session?.dynamicTitle = trimmed
        }
    }

    func hostCurrentDirectoryUpdate(source: TerminalView, directory: String?) {}

    func processTerminated(source: TerminalView, exitCode: Int32?) {
        DispatchQueue.main.async { [weak self] in
            self?.session?.handleProcessTerminated(exitCode: exitCode)
        }
    }
}

/// Hosts a persistent `LocalProcessTerminalView` without recreating its PTY across SwiftUI updates
/// or when docking/expanding between the detail drawer and full-screen terminal workspace.
struct EmbeddedTerminalHostView: NSViewRepresentable {
    @ObservedObject var session: TerminalSession

    func makeNSView(context: Context) -> NSView {
        let container = NSView(frame: .zero)
        container.wantsLayer = true
        container.layer?.backgroundColor = session.canvasBackgroundColor.cgColor
        attachTerminal(into: container)
        return container
    }

    func updateNSView(_ nsView: NSView, context: Context) {
        nsView.layer?.backgroundColor = session.canvasBackgroundColor.cgColor
        if nsView.subviews.first !== session.terminalView {
            attachTerminal(into: nsView)
        }
    }

    private func attachTerminal(into container: NSView) {
        for sub in container.subviews {
            sub.removeFromSuperview()
        }
        let tv = session.terminalView
        tv.removeFromSuperview()
        tv.translatesAutoresizingMaskIntoConstraints = false
        container.addSubview(tv)
        NSLayoutConstraint.activate([
            tv.leadingAnchor.constraint(equalTo: container.leadingAnchor, constant: 14),
            tv.trailingAnchor.constraint(equalTo: container.trailingAnchor, constant: -14),
            tv.topAnchor.constraint(equalTo: container.topAnchor, constant: 10),
            tv.bottomAnchor.constraint(equalTo: container.bottomAnchor, constant: -8)
        ])
        session.focus()
    }
}

/// Native AppKit vertical splitter handle for resizing the bottom-docked terminal drawer.
/// Explicitly opts out of window dragging (`mouseDownCanMoveWindow = false`) and tracks global
/// screen Y coordinates (`NSEvent.mouseLocation.y`) for 100% jitter-free resizing.
struct TerminalResizeHandle: NSViewRepresentable {
    @Binding var height: CGFloat
    let minHeight: CGFloat
    let maxHeight: CGFloat
    var onCommit: ((CGFloat) -> Void)? = nil

    func makeCoordinator() -> Coordinator {
        Coordinator(height: $height, minHeight: minHeight, maxHeight: maxHeight, onCommit: onCommit)
    }

    func makeNSView(context: Context) -> ResizeHandleNSView {
        let view = ResizeHandleNSView()
        view.coordinator = context.coordinator
        return view
    }

    func updateNSView(_ nsView: ResizeHandleNSView, context: Context) {
        context.coordinator.height = $height
        context.coordinator.minHeight = minHeight
        context.coordinator.maxHeight = maxHeight
        context.coordinator.onCommit = onCommit
    }

    final class Coordinator {
        var height: Binding<CGFloat>
        var minHeight: CGFloat
        var maxHeight: CGFloat
        var onCommit: ((CGFloat) -> Void)?
        var dragStartScreenY: CGFloat = 0
        var dragStartHeight: CGFloat = 0
        var lastClampedHeight: CGFloat = 0

        init(height: Binding<CGFloat>, minHeight: CGFloat, maxHeight: CGFloat, onCommit: ((CGFloat) -> Void)?) {
            self.height = height
            self.minHeight = minHeight
            self.maxHeight = maxHeight
            self.onCommit = onCommit
        }
    }

    final class ResizeHandleNSView: NSView {
        weak var coordinator: Coordinator?

        override var mouseDownCanMoveWindow: Bool { false }

        override func resetCursorRects() {
            super.resetCursorRects()
            addCursorRect(bounds, cursor: .resizeUpDown)
        }

        override func mouseDown(with event: NSEvent) {
            guard let coordinator else { return }
            coordinator.dragStartScreenY = NSEvent.mouseLocation.y
            coordinator.dragStartHeight = coordinator.height.wrappedValue
            coordinator.lastClampedHeight = coordinator.dragStartHeight
        }

        override func mouseDragged(with event: NSEvent) {
            guard let coordinator else { return }
            // macOS screen Y increases upward: dragging up increases terminal height.
            let deltaY = NSEvent.mouseLocation.y - coordinator.dragStartScreenY
            let clamped = min(coordinator.maxHeight, max(coordinator.minHeight, coordinator.dragStartHeight + deltaY))
            coordinator.lastClampedHeight = clamped
            coordinator.height.wrappedValue = clamped
        }

        override func mouseUp(with event: NSEvent) {
            guard let coordinator else { return }
            coordinator.onCommit?(coordinator.lastClampedHeight)
        }
    }
}

/// Bottom-docked resizable embedded terminal living inside `HostDetailPaneView`.
/// Users can work right inside the detail pane, drag to resize, or click expand (`⤢`) to go full workspace.
struct DockedHostTerminalView: View {
    @ObservedObject var store: AppStore
    let host: Host
    let sessions: [TerminalSession]
    let activeSession: TerminalSession
    @Binding var height: CGFloat
    var maxHeight: CGFloat = 760
    var onCommitHeight: ((CGFloat) -> Void)? = nil

    var body: some View {
        VStack(spacing: 0) {
            // Native AppKit Draggable Resize Handle (never triggers window dragging)
            ZStack {
                Rectangle()
                    .fill(PorticoTheme.divider)
                    .frame(height: 1)
                Capsule()
                    .fill(PorticoTheme.textTertiary.opacity(0.35))
                    .frame(width: 34, height: 3.5)
                TerminalResizeHandle(
                    height: $height,
                    minHeight: 160,
                    maxHeight: maxHeight,
                    onCommit: onCommitHeight
                )
            }
            .frame(height: 12)
            .frame(maxWidth: .infinity)

            // Docked Terminal Toolbar
            HStack(spacing: 8) {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 5) {
                        ForEach(sessions) { session in
                            TerminalSessionTab(
                                session: session,
                                isActive: session.id == activeSession.id,
                                compact: true,
                                onSelect: {
                                    store.selectDockedTerminal(session, for: host.id)
                                },
                                onClose: {
                                    store.closeTerminalSession(session.id)
                                }
                            )
                        }
                    }
                }

                Spacer(minLength: 6)

                HStack(spacing: 4) {
                    Button {
                        Task {
                            await store.launchTerminal(
                                for: host,
                                workingDir: host.profile.work_dir,
                                docked: true,
                                forceNew: true
                            )
                        }
                    } label: {
                        Image(systemName: "plus")
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(width: 24, height: 24)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help("新建终端标签 (⌘T)")

                    Button {
                        Task { await store.reconnectTerminalSession(activeSession) }
                    } label: {
                        Image(systemName: "arrow.clockwise")
                            .font(.system(size: 10.5))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(width: 24, height: 24)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help("重新连接")

                    Button {
                        store.expandTerminalToFullWorkspace(activeSession)
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "arrow.up.left.and.arrow.down.right")
                                .font(.system(size: 10))
                            Text("全屏终端")
                                .font(.system(size: 11, weight: .medium))
                        }
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 4)
                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 6, style: .continuous)
                                .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                        )
                    }
                    .buttonStyle(.plain)
                    .help("放大进入全屏终端页 (⇧⌘F)")

                    Button {
                        store.hideDockedTerminal(for: host.id)
                    } label: {
                        Image(systemName: "chevron.down")
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(width: 24, height: 24)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help("收起终端抽屉（会话继续在后台运行，点小标签 × 才会关闭）")
                }
            }
            .padding(.horizontal, 14)
            .frame(height: 36)
            .background(PorticoTheme.subBg.opacity(0.85))

            if case .exited(let code) = activeSession.state {
                exitedBanner(session: activeSession, code: code)
            }

            EmbeddedTerminalHostView(session: activeSession)
                .id(activeSession.id)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                )
                .padding(.horizontal, 10)
                .padding(.bottom, 10)
                .padding(.top, 4)
                .background(PorticoTheme.workspaceBg)
        }
        .frame(height: height)
        .background(PorticoTheme.workspaceBg)
    }

    private func exitedBanner(session: TerminalSession, code: Int32?) -> some View {
        HStack(spacing: 10) {
            Image(systemName: "bolt.slash")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.warn)
            Text("SSH 连接异常中断（退出码 \(code.map(String.init) ?? "-")）")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.warn)
            Spacer()
            Button("重新连接") {
                Task { await store.reconnectTerminalSession(session) }
            }
            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            Button("关闭") {
                store.closeTerminalSession(session.id)
            }
            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 6)
        .background(PorticoTheme.warnSoft)
    }
}

/// Full-workspace embedded multi-tab terminal inside the main floating card.
/// Uses a unified edge-to-edge surface derived from the active terminal palette (Ghostty / Prompt 3 style),
/// borderless macOS toolbar icons, inline `⌘F` search, `⌘D` split pane, `⌘E` SFTP drawer, and 28pt status bar.
struct TerminalWorkspaceView: View {
    @ObservedObject var store: AppStore
    @ObservedObject var nav: WindowNavigationState
    var leadingTopInset: CGFloat = 0

    @State private var isSearchOpen = false
    @State private var isSftpDrawerOpen = false
    @State private var splitSessionId: UUID? = nil
    @State private var isHostInfoOpen: Bool = {
        if UserDefaults.standard.object(forKey: "portico.terminalHostInfoOpen") == nil {
            return true
        }
        return UserDefaults.standard.bool(forKey: "portico.terminalHostInfoOpen")
    }()
    @State private var infoSidebarWidth: CGFloat = {
        let saved = UserDefaults.standard.double(forKey: "portico.terminalHostInfoWidth")
        return saved > 0 ? CGFloat(saved) : TerminalSplitLayoutPolicy.defaultInfoWidth
    }()
    @State private var infoTopHeight: CGFloat = {
        let saved = UserDefaults.standard.double(forKey: "portico.terminalHostInfoTopHeight")
        return saved > 0 ? CGFloat(saved) : TerminalSplitLayoutPolicy.defaultTopInfoHeight
    }()
    @State private var infoDragStartSize: CGFloat? = nil
    @State private var isInfoDividerHovered = false

    private var chrome: TerminalChromePalette {
        TerminalChromePalette.resolve(theme: store.terminalColorTheme, appearance: store.appearanceMode)
    }

    private var splitSession: TerminalSession? {
        guard let splitSessionId,
              splitSessionId != store.fullScreenTerminalSessionId
        else { return nil }
        return store.terminalSessions.first(where: { $0.id == splitSessionId })
    }

    var body: some View {
        VStack(spacing: 0) {
            // Unified 42pt Header & Tab Strip (draggable & double-click-zoomable)
            ZStack {
                TitlebarDragArea()

                HStack(spacing: 6) {
                    if leadingTopInset > 0 {
                        Spacer().frame(width: leadingTopInset)
                    }

                    ScrollView(.horizontal, showsIndicators: false) {
                        HStack(spacing: 4) {
                            ForEach(store.terminalSessions) { session in
                                TerminalSessionTab(
                                    session: session,
                                    isActive: store.fullScreenTerminalSessionId == session.id,
                                    compact: false,
                                    chrome: chrome,
                                    onSelect: {
                                        if splitSessionId == session.id {
                                            splitSessionId = store.fullScreenTerminalSessionId
                                        }
                                        store.selectFullScreenTerminalSession(session.id)
                                    },
                                    onClose: {
                                        if splitSessionId == session.id {
                                            splitSessionId = nil
                                        }
                                        store.closeTerminalSession(session.id)
                                    }
                                )
                            }

                            if let current = store.fullScreenTerminalSession {
                                TerminalBorderlessIconButton(
                                    systemName: "plus",
                                    helpText: "为「\(current.host.name)」新建终端标签 (⌘T)",
                                    chrome: chrome,
                                    size: 24,
                                    iconSize: 11
                                ) {
                                    Task {
                                        await store.launchTerminal(
                                            for: current.host,
                                            workingDir: current.host.profile.work_dir,
                                            docked: false,
                                            forceNew: true
                                        )
                                    }
                                }
                            }
                        }
                        .padding(.vertical, 5)
                    }

                    Spacer(minLength: 8)

                    if let current = store.fullScreenTerminalSession {
                        HStack(spacing: 2) {
                            TerminalBorderlessIconButton(
                                systemName: "sidebar.left",
                                helpText: isHostInfoOpen ? "收起主机信息栏进入纯终端 (⌘I)" : "展开主机信息栏（宽屏左栏 / 窄屏顶栏 · ⌘I）",
                                chrome: chrome,
                                isActive: isHostInfoOpen
                            ) {
                                toggleHostInfoSidebar()
                            }

                            TerminalBorderlessIconButton(
                                systemName: "magnifyingglass",
                                helpText: "终端内搜索 (⌘F)",
                                chrome: chrome,
                                isActive: isSearchOpen
                            ) {
                                withAnimation(.easeOut(duration: 0.14)) {
                                    isSearchOpen.toggle()
                                }
                            }

                            TerminalBorderlessIconButton(
                                systemName: "rectangle.split.2x1",
                                helpText: "并排双终端分屏 (⌘D)",
                                chrome: chrome,
                                isActive: splitSession != nil
                            ) {
                                toggleSplitPane(for: current)
                            }

                            TerminalBorderlessIconButton(
                                systemName: "folder",
                                helpText: "展开/收起右侧 SFTP 文件抽屉 (⌘E)",
                                chrome: chrome,
                                isActive: isSftpDrawerOpen
                            ) {
                                withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                                    isSftpDrawerOpen.toggle()
                                }
                            }

                            Rectangle()
                                .fill(chrome.border)
                                .frame(width: 1, height: 14)
                                .padding(.horizontal, 4)

                            let isContainerSession = store.containerDrawerSessionIds.contains(current.id)
                            TerminalBorderlessIconButton(
                                systemName: "arrow.down.right.and.arrow.up.left",
                                helpText: isContainerSession ? "缩小回到容器页底部抽屉 (⇧⌘F)" : "缩小回到主机详情页底部抽屉 (⇧⌘F)",
                                chrome: chrome
                            ) {
                                if isContainerSession {
                                    nav.activeSection = .containers
                                    store.selectContainerDrawerSession(current.id)
                                } else {
                                    store.dockTerminalToDetail(current)
                                    nav.openInspector(for: current.host, tab: nav.hostDetailTab)
                                }
                            }

                            TerminalBorderlessIconButton(
                                systemName: "arrow.clockwise",
                                helpText: "重新连接当前会话",
                                chrome: chrome
                            ) {
                                Task { await store.reconnectTerminalSession(current) }
                            }

                            TerminalBorderlessIconButton(
                                systemName: "arrow.up.forward.square",
                                helpText: "在外部系统终端打开",
                                chrome: chrome
                            ) {
                                Task {
                                    await store.launchExternalTerminal(
                                        for: current.host,
                                        workingDir: current.workingDir,
                                        remoteCommand: current.remoteCommand
                                    )
                                }
                            }

                            TerminalBorderlessIconButton(
                                systemName: "chevron.down",
                                helpText: "收起全屏终端返回主面板（会话继续在后台运行）",
                                chrome: chrome
                            ) {
                                store.hideFullScreenTerminal()
                            }
                        }
                    }
                }
                .padding(.horizontal, 12)
            }
            .frame(height: 42)
            .background(chrome.headerBg)

            Rectangle().fill(chrome.border).frame(height: 1)

            // Adaptive Layout: Wide -> Left Info + Right Terminal | Medium -> Top Info + Bottom Terminal | Compact -> Terminal Only
            if let current = store.fullScreenTerminalSession {
                GeometryReader { workspaceGeo in
                    let layoutMode = TerminalSplitLayoutPolicy.resolve(
                        containerWidth: workspaceGeo.size.width,
                        containerHeight: workspaceGeo.size.height,
                        userInfoVisible: isHostInfoOpen
                    )
                    let clampedLeftW = TerminalSplitLayoutPolicy.clampedInfoWidth(
                        infoSidebarWidth,
                        containerWidth: workspaceGeo.size.width
                    )
                    let clampedTopH = TerminalSplitLayoutPolicy.clampedTopInfoHeight(
                        infoTopHeight,
                        containerHeight: workspaceGeo.size.height
                    )

                    Group {
                        switch layoutMode {
                        case .sideBySide:
                            HStack(spacing: 0) {
                                hostInfoSidebar(for: current, isStackedHorizontal: false)
                                    .frame(width: clampedLeftW)
                                    .frame(maxHeight: .infinity)

                                terminalInfoDivider(
                                    vertical: true,
                                    currentSize: clampedLeftW,
                                    containerExtent: workspaceGeo.size.width
                                )

                                terminalCanvasWithDrawers(current: current)
                            }
                        case .stackedTopBottom:
                            VStack(spacing: 0) {
                                hostInfoSidebar(for: current, isStackedHorizontal: true)
                                    .frame(height: clampedTopH)
                                    .frame(maxWidth: .infinity)

                                terminalInfoDivider(
                                    vertical: false,
                                    currentSize: clampedTopH,
                                    containerExtent: workspaceGeo.size.height
                                )

                                terminalCanvasWithDrawers(current: current)
                            }
                        case .terminalOnly:
                            terminalCanvasWithDrawers(current: current)
                        }
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                    .animation(.spring(response: 0.24, dampingFraction: 0.88), value: layoutMode)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)

                TerminalStatusBarView(
                    store: store,
                    session: current,
                    chrome: chrome,
                    isSplitOpen: splitSession != nil,
                    isSftpOpen: isSftpDrawerOpen,
                    onToggleSplit: { toggleSplitPane(for: current) },
                    onToggleSftp: {
                        withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                            isSftpDrawerOpen.toggle()
                        }
                    }
                )
            }
        }
        .background(chrome.canvasBg)
        .onReceive(NotificationCenter.default.publisher(for: .porticoToggleTerminalSearch)) { _ in
            withAnimation(.easeOut(duration: 0.14)) {
                isSearchOpen.toggle()
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: .porticoToggleTerminalSplit)) { _ in
            if let current = store.fullScreenTerminalSession {
                toggleSplitPane(for: current)
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: .porticoToggleTerminalSftpDrawer)) { _ in
            withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                isSftpDrawerOpen.toggle()
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: .porticoToggleTerminalInfoSidebar)) { _ in
            toggleHostInfoSidebar()
        }
    }

    private func toggleHostInfoSidebar() {
        withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
            isHostInfoOpen.toggle()
        }
        UserDefaults.standard.set(isHostInfoOpen, forKey: "portico.terminalHostInfoOpen")
    }

    private func hostInfoSidebar(for session: TerminalSession, isStackedHorizontal: Bool) -> some View {
        TerminalHostInfoSidebar(
            store: store,
            nav: nav,
            host: session.host,
            chrome: chrome,
            isStackedHorizontal: isStackedHorizontal,
            onOpenFullDetail: {
                nav.openInspector(for: session.host, tab: .overview)
                store.hideFullScreenTerminal()
            },
            onCollapse: { toggleHostInfoSidebar() }
        )
    }

    private func terminalInfoDivider(vertical: Bool, currentSize: CGFloat, containerExtent: CGFloat) -> some View {
        ZStack {
            Rectangle()
                .fill(isInfoDividerHovered || infoDragStartSize != nil ? chrome.activeAccentText.opacity(0.6) : chrome.border)
                .frame(width: vertical ? 1 : nil, height: vertical ? nil : 1)
        }
        .frame(width: vertical ? 6 : nil, height: vertical ? nil : 6)
        .contentShape(Rectangle())
        .onHover { hovering in
            isInfoDividerHovered = hovering
            if hovering {
                (vertical ? NSCursor.resizeLeftRight : NSCursor.resizeUpDown).push()
            } else {
                NSCursor.pop()
            }
        }
        .gesture(
            DragGesture(minimumDistance: 2)
                .onChanged { value in
                    if infoDragStartSize == nil { infoDragStartSize = currentSize }
                    let base = infoDragStartSize ?? currentSize
                    if vertical {
                        infoSidebarWidth = TerminalSplitLayoutPolicy.clampedInfoWidth(
                            base + value.translation.width,
                            containerWidth: containerExtent
                        )
                    } else {
                        infoTopHeight = TerminalSplitLayoutPolicy.clampedTopInfoHeight(
                            base + value.translation.height,
                            containerHeight: containerExtent
                        )
                    }
                }
                .onEnded { _ in
                    infoDragStartSize = nil
                    if vertical {
                        UserDefaults.standard.set(Double(infoSidebarWidth), forKey: "portico.terminalHostInfoWidth")
                    } else {
                        UserDefaults.standard.set(Double(infoTopHeight), forKey: "portico.terminalHostInfoTopHeight")
                    }
                }
        )
        .onTapGesture(count: 2) {
            withAnimation(.easeOut(duration: 0.16)) {
                if vertical {
                    infoSidebarWidth = TerminalSplitLayoutPolicy.defaultInfoWidth
                    UserDefaults.standard.set(Double(infoSidebarWidth), forKey: "portico.terminalHostInfoWidth")
                } else {
                    infoTopHeight = TerminalSplitLayoutPolicy.defaultTopInfoHeight
                    UserDefaults.standard.set(Double(infoTopHeight), forKey: "portico.terminalHostInfoTopHeight")
                }
            }
        }
    }

    private func terminalCanvasWithDrawers(current: TerminalSession) -> some View {
        HStack(spacing: 0) {
            ZStack(alignment: .topTrailing) {
                HStack(spacing: 0) {
                    terminalPane(session: current, isSecondary: false)

                    if let secondary = splitSession {
                        Rectangle()
                            .fill(chrome.border)
                            .frame(width: 1)

                        terminalPane(session: secondary, isSecondary: true)
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(chrome.canvasBg)

                if isSearchOpen {
                    TerminalSearchOverlayView(
                        session: current,
                        chrome: chrome,
                        onClose: {
                            withAnimation(.easeOut(duration: 0.14)) {
                                isSearchOpen = false
                            }
                            current.focus()
                        }
                    )
                    .padding(.top, 10)
                    .padding(.trailing, 12)
                    .transition(.move(edge: .top).combined(with: .opacity))
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)

            if isSftpDrawerOpen {
                TerminalSlideOverSftpDrawer(
                    store: store,
                    coordinator: RemoteFilesCoordinator.shared,
                    session: current,
                    chrome: chrome,
                    onClose: {
                        withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                            isSftpDrawerOpen = false
                        }
                    },
                    onOpenFullFiles: {
                        nav.openInspector(for: current.host, tab: .files)
                        store.hideFullScreenTerminal()
                    }
                )
                .transition(.move(edge: .trailing).combined(with: .opacity))
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    @ViewBuilder
    private func terminalPane(session: TerminalSession, isSecondary: Bool) -> some View {
        VStack(spacing: 0) {
            if isSecondary {
                HStack(spacing: 6) {
                    Circle()
                        .fill(session.state == .running ? SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51) : chrome.warnText)
                        .frame(width: 5.5, height: 5.5)
                    Text("\(session.title) · 分屏")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(chrome.textSecondary)
                        .lineLimit(1)
                    Spacer()
                    TerminalBorderlessIconButton(
                        systemName: "arrow.left.arrow.right",
                        helpText: "交换左右分屏",
                        chrome: chrome,
                        size: 20,
                        iconSize: 9.5
                    ) {
                        let oldPrimary = store.fullScreenTerminalSessionId
                        store.selectFullScreenTerminalSession(session.id)
                        splitSessionId = oldPrimary
                    }
                    TerminalBorderlessIconButton(
                        systemName: "xmark",
                        helpText: "关闭右侧分屏视图（保留标签）",
                        chrome: chrome,
                        size: 20,
                        iconSize: 9.5
                    ) {
                        withAnimation(.easeOut(duration: 0.15)) {
                            splitSessionId = nil
                        }
                    }
                }
                .padding(.horizontal, 10)
                .frame(height: 26)
                .background(chrome.headerBg.opacity(0.85))
                .overlay(alignment: .bottom) {
                    Rectangle().fill(chrome.border).frame(height: 1)
                }
            }

            if case .exited(let code) = session.state {
                HStack(spacing: 10) {
                    Image(systemName: "bolt.slash")
                        .font(.system(size: 11.5))
                        .foregroundStyle(chrome.warnText)
                    Text("SSH 连接异常中断（退出码 \(code.map(String.init) ?? "-")）")
                        .font(.system(size: 11.5))
                        .foregroundStyle(chrome.warnText)
                    Spacer()
                    Button("重新连接") {
                        Task { await store.reconnectTerminalSession(session) }
                    }
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(chrome.textPrimary)
                    .padding(.horizontal, 8)
                    .padding(.vertical, 3)
                    .background(chrome.hoverBg, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                    .buttonStyle(.plain)

                    Button("关闭标签") {
                        if splitSessionId == session.id { splitSessionId = nil }
                        store.closeTerminalSession(session.id)
                    }
                    .font(.system(size: 11))
                    .foregroundStyle(chrome.textSecondary)
                    .padding(.horizontal, 8)
                    .padding(.vertical, 3)
                    .background(chrome.hoverBg.opacity(0.6), in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                    .buttonStyle(.plain)
                }
                .padding(.horizontal, 14)
                .padding(.vertical, 7)
                .background(chrome.warnBg)
            }

            EmbeddedTerminalHostView(session: session)
                .id(session.id)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    private func toggleSplitPane(for current: TerminalSession) {
        if splitSession != nil {
            withAnimation(.easeOut(duration: 0.15)) {
                splitSessionId = nil
            }
            return
        }
        // Prefer an existing secondary session if available; otherwise spawn a companion shell on the same host.
        if let existingOther = store.terminalSessions.first(where: { $0.id != current.id }) {
            withAnimation(.easeOut(duration: 0.15)) {
                splitSessionId = existingOther.id
            }
            return
        }
        let primaryId = current.id
        let existingIds = Set(store.terminalSessions.map(\.id))
        Task {
            await store.launchTerminal(
                for: current.host,
                workingDir: current.host.profile.work_dir,
                docked: false,
                forceNew: true
            )
            if let newlyCreated = store.terminalSessions.first(where: { !existingIds.contains($0.id) }) {
                store.selectFullScreenTerminalSession(primaryId)
                withAnimation(.easeOut(duration: 0.15)) {
                    splitSessionId = newlyCreated.id
                }
            }
        }
    }
}

struct TerminalSessionTab: View {
    @ObservedObject var session: TerminalSession
    let isActive: Bool
    let compact: Bool
    var chrome: TerminalChromePalette? = nil
    let onSelect: () -> Void
    let onClose: () -> Void
    @State private var isHovered = false

    private var dotColor: SwiftUI.Color {
        switch session.state {
        case .running: return SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51)
        case .connecting: return chrome?.textMuted ?? PorticoTheme.textTertiary
        case .exited, .failed: return chrome?.warnText ?? PorticoTheme.warn
        }
    }

    private var activeBg: SwiftUI.Color {
        chrome?.tabActiveBg ?? PorticoTheme.cardBg
    }

    private var hoverBg: SwiftUI.Color {
        chrome?.tabHoverBg ?? PorticoTheme.navHover
    }

    private var primaryText: SwiftUI.Color {
        chrome?.textPrimary ?? PorticoTheme.textPrimary
    }

    private var secondaryText: SwiftUI.Color {
        chrome?.textSecondary ?? PorticoTheme.textSecondary
    }

    private var mutedText: SwiftUI.Color {
        chrome?.textMuted ?? PorticoTheme.textTertiary
    }

    private var activeBorder: SwiftUI.Color {
        chrome?.border ?? PorticoTheme.cardBorder
    }

    var body: some View {
        HStack(spacing: 6) {
            Circle()
                .fill(dotColor)
                .frame(width: 6, height: 6)

            Text(session.title)
                .font(.system(size: compact ? 11.5 : 12, weight: isActive ? .semibold : .regular))
                .foregroundStyle(isActive ? primaryText : secondaryText)
                .lineLimit(1)

            if !compact {
                Text("\(session.endpointLabel)·\(String(session.rttMs))ms")
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundStyle(mutedText)
            }

            Button(action: onClose) {
                Image(systemName: "xmark")
                    .font(.system(size: 8.5, weight: .semibold))
                    .foregroundStyle(mutedText)
                    .frame(width: 15, height: 15)
                    .background(isHovered ? hoverBg : SwiftUI.Color.clear, in: Circle())
            }
            .buttonStyle(.plain)
            .opacity(isHovered || isActive ? 1 : 0.45)
        }
        .padding(.horizontal, compact ? 8 : 10)
        .padding(.vertical, compact ? 4 : 5)
        .background(
            isActive ? activeBg : (isHovered ? hoverBg : SwiftUI.Color.clear),
            in: RoundedRectangle(cornerRadius: 7, style: .continuous)
        )
        .overlay(
            RoundedRectangle(cornerRadius: 7, style: .continuous)
                .strokeBorder(isActive ? activeBorder : SwiftUI.Color.clear, lineWidth: 1)
        )
        .contentShape(Rectangle())
        .onHover { isHovered = $0 }
        .onTapGesture(perform: onSelect)
    }
}
