import AppKit
import SwiftUI

final class AppDelegate: NSObject, NSApplicationDelegate {
    var onTerminate: (() -> Void)?
    var runningTerminalCountProvider: (() -> Int)?
    weak var mainWindow: NSWindow?
    private weak var store: AppStore?
    private weak var primaryNav: WindowNavigationState?
    private var isUnregisteringWatcherForQuit = false
    private var hasUnregisteredWatcherForQuit = false
    let launchesAgentOnly = PorticoLaunchMode.isAgentOnly()

    func bind(store: AppStore, primaryNav: WindowNavigationState) {
        self.store = store
        self.primaryNav = primaryNav
    }

    func applicationWillFinishLaunching(_ notification: Notification) {
        if launchesAgentOnly {
            NSApplication.shared.setActivationPolicy(.accessory)
        }
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        ClientLogger.shared.info(
            "lifecycle",
            "app.launch",
            detail: "mode=\(launchesAgentOnly ? "agent-only" : "normal")"
        )
        PorticoAppIconLoader.applyIfNeeded()
        if let store {
            MainActor.assumeIsolated {
                configureAgentAndLifecycle(for: store)
            }
        }
        if launchesAgentOnly {
            NSApplication.shared.setActivationPolicy(.accessory)
            if let store {
                Task { @MainActor in
                    await store.bootstrapAgentOnly()
                    MenuBarAgentController.shared.refreshStatusSnapshot()
                }
            }
        } else {
            NSApplication.shared.setActivationPolicy(.regular)
            NSApplication.shared.activate()
        }
    }

    @MainActor
    func configureAgentAndLifecycle(for store: AppStore) {
        store.mainWindowProvider = { [weak self] in
            self?.mainWindow
        }
        runningTerminalCountProvider = {
            MainActor.assumeIsolated {
                store.runningTerminalCount
            }
        }
        onTerminate = {
            MainActor.assumeIsolated {
                store.stopWatcherHeartbeatLoop()
                GlobalHotkeyManager.shared.unregister()
                store.terminateAllTerminalSessions()
                store.terminateAllPortForwards()
            }
        }
        MenuBarAgentController.shared.configure(
            store: store,
            agentOnly: launchesAgentOnly,
            openWorkbench: { [weak self] in
                self?.showOrCreateMainWindow()
            },
            hideWorkbench: { [weak self] in
                ClientLogger.shared.info("lifecycle", "window.hide", detail: "trigger=menubar_accessory")
                MenuBarAgentController.shared.enterAccessoryMode(hiding: self?.mainWindow)
            }
        )
        // Bind the floating approval / 2FA HUD controller at startup so incoming KBI challenges
        // auto-surface in both headed and `--agent-only` (.accessory) modes before any approval arrives.
        AiApprovalWindowController.shared.bind(store: store)
    }

    @MainActor
    func showOrCreateMainWindow() {
        if let existing = mainWindow ?? NSApp.windows.first(where: { $0.canBecomeKey && !($0 is NSPanel) }) {
            ClientLogger.shared.info("lifecycle", "window.open", detail: "reused=true")
            mainWindow = existing
            if existing.isMiniaturized {
                existing.deminiaturize(nil)
            }
            existing.makeKeyAndOrderFront(nil)
            return
        }
        guard let store, let primaryNav else { return }
        ClientLogger.shared.info("lifecycle", "window.open", detail: "reused=false")
        let rootView = MainView(store: store, nav: primaryNav)
            .preferredColorScheme(store.appearanceMode.colorScheme)
            .background(
                NornWindowConfigurator(hideOnClosePreference: true) { [weak self] window in
                    self?.mainWindow = window
                }
            )
            .frame(minWidth: 940, minHeight: 600)
        let hosting = NSHostingController(rootView: rootView)
        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 1180, height: 740),
            styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        window.title = "Portico"
        window.contentViewController = hosting
        window.isReleasedWhenClosed = false
        window.center()
        mainWindow = window
        window.makeKeyAndOrderFront(nil)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        if launchesAgentOnly {
            return false
        }
        let hideOnClose = UserDefaults.standard.object(forKey: "portico.hideWindowOnClose") as? Bool ?? true
        return !hideOnClose
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag {
            MainActor.assumeIsolated {
                MenuBarAgentController.shared.openFullWorkbench()
            }
        }
        return true
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        if hasUnregisteredWatcherForQuit {
            return .terminateNow
        }
        if isUnregisteringWatcherForQuit {
            return .terminateLater
        }

        let running = runningTerminalCountProvider?() ?? 0
        if running > 0 {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "当前有 \(running) 个 SSH 终端正在运行"
            alert.informativeText = "退出 Portico 将断开所有活跃终端会话。如果只是想暂时收起界面，可以选择隐藏窗口（Shift+Esc 或点击左上角关闭按钮），后台终端将继续运行。"
            alert.addButton(withTitle: "取消")
            alert.addButton(withTitle: "仅隐藏窗口")
            alert.addButton(withTitle: "退出并断开")

            switch alert.runModal() {
            case .alertSecondButtonReturn:
                (mainWindow ?? NSApp.keyWindow)?.orderOut(nil)
                return .terminateCancel
            case .alertThirdButtonReturn:
                break
            default:
                return .terminateCancel
            }
        }

        let isRunningTests = ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
        guard !isRunningTests, let store else {
            return .terminateNow
        }

        // Stop heartbeats synchronously so no late tick re-registers the watcher after unregister.
        MainActor.assumeIsolated {
            store.stopWatcherHeartbeatLoop()
        }

        isUnregisteringWatcherForQuit = true
        let finishQuit: @MainActor () -> Void = { [weak self] in
            guard let self, !self.hasUnregisteredWatcherForQuit else { return }
            self.hasUnregisteredWatcherForQuit = true
            self.isUnregisteringWatcherForQuit = false
            NSApp.reply(toApplicationShouldTerminate: true)
        }

        // Bounded unregister (400ms max) so porticod drops the watcher immediately on quit
        // without blocking shutdown if the daemon is unreachable.
        Task { @MainActor in
            await store.unregisterWatcher()
            finishQuit()
        }
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 400_000_000)
            finishQuit()
        }
        return .terminateLater
    }

    func applicationWillTerminate(_ notification: Notification) {
        ClientLogger.shared.info("lifecycle", "app.terminate")
        onTerminate?()
        ClientLogger.shared.flush()
    }
}

/// Native NSVisualEffectView (.sidebar, .behindWindow) matching Norn's macOS vibrancy base.
/// Configured once in `makeNSView` so SwiftUI state updates never invalidate the backdrop texture cache.
struct NativeSidebarVibrancy: NSViewRepresentable {
    func makeNSView(context: Context) -> NSVisualEffectView {
        let view = NSVisualEffectView()
        view.material = .sidebar
        view.blendingMode = .behindWindow
        view.state = .followsWindowActiveState
        return view
    }

    func updateNSView(_ nsView: NSVisualEffectView, context: Context) {}
}

/// Interactive 44pt macOS titlebar background region:
/// - Single-click drag moves the window natively (`performDrag`).
/// - Double-click toggles window zoom/maximize (or minimizes if the user configured
///   System Settings → Desktop & Dock → Double-click window's title bar to Minimize).
struct TitlebarDragArea: NSViewRepresentable {
    func makeNSView(context: Context) -> TitlebarDragNSView {
        TitlebarDragNSView()
    }

    func updateNSView(_ nsView: TitlebarDragNSView, context: Context) {}

    final class TitlebarDragNSView: NSView {
        private var pendingDragEvent: NSEvent?

        override var mouseDownCanMoveWindow: Bool { false }

        override func mouseDown(with event: NSEvent) {
            guard let window else { return }
            if event.clickCount == 2 {
                pendingDragEvent = nil
                let action = UserDefaults.standard.string(forKey: "AppleActionOnDoubleClick")
                if action == "Minimize" {
                    window.miniaturize(nil)
                } else {
                    window.zoom(nil)
                }
            } else {
                pendingDragEvent = event
            }
        }

        override func mouseDragged(with event: NSEvent) {
            guard let window, let down = pendingDragEvent else { return }
            pendingDragEvent = nil
            window.performDrag(with: down)
        }

        override func mouseUp(with event: NSEvent) {
            pendingDragEvent = nil
        }
    }
}

/// Configures a transparent full-size macOS window matching Norn's traffic-light geometry
/// (x = 16, center Y = 22 inside a 44pt overlay titlebar) while restricting the native
/// titlebar hit region strictly to the leading 76pt traffic-light zone.
struct NornWindowConfigurator: NSViewRepresentable {
    var hideOnClosePreference: Bool = true
    var onWindowAttached: ((NSWindow) -> Void)? = nil

    func makeCoordinator() -> Coordinator {
        Coordinator(hideOnClosePreference: hideOnClosePreference, onWindowAttached: onWindowAttached)
    }

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        DispatchQueue.main.async {
            if let window = view.window {
                context.coordinator.attach(to: window)
            }
        }
        return view
    }

    func updateNSView(_ nsView: NSView, context: Context) {
        // Attach once per window; NSWindow resize/fullscreen notifications keep traffic lights aligned
        // without mutating AppKit titlebar frames on every SwiftUI state redraw.
        context.coordinator.onWindowAttached = onWindowAttached
        if context.coordinator.needsAttach, let window = nsView.window {
            DispatchQueue.main.async {
                context.coordinator.attach(to: window)
            }
        }
    }

    final class Coordinator: NSObject, NSWindowDelegate {
        private weak var configuredWindow: NSWindow?
        private var observers: [NSObjectProtocol] = []
        let hideOnClosePreference: Bool
        var onWindowAttached: ((NSWindow) -> Void)?

        init(hideOnClosePreference: Bool, onWindowAttached: ((NSWindow) -> Void)?) {
            self.hideOnClosePreference = hideOnClosePreference
            self.onWindowAttached = onWindowAttached
        }

        var needsAttach: Bool { configuredWindow == nil }

        func attach(to window: NSWindow) {
            guard configuredWindow !== window else { return }
            configuredWindow = window
            onWindowAttached?(window)

            window.isOpaque = false
            window.backgroundColor = .clear
            window.titlebarAppearsTransparent = true
            window.titleVisibility = .hidden
            window.styleMask.insert(.fullSizeContentView)
            // Keep content drags (like the bottom terminal resize handle) strictly inside content;
            // window dragging & double-click zoom are handled exclusively by `TitlebarDragArea`.
            window.isMovableByWindowBackground = false
            window.toolbar = nil
            window.delegate = self

            layoutTrafficLights(in: window)
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.06) { [weak self, weak window] in
                if let window { self?.layoutTrafficLights(in: window) }
            }

            let nc = NotificationCenter.default
            observers.forEach { nc.removeObserver($0) }
            let names: [Notification.Name] = [
                NSWindow.didResizeNotification,
                NSWindow.didBecomeKeyNotification,
                NSWindow.didEndLiveResizeNotification,
                NSWindow.didExitFullScreenNotification
            ]
            observers = names.map { name in
                nc.addObserver(forName: name, object: window, queue: .main) { [weak self, weak window] _ in
                    if let window {
                        DispatchQueue.main.async {
                            self?.layoutTrafficLights(in: window)
                        }
                    }
                }
            }
        }

        /// Decouple window close from terminal session lifetime when `hideWindowOnClose` is enabled
        /// on the primary window (secondary multi-windows close normally).
        func windowShouldClose(_ sender: NSWindow) -> Bool {
            guard hideOnClosePreference else { return true }
            let hideOnClose = UserDefaults.standard.object(forKey: "portico.hideWindowOnClose") as? Bool ?? true
            if hideOnClose {
                ClientLogger.shared.info("lifecycle", "window.hide", detail: "trigger=close_button")
                sender.orderOut(nil)
                MainActor.assumeIsolated {
                    MenuBarAgentController.shared.syncActivationPolicyAfterWindowChange(excluding: sender)
                }
                return false
            }
            return true
        }

        func windowWillClose(_ notification: Notification) {
            guard let closingWindow = notification.object as? NSWindow else { return }
            let hideOnClose = UserDefaults.standard.object(forKey: "portico.hideWindowOnClose") as? Bool ?? true
            if hideOnClose || PorticoLaunchMode.isAgentOnly() {
                MainActor.assumeIsolated {
                    MenuBarAgentController.shared.syncActivationPolicyAfterWindowChange(excluding: closingWindow)
                }
            }
        }

        private func layoutTrafficLights(in window: NSWindow) {
            guard
                let close = window.standardWindowButton(.closeButton),
                let mini = window.standardWindowButton(.miniaturizeButton),
                let zoom = window.standardWindowButton(.zoomButton),
                let titlebar = close.superview
            else { return }

            let titlebarHeight: CGFloat = 44
            let trafficZoneWidth: CGFloat = 76

            if let container = titlebar.superview, let frameView = container.superview {
                let containerY = frameView.isFlipped
                    ? 0
                    : frameView.bounds.height - titlebarHeight
                container.frame = NSRect(x: 0, y: containerY, width: trafficZoneWidth, height: titlebarHeight)
                titlebar.frame = container.bounds
            }

            let buttons = [close, mini, zoom]
            let btnH = close.frame.height
            let startX: CGFloat = 16
            let spacing: CGFloat = 20
            let centerFromTop: CGFloat = 22

            let targetY = titlebar.isFlipped
                ? (centerFromTop - btnH / 2)
                : (titlebar.bounds.height - centerFromTop - btnH / 2)

            for (index, btn) in buttons.enumerated() {
                var origin = btn.frame.origin
                origin.x = startX + CGFloat(index) * spacing
                origin.y = max(4, targetY)
                btn.setFrameOrigin(origin)
            }
        }

        deinit {
            observers.forEach { NotificationCenter.default.removeObserver($0) }
        }
    }
}

@main
struct PorticoApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @StateObject private var store: AppStore
    @StateObject private var primaryNav: WindowNavigationState
    private let launchesAgentOnly = PorticoLaunchMode.isAgentOnly()

    init() {
        let sharedStore = AppStore()
        let nav = WindowNavigationState(isPrimaryWindow: true)
        _store = StateObject(wrappedValue: sharedStore)
        _primaryNav = StateObject(wrappedValue: nav)
        // Configure local structured diagnostics & crash capture before any lifecycle or IPC call.
        ClientLogger.shared.configure(dataDir: sharedStore.client.dataDir)
        let isRunningTests = ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
        if !isRunningTests {
            ClientLogger.shared.installCrashHandlers()
        }
        ClientLogger.shared.recordEnvironmentSnapshot()
        // Hand store/nav references to AppDelegate before applicationDidFinishLaunching runs
        // so `--agent-only` launches can bootstrap daemon polling and menu bar state without a window.
        appDelegate.bind(store: sharedStore, primaryNav: nav)
    }

    var body: some Scene {
        WindowGroup("Portico", id: "portico-main") {
            MainView(store: store, nav: primaryNav)
                .preferredColorScheme(store.appearanceMode.colorScheme)
                .background(
                    NornWindowConfigurator(hideOnClosePreference: true) { window in
                        appDelegate.mainWindow = window
                    }
                )
                .frame(minWidth: 940, minHeight: 600)
                .onAppear {
                    appDelegate.bind(store: store, primaryNav: primaryNav)
                    appDelegate.configureAgentAndLifecycle(for: store)
                    store.applyAppearanceAndTerminalTheme()
                    store.syncGlobalHotkey()
                    store.installSystemObserversIfNeeded()
                    store.startWatcherHeartbeatLoop(kind: "macos-menubar", ttlSecs: 15)
                    Task { await store.refreshSecurityPolicySnapshot() }
                }
        }
        .windowStyle(.hiddenTitleBar)
        .defaultSize(width: 1180, height: 740)
        .defaultLaunchBehavior(launchesAgentOnly ? .suppressed : .presented)
        .commands {
            PorticoWindowCommands(store: store, primaryNav: primaryNav)
        }

        // Independent full-featured Portico windows opened via `⌘N` or "在新窗口中打开"
        WindowGroup("Portico", id: "portico-window", for: PorticoWindowRequest.self) { $request in
            PorticoSecondaryWindowRoot(store: store, initialRequest: request)
                .preferredColorScheme(store.appearanceMode.colorScheme)
                .background(NornWindowConfigurator(hideOnClosePreference: false))
                .frame(minWidth: 900, minHeight: 580)
        }
        .windowStyle(.hiddenTitleBar)
        .defaultSize(width: 1120, height: 720)
        .defaultLaunchBehavior(.suppressed)
    }
}

private struct PorticoSecondaryWindowRoot: View {
    @ObservedObject var store: AppStore
    @StateObject private var nav: WindowNavigationState

    init(store: AppStore, initialRequest: PorticoWindowRequest?) {
        self.store = store
        _nav = StateObject(wrappedValue: WindowNavigationState(isPrimaryWindow: false, request: initialRequest))
    }

    var body: some View {
        MainView(store: store, nav: nav)
    }
}

private struct PorticoWindowCommands: Commands {
    @ObservedObject var store: AppStore
    @ObservedObject var primaryNav: WindowNavigationState
    @Environment(\.openWindow) private var openWindow

    var body: some Commands {
        CommandGroup(replacing: .newItem) {
            Button("新建窗口") {
                openWindow(
                    id: "portico-window",
                    value: PorticoWindowRequest(section: .status)
                )
            }
            .keyboardShortcut("n", modifiers: [.command])

            Button("添加主机…") {
                store.showAddHostSheet = true
            }
            .keyboardShortcut("n", modifiers: [.command, .shift])
        }
    }
}
