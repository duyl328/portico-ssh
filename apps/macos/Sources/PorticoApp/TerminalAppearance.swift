import AppKit
import SwiftTerm
import SwiftUI

/// Concrete resolved color palette applied to a native Metal `LocalProcessTerminalView`.
struct TerminalPalette {
    let background: NSColor
    let foreground: NSColor
    let caret: NSColor
    let selection: NSColor
    let ansi16: [SwiftTerm.Color]
    /// Representative preview dots shown in Settings swatches.
    let previewAccents: [SwiftUI.Color]

    static func rgb(_ r: UInt8, _ g: UInt8, _ b: UInt8) -> SwiftTerm.Color {
        SwiftTerm.Color(red: UInt16(r) * 257, green: UInt16(g) * 257, blue: UInt16(b) * 257)
    }

    static func hex(_ value: UInt32) -> SwiftTerm.Color {
        let r = UInt8((value >> 16) & 0xFF)
        let g = UInt8((value >> 8) & 0xFF)
        let b = UInt8(value & 0xFF)
        return rgb(r, g, b)
    }

    static func nsHex(_ value: UInt32, alpha: CGFloat = 1.0) -> NSColor {
        let r = CGFloat((value >> 16) & 0xFF) / 255.0
        let g = CGFloat((value >> 8) & 0xFF) / 255.0
        let b = CGFloat(value & 0xFF) / 255.0
        return NSColor(red: r, green: g, blue: b, alpha: alpha)
    }

    static func swiftHex(_ value: UInt32) -> SwiftUI.Color {
        SwiftUI.Color(nsColor: nsHex(value))
    }
}

/// Curated terminal color themes (including Auto follow-appearance).
enum TerminalColorTheme: String, CaseIterable, Identifiable {
    case auto
    case obsidian
    case midnight
    case nord
    case paperLight
    case solarizedLight

    var id: String { rawValue }

    var title: String {
        switch self {
        case .auto: return "跟随外观"
        case .obsidian: return "曜石暗夜"
        case .midnight: return "深邃墨黑"
        case .nord: return "极地深蓝"
        case .paperLight: return "素雅浅灰"
        case .solarizedLight: return "暖沙日间"
        }
    }

    var isLightPreview: Bool {
        switch self {
        case .paperLight, .solarizedLight: return true
        default: return false
        }
    }

    @MainActor
    func resolvedPalette(appearance: AppAppearanceMode) -> TerminalPalette {
        switch self {
        case .auto:
            return appearance.isEffectivelyDark
                ? Self.obsidian.staticPalette
                : Self.paperLight.staticPalette
        default:
            return staticPalette
        }
    }

    var staticPalette: TerminalPalette {
        switch self {
        case .auto, .obsidian:
            return TerminalPalette(
                background: TerminalPalette.nsHex(0x15171C),
                foreground: TerminalPalette.nsHex(0xE7EBF1),
                caret: TerminalPalette.nsHex(0x73CCC7),
                selection: TerminalPalette.nsHex(0x3D6B8F, alpha: 0.48),
                ansi16: [
                    TerminalPalette.hex(0x232730), TerminalPalette.hex(0xF87171),
                    TerminalPalette.hex(0x34D399), TerminalPalette.hex(0xFBBF24),
                    TerminalPalette.hex(0x60A5FA), TerminalPalette.hex(0xC084FC),
                    TerminalPalette.hex(0x2DD4BF), TerminalPalette.hex(0xD1D5DB),
                    TerminalPalette.hex(0x6B7280), TerminalPalette.hex(0xFCA5A5),
                    TerminalPalette.hex(0x6EE7B7), TerminalPalette.hex(0xFDE68A),
                    TerminalPalette.hex(0x93C5FD), TerminalPalette.hex(0xD8B4FE),
                    TerminalPalette.hex(0x5EEAD4), TerminalPalette.hex(0xF9FAFB),
                ],
                previewAccents: [
                    TerminalPalette.swiftHex(0x34D399),
                    TerminalPalette.swiftHex(0x60A5FA),
                    TerminalPalette.swiftHex(0xFBBF24),
                ]
            )

        case .midnight:
            return TerminalPalette(
                background: TerminalPalette.nsHex(0x0B0D12),
                foreground: TerminalPalette.nsHex(0xEDF2F7),
                caret: TerminalPalette.nsHex(0x7AA2F7),
                selection: TerminalPalette.nsHex(0x33467C, alpha: 0.58),
                ansi16: [
                    TerminalPalette.hex(0x15161E), TerminalPalette.hex(0xF7768E),
                    TerminalPalette.hex(0x9ECE6A), TerminalPalette.hex(0xE0AF68),
                    TerminalPalette.hex(0x7AA2F7), TerminalPalette.hex(0xBB9AF7),
                    TerminalPalette.hex(0x7DCFFF), TerminalPalette.hex(0xA9B1D6),
                    TerminalPalette.hex(0x414868), TerminalPalette.hex(0xFF899D),
                    TerminalPalette.hex(0xB9F27C), TerminalPalette.hex(0xFFC777),
                    TerminalPalette.hex(0x89B4FA), TerminalPalette.hex(0xD2A6FF),
                    TerminalPalette.hex(0xB4F9F8), TerminalPalette.hex(0xFFFFFF),
                ],
                previewAccents: [
                    TerminalPalette.swiftHex(0x9ECE6A),
                    TerminalPalette.swiftHex(0x7AA2F7),
                    TerminalPalette.swiftHex(0xBB9AF7),
                ]
            )

        case .nord:
            return TerminalPalette(
                background: TerminalPalette.nsHex(0x2E3440),
                foreground: TerminalPalette.nsHex(0xECEFF4),
                caret: TerminalPalette.nsHex(0x88C0D0),
                selection: TerminalPalette.nsHex(0x4C566A, alpha: 0.65),
                ansi16: [
                    TerminalPalette.hex(0x3B4252), TerminalPalette.hex(0xBF616A),
                    TerminalPalette.hex(0xA3BE8C), TerminalPalette.hex(0xEBCB8B),
                    TerminalPalette.hex(0x81A1C1), TerminalPalette.hex(0xB48EAD),
                    TerminalPalette.hex(0x88C0D0), TerminalPalette.hex(0xE5E9F0),
                    TerminalPalette.hex(0x4C566A), TerminalPalette.hex(0xD06F79),
                    TerminalPalette.hex(0xB1D196), TerminalPalette.hex(0xF0D399),
                    TerminalPalette.hex(0x88C0D0), TerminalPalette.hex(0xC895BF),
                    TerminalPalette.hex(0x8FBCBB), TerminalPalette.hex(0xECEFF4),
                ],
                previewAccents: [
                    TerminalPalette.swiftHex(0xA3BE8C),
                    TerminalPalette.swiftHex(0x88C0D0),
                    TerminalPalette.swiftHex(0xEBCB8B),
                ]
            )

        case .paperLight:
            return TerminalPalette(
                background: TerminalPalette.nsHex(0xF8FAFC),
                foreground: TerminalPalette.nsHex(0x1E293B),
                caret: TerminalPalette.nsHex(0x0F766E),
                selection: TerminalPalette.nsHex(0x93C5FD, alpha: 0.42),
                ansi16: [
                    TerminalPalette.hex(0x1E293B), TerminalPalette.hex(0xDC2626),
                    TerminalPalette.hex(0x059669), TerminalPalette.hex(0xD97706),
                    TerminalPalette.hex(0x2563EB), TerminalPalette.hex(0x7C3AED),
                    TerminalPalette.hex(0x0891B2), TerminalPalette.hex(0x475569),
                    TerminalPalette.hex(0x64748B), TerminalPalette.hex(0xEF4444),
                    TerminalPalette.hex(0x10B981), TerminalPalette.hex(0xF59E0B),
                    TerminalPalette.hex(0x3B82F6), TerminalPalette.hex(0x8B5CF6),
                    TerminalPalette.hex(0x06B6D4), TerminalPalette.hex(0x0F172A),
                ],
                previewAccents: [
                    TerminalPalette.swiftHex(0x059669),
                    TerminalPalette.swiftHex(0x2563EB),
                    TerminalPalette.swiftHex(0xD97706),
                ]
            )

        case .solarizedLight:
            return TerminalPalette(
                background: TerminalPalette.nsHex(0xFDF6E3),
                foreground: TerminalPalette.nsHex(0x586E75),
                caret: TerminalPalette.nsHex(0x2AA198),
                selection: TerminalPalette.nsHex(0xEEE8D5, alpha: 0.90),
                ansi16: [
                    TerminalPalette.hex(0x073642), TerminalPalette.hex(0xDC322F),
                    TerminalPalette.hex(0x859900), TerminalPalette.hex(0xB58900),
                    TerminalPalette.hex(0x268BD2), TerminalPalette.hex(0xD33682),
                    TerminalPalette.hex(0x2AA198), TerminalPalette.hex(0x657B83),
                    TerminalPalette.hex(0x002B36), TerminalPalette.hex(0xCB4B16),
                    TerminalPalette.hex(0x586E75), TerminalPalette.hex(0x657B83),
                    TerminalPalette.hex(0x839496), TerminalPalette.hex(0x6C71C4),
                    TerminalPalette.hex(0x93A1A1), TerminalPalette.hex(0x073642),
                ],
                previewAccents: [
                    TerminalPalette.swiftHex(0x859900),
                    TerminalPalette.swiftHex(0x268BD2),
                    TerminalPalette.swiftHex(0xCB4B16),
                ]
            )
        }
    }

    @MainActor
    static func currentFromDefaults(defaults: UserDefaults = .standard) -> TerminalColorTheme {
        let raw = defaults.string(forKey: "portico.terminalColorTheme") ?? TerminalColorTheme.auto.rawValue
        return TerminalColorTheme(rawValue: raw) ?? .auto
    }

    static func currentScrollbackFromDefaults() -> Int {
        let saved = UserDefaults.standard.object(forKey: "portico.terminalScrollbackLines") as? Int ?? 5000
        return max(500, min(saved, 100_000))
    }

    static func currentFontSizeFromDefaults() -> Int {
        let saved = UserDefaults.standard.object(forKey: "portico.terminalFontSize") as? Int ?? 12
        return max(10, min(saved, 18))
    }
}
