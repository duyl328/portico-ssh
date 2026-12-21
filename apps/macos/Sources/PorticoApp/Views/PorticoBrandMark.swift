import AppKit
import SwiftUI

/// Exact 180-degree symmetric diagonal-cut interlocking fold geometry for the Portico brand mark (128x128 canonical space).
private struct PorticoFoldArmShape: Shape {
    let isUpper: Bool

    func path(in rect: CGRect) -> Path {
        let sx = rect.width / 128.0
        let sy = rect.height / 128.0
        func pt(_ x: CGFloat, _ y: CGFloat) -> CGPoint {
            CGPoint(x: rect.minX + x * sx, y: rect.minY + y * sy)
        }

        var path = Path()
        if isUpper {
            path.move(to: pt(34, 68))
            path.addLine(to: pt(34, 38))
            path.addQuadCurve(to: pt(42, 30), control: pt(34, 30))
            path.addLine(to: pt(86, 30))
            path.addQuadCurve(to: pt(94, 38), control: pt(94, 30))
            path.addLine(to: pt(94, 50))
            path.addLine(to: pt(78, 58))
            path.addLine(to: pt(78, 48.5))
            path.addQuadCurve(to: pt(75.5, 46), control: pt(78, 46))
            path.addLine(to: pt(52.5, 46))
            path.addQuadCurve(to: pt(50, 48.5), control: pt(50, 46))
            path.addLine(to: pt(50, 60))
            path.closeSubpath()
        } else {
            path.move(to: pt(94, 60))
            path.addLine(to: pt(94, 90))
            path.addQuadCurve(to: pt(86, 98), control: pt(94, 98))
            path.addLine(to: pt(42, 98))
            path.addQuadCurve(to: pt(34, 90), control: pt(34, 98))
            path.addLine(to: pt(34, 78))
            path.addLine(to: pt(50, 70))
            path.addLine(to: pt(50, 79.5))
            path.addQuadCurve(to: pt(52.5, 82), control: pt(50, 82))
            path.addLine(to: pt(75.5, 82))
            path.addQuadCurve(to: pt(78, 79.5), control: pt(78, 82))
            path.addLine(to: pt(78, 68))
            path.closeSubpath()
        }
        return path
    }
}

/// Pure transparent vector Portico brand mark adapting automatically to Light & Dark modes.
struct PorticoLogoMark: View {
    var size: CGFloat = 18

    var body: some View {
        ZStack {
            PorticoFoldArmShape(isUpper: true)
                .fill(PorticoTheme.textPrimary)
            PorticoFoldArmShape(isUpper: false)
                .fill(PorticoTheme.textSecondary.opacity(0.75))
        }
        .scaleEffect(1.36)
        .frame(width: size, height: size)
        .accessibilityHidden(true)
    }
}

/// Full ceramic squircle Portico app icon rendered crisply in SwiftUI vector paths.
struct PorticoAppIconView: View {
    var size: CGFloat = 40

    var body: some View {
        let cornerRadius = size * 0.23
        ZStack {
            RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                .fill(
                    LinearGradient(
                        colors: [
                            Color.white,
                            Color(red: 0.925, green: 0.937, blue: 0.957),
                        ],
                        startPoint: .top,
                        endPoint: .bottom
                    )
                )
            RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                .strokeBorder(Color(red: 0.059, green: 0.090, blue: 0.165).opacity(0.12), lineWidth: max(0.75, size * 0.015))

            PorticoFoldArmShape(isUpper: true)
                .fill(
                    LinearGradient(
                        colors: [
                            Color(red: 0.118, green: 0.129, blue: 0.157),
                            Color(red: 0.051, green: 0.059, blue: 0.075),
                        ],
                        startPoint: .topLeading,
                        endPoint: .bottomTrailing
                    )
                )
            PorticoFoldArmShape(isUpper: false)
                .fill(
                    LinearGradient(
                        colors: [
                            Color(red: 0.482, green: 0.518, blue: 0.580),
                            Color(red: 0.294, green: 0.325, blue: 0.384),
                        ],
                        startPoint: .topLeading,
                        endPoint: .bottomTrailing
                    )
                )
        }
        .frame(width: size, height: size)
        .shadow(color: Color.black.opacity(0.10), radius: size * 0.10, x: 0, y: size * 0.05)
        .accessibilityLabel("Portico")
    }
}

/// Calm identity header displayed at the top of SettingsView.
struct PorticoBrandSettingsBanner: View {
    private var appVersion: String {
        let short = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0.1.0"
        return "v\(short)"
    }

    var body: some View {
        HStack(spacing: 14) {
            PorticoAppIconView(size: 42)
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 8) {
                    Text("Portico")
                        .font(.system(size: 16, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(appVersion)
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(PorticoTheme.subBg, in: Capsule())
                        .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                }
                Text("原生轻量 SSH 控制面与 AI 受控接入层")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)
            }
            Spacer()
        }
        .porticoCard()
    }
}

/// Loads `AppIcon.icns` into `NSApp.applicationIconImage` when launched outside a `.app` bundle (e.g. `swift run`).
enum PorticoAppIconLoader {
    @MainActor
    static func applyIfNeeded() {
        if let bundled = Bundle.main.url(forResource: "AppIcon", withExtension: "icns"),
           let image = NSImage(contentsOf: bundled) {
            NSApplication.shared.applicationIconImage = image
            return
        }

        // Dev fallback: walk upward from executable to locate apps/macos/Resources/AppIcon.icns
        var dir = Bundle.main.executableURL?.deletingLastPathComponent()
        for _ in 0..<6 {
            guard let current = dir else { break }
            let direct = current.appendingPathComponent("Resources/AppIcon.icns")
            if FileManager.default.fileExists(atPath: direct.path),
               let image = NSImage(contentsOf: direct) {
                NSApplication.shared.applicationIconImage = image
                return
            }
            let nested = current.appendingPathComponent("apps/macos/Resources/AppIcon.icns")
            if FileManager.default.fileExists(atPath: nested.path),
               let image = NSImage(contentsOf: nested) {
                NSApplication.shared.applicationIconImage = image
                return
            }
            dir = current.deletingLastPathComponent()
        }
    }
}
