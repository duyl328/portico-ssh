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
        state = .running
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

    func terminate() {
        onProcessExit = nil
        if terminalView.process.running {
            terminalView.process.terminate()
        }
    }

    fileprivate func handleProcessTerminated(exitCode: Int32?) {
        state = .exited(exitCode)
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
            tv.leadingAnchor.constraint(equalTo: container.leadingAnchor, constant: 10),
            tv.trailingAnchor.constraint(equalTo: container.trailingAnchor, constant: -10),
            tv.topAnchor.constraint(equalTo: container.topAnchor, constant: 6),
            tv.bottomAnchor.constraint(equalTo: container.bottomAnchor, constant: -6)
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
struct TerminalWorkspaceView: View {
    @ObservedObject var store: AppStore
    var leadingTopInset: CGFloat = 0

    var body: some View {
        VStack(spacing: 0) {
            // Compact Session Tab Strip (integrated draggable & double-click-zoomable header)
            ZStack {
                TitlebarDragArea()

                HStack(spacing: 8) {
                    if leadingTopInset > 0 {
                        Spacer().frame(width: leadingTopInset)
                    }

                    ScrollView(.horizontal, showsIndicators: false) {
                        HStack(spacing: 6) {
                            ForEach(store.terminalSessions) { session in
                                TerminalSessionTab(
                                    session: session,
                                    isActive: store.fullScreenTerminalSessionId == session.id,
                                    compact: false,
                                    onSelect: { store.selectFullScreenTerminalSession(session.id) },
                                    onClose: { store.closeTerminalSession(session.id) }
                                )
                            }
                        }
                        .padding(.vertical, 6)
                    }

                    Spacer(minLength: 8)

                    if let current = store.fullScreenTerminalSession {
                        HStack(spacing: 6) {
                            Button {
                                Task {
                                    await store.launchTerminal(
                                        for: current.host,
                                        workingDir: current.host.profile.work_dir,
                                        docked: false,
                                        forceNew: true
                                    )
                                }
                            } label: {
                                Image(systemName: "plus")
                                    .font(.system(size: 11, weight: .semibold))
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .help("为「\(current.host.name)」新建终端标签 (⌘T)")

                            let isContainerSession = store.containerDrawerSessionIds.contains(current.id)
                            Button {
                                if isContainerSession {
                                    store.activeSection = .containers
                                    store.selectContainerDrawerSession(current.id)
                                } else {
                                    store.dockTerminalToDetail(current)
                                }
                            } label: {
                                HStack(spacing: 4) {
                                    Image(systemName: "arrow.down.right.and.arrow.up.left")
                                        .font(.system(size: 10))
                                    Text(isContainerSession ? "缩小到容器" : "缩小到详情")
                                }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .help(isContainerSession ? "缩小回到容器页底部抽屉 (⇧⌘F)" : "缩小回到主机详情页底部抽屉 (⇧⌘F)")

                            Button {
                                Task { await store.reconnectTerminalSession(current) }
                            } label: {
                                HStack(spacing: 4) {
                                    Image(systemName: "arrow.clockwise").font(.system(size: 10.5))
                                    Text("重连")
                                }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                            Button {
                                Task {
                                    await store.launchExternalTerminal(
                                        for: current.host,
                                        workingDir: current.workingDir,
                                        remoteCommand: current.remoteCommand
                                    )
                                }
                            } label: {
                                Image(systemName: "arrow.up.forward.square")
                                    .font(.system(size: 12))
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .help("在外部系统终端打开")

                            Button {
                                store.hideFullScreenTerminal()
                            } label: {
                                Image(systemName: "chevron.down")
                                    .font(.system(size: 10.5, weight: .semibold))
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .help("收起全屏终端返回主面板（会话继续在后台运行）")
                        }
                    }
                }
                .padding(.horizontal, 16)
            }
            .frame(height: 46)
            .background(PorticoTheme.workspaceBg)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            // Embedded Native Metal Terminal Surface
            if let current = store.fullScreenTerminalSession {
                VStack(spacing: 0) {
                    if case .exited(let code) = current.state {
                        HStack(spacing: 10) {
                            Image(systemName: "bolt.slash")
                                .font(.system(size: 12))
                                .foregroundStyle(PorticoTheme.warn)
                            Text("SSH 连接异常中断（退出码 \(code.map(String.init) ?? "-")）")
                                .font(.system(size: 12))
                                .foregroundStyle(PorticoTheme.warn)
                            Spacer()
                            Button("重新连接") {
                                Task { await store.reconnectTerminalSession(current) }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            Button("关闭标签") {
                                store.closeTerminalSession(current.id)
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }
                        .padding(.horizontal, 16)
                        .padding(.vertical, 8)
                        .background(PorticoTheme.warnSoft)
                    }

                    EmbeddedTerminalHostView(session: current)
                        .id(current.id)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                        .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 10, style: .continuous)
                                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                        )
                        .padding(8)
                }
                .background(PorticoTheme.workspaceBg)
            }
        }
    }
}

struct TerminalSessionTab: View {
    @ObservedObject var session: TerminalSession
    let isActive: Bool
    let compact: Bool
    let onSelect: () -> Void
    let onClose: () -> Void
    @State private var isHovered = false

    private var dotColor: SwiftUI.Color {
        switch session.state {
        case .running: return PorticoTheme.healthy
        case .connecting: return PorticoTheme.textTertiary
        case .exited, .failed: return PorticoTheme.warn
        }
    }

    var body: some View {
        HStack(spacing: 6) {
            Circle()
                .fill(dotColor)
                .frame(width: 6, height: 6)

            Text(session.title)
                .font(.system(size: compact ? 11.5 : 12, weight: isActive ? .semibold : .regular))
                .foregroundStyle(isActive ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                .lineLimit(1)

            if !compact {
                Text("\(session.endpointLabel)·\(String(session.rttMs))ms")
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }

            Button(action: onClose) {
                Image(systemName: "xmark")
                    .font(.system(size: 8.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 15, height: 15)
                    .background(isHovered ? PorticoTheme.navHover : SwiftUI.Color.clear, in: Circle())
            }
            .buttonStyle(.plain)
            .opacity(isHovered || isActive ? 1 : 0.45)
        }
        .padding(.horizontal, compact ? 8 : 10)
        .padding(.vertical, compact ? 4 : 5)
        .background(
            isActive ? PorticoTheme.cardBg : (isHovered ? PorticoTheme.navHover : SwiftUI.Color.clear),
            in: RoundedRectangle(cornerRadius: 7, style: .continuous)
        )
        .overlay(
            RoundedRectangle(cornerRadius: 7, style: .continuous)
                .strokeBorder(isActive ? PorticoTheme.cardBorder : SwiftUI.Color.clear, lineWidth: 1)
        )
        .contentShape(Rectangle())
        .onHover { isHovered = $0 }
        .onTapGesture(perform: onSelect)
    }
}
