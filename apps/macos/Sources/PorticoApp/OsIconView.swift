import SwiftUI

/// Recognized operating system / platform families inferred from live `SystemInfo`
/// (with graceful fallback to host profile hints and naming conventions).
enum DetectedOsKind: Equatable {
    case macOS
    case ubuntu
    case debian
    case alibabaLinux
    case redhatCentos
    case fedora
    case openwrt
    case windows
    case alpine
    case arch
    case linux
    case unknown

    static func detect(host: Host, snapshot: HostSnapshot?) -> DetectedOsKind {
        let candidates = [
            snapshot?.system_info?.os_name,
            host.profile.os_hint,
            host.profile.hardware,
            host.name
        ].compactMap { $0?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }
         .filter { !$0.isEmpty }

        for text in candidates {
            if text.contains("macos") || text.contains("darwin") || text.contains("os x")
                || text.contains("macmini") || text.contains("macbook") || text.contains("imac")
            {
                return .macOS
            }
            if text.contains("ubuntu") { return .ubuntu }
            if text.contains("openwrt") || text.contains("immortalwrt") || text.contains("lede")
                || text.contains("mt6000") || text.contains("router")
            {
                return .openwrt
            }
            if text.contains("alibaba") || text.contains("alinux") || text.contains("aliyun") {
                return .alibabaLinux
            }
            if text.contains("debian") || text.contains("raspbian") { return .debian }
            if text.contains("fedora") { return .fedora }
            if text.contains("centos") || text.contains("red hat") || text.contains("rhel")
                || text.contains("rocky") || text.contains("alma")
            {
                return .redhatCentos
            }
            if text.contains("alpine") { return .alpine }
            if text.contains("arch") || text.contains("manjaro") { return .arch }
            if text.contains("windows") || text.hasPrefix("win-") || text.hasPrefix("win_") {
                return .windows
            }
            if text.contains("linux") || text.contains("jetson") {
                return .linux
            }
        }
        return .unknown
    }

    var displayName: String {
        switch self {
        case .macOS: return "macOS"
        case .ubuntu: return "Ubuntu"
        case .debian: return "Debian"
        case .alibabaLinux: return "Alibaba Cloud Linux"
        case .redhatCentos: return "RHEL / CentOS"
        case .fedora: return "Fedora"
        case .openwrt: return "OpenWrt"
        case .windows: return "Windows"
        case .alpine: return "Alpine Linux"
        case .arch: return "Arch Linux"
        case .linux: return "Linux"
        case .unknown: return "服务器"
        }
    }

    var tintColor: Color {
        switch self {
        case .macOS: return PorticoTheme.textPrimary.opacity(0.84)
        case .ubuntu: return Color(red: 0.91, green: 0.33, blue: 0.13)
        case .debian: return Color(red: 0.80, green: 0.08, blue: 0.33)
        case .alibabaLinux: return Color(red: 0.92, green: 0.39, blue: 0.05)
        case .redhatCentos: return Color(red: 0.82, green: 0.12, blue: 0.12)
        case .fedora: return Color(red: 0.21, green: 0.42, blue: 0.78)
        case .openwrt: return Color(red: 0.05, green: 0.58, blue: 0.53)
        case .windows: return Color(red: 0.01, green: 0.52, blue: 0.78)
        case .alpine: return Color(red: 0.06, green: 0.36, blue: 0.52)
        case .arch: return Color(red: 0.09, green: 0.58, blue: 0.82)
        case .linux: return PorticoTheme.textSecondary
        case .unknown: return PorticoTheme.textTertiary
        }
    }
}

/// Crisp, single-glyph OS icon rendered purely via vector Paths & SF Symbols so it stays
/// razor-sharp at 12pt–18pt on Retina displays without external bitmap assets.
struct OsBadgeIcon: View {
    let kind: DetectedOsKind
    var size: CGFloat = 14
    var monochrome: Bool = false

    private var resolvedTint: Color {
        monochrome ? PorticoTheme.textSecondary : kind.tintColor
    }

    var body: some View {
        Group {
            switch kind {
            case .macOS:
                Image(systemName: "apple.logo")
                    .font(.system(size: size * 0.92, weight: .medium))
                    .foregroundStyle(resolvedTint)

            case .ubuntu:
                UbuntuCircleGlyph(color: resolvedTint, size: size)

            case .windows:
                WindowsGridGlyph(color: resolvedTint, size: size * 0.86)

            case .openwrt:
                Image(systemName: "wifi.router")
                    .font(.system(size: size * 0.88, weight: .medium))
                    .foregroundStyle(resolvedTint)

            case .alibabaLinux:
                Image(systemName: "cloud.fill")
                    .font(.system(size: size * 0.82, weight: .medium))
                    .foregroundStyle(resolvedTint)

            case .debian:
                Image(systemName: "tornado")
                    .font(.system(size: size * 0.88, weight: .semibold))
                    .foregroundStyle(resolvedTint)

            case .redhatCentos:
                Image(systemName: "shield.lefthalf.filled")
                    .font(.system(size: size * 0.88, weight: .medium))
                    .foregroundStyle(resolvedTint)

            case .fedora:
                Image(systemName: "f.circle.fill")
                    .font(.system(size: size * 0.92, weight: .medium))
                    .foregroundStyle(resolvedTint)

            case .alpine:
                Image(systemName: "mountain.2.fill")
                    .font(.system(size: size * 0.78, weight: .medium))
                    .foregroundStyle(resolvedTint)

            case .arch:
                Image(systemName: "triangle.fill")
                    .font(.system(size: size * 0.78, weight: .medium))
                    .foregroundStyle(resolvedTint)

            case .linux:
                Image(systemName: "terminal.fill")
                    .font(.system(size: size * 0.82, weight: .medium))
                    .foregroundStyle(resolvedTint)

            case .unknown:
                Image(systemName: "server.rack")
                    .font(.system(size: size * 0.84, weight: .regular))
                    .foregroundStyle(resolvedTint)
            }
        }
        .frame(width: size + 2, height: size + 2, alignment: .center)
        .help(kind.displayName)
    }
}

/// Minimal geometric Ubuntu "Circle of Friends" glyph (ring + 3 nodes at 120° intervals).
private struct UbuntuCircleGlyph: View {
    let color: Color
    let size: CGFloat

    var body: some View {
        ZStack {
            Circle()
                .strokeBorder(color, lineWidth: max(1.4, size * 0.13))
                .frame(width: size * 0.74, height: size * 0.74)

            ForEach(0..<3, id: \.self) { i in
                let angle = Double(i) * (2.0 * .pi / 3.0) - .pi / 2.0
                let radius = size * 0.36
                Circle()
                    .fill(color)
                    .frame(width: size * 0.24, height: size * 0.24)
                    .overlay(
                        Circle()
                            .strokeBorder(PorticoTheme.cardBg, lineWidth: max(0.8, size * 0.06))
                    )
                    .offset(
                        x: CGFloat(cos(angle)) * radius,
                        y: CGFloat(sin(angle)) * radius
                    )
            }
        }
        .frame(width: size, height: size)
    }
}

/// Minimal 4-pane geometric Windows glyph.
private struct WindowsGridGlyph: View {
    let color: Color
    let size: CGFloat

    var body: some View {
        let gap = max(1.2, size * 0.12)
        let cell = (size - gap) / 2
        VStack(spacing: gap) {
            HStack(spacing: gap) {
                RoundedRectangle(cornerRadius: 1, style: .continuous).fill(color).frame(width: cell, height: cell)
                RoundedRectangle(cornerRadius: 1, style: .continuous).fill(color).frame(width: cell, height: cell)
            }
            HStack(spacing: gap) {
                RoundedRectangle(cornerRadius: 1, style: .continuous).fill(color).frame(width: cell, height: cell)
                RoundedRectangle(cornerRadius: 1, style: .continuous).fill(color).frame(width: cell, height: cell)
            }
        }
        .frame(width: size, height: size)
    }
}
