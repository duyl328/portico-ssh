import SwiftUI

/// Fixed-height (`30pt`) primary navigation row in the main sidebar.
struct SidebarRowButton: View {
    let title: String
    let symbol: String
    let isSelected: Bool
    let badge: String?
    let dotColor: Color?
    var forcedHover: Bool? = nil
    let action: () -> Void
    @State private var isHovered = false

    private var effectiveHovered: Bool { forcedHover ?? isHovered }

    var body: some View {
        Button(action: action) {
            HStack(spacing: 10) {
                Image(systemName: symbol)
                    .font(.system(size: 13.5, weight: .regular))
                    .frame(width: 18, alignment: .center)
                    .foregroundStyle(isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)

                Text(title)
                    .font(.system(size: 13, weight: isSelected ? .medium : .regular))
                    .foregroundStyle(isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                    .lineLimit(1)

                Spacer(minLength: 4)

                if let badge {
                    Text(badge)
                        .font(.system(size: 10, weight: .medium, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(PorticoTheme.navHover, in: Capsule())
                }

                if let dotColor {
                    Circle()
                        .fill(dotColor)
                        .frame(width: 6, height: 6)
                }
            }
            .padding(.horizontal, 10)
            .frame(height: 30)
            .background(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .fill(isSelected ? PorticoTheme.navActive : (effectiveHovered ? PorticoTheme.navHover : Color.clear))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
    }
}

/// Fixed-height (`28pt`) active terminal session row with zero layout shift on hover.
struct SidebarSessionRow: View {
    @ObservedObject var session: TerminalSession
    let isSelected: Bool
    var forcedHover: Bool? = nil
    let onSelect: () -> Void
    let onClose: () -> Void
    @State private var isHovered = false

    private var effectiveHovered: Bool { forcedHover ?? isHovered }

    private var dotColor: Color {
        switch session.state {
        case .running: return PorticoTheme.healthy
        case .connecting: return PorticoTheme.textTertiary
        case .exited, .failed: return PorticoTheme.warn
        }
    }

    var body: some View {
        Button(action: onSelect) {
            HStack(spacing: 7) {
                Image(systemName: "apple.terminal")
                    .font(.system(size: 11.5))
                    .foregroundStyle(isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)

                Text(session.title)
                    .font(.system(size: 12.5, weight: isSelected ? .medium : .regular))
                    .foregroundStyle(isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                    .lineLimit(1)

                Spacer(minLength: 4)

                ZStack(alignment: .trailing) {
                    Circle()
                        .fill(dotColor)
                        .frame(width: 6, height: 6)
                        .opacity(effectiveHovered ? 0 : 1)

                    Button(action: onClose) {
                        Image(systemName: "xmark")
                            .font(.system(size: 9, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(width: 16, height: 16)
                    }
                    .buttonStyle(.plain)
                    .opacity(effectiveHovered ? 1 : 0)
                    .allowsHitTesting(effectiveHovered)
                }
                .frame(width: 16, height: 16, alignment: .trailing)
            }
            .padding(.horizontal, 10)
            .frame(height: 28)
            .background(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .fill(isSelected ? PorticoTheme.navActive : (effectiveHovered ? PorticoTheme.navHover : Color.clear))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
    }
}

/// Fixed-height (`28pt`) sidebar host row with zero vertical or horizontal layout shift on hover.
struct QuickDeviceRow: View {
    let host: Host
    let snapshot: HostSnapshot?
    let isSelected: Bool
    var hasActiveTerminal: Bool = false
    var mergeTargets: [Host] = []
    var forcedHover: Bool? = nil
    let onInspect: () -> Void
    let onConnect: () -> Void
    let onExternalConnect: () -> Void
    var onMergeInto: ((Host) -> Void)? = nil
    @State private var isHovered = false

    private var effectiveHovered: Bool { forcedHover ?? isHovered }

    private var online: Bool {
        guard let snap = snapshot else { return false }
        return snap.reachable && snap.error == nil
    }

    private var showTerminalAction: Bool {
        effectiveHovered && online
    }

    var body: some View {
        Button(action: onInspect) {
            HStack(spacing: 7) {
                let osKind = DetectedOsKind.detect(host: host, snapshot: snapshot)
                OsBadgeIcon(kind: osKind, size: 12, monochrome: true)
                    .opacity(online ? (isSelected ? 0.95 : 0.72) : 0.45)

                Text(host.name)
                    .font(.system(size: 12.5, weight: isSelected ? .medium : .regular))
                    .foregroundStyle(
                        online
                            ? (isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                            : PorticoTheme.textTertiary
                    )
                    .lineLimit(1)

                if hasActiveTerminal {
                    Circle()
                        .fill(PorticoTheme.healthy)
                        .frame(width: 5.5, height: 5.5)
                        .help("终端会话运行中")
                }

                Spacer(minLength: 4)

                ZStack(alignment: .trailing) {
                    Group {
                        if let rtt = snapshot?.active_endpoint?.rtt_ms, online {
                            Text("\(rtt)ms")
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textTertiary)
                        } else if snapshot != nil && !online {
                            Text(snapshot?.auth_guidance != nil ? "待认证" : "离线")
                                .font(.system(size: 10.5))
                                .foregroundStyle(
                                    snapshot?.auth_guidance != nil
                                        ? PorticoTheme.warn
                                        : PorticoTheme.textTertiary.opacity(0.65)
                                )
                        }
                    }
                    .lineLimit(1)
                    .fixedSize()
                    .opacity(showTerminalAction ? 0 : 1)

                    Button(action: onConnect) {
                        Image(systemName: "apple.terminal")
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(width: 20, height: 18)
                            .background(PorticoTheme.navHover, in: RoundedRectangle(cornerRadius: 4, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .help("打开内嵌终端")
                    .opacity(showTerminalAction ? 1 : 0)
                    .allowsHitTesting(showTerminalAction)
                }
                .frame(height: 18, alignment: .trailing)
            }
            .padding(.horizontal, 9)
            .frame(height: 28)
            .opacity(online || isSelected ? 1.0 : 0.72)
            .background(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .fill(isSelected ? PorticoTheme.navActive : (effectiveHovered ? PorticoTheme.navHover : Color.clear))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
        .nativeContextMenu {
            HostContextMenuBuilder.entries(
                onConnect: onConnect,
                onExternalConnect: onExternalConnect,
                onSelect: onInspect,
                mergeTargets: mergeTargets,
                onMergeInto: onMergeInto
            )
        }
    }
}
