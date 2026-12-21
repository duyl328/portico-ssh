import AppKit
import SwiftUI

/// Standalone floating macOS security-prompt window (`NSPanel`) for AI approvals.
/// Appears independently above the user's current IDE/workspace without dragging the full
/// Portico main window to the foreground or colliding with embedded SwiftUI `.sheet` modals.
@MainActor
final class AiApprovalWindowController: NSObject, NSWindowDelegate {
    static let shared = AiApprovalWindowController()

    private var panel: NSPanel?
    private var hostingController: NSHostingController<AnyView>?
    private weak var boundStore: AppStore?

    private override init() {
        super.init()
    }

    private var isRunningTests: Bool {
        ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
    }

    func sync(store: AppStore, record: AiApprovalRecord?, forceFront: Bool = false) {
        guard !isRunningTests else { return }
        boundStore = store

        guard let record else {
            panel?.orderOut(nil)
            return
        }

        let contentView = AnyView(
            AiApprovalSheet(store: store, record: record)
                .environment(\.colorScheme, resolvedColorScheme(for: store.appearanceMode))
        )

        let wasVisible = panel?.isVisible == true
        let targetPanel = ensurePanel(with: contentView)
        hostingController?.rootView = contentView

        // Size panel cleanly to the SwiftUI view's fitting size.
        if let hc = hostingController {
            hc.view.layoutSubtreeIfNeeded()
            let fit = hc.view.fittingSize
            let width = max(540, fit.width)
            let height = max(280, fit.height)
            var frame = targetPanel.frame
            if abs(frame.width - width) > 2 || abs(frame.height - height) > 2 {
                let topY = frame.maxY
                frame.size = NSSize(width: width, height: height)
                frame.origin.y = topY - height
                targetPanel.setFrame(frame, display: true)
            }
        }

        if !wasVisible {
            centerOnActiveScreen(targetPanel)
        }

        if forceFront || !wasVisible {
            targetPanel.orderFrontRegardless()
            targetPanel.makeKeyAndOrderFront(nil)
            // Activate only when the user clicks or a brand-new approval pops, without unhiding main window.
            NSApp.activate(ignoringOtherApps: true)
        }
    }

    private func ensurePanel(with rootView: AnyView) -> NSPanel {
        if let existing = panel {
            return existing
        }

        let hc = NSHostingController(rootView: rootView)
        let p = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 540, height: 340),
            styleMask: [.titled, .closable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        p.title = "Portico 安全确认"
        p.titleVisibility = .hidden
        p.titlebarAppearsTransparent = true
        p.isMovableByWindowBackground = true
        p.isFloatingPanel = true
        p.hidesOnDeactivate = false
        p.isReleasedWhenClosed = false
        p.level = .floating
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        p.standardWindowButton(.closeButton)?.isHidden = true
        p.standardWindowButton(.miniaturizeButton)?.isHidden = true
        p.standardWindowButton(.zoomButton)?.isHidden = true
        p.backgroundColor = .clear
        p.hasShadow = true
        p.contentViewController = hc
        p.delegate = self

        hostingController = hc
        panel = p
        return p
    }

    private func centerOnActiveScreen(_ window: NSWindow) {
        let mouseLoc = NSEvent.mouseLocation
        let screen = NSScreen.screens.first(where: { NSMouseInRect(mouseLoc, $0.frame, false) })
            ?? NSScreen.main
            ?? NSScreen.screens.first
        guard let visible = screen?.visibleFrame else {
            window.center()
            return
        }
        let size = window.frame.size
        let x = visible.midX - size.width / 2
        // Slightly above optical center (like Spotlight / 1Password / Touch ID prompt).
        let y = visible.midY - size.height / 2 + visible.height * 0.06
        window.setFrameOrigin(NSPoint(x: x, y: y))
    }

    private func resolvedColorScheme(for mode: AppAppearanceMode) -> ColorScheme {
        switch mode {
        case .light:
            return .light
        case .dark:
            return .dark
        case .system:
            let best = NSApp.effectiveAppearance.bestMatch(from: [.darkAqua, .aqua])
            return best == .darkAqua ? .dark : .light
        }
    }

    func windowWillClose(_ notification: Notification) {
        guard let store = boundStore, store.activeApproval != nil else { return }
        store.dismissActiveApprovalTemporarily()
    }
}
