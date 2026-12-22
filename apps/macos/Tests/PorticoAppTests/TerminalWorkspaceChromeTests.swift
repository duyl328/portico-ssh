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
}
