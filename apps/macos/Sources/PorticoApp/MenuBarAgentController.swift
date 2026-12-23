import AppKit
import Combine
import Foundation

/// Resolves launch-mode flags for headed workbench vs headless menu bar companion (`--agent-only`).
enum PorticoLaunchMode {
    static let agentOnlyFlag = "--agent-only"

    static func isAgentOnly(arguments: [String] = CommandLine.arguments) -> Bool {
        arguments.contains(agentOnlyFlag)
    }

    static func activationPolicy(
        agentOnly: Bool,
        hasVisibleWorkbenchWindow: Bool
    ) -> NSApplication.ActivationPolicy {
        if hasVisibleWorkbenchWindow && !agentOnly {
            return .regular
        }
        if hasVisibleWorkbenchWindow {
            return .regular
        }
        return .accessory
    }
}

/// Pure, unit-testable menu descriptor rendered into the native `NSStatusItem` `NSMenu`.
struct MenuBarMenuSnapshot: Equatable, Sendable {
    let statusBarSymbol: String
    let statusBarTitle: String
    let modeHeader: String
    let onlineHostsLine: String
    let pendingApprovalsLine: String
    let pendingKbiLine: String?
    let activeJitLine: String
    let revokeAllJitTitle: String
    let openApprovalsEnabled: Bool
    let openWorkbenchTitle: String
    let switchToMenuBarOnlyTitle: String
    let quitTitle: String

    static func build(from summary: MenuBarStatusSummary) -> MenuBarMenuSnapshot {
        MenuBarMenuSnapshot(
            statusBarSymbol: summary.statusBarSymbol,
            statusBarTitle: summary.statusBarTitle,
            modeHeader: summary.modeHeaderText,
            onlineHostsLine: summary.onlineHostsText,
            pendingApprovalsLine: summary.pendingApprovalsText,
            pendingKbiLine: summary.pendingKbiCount > 0 ? summary.pendingKbiText : nil,
            activeJitLine: summary.activeJitText,
            revokeAllJitTitle: summary.revokeAllJitText,
            openApprovalsEnabled: summary.pendingApprovalCount > 0,
            openWorkbenchTitle: "打开完整工作台",
            switchToMenuBarOnlyTitle: "隐藏窗口（仅保留菜单栏）",
            quitTitle: "退出 Portico"
        )
    }
}

/// Native macOS `NSStatusItem` menu bar companion supporting `.accessory` headless mode.
///
/// Behaviors:
/// - Launched with `--agent-only`: stays in `.accessory` (no Dock icon, no main window).
/// - Closing the main workbench window (with `hideWindowOnClose` enabled): transitions cleanly to `.accessory`.
/// - Menu shows live online host count, pending approvals, pending 2FA challenges, active JIT count,
///   a one-click emergency revoke-all-JIT kill switch, and one-click open full workbench.
@MainActor
final class MenuBarAgentController: NSObject, NSMenuDelegate {
    static let shared = MenuBarAgentController()

    private var statusItem: NSStatusItem?
    private var statusMenu: NSMenu?
    private weak var boundStore: AppStore?
    private var openWorkbenchHandler: (() -> Void)?
    private var hideWorkbenchHandler: (() -> Void)?
    private var cancellables: Set<AnyCancellable> = []
    private var menuRefreshTask: Task<Void, Never>?
    private var windowObserver: NSObjectProtocol?
    private var hasAppliedStatusItemOnce = false
    private(set) var currentActivationPolicy: NSApplication.ActivationPolicy = .regular
    private(set) var latestSnapshot: MenuBarMenuSnapshot = .build(
        from: MenuBarStatusSummary(
            onlineHostCount: 0,
            totalHostCount: 0,
            pendingApprovalCount: 0,
            pendingKbiCount: 0,
            activeJitCount: 0,
            activeWatcherCount: 0,
            isAgentOnlyMode: false
        )
    )

    private var isRunningTests: Bool {
        ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
    }

    private override init() {
        super.init()
    }

    func configure(
        store: AppStore,
        agentOnly: Bool,
        openWorkbench: @escaping () -> Void,
        hideWorkbench: @escaping () -> Void
    ) {
        boundStore = store
        openWorkbenchHandler = openWorkbench
        hideWorkbenchHandler = hideWorkbench
        store.securityPolicyState.isAgentOnlyMode = agentOnly

        guard !isRunningTests else {
            refreshStatusSnapshot()
            return
        }

        ensureStatusItemInstalled()
        bindStoreObservers(store)
        installWindowVisibilityObserver()

        if agentOnly {
            setActivationPolicy(.accessory)
        } else {
            setActivationPolicy(.regular)
        }
        refreshStatusSnapshot()
    }

    func refreshStatusSnapshot(force: Bool = false) {
        let summary = boundStore?.makeMenuBarStatusSummary() ?? MenuBarStatusSummary(
            onlineHostCount: 0,
            totalHostCount: 0,
            pendingApprovalCount: 0,
            pendingKbiCount: 0,
            activeJitCount: 0,
            activeWatcherCount: 0,
            isAgentOnlyMode: false
        )
        let snapshot = MenuBarMenuSnapshot.build(from: summary)
        let changed = snapshot != latestSnapshot
        latestSnapshot = snapshot

        guard !isRunningTests else { return }
        guard force || !hasAppliedStatusItemOnce || changed else { return }
        hasAppliedStatusItemOnce = true
        applyStatusItemButton(snapshot)
        rebuildMenu(snapshot)
    }

    func enterAccessoryMode(hiding targetWindow: NSWindow? = nil) {
        boundStore?.securityPolicyState.isAgentOnlyMode = true
        guard !isRunningTests else {
            currentActivationPolicy = .accessory
            refreshStatusSnapshot()
            return
        }
        if let targetWindow {
            targetWindow.orderOut(nil)
        } else {
            for window in NSApp.windows where !(window is NSPanel) && window.isVisible {
                window.orderOut(nil)
            }
        }
        setActivationPolicy(.accessory)
        refreshStatusSnapshot()
    }

    func syncActivationPolicyAfterWindowChange(excluding closingWindow: NSWindow? = nil) {
        guard !isRunningTests else { return }
        let hasOtherVisibleWorkbench = NSApp.windows.contains { window in
            window !== closingWindow
                && window.isVisible
                && !(window is NSPanel)
                && window.canBecomeKey
        }
        if hasOtherVisibleWorkbench {
            boundStore?.securityPolicyState.isAgentOnlyMode = false
            setActivationPolicy(.regular)
        } else {
            boundStore?.securityPolicyState.isAgentOnlyMode = true
            setActivationPolicy(.accessory)
        }
        refreshStatusSnapshot()
    }

    func openFullWorkbench() {
        boundStore?.securityPolicyState.isAgentOnlyMode = false
        guard !isRunningTests else {
            currentActivationPolicy = .regular
            refreshStatusSnapshot()
            return
        }
        setActivationPolicy(.regular)
        openWorkbenchHandler?()
        NSApp.unhide(nil)
        NSApp.activate(ignoringOtherApps: true)
        if let store = boundStore {
            Task { await store.refreshSecurityPolicySnapshot() }
        }
        refreshStatusSnapshot()
    }

    // MARK: - NSMenuDelegate

    func menuNeedsUpdate(_ menu: NSMenu) {
        refreshStatusSnapshot()
        guard let store = boundStore else { return }
        menuRefreshTask?.cancel()
        menuRefreshTask = Task { @MainActor [weak self, weak store] in
            guard let store else { return }
            await store.refreshMenuBarLiveState()
            guard !Task.isCancelled else { return }
            self?.refreshStatusSnapshot()
        }
    }

    // MARK: - Menu Actions

    @objc private func handleOpenApprovals() {
        boundStore?.openPendingApprovalSheet()
    }

    @objc private func handleRevokeAllJit() {
        guard let store = boundStore else { return }
        Task {
            _ = await store.revokeAllJitGrants()
            self.refreshStatusSnapshot()
        }
    }

    @objc private func handleOpenWorkbench() {
        openFullWorkbench()
    }

    @objc private func handleSwitchToAccessory() {
        if let hideWorkbenchHandler {
            hideWorkbenchHandler()
        } else {
            enterAccessoryMode()
        }
    }

    @objc private func handleQuit() {
        NSApp.terminate(nil)
    }

    // MARK: - Internal AppKit Setup

    private func setActivationPolicy(_ policy: NSApplication.ActivationPolicy) {
        currentActivationPolicy = policy
        if NSApplication.shared.activationPolicy() != policy {
            NSApplication.shared.setActivationPolicy(policy)
        }
    }

    private func ensureStatusItemInstalled() {
        if statusItem != nil { return }
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        let menu = NSMenu()
        menu.delegate = self
        item.menu = menu
        statusItem = item
        statusMenu = menu
    }

    private func applyStatusItemButton(_ snapshot: MenuBarMenuSnapshot) {
        guard let button = statusItem?.button else { return }
        let image = NSImage(systemSymbolName: snapshot.statusBarSymbol, accessibilityDescription: "Portico")
        image?.isTemplate = true
        button.image = image
        button.imagePosition = snapshot.statusBarTitle.isEmpty ? .imageOnly : .imageLeading
        button.title = snapshot.statusBarTitle
    }

    private func rebuildMenu(_ snapshot: MenuBarMenuSnapshot) {
        guard let menu = statusMenu else { return }
        menu.removeAllItems()

        let header = NSMenuItem(title: snapshot.modeHeader, action: nil, keyEquivalent: "")
        header.isEnabled = false
        menu.addItem(header)
        menu.addItem(.separator())

        let hostsItem = NSMenuItem(title: snapshot.onlineHostsLine, action: nil, keyEquivalent: "")
        hostsItem.isEnabled = false
        menu.addItem(hostsItem)

        let approvalsItem = NSMenuItem(
            title: snapshot.pendingApprovalsLine,
            action: snapshot.openApprovalsEnabled ? #selector(handleOpenApprovals) : nil,
            keyEquivalent: ""
        )
        approvalsItem.target = self
        approvalsItem.isEnabled = snapshot.openApprovalsEnabled
        menu.addItem(approvalsItem)

        if let kbiLine = snapshot.pendingKbiLine {
            let kbiItem = NSMenuItem(title: kbiLine, action: nil, keyEquivalent: "")
            kbiItem.isEnabled = false
            menu.addItem(kbiItem)
        }

        let jitItem = NSMenuItem(title: snapshot.activeJitLine, action: nil, keyEquivalent: "")
        jitItem.isEnabled = false
        menu.addItem(jitItem)

        let revokeItem = NSMenuItem(
            title: snapshot.revokeAllJitTitle,
            action: #selector(handleRevokeAllJit),
            keyEquivalent: ""
        )
        revokeItem.target = self
        revokeItem.isEnabled = true
        menu.addItem(revokeItem)

        menu.addItem(.separator())

        let openItem = NSMenuItem(
            title: snapshot.openWorkbenchTitle,
            action: #selector(handleOpenWorkbench),
            keyEquivalent: "o"
        )
        openItem.target = self
        menu.addItem(openItem)

        let hideItem = NSMenuItem(
            title: snapshot.switchToMenuBarOnlyTitle,
            action: #selector(handleSwitchToAccessory),
            keyEquivalent: ""
        )
        hideItem.target = self
        menu.addItem(hideItem)

        menu.addItem(.separator())

        let quitItem = NSMenuItem(
            title: snapshot.quitTitle,
            action: #selector(handleQuit),
            keyEquivalent: "q"
        )
        quitItem.target = self
        menu.addItem(quitItem)
    }

    private func bindStoreObservers(_ store: AppStore) {
        cancellables.removeAll()
        Publishers.Merge(
            store.objectWillChange.map { _ in () },
            store.securityPolicyState.objectWillChange.map { _ in () }
        )
        .debounce(for: .milliseconds(120), scheduler: RunLoop.main)
        .sink { [weak self] in
            self?.refreshStatusSnapshot()
        }
        .store(in: &cancellables)
    }

    private func installWindowVisibilityObserver() {
        if let windowObserver {
            NotificationCenter.default.removeObserver(windowObserver)
        }
        windowObserver = NotificationCenter.default.addObserver(
            forName: NSWindow.didBecomeKeyNotification,
            object: nil,
            queue: .main
        ) { [weak self] notification in
            guard let window = notification.object as? NSWindow,
                  !(window is NSPanel)
            else { return }
            Task { @MainActor in
                guard let self else { return }
                if self.currentActivationPolicy != .regular {
                    self.boundStore?.securityPolicyState.isAgentOnlyMode = false
                    self.setActivationPolicy(.regular)
                    self.refreshStatusSnapshot()
                }
            }
        }
    }
}
