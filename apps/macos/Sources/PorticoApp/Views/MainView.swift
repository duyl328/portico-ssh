import AppKit
import SwiftUI

/// Norn-inspired macOS layout with:
/// - Full-window native NSVisualEffectView(.sidebar) vibrancy base
/// - Frameless transparent left sidebar with active embedded terminal sessions + quick devices
/// - Quiet 44pt transparent overlay titlebar
/// - Single elevated rounded workspace card hosting either embedded SwiftTerm sessions,
///   Master-Detail focused host view, or the overview dashboard
struct MainView: View {
    @ObservedObject var store: AppStore
    @ObservedObject var nav: WindowNavigationState
    @Environment(\.openWindow) private var openWindow
    @State private var sidebarOpen = true
    @State private var escKeyMonitor: Any?
    @State private var hostingWindow: NSWindow?
    @FocusState private var isSidebarSearchFocused: Bool

    private static let savedSidebarWidthKey = "portico.sidebarWidth"
    private static let defaultSidebarWidth: CGFloat = 212
    private static let minSidebarWidth: CGFloat = 176
    private static let maxSidebarWidth: CGFloat = 340

    @State private var sidebarWidth: CGFloat = {
        let saved = UserDefaults.standard.double(forKey: "portico.sidebarWidth")
        return saved >= 176 ? min(340, max(176, CGFloat(saved))) : 212
    }()
    @State private var sidebarDragStartWidth: CGFloat?
    @State private var sidebarResizeHovered = false
    private let titlebarHeight: CGFloat = 44

    private var activeTerminalChrome: TerminalChromePalette {
        TerminalChromePalette.resolve(theme: store.terminalColorTheme, appearance: store.appearanceMode)
    }

    private var onlineFilteredHosts: [Host] {
        store.filteredHosts.filter { host in
            guard let snap = store.snapshots[host.id] else { return false }
            return snap.reachable && snap.error == nil
        }
    }

    private var offlineFilteredHosts: [Host] {
        store.filteredHosts.filter { host in
            guard let snap = store.snapshots[host.id] else { return true }
            return !(snap.reachable && snap.error == nil)
        }
    }

    /// Show dedicated active-session rows only when the host device list isn't already showing them
    /// (or when there are container / multi-tab sessions that need direct selection).
    private var sidebarExtraSessions: [TerminalSession] {
        if !shouldShowSidebarDevices {
            return store.terminalSessions
        }
        return store.terminalSessions.filter { session in
            store.containerDrawerSessionIds.contains(session.id)
                || store.terminalSessions.filter { $0.host.id == session.host.id }.count > 1
        }
    }

    private var isShowingTerminal: Bool {
        store.fullScreenTerminalSession != nil
    }

    private var activeInspectedHost: Host? {
        guard !isShowingTerminal, nav.activeSection == .status, let id = nav.inspectingHostId else { return nil }
        return store.hosts.first(where: { $0.id == id })
    }

    private var isShowingMasterDetail: Bool {
        activeInspectedHost != nil
    }

    /// Show the device list in the sidebar ONLY when the main workspace is not already
    /// showing the hosts overview grid/list (eliminates duplicate lists while always
    /// showing the quick-switch device list whenever Host Detail, Containers, Terminal, etc. is open).
    private var shouldShowSidebarDevices: Bool {
        guard !store.hosts.isEmpty else { return false }
        if isShowingTerminal { return true }
        if nav.activeSection != .status { return true }
        return activeInspectedHost != nil
    }

    /// Leading horizontal space inside the white card's top bar when the sidebar is collapsed,
    /// so header titles & tabs never overlap the traffic lights or sidebar toggle button.
    private var collapsedHeaderLeadingInset: CGFloat {
        sidebarOpen ? 0 : 108
    }

    var body: some View {
        ZStack(alignment: .topLeading) {
            NativeSidebarVibrancy()
                .ignoresSafeArea()
            PorticoTheme.vibrancyWash
                .ignoresSafeArea()

            HStack(spacing: 0) {
                if sidebarOpen {
                    VStack(spacing: 0) {
                        // Draggable & double-click-zoomable top region above the sidebar
                        TitlebarDragArea()
                            .frame(height: titlebarHeight)
                        integratedSidebar
                            .padding(.bottom, 8)
                    }
                    .frame(width: sidebarWidth)
                    .transition(.move(edge: .leading).combined(with: .opacity))

                    // Subtle vertical drag handle to resize the sidebar smoothly (176..340pt, double-click resets)
                    ZStack {
                        Color.clear
                        RoundedRectangle(cornerRadius: 1)
                            .fill(sidebarResizeHovered || sidebarDragStartWidth != nil ? PorticoTheme.textTertiary.opacity(0.45) : Color.clear)
                            .frame(width: 2)
                            .padding(.vertical, 16)
                    }
                    .frame(width: 6)
                    .contentShape(Rectangle())
                    .onHover { hovering in
                        sidebarResizeHovered = hovering
                        if hovering {
                            NSCursor.resizeLeftRight.push()
                        } else {
                            NSCursor.pop()
                        }
                    }
                    .gesture(
                        DragGesture(minimumDistance: 1, coordinateSpace: .global)
                            .onChanged { value in
                                let start = sidebarDragStartWidth ?? sidebarWidth
                                if sidebarDragStartWidth == nil {
                                    sidebarDragStartWidth = start
                                }
                                sidebarWidth = min(
                                    Self.maxSidebarWidth,
                                    max(Self.minSidebarWidth, start + value.translation.width)
                                )
                            }
                            .onEnded { _ in
                                sidebarDragStartWidth = nil
                                UserDefaults.standard.set(Double(sidebarWidth), forKey: Self.savedSidebarWidthKey)
                            }
                    )
                    .onTapGesture(count: 2) {
                        withAnimation(.easeOut(duration: 0.16)) {
                            sidebarWidth = Self.defaultSidebarWidth
                        }
                        UserDefaults.standard.set(Double(Self.defaultSidebarWidth), forKey: Self.savedSidebarWidthKey)
                    }
                    .help("拖动调整侧边栏宽度（双击恢复默认）")
                }

                // Single elevated white workspace card extending cleanly all the way to the top (8pt margin).
                // Shadow stays strictly on the background shape so scrolling & Metal terminal avoid offscreen compositing.
                ZStack {
                    Group {
                        if let inspected = activeInspectedHost {
                            HostDetailPaneView(
                                store: store,
                                nav: nav,
                                host: inspected,
                                leadingTopInset: collapsedHeaderLeadingInset
                            )
                            .id(inspected.id)
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                            .transition(.asymmetric(
                                insertion: .move(edge: .trailing).combined(with: .opacity),
                                removal: .opacity
                            ))
                        } else {
                            VStack(spacing: 0) {
                                workspaceHeader
                                ZStack {
                                    activeContent
                                        .id(nav.activeSection)
                                        .transition(.opacity.combined(with: .offset(y: 4)))
                                }
                                .animation(.spring(response: 0.26, dampingFraction: 0.88), value: nav.activeSection)
                                .frame(maxWidth: .infinity, maxHeight: .infinity)
                            }
                            .transition(.opacity)
                        }
                    }
                    .animation(.spring(response: 0.28, dampingFraction: 0.88), value: nav.inspectingHostId)
                    .opacity(isShowingTerminal ? 0 : 1)
                    .allowsHitTesting(!isShowingTerminal)

                    if isShowingTerminal {
                        TerminalWorkspaceView(
                            store: store,
                            nav: nav,
                            leadingTopInset: collapsedHeaderLeadingInset
                        )
                            .transition(
                                .asymmetric(
                                    insertion: .move(edge: .bottom)
                                        .combined(with: .scale(scale: 0.96, anchor: .bottom))
                                        .combined(with: .opacity),
                                    removal: .move(edge: .bottom)
                                        .combined(with: .scale(scale: 0.96, anchor: .bottom))
                                        .combined(with: .opacity)
                                )
                            )
                    }
                }
                .animation(.spring(response: 0.34, dampingFraction: 0.86), value: isShowingTerminal)
                .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
                .background {
                    RoundedRectangle(cornerRadius: 12, style: .continuous)
                        .fill(isShowingTerminal ? activeTerminalChrome.canvasBg : PorticoTheme.workspaceBg)
                        .shadow(color: Color.black.opacity(isShowingTerminal && activeTerminalChrome.isDark ? 0.14 : 0.035), radius: 10, x: 0, y: 2)
                }
                .overlay {
                    RoundedRectangle(cornerRadius: 12, style: .continuous)
                        .strokeBorder(isShowingTerminal ? activeTerminalChrome.border : PorticoTheme.workspaceBorder, lineWidth: 1)
                }
                .padding(.top, 8)
                .padding(.leading, sidebarOpen ? 0 : 8)
                .padding(.trailing, 8)
                .padding(.bottom, 8)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
            .ignoresSafeArea(.container, edges: .top)
            .animation(.spring(response: 0.30, dampingFraction: 0.90), value: sidebarOpen)

            // Stationary sidebar toggle button anchored right beside the native traffic lights (never blocks other clicks)
            GhostTitlebarIconButton(
                systemName: "sidebar.left",
                helpText: sidebarOpen ? "收起侧边栏 (⌥⌘S)" : "展开侧边栏 (⌥⌘S)",
                isActive: sidebarOpen
            ) {
                sidebarOpen.toggle()
            }
            .accessibilityIdentifier("portico-sidebar-toggle")
            .keyboardShortcut("s", modifiers: [.command, .option])
            .padding(.leading, 80)
            .padding(.top, 8)
            .ignoresSafeArea(.container, edges: .top)
        }
        .overlay(alignment: .bottomTrailing) {
            VStack(alignment: .trailing, spacing: 8) {
                if store.activeApproval == nil && !store.pendingApprovals.isEmpty {
                    Button {
                        store.openPendingApprovalSheet()
                    } label: {
                        HStack(spacing: 7) {
                            Image(systemName: "shield.lefthalf.filled")
                                .font(.system(size: 12, weight: .semibold))
                                .foregroundStyle(PorticoTheme.warn)
                            Text("待审批 AI 请求 (\(store.pendingApprovals.count))")
                                .font(.system(size: 12, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textPrimary)
                        }
                        .padding(.horizontal, 14)
                        .padding(.vertical, 8)
                        .background(PorticoTheme.modalBg, in: Capsule())
                        .overlay(Capsule().strokeBorder(PorticoTheme.warn.opacity(0.45), lineWidth: 1))
                        .shadow(color: Color.black.opacity(0.12), radius: 12, x: 0, y: 4)
                    }
                    .buttonStyle(.plain)
                    .transition(.opacity.combined(with: .move(edge: .bottom)))
                }

                if let toast = store.toastMessage {
                    Text(toast)
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .padding(.horizontal, 14)
                        .padding(.vertical, 8)
                        .background(PorticoTheme.modalBg, in: Capsule())
                        .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                        .shadow(color: Color.black.opacity(0.10), radius: 12, x: 0, y: 4)
                        .transition(.opacity)
                }
            }
            .padding(20)
        }
        .alert("Portico", isPresented: Binding(
            get: { store.errorMessage != nil },
            set: { if !$0 { store.errorMessage = nil } }
        )) {
            Button("导出报错日志") {
                let errNote = store.errorMessage
                store.errorMessage = nil
                Task { await store.exportDiagnosticBundle(userNote: errNote, revealInFinder: true) }
            }
            Button("确定", role: .cancel) { store.errorMessage = nil }
        } message: {
            Text(store.errorMessage ?? "")
        }
        .onChange(of: nav.activeSection) { _, newSection in
            store.trackUiEvent(kind: "ui_nav", name: "nav.section", detail: newSection.rawValue)
        }
        .onChange(of: nav.inspectingHostId) { _, newHostId in
            if let hid = newHostId, let host = store.hosts.first(where: { $0.id == hid }) {
                store.trackUiEvent(kind: "ui_nav", name: "nav.host_detail", detail: host.name)
            }
        }
        .alert(
            "关闭正在运行的终端？",
            isPresented: Binding(
                get: { store.pendingCloseTerminalSession != nil },
                set: { if !$0 { store.pendingCloseTerminalSession = nil } }
            ),
            presenting: store.pendingCloseTerminalSession
        ) { session in
            Button("关闭终端", role: .destructive) {
                store.pendingCloseTerminalSession = nil
                store.closeTerminalSession(session.id)
            }
            Button("取消", role: .cancel) {
                store.pendingCloseTerminalSession = nil
            }
        } message: { session in
            Text("终端「\(session.title)」仍在运行中，关闭将中断当前 SSH 会话。如果只想暂时收起，请使用收起按钮或按 Shift+Esc 隐藏窗口。")
        }
        .sheet(isPresented: $store.showAddHostSheet) {
            HostFormSheet(store: store)
        }
        .sheet(item: $store.editingHost) { host in
            HostFormSheet(store: store, editingHost: host)
        }
        .sheet(item: $store.inspectingSecret) { secret in
            KeyDetailSheet(store: store, secret: secret)
        }
        .sheet(item: $store.portForwardDraft) { draft in
            PortForwardSheet(store: store, draft: draft)
        }
        .sheet(isPresented: $store.showVaultSheet) {
            VaultSheet(store: store)
        }
        .sheet(isPresented: $store.showProfileSheet) {
            if let host = store.selectedHost {
                EditProfileSheet(store: store, host: host)
            }
        }
        .sheet(isPresented: $store.showEnrollKeySheet) {
            if let host = store.selectedHost {
                EnrollKeySheet(store: store, host: host)
            }
        }
        .sheet(isPresented: $store.showApprovalDemoSheet) {
            AiApprovalDemoSheet(store: store)
        }
        .sheet(isPresented: $store.showAiActivitySheet) {
            AiActivitySheet(store: store)
        }
        .sheet(isPresented: $store.showOnePasswordSheet) {
            OnePasswordImportSheet(store: store)
        }
        .sheet(isPresented: $store.showImportKeySheet) {
            ImportPrivateKeySheet(store: store)
        }
        .sheet(isPresented: $store.showExportBackupSheet) {
            VaultExportBackupSheet(store: store)
        }
        .sheet(isPresented: $store.showImportBackupSheet) {
            VaultImportBackupSheet(store: store)
        }
        .sheet(item: $store.authGuideContext) { ctx in
            SmartAuthGuideSheet(store: store, context: ctx)
        }
        .background(MainWindowAccessorView { win in
            self.hostingWindow = win
        })
        .task {
            if nav.isPrimaryWindow || store.daemonStatus == nil {
                await store.bootstrap()
            }
        }
        .onChange(of: nav.activeSection) { _, newSec in
            store.activeSection = newSec
        }
        .onChange(of: nav.inspectingHostId) { _, newId in
            store.inspectingHostId = newId
        }
        .onAppear {
            installKeyboardShortcutMonitor()
        }
        .onDisappear {
            if let monitor = escKeyMonitor {
                NSEvent.removeMonitor(monitor)
                escKeyMonitor = nil
            }
        }
    }

    private var hasPresentedSheet: Bool {
        store.showAddHostSheet
            || store.editingHost != nil
            || store.inspectingSecret != nil
            || store.portForwardDraft != nil
            || store.showVaultSheet
            || store.showProfileSheet
            || store.showEnrollKeySheet
            || store.showApprovalDemoSheet
            || store.activeApproval != nil
            || store.showAiActivitySheet
            || store.showOnePasswordSheet
            || store.showImportKeySheet
            || store.errorMessage != nil
            || store.pendingCloseTerminalSession != nil
            || store.authGuideContext != nil
    }

    /// Unified macOS keyboard shortcut layer:
    /// - `Shift+Esc`: hide main window (active SSH terminals keep running in background)
    /// - `Esc`: cancel / close Host Detail inspector (passes through to Vim / text inputs / sheets)
    /// - `⌘T` (or `Ctrl+T` when not focused in a terminal/text input): create new terminal tab or add host
    /// - `⌘W`: close active terminal tab (with confirmation if running), else close detail / hide window
    /// - `⇧⌘F`: smoothly expand docked terminal to full-screen or shrink back into Host Detail
    private func installKeyboardShortcutMonitor() {
        guard escKeyMonitor == nil else { return }
        escKeyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            // Only handle shortcuts for the currently focused Portico window
            if let myWin = hostingWindow, NSApp.keyWindow !== myWin {
                return event
            }
            let mods = event.modifierFlags.intersection([.command, .option, .control, .shift])
            let keyChar = event.charactersIgnoringModifiers?.lowercased() ?? ""

            let responder = NSApp.keyWindow?.firstResponder
            let responderName = responder.map { String(describing: type(of: $0)) } ?? ""
            let isInTextInput = (responder is NSTextView)
            let isInTerminal = responderName.contains("TerminalView")

            // 1. Shift+Esc -> Hide window globally without killing any terminal sessions
            if event.keyCode == 53 && mods == [.shift] {
                DispatchQueue.main.async {
                    if nav.isPrimaryWindow {
                        store.hideMainWindow()
                    } else {
                        hostingWindow?.orderOut(nil)
                    }
                }
                return nil
            }

            // 2. Esc (no modifiers) -> Close Host Detail inspector when not in sheet/input/terminal
            if event.keyCode == 53 && mods.isEmpty {
                guard nav.inspectingHostId != nil,
                      store.fullScreenTerminalSessionId == nil,
                      !hasPresentedSheet,
                      !isInTextInput,
                      !isInTerminal
                else {
                    return event
                }
                DispatchQueue.main.async {
                    nav.closeInspector()
                }
                return nil
            }

            // 3. ⌘T (or Ctrl+T outside terminal/text input) -> Create new terminal tab (or Add Host on overview)
            let isCreateShortcut = (keyChar == "t" && mods == [.command])
                || (keyChar == "t" && mods == [.control] && !isInTerminal && !isInTextInput)
            if isCreateShortcut && !hasPresentedSheet {
                if let current = store.fullScreenTerminalSession {
                    Task {
                        await store.launchTerminal(
                            for: current.host,
                            workingDir: current.host.profile.work_dir,
                            docked: false,
                            forceNew: true
                        )
                    }
                    return nil
                } else if let host = activeInspectedHost {
                    Task {
                        await store.launchTerminal(
                            for: host,
                            workingDir: host.profile.work_dir,
                            docked: true,
                            forceNew: true
                        )
                    }
                    return nil
                } else {
                    store.showAddHostSheet = true
                    return nil
                }
            }

            // 4. ⌘W -> Guarded close of active terminal tab (prompts if running), else close detail / window
            if keyChar == "w" && mods == [.command] {
                guard !hasPresentedSheet else { return event }
                if let activeTerm = store.activeFocusedTerminalSession {
                    DispatchQueue.main.async {
                        store.requestCloseTerminalSession(activeTerm, confirmIfRunning: true)
                    }
                    return nil
                } else if !nav.isPrimaryWindow {
                    DispatchQueue.main.async {
                        hostingWindow?.performClose(nil)
                    }
                    return nil
                } else if nav.inspectingHostId != nil {
                    DispatchQueue.main.async {
                        nav.closeInspector()
                    }
                    return nil
                } else {
                    DispatchQueue.main.async {
                        store.hideMainWindow()
                    }
                    return nil
                }
            }

            // 5. ⇧⌘F -> Animated expand to full-screen terminal / shrink back into detail/container drawer
            if keyChar == "f" && mods == [.command, .shift] && !hasPresentedSheet {
                if let fs = store.fullScreenTerminalSession {
                    DispatchQueue.main.async {
                        if store.containerDrawerSessionIds.contains(fs.id) {
                            store.selectContainerDrawerSession(fs.id)
                            nav.activeSection = .containers
                        } else {
                            store.dockTerminalToDetail(fs)
                            nav.openInspector(for: fs.host, tab: nav.hostDetailTab)
                        }
                    }
                    return nil
                } else if nav.activeSection == .containers,
                          let ct = store.activeContainerDrawerSession {
                    DispatchQueue.main.async {
                        store.expandTerminalToFullWorkspace(ct)
                    }
                    return nil
                } else if let host = activeInspectedHost,
                          let docked = store.activeDockedTerminal(for: host.id) {
                    DispatchQueue.main.async {
                        store.expandTerminalToFullWorkspace(docked)
                    }
                    return nil
                }
            }

            // 6. Pro Terminal shortcuts: ⌘F (search), ⌘D (split), ⌘E (SFTP drawer) when full-screen terminal is active
            if store.fullScreenTerminalSession != nil && !hasPresentedSheet && mods == [.command] {
                if keyChar == "f" {
                    DispatchQueue.main.async {
                        NotificationCenter.default.post(name: .porticoToggleTerminalSearch, object: nil)
                    }
                    return nil
                }
                if keyChar == "d" {
                    DispatchQueue.main.async {
                        NotificationCenter.default.post(name: .porticoToggleTerminalSplit, object: nil)
                    }
                    return nil
                }
                if keyChar == "e" {
                    DispatchQueue.main.async {
                        NotificationCenter.default.post(name: .porticoToggleTerminalSftpDrawer, object: nil)
                    }
                    return nil
                }
                if keyChar == "i" {
                    DispatchQueue.main.async {
                        NotificationCenter.default.post(name: .porticoToggleTerminalInfoSidebar, object: nil)
                    }
                    return nil
                }
            }

            // 7. ⌘K -> Focus sidebar quick filter search box (opens sidebar if collapsed)
            if keyChar == "k" && mods == [.command] && !hasPresentedSheet {
                DispatchQueue.main.async {
                    if !sidebarOpen {
                        sidebarOpen = true
                    }
                    NotificationCenter.default.post(name: .porticoFocusSidebarSearch, object: nil)
                }
                return nil
            }

            return event
        }
    }

    // MARK: - Integrated Frameless Transparent Sidebar
    private var integratedSidebar: some View {
        VStack(alignment: .leading, spacing: 0) {
            // Compact ⌘K Quick Filter Box
            HStack(spacing: 6) {
                Image(systemName: "magnifyingglass")
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(PorticoTheme.textTertiary)

                TextField("搜索主机…", text: $store.searchQuery)
                    .textFieldStyle(.plain)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .focused($isSidebarSearchFocused)
                    .accessibilityIdentifier("portico-sidebar-search")

                if !store.searchQuery.isEmpty {
                    Button {
                        store.searchQuery = ""
                    } label: {
                        Image(systemName: "xmark.circle.fill")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                    .buttonStyle(.plain)
                } else {
                    Text("⌘K")
                        .font(.system(size: 9.5, weight: .medium, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .padding(.horizontal, 4.5)
                        .padding(.vertical, 1.5)
                        .background(PorticoTheme.navHover, in: RoundedRectangle(cornerRadius: 4, style: .continuous))
                }
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 5.5)
            .background(
                PorticoTheme.cardBg.opacity(0.65),
                in: RoundedRectangle(cornerRadius: 7, style: .continuous)
            )
            .overlay(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .strokeBorder(
                        isSidebarSearchFocused ? PorticoTheme.textTertiary.opacity(0.5) : PorticoTheme.divider,
                        lineWidth: 1
                    )
            )
            .padding(.horizontal, 10)
            .padding(.top, 2)
            .padding(.bottom, 8)
            .onReceive(NotificationCenter.default.publisher(for: .porticoFocusSidebarSearch)) { _ in
                isSidebarSearchFocused = true
            }

            VStack(spacing: 2) {
                ForEach(SidebarSection.primaryItems) { item in
                    let rowBadge: String? = {
                        if item == .containers && store.totalContainerCount > 0 {
                            return "\(store.totalContainerCount)"
                        }
                        if item == .ai {
                            return store.aiSidebarBadge
                        }
                        return nil
                    }()
                    let rowDot: Color? = {
                        guard item == .ai else { return nil }
                        if !store.pendingApprovals.isEmpty { return PorticoTheme.warn }
                        return store.hasActiveAiConnection ? PorticoTheme.healthy : nil
                    }()
                    SidebarRowButton(
                        title: item.title,
                        symbol: item.symbol,
                        isSelected: !isShowingTerminal && nav.activeSection == item,
                        badge: rowBadge,
                        dotColor: rowDot
                    ) {
                        withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                            store.fullScreenTerminalSessionId = nil
                            if item == .status {
                                nav.inspectingHostId = nil
                            }
                            nav.activeSection = item
                        }
                    }
                    .accessibilityIdentifier(sidebarNavIdentifier(for: item))
                }
            }
            .padding(.horizontal, 10)

            // Active Sessions (deduplicated) + Clean Grouped Devices
            ScrollView(.vertical, showsIndicators: false) {
                VStack(alignment: .leading, spacing: 4) {
                    if !sidebarExtraSessions.isEmpty {
                        Text("活跃会话（\(sidebarExtraSessions.count)）")
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .padding(.horizontal, 10)
                            .padding(.top, 14)
                            .padding(.bottom, 2)

                        VStack(spacing: 2) {
                            ForEach(sidebarExtraSessions) { session in
                                SidebarSessionRow(
                                    session: session,
                                    isSelected: store.fullScreenTerminalSessionId == session.id,
                                    onSelect: { store.selectFullScreenTerminalSession(session.id) },
                                    onClose: { store.closeTerminalSession(session.id) }
                                )
                            }
                        }
                    }

                    if shouldShowSidebarDevices {
                        VStack(alignment: .leading, spacing: 4) {
                            HStack {
                                Text("在线设备（\(onlineFilteredHosts.count)）")
                                    .font(.system(size: 10.5, weight: .medium))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                                Spacer()
                                if activeInspectedHost != nil {
                                    Button {
                                        nav.closeInspector()
                                    } label: {
                                        Image(systemName: "square.grid.2x2")
                                            .font(.system(size: 11))
                                            .foregroundStyle(PorticoTheme.textTertiary)
                                            .frame(width: 20, height: 20)
                                            .contentShape(Rectangle())
                                    }
                                    .buttonStyle(.plain)
                                    .focusEffectDisabled()
                                    .help("返回主机总览")
                                }
                            }
                            .padding(.horizontal, 10)
                            .padding(.top, 14)
                            .padding(.bottom, 2)

                            VStack(spacing: 1.5) {
                                ForEach(onlineFilteredHosts) { host in
                                    sidebarDeviceRow(for: host)
                                }
                            }

                            if !offlineFilteredHosts.isEmpty {
                                Text("离线（\(offlineFilteredHosts.count)）")
                                    .font(.system(size: 10.5, weight: .medium))
                                    .foregroundStyle(PorticoTheme.textTertiary.opacity(0.75))
                                    .padding(.horizontal, 10)
                                    .padding(.top, 10)
                                    .padding(.bottom, 2)

                                VStack(spacing: 1.5) {
                                    ForEach(offlineFilteredHosts) { host in
                                        sidebarDeviceRow(for: host)
                                    }
                                }
                            }
                        }
                        .transition(.move(edge: .leading).combined(with: .opacity))
                    }
                }
                .padding(.horizontal, 10)
            }

            Spacer(minLength: 8)

            Rectangle()
                .fill(PorticoTheme.divider)
                .frame(height: 1)
                .padding(.horizontal, 14)
                .padding(.bottom, 6)

            VStack(spacing: 2) {
                ForEach(SidebarSection.footerItems) { item in
                    SidebarRowButton(
                        title: item.title,
                        symbol: item.symbol,
                        isSelected: !isShowingTerminal && nav.activeSection == item,
                        badge: nil,
                        dotColor: item == .keys
                            ? ((store.vaultStatus?.unlocked == true) ? PorticoTheme.healthy : PorticoTheme.warn)
                            : nil
                    ) {
                        withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                            store.fullScreenTerminalSessionId = nil
                            nav.activeSection = item
                        }
                    }
                    .accessibilityIdentifier(sidebarNavIdentifier(for: item))
                }
            }
            .padding(.horizontal, 10)
            .padding(.bottom, 2)
        }
    }

    @ViewBuilder
    private func sidebarDeviceRow(for host: Host) -> some View {
        let hostSession = store.terminalSessions.first(where: { $0.host.id == host.id })
        let isTerminalFocused = isShowingTerminal && store.fullScreenTerminalSession?.host.id == host.id
        let isDetailFocused = !isShowingTerminal && nav.inspectingHostId == host.id
        QuickDeviceRow(
            host: host,
            snapshot: store.snapshots[host.id],
            isSelected: isTerminalFocused || isDetailFocused,
            hasActiveTerminal: hostSession != nil,
            mergeTargets: store.hosts.filter { $0.id != host.id },
            onInspect: {
                if isShowingTerminal, let active = hostSession {
                    store.selectFullScreenTerminalSession(active.id)
                } else {
                    store.fullScreenTerminalSessionId = nil
                    nav.openInspector(for: host, tab: nav.hostDetailTab)
                }
            },
            onConnect: {
                Task { await store.launchTerminal(for: host, workingDir: host.profile.work_dir) }
            },
            onExternalConnect: {
                Task { await store.launchExternalTerminal(for: host, workingDir: host.profile.work_dir) }
            },
            onMergeInto: { target in
                Task { await store.mergeHosts(target: target, source: host) }
            }
        )
    }

    private var workspaceHeader: some View {
        HStack(alignment: .center, spacing: 10) {
            if collapsedHeaderLeadingInset > 0 {
                Spacer().frame(width: collapsedHeaderLeadingInset)
            }

            HStack(alignment: .firstTextBaseline, spacing: 10) {
                Text(nav.activeSection.title)
                    .font(.system(size: 15.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .fixedSize()

                Text(sectionSubtitle)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(1)
            }

            Spacer()

            HStack(spacing: 6) {
                if nav.activeSection == .status && !store.hosts.isEmpty {
                    HStack(spacing: 2) {
                        ForEach(HostsDisplayMode.allCases) { mode in
                            let active = store.hostsDisplayMode == mode
                            Button {
                                withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                                    store.hostsDisplayMode = mode
                                }
                            } label: {
                                Image(systemName: mode == .card ? "square.grid.2x2" : "list.bullet")
                                    .font(.system(size: 11.5, weight: active ? .semibold : .regular))
                                    .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textTertiary)
                                    .frame(width: 26, height: 22)
                                    .background(
                                        active ? PorticoTheme.cardBg : Color.clear,
                                        in: RoundedRectangle(cornerRadius: 5, style: .continuous)
                                    )
                                    .contentShape(RoundedRectangle(cornerRadius: 5, style: .continuous))
                            }
                            .buttonStyle(.plain)
                            .focusEffectDisabled()
                            .help(mode == .card ? "状态卡片视图" : "紧凑列表视图")
                            .accessibilityIdentifier(mode == .card ? "portico-display-card" : "portico-display-list")
                        }
                    }
                    .padding(2)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 7, style: .continuous)
                            .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                    )
                    .padding(.trailing, 4)

                    GhostTitlebarIconButton(
                        systemName: "square.and.arrow.down",
                        helpText: "无损导入 ~/.ssh/config"
                    ) {
                        Task { await store.importDefaultSshConfig() }
                    }
                }

                GhostTitlebarIconButton(
                    systemName: "arrow.clockwise",
                    helpText: "刷新全部主机状态 (⌘R)",
                    isSpinning: store.isProbingAll
                ) {
                    Task { await store.probeAllHosts() }
                }
                .accessibilityIdentifier("portico-btn-refresh")
                .keyboardShortcut("r", modifiers: [.command])

                GhostTitlebarIconButton(
                    systemName: "macwindow.badge.plus",
                    helpText: "新建 Portico 窗口 (⌘N)"
                ) {
                    openWindow(
                        id: "portico-window",
                        value: PorticoWindowRequest(section: nav.activeSection)
                    )
                }
                .accessibilityIdentifier("portico-btn-new-window")

                GhostTitlebarIconButton(
                    systemName: "plus",
                    helpText: "添加主机 (⇧⌘N)"
                ) {
                    store.showAddHostSheet = true
                }
                .accessibilityIdentifier("portico-btn-add-host")
                .keyboardShortcut("n", modifiers: [.command, .shift])
            }
        }
        .padding(.leading, collapsedHeaderLeadingInset > 0 ? 12 : 22)
        .padding(.trailing, 14)
        .frame(height: 46)
        .background(TitlebarDragArea())
        .accessibilityIdentifier("portico-workspace-header")
    }

    private func sidebarNavIdentifier(for section: SidebarSection) -> String {
        switch section {
        case .status: return "portico-nav-status"
        case .containers: return "portico-nav-containers"
        case .snippets: return "portico-nav-snippets"
        case .ai: return "portico-nav-ai"
        case .keys: return "portico-nav-keys"
        case .settings: return "portico-nav-settings"
        }
    }

    private var sectionSubtitle: String {
        switch nav.activeSection {
        case .status:
            return store.hosts.isEmpty ? "实时设备状态与连接入口" : "\(store.onlineHostCount)/\(store.hosts.count) 在线"
        case .containers:
            return "跨主机 Docker 聚合视图"
        case .snippets:
            return "原子指令与组合编排"
        case .ai:
            return "省 Token MCP / CLI 与桌面安全审批"
        case .keys:
            return "Argon2id + XChaCha20-Poly1305 本地加密"
        case .settings:
            return "原生内嵌终端与本地守护进程"
        }
    }

    @ViewBuilder
    private var activeContent: some View {
        switch nav.activeSection {
        case .status:
            StatusGridView(store: store, nav: nav)
        case .containers:
            ContainersView(store: store)
        case .keys:
            VaultView(store: store)
        case .settings:
            SettingsView(store: store)
        case .snippets:
            AiCommandsRegistryView(store: store)
        case .ai:
            AiActivitySheet(store: store, isEmbeddedPage: true)
        }
    }
}

private struct SidebarRowButton: View {
    let title: String
    let symbol: String
    let isSelected: Bool
    let badge: String?
    let dotColor: Color?
    let action: () -> Void
    @State private var isHovered = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 10) {
                Image(systemName: symbol)
                    .font(.system(size: 13.5, weight: .regular))
                    .frame(width: 18, alignment: .center)
                    .foregroundStyle(isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)

                Text(title)
                    .font(.system(size: 13, weight: isSelected ? .medium : .regular))
                    .foregroundStyle(isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)

                Spacer(minLength: 4)

                if let badge {
                    Text(badge)
                        .font(.system(size: 10, weight: .medium, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(PorticoTheme.navHover, in: Capsule())
                }

                if let dotColor {
                    Circle()
                        .fill(dotColor)
                        .frame(width: 6, height: 6)
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 7)
            .background(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .fill(isSelected ? PorticoTheme.navActive : (isHovered ? PorticoTheme.navHover : Color.clear))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
    }
}

private struct SidebarSessionRow: View {
    @ObservedObject var session: TerminalSession
    let isSelected: Bool
    let onSelect: () -> Void
    let onClose: () -> Void
    @State private var isHovered = false

    private var dotColor: Color {
        switch session.state {
        case .running: return PorticoTheme.healthy
        case .connecting: return PorticoTheme.textTertiary
        case .exited, .failed: return PorticoTheme.warn
        }
    }

    var body: some View {
        Button(action: onSelect) {
            HStack(spacing: 7) {
                Image(systemName: "apple.terminal")
                    .font(.system(size: 11.5))
                    .foregroundStyle(isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)

                Text(session.title)
                    .font(.system(size: 12.5, weight: isSelected ? .medium : .regular))
                    .foregroundStyle(isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                    .lineLimit(1)

                Spacer(minLength: 4)

                if isHovered {
                    Button(action: onClose) {
                        Image(systemName: "xmark")
                            .font(.system(size: 9, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(width: 16, height: 16)
                    }
                    .buttonStyle(.plain)
                } else {
                    Circle()
                        .fill(dotColor)
                        .frame(width: 6, height: 6)
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            .background(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .fill(isSelected ? PorticoTheme.navActive : (isHovered ? PorticoTheme.navHover : Color.clear))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
    }
}

private struct QuickDeviceRow: View {
    let host: Host
    let snapshot: HostSnapshot?
    let isSelected: Bool
    var hasActiveTerminal: Bool = false
    var mergeTargets: [Host] = []
    let onInspect: () -> Void
    let onConnect: () -> Void
    let onExternalConnect: () -> Void
    var onMergeInto: ((Host) -> Void)? = nil
    @State private var isHovered = false

    private var online: Bool {
        guard let snap = snapshot else { return false }
        return snap.reachable && snap.error == nil
    }

    var body: some View {
        Button(action: onInspect) {
            HStack(spacing: 7) {
                let osKind = DetectedOsKind.detect(host: host, snapshot: snapshot)
                OsBadgeIcon(kind: osKind, size: 12, monochrome: true)
                    .opacity(online ? (isSelected ? 0.95 : 0.72) : 0.45)

                Text(host.name)
                    .font(.system(size: 12.5, weight: isSelected ? .medium : .regular))
                    .foregroundStyle(
                        online
                            ? (isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                            : PorticoTheme.textTertiary
                    )
                    .lineLimit(1)

                if hasActiveTerminal {
                    Circle()
                        .fill(PorticoTheme.healthy)
                        .frame(width: 5.5, height: 5.5)
                        .help("终端会话运行中")
                }

                Spacer(minLength: 4)

                if isHovered && online {
                    Button(action: onConnect) {
                        Image(systemName: "apple.terminal")
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(width: 20, height: 18)
                            .background(PorticoTheme.navHover, in: RoundedRectangle(cornerRadius: 4, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .help("打开内嵌终端")
                } else if let rtt = snapshot?.active_endpoint?.rtt_ms, online {
                    Text("\(rtt)ms")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                } else if snapshot != nil && !online {
                    Text(snapshot?.auth_guidance != nil ? "待认证" : "离线")
                        .font(.system(size: 10.5))
                        .foregroundStyle(
                            snapshot?.auth_guidance != nil
                                ? PorticoTheme.warn
                                : PorticoTheme.textTertiary.opacity(0.65)
                        )
                }
            }
            .padding(.horizontal, 9)
            .padding(.vertical, 5.5)
            .opacity(online || isSelected ? 1.0 : 0.72)
            .background(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .fill(isSelected ? PorticoTheme.navActive : (isHovered ? PorticoTheme.navHover : Color.clear))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
        .nativeContextMenu {
            HostContextMenuBuilder.entries(
                onConnect: onConnect,
                onExternalConnect: onExternalConnect,
                onSelect: onInspect,
                mergeTargets: mergeTargets,
                onMergeInto: onMergeInto
            )
        }
    }
}

private struct MainWindowAccessorView: NSViewRepresentable {
    let onWindow: (NSWindow?) -> Void

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        DispatchQueue.main.async { [weak view] in
            onWindow(view?.window)
        }
        return view
    }

    func updateNSView(_ nsView: NSView, context: Context) {
        if let w = nsView.window {
            DispatchQueue.main.async {
                onWindow(w)
            }
        }
    }
}
