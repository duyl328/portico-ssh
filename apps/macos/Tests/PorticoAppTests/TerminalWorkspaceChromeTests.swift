import XCTest
@testable import PorticoApp

final class TerminalWorkspaceChromeTests: XCTestCase {
    func testChromePaletteResolvesDarkAndLightThemesConsistently() {
        let obsidian = TerminalChromePalette.resolve(theme: .obsidian, isSystemDark: false)
        XCTAssertTrue(obsidian.isDark, "Obsidian terminal theme must keep unified dark chrome even in light macOS mode")

        let midnight = TerminalChromePalette.resolve(theme: .midnight, isSystemDark: false)
        XCTAssertTrue(midnight.isDark)

        let nord = TerminalChromePalette.resolve(theme: .nord, isSystemDark: false)
        XCTAssertTrue(nord.isDark)

        let paper = TerminalChromePalette.resolve(theme: .paperLight, isSystemDark: true)
        XCTAssertFalse(paper.isDark, "Paper light theme must keep light chrome even in dark macOS mode")

        let solarized = TerminalChromePalette.resolve(theme: .solarizedLight, isSystemDark: true)
        XCTAssertFalse(solarized.isDark)

        let autoDark = TerminalChromePalette.resolve(theme: .auto, isSystemDark: true)
        XCTAssertEqual(autoDark, obsidian)

        let autoLight = TerminalChromePalette.resolve(theme: .auto, isSystemDark: false)
        XCTAssertEqual(autoLight, paper)
    }

    func testAiModePresentationCoversAllHostTiers() {
        XCTAssertEqual(TerminalAiModePresentation.forTier(.dev).shortLabel, "宽松")
        XCTAssertEqual(TerminalAiModePresentation.forTier(.staging).shortLabel, "平衡")
        XCTAssertEqual(TerminalAiModePresentation.forTier(.prod).shortLabel, "严格")
        XCTAssertEqual(TerminalAiModePresentation.forTier(.hardware).shortLabel, "真机")
        XCTAssertEqual(TerminalAiModePresentation.forTier(.readOnly).shortLabel, "只读")
        XCTAssertEqual(TerminalAiModePresentation.quickSwitchTiers, [.dev, .staging, .prod, .readOnly])
    }

    func testBufferSearchEngineFindsRowsAndTrimsPreview() {
        let buffer = """
        root@JPKT:~# ss -tulnp | grep tailscaled
        udp   UNCONN 0  0  0.0.0.0:41641  0.0.0.0:*
        udp   UNCONN 0  0  0.0.0.0:40000  0.0.0.0:*
        Server port: 40000
        Sessions count: 0
        """

        let matches = TerminalBufferSearchEngine.findMatches(in: buffer, query: "40000")
        XCTAssertEqual(matches.count, 2)
        XCTAssertEqual(matches[0].row, 2)
        XCTAssertTrue(matches[0].linePreview.contains("0.0.0.0:40000"))
        XCTAssertEqual(matches[1].row, 3)
        XCTAssertEqual(matches[1].linePreview, "Server port: 40000")

        let caseInsensitive = TerminalBufferSearchEngine.findMatches(in: buffer, query: "TAILSCALED")
        XCTAssertEqual(caseInsensitive.count, 1)
        XCTAssertEqual(caseInsensitive[0].row, 0)

        XCTAssertTrue(TerminalBufferSearchEngine.findMatches(in: buffer, query: "   ").isEmpty)
        XCTAssertTrue(TerminalBufferSearchEngine.findMatches(in: buffer, query: "nonexistent").isEmpty)
    }

    func testAdaptiveTerminalSplitLayoutPolicyHandlesWideMediumAndCompactViewports() {
        // Wide viewport -> side-by-side (left host info + right full-height terminal)
        XCTAssertEqual(
            TerminalSplitLayoutPolicy.resolve(containerWidth: 1180, containerHeight: 720, userInfoVisible: true),
            .sideBySide
        )
        XCTAssertEqual(
            TerminalSplitLayoutPolicy.resolve(containerWidth: 900, containerHeight: 500, userInfoVisible: true),
            .sideBySide
        )

        // Medium width with enough height -> stacked top-bottom (top host info + bottom full-width terminal)
        XCTAssertEqual(
            TerminalSplitLayoutPolicy.resolve(containerWidth: 760, containerHeight: 620, userInfoVisible: true),
            .stackedTopBottom
        )

        // Very narrow or very short viewport -> automatic collapse to terminalOnly
        XCTAssertEqual(
            TerminalSplitLayoutPolicy.resolve(containerWidth: 520, containerHeight: 680, userInfoVisible: true),
            .terminalOnly
        )
        XCTAssertEqual(
            TerminalSplitLayoutPolicy.resolve(containerWidth: 760, containerHeight: 400, userInfoVisible: true),
            .terminalOnly
        )

        // User explicitly collapsed info sidebar -> always terminalOnly
        XCTAssertEqual(
            TerminalSplitLayoutPolicy.resolve(containerWidth: 1400, containerHeight: 900, userInfoVisible: false),
            .terminalOnly
        )

        // Width & height clamps preserve minimum terminal breathing room
        XCTAssertEqual(TerminalSplitLayoutPolicy.clampedInfoWidth(120, containerWidth: 1100), 250)
        XCTAssertEqual(TerminalSplitLayoutPolicy.clampedInfoWidth(600, containerWidth: 1100), 420)
        XCTAssertEqual(TerminalSplitLayoutPolicy.clampedInfoWidth(400, containerWidth: 780), 320)
        XCTAssertEqual(TerminalSplitLayoutPolicy.clampedTopInfoHeight(80, containerHeight: 600), 140)
        XCTAssertEqual(TerminalSplitLayoutPolicy.clampedTopInfoHeight(450, containerHeight: 500), 280)

        // HostDetail independent right companion pane stays side-by-side whenever both left & right minimum widths fit,
        // regardless of whether the left pane is Overview or Files.
        XCTAssertTrue(
            HostDetailSplitLayoutPolicy.canShowSideBySide(containerWidth: 960, leftTab: .overview)
        )
        XCTAssertTrue(
            HostDetailSplitLayoutPolicy.canShowSideBySide(containerWidth: 700, leftTab: .overview)
        )
        XCTAssertFalse(
            HostDetailSplitLayoutPolicy.canShowSideBySide(containerWidth: 640, leftTab: .overview)
        )
        XCTAssertTrue(
            HostDetailSplitLayoutPolicy.canShowSideBySide(containerWidth: 900, leftTab: .files)
        )
        XCTAssertFalse(
            HostDetailSplitLayoutPolicy.canShowSideBySide(containerWidth: 760, leftTab: .files)
        )

        // Clamping guarantees both left and right panes strictly satisfy their minimum widths.
        let overviewLeftTooSmall = HostDetailSplitLayoutPolicy.clampedLeftWidth(120, containerWidth: 900, leftTab: .overview)
        XCTAssertEqual(overviewLeftTooSmall, HostDetailSplitLayoutPolicy.minLeftOverviewWidth)

        let overviewLeftTooBig = HostDetailSplitLayoutPolicy.clampedLeftWidth(800, containerWidth: 900, leftTab: .overview)
        XCTAssertEqual(
            900 - HostDetailSplitLayoutPolicy.dividerWidth - overviewLeftTooBig,
            HostDetailSplitLayoutPolicy.minRightPaneWidth
        )

        let filesLeftTooSmall = HostDetailSplitLayoutPolicy.clampedLeftWidth(200, containerWidth: 1000, leftTab: .files)
        XCTAssertEqual(filesLeftTooSmall, HostDetailSplitLayoutPolicy.minLeftFilesWidth)

        let filesLeftTooBig = HostDetailSplitLayoutPolicy.clampedLeftWidth(900, containerWidth: 1000, leftTab: .files)
        XCTAssertEqual(
            1000 - HostDetailSplitLayoutPolicy.dividerWidth - filesLeftTooBig,
            HostDetailSplitLayoutPolicy.minRightPaneWidth
        )

        XCTAssertTrue(
            TerminalSplitLayoutPolicy.shouldDockDetailTerminalOnRight(
                containerWidth: 960, isServicesInspectorOpen: false, isFilesTab: false
            )
        )
        XCTAssertTrue(
            TerminalSplitLayoutPolicy.shouldDockDetailTerminalOnRight(
                containerWidth: 1200, isServicesInspectorOpen: true, isFilesTab: true
            )
        )
        XCTAssertFalse(
            TerminalSplitLayoutPolicy.shouldDockDetailTerminalOnRight(
                containerWidth: 640, isServicesInspectorOpen: false, isFilesTab: false
            )
        )
    }

    @MainActor
    func testRightPaneStateRemainsIndependentOfLeftOverviewAndFilesTabs() {
        let nav = WindowNavigationState()
        XCTAssertFalse(nav.isRightPaneOpen)

        nav.openRightPane(.services)
        XCTAssertTrue(nav.isRightPaneOpen)
        XCTAssertEqual(nav.rightPaneTab, .services)
        XCTAssertTrue(nav.isServicesInspectorOpen)

        // Switching left pane between Overview and Files must never close or change the right pane tab
        nav.hostDetailTab = .files
        XCTAssertTrue(nav.isRightPaneOpen)
        XCTAssertEqual(nav.rightPaneTab, .services)

        nav.openRightPane(.terminal)
        XCTAssertTrue(nav.isRightPaneOpen)
        XCTAssertEqual(nav.rightPaneTab, .terminal)
        XCTAssertEqual(nav.hostDetailTab, .files)

        nav.hostDetailTab = .overview
        XCTAssertTrue(nav.isRightPaneOpen)
        XCTAssertEqual(nav.rightPaneTab, .terminal)

        nav.closeRightPane()
        XCTAssertFalse(nav.isRightPaneOpen)
        XCTAssertFalse(nav.isServicesInspectorOpen)
    }

    @MainActor
    func testDefaultTerminalThemeFollowsAppearance() {
        let suite = "io.portico.tests.terminalTheme.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suite)!
        defer { defaults.removePersistentDomain(forName: suite) }

        XCTAssertEqual(TerminalColorTheme.currentFromDefaults(defaults: defaults), .auto)

        defaults.set(TerminalColorTheme.nord.rawValue, forKey: "portico.terminalColorTheme")
        XCTAssertEqual(TerminalColorTheme.currentFromDefaults(defaults: defaults), .nord)
    }

    func testSplitWidthClampingSnapsToIntegerPointsAndTrafficLightsStayInvariant() {
        // Fractional drag inputs must snap to exact integer points to prevent subpixel CJK blur.
        let overviewSnapped = HostDetailSplitLayoutPolicy.clampedLeftWidth(341.37, containerWidth: 1100, leftTab: .overview)
        XCTAssertEqual(overviewSnapped, 341)
        XCTAssertEqual(overviewSnapped, overviewSnapped.rounded())

        let filesSnapped = HostDetailSplitLayoutPolicy.clampedLeftWidth(519.62, containerWidth: 1200, leftTab: .files)
        XCTAssertEqual(filesSnapped, 520)
        XCTAssertEqual(filesSnapped, filesSnapped.rounded())

        // Traffic light container and button origins depend strictly on top edge, never window width,
        // and always land on integer coordinates.
        let c1 = TrafficLightLayoutSpec.containerFrame(frameViewHeight: 760, isFlipped: false)
        let c2 = TrafficLightLayoutSpec.containerFrame(frameViewHeight: 760, isFlipped: false)
        XCTAssertEqual(c1, c2)
        XCTAssertEqual(c1.origin.x, 0)
        XCTAssertEqual(c1.origin.y, 716)
        XCTAssertEqual(c1.width, 76)
        XCTAssertEqual(c1.height, 44)

        let origins = TrafficLightLayoutSpec.buttonOrigins(titlebarHeight: 44, buttonHeight: 12, isFlipped: false)
        XCTAssertEqual(origins, [
            NSPoint(x: 16, y: 16),
            NSPoint(x: 36, y: 16),
            NSPoint(x: 56, y: 16),
        ])
    }
}
