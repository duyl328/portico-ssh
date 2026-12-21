import AppKit
import SwiftUI

/// Compact, non-activating floating macOS HUD panel (`NSPanel`) for AI approvals.
/// Floats quietly in the upper-right corner above the user's current IDE without activating
/// Portico or pulling the main Portico window into the foreground.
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

        // Size panel cleanly to the compact SwiftUI card's fitting size.
        if let hc = hostingController {
            hc.view.layoutSubtreeIfNeeded()
            let fit = hc.view.fittingSize
            let width = max(416, fit.width)
            let height = max(172, fit.height)
            var frame = targetPanel.frame
            if abs(frame.width - width) > 2 || abs(frame.height - height) > 2 {
                let topY = frame.maxY
                frame.size = NSSize(width: width, height: height)
                frame.origin.y = topY - height
                targetPanel.setFrame(frame, display: true)
            }
        }

        if !wasVisible {
            positionTopRightOnActiveScreen(targetPanel)
        }

        if forceFront || !wasVisible {
            // Non-activating orderFrontRegardless floats ONLY this small HUD card
            // and NEVER activates or raises the Portico main window!
            targetPanel.orderFrontRegardless()
        }
    }

    private func ensurePanel(with rootView: AnyView) -> NSPanel {
        if let existing = panel {
            return existing
        }

        let hc = NSHostingController(rootView: rootView)
        let p = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 416, height: 220),
            styleMask: [.nonactivatingPanel, .borderless],
            backing: .buffered,
            defer: false
        )
        p.title = "Portico 操作确认"
        p.isMovableByWindowBackground = true
        p.isFloatingPanel = true
        p.becomesKeyOnlyIfNeeded = true
        p.hidesOnDeactivate = false
        p.isReleasedWhenClosed = false
        p.level = .floating
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = true
        p.contentViewController = hc
        p.delegate = self

        hostingController = hc
        panel = p
        return p
    }

    private func positionTopRightOnActiveScreen(_ window: NSWindow) {
        let mouseLoc = NSEvent.mouseLocation
        let screen = NSScreen.screens.first(where: { NSMouseInRect(mouseLoc, $0.frame, false) })
            ?? NSScreen.main
            ?? NSScreen.screens.first
        guard let visible = screen?.visibleFrame else {
            window.center()
            return
        }
        let size = window.frame.size
        let margin: CGFloat = 20
        let x = visible.maxX - size.width - margin
        let y = visible.maxY - size.height - margin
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
