import Foundation
import SwiftUI

/// Launch payload for opening an independent, full-featured Portico window (`⌘N` or "在新窗口打开").
struct PorticoWindowRequest: Codable, Hashable {
    var section: String?
    var hostId: String?
    var hostTab: HostDetailTab?
    var initialFilePath: String?

    init(
        section: SidebarSection? = nil,
        hostId: String? = nil,
        hostTab: HostDetailTab? = nil,
        initialFilePath: String? = nil
    ) {
        self.section = section?.rawValue
        self.hostId = hostId
        self.hostTab = hostTab
        self.initialFilePath = initialFilePath
    }
}

/// Independent per-window navigation state so every `⌘N` window is a full Portico workspace
/// (capable of switching between Hosts, Containers, Files, Terminal, Settings, etc.) while
/// sharing the global `AppStore` and `RemoteFilesCoordinator`.
@MainActor
final class WindowNavigationState: ObservableObject {
    let isPrimaryWindow: Bool
    @Published var activeSection: SidebarSection
    @Published var inspectingHostId: String?
    @Published var hostDetailTab: HostDetailTab
    @Published var isRightPaneOpen: Bool = false
    @Published var rightPaneTab: HostDetailRightPaneTab = .terminal
    @Published var servicesSubTab: HostServicesSubTab = .hostServices
    @Published var fullScreenTerminalSessionId: UUID?
    @Published var initialFilePath: String?

    /// Backwards-compatible accessor for the Services right-pane tab.
    var isServicesInspectorOpen: Bool {
        get { isRightPaneOpen && rightPaneTab == .services }
        set {
            if newValue {
                isRightPaneOpen = true
                rightPaneTab = .services
            } else if rightPaneTab == .services {
                isRightPaneOpen = false
            }
        }
    }

    func openRightPane(_ tab: HostDetailRightPaneTab) {
        isRightPaneOpen = true
        rightPaneTab = tab
    }

    func closeRightPane() {
        isRightPaneOpen = false
    }

    init(
        isPrimaryWindow: Bool = true,
        request: PorticoWindowRequest? = nil
    ) {
        self.isPrimaryWindow = isPrimaryWindow
        if let rawSec = request?.section, let sec = SidebarSection(rawValue: rawSec) {
            self.activeSection = sec
        } else {
            self.activeSection = .status
        }
        self.inspectingHostId = request?.hostId
        self.hostDetailTab = request?.hostTab ?? .overview
        self.initialFilePath = request?.initialFilePath
    }

    func openInspector(for host: Host, tab: HostDetailTab = .overview, initialPath: String? = nil) {
        fullScreenTerminalSessionId = nil
        activeSection = .status
        if let initialPath {
            initialFilePath = initialPath
        }
        withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
            hostDetailTab = tab
            inspectingHostId = host.id
        }
    }

    func closeInspector() {
        withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
            inspectingHostId = nil
        }
    }
}
