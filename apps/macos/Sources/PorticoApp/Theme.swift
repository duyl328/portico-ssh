import AppKit
import SwiftUI

enum PorticoTheme {
    private static func adaptive(light: NSColor, dark: NSColor) -> Color {
        Color(nsColor: NSColor(name: nil) { appearance in
            appearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? dark : light
        })
    }

    // MARK: - Norn-inspired macOS Vibrancy + Floating Workspace Palette
    /// Light, airy tint over native NSVisualEffectView(.sidebar) so the chrome stays crisp and bright.
    static let vibrancyWash = adaptive(
        light: NSColor(red: 0.985, green: 0.988, blue: 0.994, alpha: 0.58),
        dark: NSColor(red: 0.085, green: 0.090, blue: 0.105, alpha: 0.40)
    )

    /// The single elevated main workspace surface floating cleanly above the macOS vibrancy base.
    static let workspaceBg = adaptive(
        light: NSColor(red: 0.988, green: 0.990, blue: 0.994, alpha: 1.0),
        dark: NSColor(red: 0.102, green: 0.107, blue: 0.120, alpha: 1.0)
    )

    static let workspaceBorder = adaptive(
        light: NSColor(red: 0.059, green: 0.090, blue: 0.165, alpha: 0.065),
        dark: NSColor(white: 1.0, alpha: 0.09)
    )

    static let cardBg = adaptive(
        light: NSColor.white,
        dark: NSColor(red: 0.135, green: 0.142, blue: 0.160, alpha: 1.0)
    )

    static let cardHoverBg = adaptive(
        light: NSColor(red: 0.968, green: 0.973, blue: 0.982, alpha: 1.0),
        dark: NSColor(red: 0.162, green: 0.170, blue: 0.192, alpha: 1.0)
    )

    static let cardBorder = adaptive(
        light: NSColor(red: 0.059, green: 0.090, blue: 0.165, alpha: 0.065),
        dark: NSColor(white: 1.0, alpha: 0.08)
    )

    static let subBg = adaptive(
        light: NSColor(red: 0.972, green: 0.975, blue: 0.982, alpha: 1.0),
        dark: NSColor(red: 0.165, green: 0.175, blue: 0.198, alpha: 1.0)
    )

    /// Subtle translucent search field blending into the vibrancy titlebar (mirrors Norn .mac-titlebar-search-button).
    static let titlebarSearchBg = adaptive(
        light: NSColor(white: 1.0, alpha: 0.62),
        dark: NSColor(white: 1.0, alpha: 0.065)
    )

    static let titlebarSearchHoverBg = adaptive(
        light: NSColor(white: 1.0, alpha: 0.85),
        dark: NSColor(white: 1.0, alpha: 0.10)
    )

    static let titlebarSearchBorder = adaptive(
        light: NSColor(red: 0.059, green: 0.090, blue: 0.165, alpha: 0.075),
        dark: NSColor(white: 1.0, alpha: 0.10)
    )

    static let inputBg = adaptive(
        light: NSColor.white,
        dark: NSColor(red: 0.086, green: 0.094, blue: 0.114, alpha: 1.0)
    )

    static let inputBorder = adaptive(
        light: NSColor(red: 0.059, green: 0.090, blue: 0.165, alpha: 0.14),
        dark: NSColor(white: 1.0, alpha: 0.14)
    )

    static let textPrimary = adaptive(
        light: NSColor(red: 0.082, green: 0.094, blue: 0.118, alpha: 1.0),
        dark: NSColor(red: 0.935, green: 0.942, blue: 0.955, alpha: 1.0)
    )

    static let textSecondary = adaptive(
        light: NSColor(red: 0.365, green: 0.400, blue: 0.455, alpha: 1.0),
        dark: NSColor(red: 0.612, green: 0.639, blue: 0.686, alpha: 1.0)
    )

    static let textTertiary = adaptive(
        light: NSColor(red: 0.535, green: 0.570, blue: 0.625, alpha: 1.0),
        dark: NSColor(red: 0.440, green: 0.468, blue: 0.520, alpha: 1.0)
    )

    static let navActive = adaptive(
        light: NSColor(red: 0.059, green: 0.090, blue: 0.165, alpha: 0.075),
        dark: NSColor(white: 1.0, alpha: 0.10)
    )

    static let navHover = adaptive(
        light: NSColor(red: 0.059, green: 0.090, blue: 0.165, alpha: 0.048),
        dark: NSColor(white: 1.0, alpha: 0.06)
    )

    static let primaryBtnBg = adaptive(
        light: NSColor(red: 0.094, green: 0.102, blue: 0.122, alpha: 1.0),
        dark: NSColor(red: 0.945, green: 0.950, blue: 0.960, alpha: 1.0)
    )

    static let primaryBtnFg = adaptive(
        light: NSColor.white,
        dark: NSColor(red: 0.067, green: 0.075, blue: 0.094, alpha: 1.0)
    )

    static let secondaryBtnBg = adaptive(
        light: NSColor.white,
        dark: NSColor(white: 1.0, alpha: 0.06)
    )

    static let secondaryBtnBorder = adaptive(
        light: NSColor(red: 0.059, green: 0.090, blue: 0.165, alpha: 0.12),
        dark: NSColor(white: 1.0, alpha: 0.11)
    )

    static let divider = adaptive(
        light: NSColor(red: 0.059, green: 0.090, blue: 0.165, alpha: 0.075),
        dark: NSColor(white: 1.0, alpha: 0.08)
    )

    static let ringTrack = adaptive(
        light: NSColor(red: 0.059, green: 0.090, blue: 0.165, alpha: 0.075),
        dark: NSColor(white: 1.0, alpha: 0.10)
    )

    static let ringFill = adaptive(
        light: NSColor(red: 0.122, green: 0.161, blue: 0.216, alpha: 1.0),
        dark: NSColor(red: 0.898, green: 0.906, blue: 0.922, alpha: 1.0)
    )

    /// Distinct refined steel-teal for inner concentric ring (GPU load & VRAM).
    static let gpuRingFill = adaptive(
        light: NSColor(red: 0.075, green: 0.540, blue: 0.575, alpha: 1.0),
        dark: NSColor(red: 0.220, green: 0.785, blue: 0.765, alpha: 1.0)
    )

    static let modalBg = adaptive(
        light: NSColor.white,
        dark: NSColor(red: 0.115, green: 0.122, blue: 0.140, alpha: 1.0)
    )

    static let healthy = adaptive(
        light: NSColor(red: 0.063, green: 0.725, blue: 0.506, alpha: 1.0),
        dark: NSColor(red: 0.204, green: 0.827, blue: 0.600, alpha: 1.0)
    )

    static let warn = adaptive(
        light: NSColor(red: 0.851, green: 0.467, blue: 0.024, alpha: 1.0),
        dark: NSColor(red: 0.961, green: 0.620, blue: 0.043, alpha: 1.0)
    )

    static let warnSoft = adaptive(
        light: NSColor(red: 0.851, green: 0.467, blue: 0.024, alpha: 0.10),
        dark: NSColor(red: 0.961, green: 0.620, blue: 0.043, alpha: 0.14)
    )

    static let danger = adaptive(
        light: NSColor(red: 0.863, green: 0.149, blue: 0.149, alpha: 1.0),
        dark: NSColor(red: 0.973, green: 0.443, blue: 0.443, alpha: 1.0)
    )

    static let dangerSoft = adaptive(
        light: NSColor(red: 0.863, green: 0.149, blue: 0.149, alpha: 0.10),
        dark: NSColor(red: 0.973, green: 0.443, blue: 0.443, alpha: 0.15)
    )

    /// 3-tier semantic usage color scale for CPU / Memory / GPU / VRAM (respects Settings threshold):
    static func usageColor(for ratio: Double, isSecondary: Bool = false) -> Color {
        let savedWarn = UserDefaults.standard.object(forKey: "portico.loadWarnThreshold") as? Int ?? 70
        let warnAt = Double(savedWarn) / 100.0
        let dangerAt = max(0.88, warnAt + 0.08)
        if ratio >= dangerAt {
            return danger
        } else if ratio >= warnAt {
            return warn
        } else {
            return isSecondary ? gpuRingFill : healthy
        }
    }

    /// Disk-specific 3-tier semantic color scale (respects Settings threshold, defaults to 80% warn / 90% danger):
    static func diskUsageColor(for ratio: Double) -> Color {
        let savedWarn = UserDefaults.standard.object(forKey: "portico.diskWarnThreshold") as? Int ?? 80
        let warnAt = Double(savedWarn) / 100.0
        let dangerAt = max(0.90, warnAt + 0.05)
        if ratio >= dangerAt {
            return danger
        } else if ratio >= warnAt {
            return warn
        } else {
            return healthy
        }
    }

    /// Network RTT latency grading:
    /// - `< 100ms`: healthy emerald green (fast / LAN / nearby)
    /// - `100ms ..< 300ms`: warm amber (moderate)
    /// - `>= 300ms`: crimson red (slow / high latency)
    static func latencyColor(for rttMs: UInt32) -> Color {
        if rttMs >= 300 {
            return danger
        } else if rttMs >= 100 {
            return warn
        } else {
            return healthy
        }
    }

    static func latencyLevelLabel(for rttMs: UInt32) -> String {
        if rttMs < 100 {
            return "极速 (<100ms)"
        } else if rttMs < 300 {
            return "一般 (100–300ms)"
        } else if rttMs < 500 {
            return "偏高 (300–500ms)"
        } else {
            return "高延迟 (>500ms)"
        }
    }

    // MARK: - Typography
    static let monoNumber = Font.system(size: 15, weight: .semibold, design: .rounded).monospacedDigit()
    static let monoUnit = Font.system(size: 11, weight: .medium, design: .rounded)
    static let monoSmall = Font.system(size: 11, weight: .regular, design: .monospaced)
    static let labelCaption = Font.system(size: 11, weight: .regular)
}

// MARK: - Reusable Surfaces & Controls
struct PorticoCardModifier: ViewModifier {
    var cornerRadius: CGFloat = 14
    var padding: CGFloat = 18
    var isHovered: Bool = false

    func body(content: Content) -> some View {
        let shape = RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
        content
            .padding(padding)
            .background {
                // Attach shadow strictly to the solid background shape, never to the content subtree,
                // avoiding expensive CoreAnimation offscreen alpha-blending passes during scrolling.
                shape
                    .fill(isHovered ? PorticoTheme.cardHoverBg : PorticoTheme.cardBg)
                    .shadow(color: Color.black.opacity(0.025), radius: 5, x: 0, y: 1.5)
            }
            .overlay {
                shape.strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
            }
    }
}

extension View {
    func porticoCard(cornerRadius: CGFloat = 14, padding: CGFloat = 18, isHovered: Bool = false) -> some View {
        modifier(PorticoCardModifier(cornerRadius: cornerRadius, padding: padding, isHovered: isHovered))
    }

    func porticoInputField(height: CGFloat = 34) -> some View {
        self
            .textFieldStyle(.plain)
            .font(.system(size: 13))
            .foregroundStyle(PorticoTheme.textPrimary)
            .padding(.horizontal, 10)
            .frame(height: height)
            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
            )
    }
}

/// Borderless translucent ghost icon button mirroring Norn's `.mac-panel-toggle-button` (28x28, 6pt radius, hover 6%).
struct GhostTitlebarIconButton: View {
    let systemName: String
    let helpText: String
    var isSpinning: Bool = false
    var isActive: Bool = false
    let action: () -> Void
    @State private var isHovered = false

    var body: some View {
        Button(action: action) {
            ZStack {
                if isSpinning {
                    ProgressView()
                        .controlSize(.small)
                        .scaleEffect(0.68)
                } else {
                    Image(systemName: systemName)
                        .font(.system(size: 13.5, weight: .regular))
                        .foregroundStyle(isHovered || isActive ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                }
            }
            .frame(width: 28, height: 28)
            .background(
                RoundedRectangle(cornerRadius: 6, style: .continuous)
                    .fill(isHovered ? PorticoTheme.navActive : (isActive ? PorticoTheme.navHover : Color.clear))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
        .help(helpText)
    }
}

struct TahoePrimaryButtonStyle: ButtonStyle {
    var compact: Bool = false

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 12, weight: .medium))
            .foregroundStyle(PorticoTheme.primaryBtnFg)
            .padding(.horizontal, compact ? 12 : 15)
            .padding(.vertical, compact ? 6 : 7)
            .background(PorticoTheme.primaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .opacity(configuration.isPressed ? 0.82 : 1.0)
            .scaleEffect(configuration.isPressed ? 0.985 : 1.0)
            .animation(.easeOut(duration: 0.1), value: configuration.isPressed)
    }
}

struct TahoeSecondaryButtonStyle: ButtonStyle {
    var compact: Bool = false
    var capsule: Bool = false

    func makeBody(configuration: Configuration) -> some View {
        let shape = RoundedRectangle(cornerRadius: capsule ? 999 : 8, style: .continuous)
        configuration.label
            .font(.system(size: 12, weight: .medium))
            .foregroundStyle(PorticoTheme.textPrimary)
            .padding(.horizontal, compact ? 10 : 13)
            .padding(.vertical, compact ? 5.5 : 7)
            .background(PorticoTheme.secondaryBtnBg, in: shape)
            .overlay(shape.strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1))
            .opacity(configuration.isPressed ? 0.78 : 1.0)
            .animation(.easeOut(duration: 0.1), value: configuration.isPressed)
    }
}

struct TahoeDestructiveButtonStyle: ButtonStyle {
    var compact: Bool = false

    func makeBody(configuration: Configuration) -> some View {
        DestructiveButtonInner(configuration: configuration, compact: compact)
    }

    private struct DestructiveButtonInner: View {
        let configuration: ButtonStyle.Configuration
        let compact: Bool
        @State private var isHovered = false

        var body: some View {
            let shape = RoundedRectangle(cornerRadius: 8, style: .continuous)
            configuration.label
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(PorticoTheme.danger)
                .padding(.horizontal, compact ? 10 : 13)
                .padding(.vertical, compact ? 5.5 : 7)
                .background(isHovered ? PorticoTheme.dangerSoft : PorticoTheme.secondaryBtnBg, in: shape)
                .overlay(
                    shape.strokeBorder(
                        isHovered ? PorticoTheme.danger.opacity(0.35) : PorticoTheme.danger.opacity(0.20),
                        lineWidth: 1
                    )
                )
                .opacity(configuration.isPressed ? 0.78 : 1.0)
                .onHover { isHovered = $0 }
        }
    }
}

/// Crisp, zero-layout-shift inline copy icon button with momentary checkmark confirmation.
struct InlineCopyButton: View {
    let text: String
    var label: String? = nil
    var helpText: String = "复制"
    var onCopied: (() -> Void)? = nil

    @State private var copied = false
    @State private var isHovered = false

    var body: some View {
        Button {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(text, forType: .string)
            copied = true
            onCopied?()
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.3) {
                copied = false
            }
        } label: {
            HStack(spacing: 4) {
                Image(systemName: copied ? "checkmark" : "doc.on.doc")
                    .font(.system(size: 10.5, weight: copied ? .semibold : .regular))
                    .foregroundStyle(copied ? PorticoTheme.healthy : (isHovered ? PorticoTheme.textPrimary : PorticoTheme.textTertiary))
                if let label {
                    Text(copied ? "已复制" : label)
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(copied ? PorticoTheme.healthy : (isHovered ? PorticoTheme.textPrimary : PorticoTheme.textSecondary))
                }
            }
            .padding(.horizontal, label == nil ? 5 : 7)
            .padding(.vertical, 3)
            .background(
                RoundedRectangle(cornerRadius: 5, style: .continuous)
                    .fill(isHovered ? PorticoTheme.navHover : Color.clear)
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
        .help(helpText)
    }
}

// MARK: - Telemetry Components
/// Single or dual concentric telemetry ring with 3-tier semantic status coloring:
/// - Single ring: Primary metric (CPU load / System RAM / Storage)
/// - Dual concentric ring (inside-out):
///   - Inner ring: Primary metric (CPU load / System RAM) — directly hugs the matching center `%`
///   - Outer ring: Secondary metric (GPU load / GPU VRAM)
struct MetricRingView: View {
    let progress: Double?
    let caption: String
    var secondaryProgress: Double? = nil
    var showCaption: Bool = true
    var size: CGFloat = 50
    var isDisk: Bool = false

    private var hasDual: Bool {
        secondaryProgress != nil
    }

    private var primaryColor: Color {
        guard let p = progress else { return PorticoTheme.ringTrack }
        let clamped = min(max(p, 0), 1)
        return isDisk ? PorticoTheme.diskUsageColor(for: clamped) : PorticoTheme.usageColor(for: clamped, isSecondary: false)
    }

    private var secondaryColor: Color {
        guard let p = secondaryProgress else { return PorticoTheme.ringTrack }
        return PorticoTheme.usageColor(for: min(max(p, 0), 1), isSecondary: true)
    }

    private var centerTextColor: Color {
        guard let p = progress else { return PorticoTheme.textTertiary }
        let warnAt = isDisk ? 0.80 : 0.70
        let dangerAt = isDisk ? 0.90 : 0.88
        if p >= dangerAt { return PorticoTheme.danger }
        if p >= warnAt { return PorticoTheme.warn }
        return PorticoTheme.textPrimary
    }

    var body: some View {
        VStack(spacing: showCaption ? 6 : 0) {
            ZStack {
                if hasDual {
                    // Outer ring track + progress (Secondary: GPU / VRAM)
                    Circle()
                        .stroke(PorticoTheme.ringTrack, lineWidth: 5)
                        .frame(width: size, height: size)
                    if let sp = secondaryProgress {
                        let clampedS = min(max(sp, 0), 1)
                        Circle()
                            .trim(from: 0, to: max(clampedS, 0.02))
                            .stroke(secondaryColor, style: StrokeStyle(lineWidth: 5, lineCap: .round))
                            .rotationEffect(.degrees(-90))
                            .frame(width: size, height: size)
                            .animation(.easeOut(duration: 0.32), value: clampedS)
                    }

                    // Inner ring track + progress (Primary: CPU / RAM — matches center percentage directly)
                    let innerSize = size - 15
                    Circle()
                        .stroke(PorticoTheme.ringTrack.opacity(0.75), lineWidth: 4.5)
                        .frame(width: innerSize, height: innerSize)
                    if let p = progress {
                        let clamped = min(max(p, 0), 1)
                        Circle()
                            .trim(from: 0, to: max(clamped, 0.02))
                            .stroke(primaryColor, style: StrokeStyle(lineWidth: 4.5, lineCap: .round))
                            .rotationEffect(.degrees(-90))
                            .frame(width: innerSize, height: innerSize)
                            .animation(.easeOut(duration: 0.32), value: clamped)
                    }

                    if let p = progress {
                        let clamped = min(max(p, 0), 1)
                        Text(String(format: "%.0f%%", clamped * 100))
                            .font(.system(size: 9.5, weight: .semibold, design: .rounded).monospacedDigit())
                            .foregroundStyle(centerTextColor)
                    } else {
                        Text("%")
                            .font(.system(size: 10, weight: .medium, design: .rounded))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                } else {
                    Circle()
                        .stroke(PorticoTheme.ringTrack, lineWidth: 5.5)
                        .frame(width: size, height: size)

                    if let p = progress {
                        let clamped = min(max(p, 0), 1)
                        Circle()
                            .trim(from: 0, to: max(clamped, 0.02))
                            .stroke(primaryColor, style: StrokeStyle(lineWidth: 5.5, lineCap: .round))
                            .rotationEffect(.degrees(-90))
                            .frame(width: size, height: size)
                            .animation(.easeOut(duration: 0.32), value: clamped)

                        Text(String(format: "%.0f%%", clamped * 100))
                            .font(.system(size: 11, weight: .semibold, design: .rounded).monospacedDigit())
                            .foregroundStyle(centerTextColor)
                    } else {
                        Text("%")
                            .font(.system(size: 11, weight: .medium, design: .rounded))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                }
            }
            .frame(width: size + 4, height: size + 4)

            if showCaption && !caption.isEmpty {
                Text(caption)
                    .font(PorticoTheme.labelCaption)
                    .foregroundStyle(PorticoTheme.textSecondary)
            }
        }
    }
}

struct StackedMetricColumn: View {
    let topValue: String
    let topUnit: String
    let topLabel: String
    let bottomValue: String
    let bottomUnit: String
    let bottomLabel: String
    var topAlert: Bool = false
    var bottomAlert: Bool = false
    var bottomColor: Color? = nil

    var body: some View {
        VStack(spacing: 8) {
            metricBlock(value: topValue, unit: topUnit, label: topLabel, color: topAlert ? PorticoTheme.warn : PorticoTheme.textPrimary)
            metricBlock(
                value: bottomValue,
                unit: bottomUnit,
                label: bottomLabel,
                color: bottomColor ?? (bottomAlert ? PorticoTheme.warn : PorticoTheme.textPrimary)
            )
        }
        .frame(minWidth: 64)
    }

    private func metricBlock(value: String, unit: String, label: String, color: Color) -> some View {
        VStack(spacing: 1) {
            HStack(alignment: .firstTextBaseline, spacing: 2) {
                Text(value)
                    .font(PorticoTheme.monoNumber)
                    .foregroundStyle(color)
                if !unit.isEmpty {
                    Text(unit)
                        .font(PorticoTheme.monoUnit)
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
            }
            Text(label)
                .font(PorticoTheme.labelCaption)
                .foregroundStyle(PorticoTheme.textTertiary)
        }
    }
}

func formatBytes(_ bytes: UInt64) -> String {
    let tib = Double(1024) * 1024 * 1024 * 1024
    let gib = Double(1024 * 1024 * 1024)
    let mib = Double(1024 * 1024)
    let val = Double(bytes)
    if val >= tib {
        return String(format: "%.1fT", val / tib)
    } else if val >= gib {
        return String(format: "%.1fG", val / gib)
    } else if val >= mib {
        return String(format: "%.0fM", val / mib)
    } else {
        return "\(bytes)B"
    }
}

func formatMegabytes(_ mb: UInt64) -> String {
    let val = Double(mb)
    if val >= 1024 {
        return String(format: "%.1fG", val / 1024.0)
    } else {
        return "\(mb)M"
    }
}

func formatUptime(_ secs: UInt64) -> String {
    let days = secs / 86400
    let hours = (secs % 86400) / 3600
    let mins = (secs % 3600) / 60
    if days > 0 {
        return hours > 0 ? "\(days)天 \(hours)小时" : "\(days)天"
    } else if hours > 0 {
        return "\(hours)小时 \(mins)分"
    } else {
        return "\(max(1, mins))分钟"
    }
}

func formatBytesSplit(_ bytes: UInt64) -> (String, String) {
    let tib = Double(1024) * 1024 * 1024 * 1024
    let gib = Double(1024 * 1024 * 1024)
    let mib = Double(1024 * 1024)
    let val = Double(bytes)
    if val >= tib {
        return (String(format: "%.1f", val / tib), "T")
    } else if val >= gib {
        return (String(format: "%.0f", val / gib), "G")
    } else if val >= mib {
        return (String(format: "%.0f", val / mib), "M")
    } else {
        return ("0", "M")
    }
}

func usageRatio(used: UInt64, total: UInt64) -> Double {
    guard total > 0 else { return 0 }
    return min(max(Double(used) / Double(total), 0), 1)
}
