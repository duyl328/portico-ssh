import AppKit
import SwiftTerm
import SwiftUI

extension Notification.Name {
    static let porticoToggleTerminalSearch = Notification.Name("portico.terminal.toggleSearch")
    static let porticoToggleTerminalSplit = Notification.Name("portico.terminal.toggleSplit")
    static let porticoToggleTerminalSftpDrawer = Notification.Name("portico.terminal.toggleSftpDrawer")
    static let porticoToggleTerminalInfoSidebar = Notification.Name("portico.terminal.toggleInfoSidebar")
    static let porticoFocusSidebarSearch = Notification.Name("portico.sidebar.focusSearch")
}

/// Seamless terminal workspace chrome palette derived directly from the active terminal color theme,
/// eliminating the "white card framing a black brick" contrast jar.
struct TerminalChromePalette: Equatable {
    let isDark: Bool
    let canvasBg: SwiftUI.Color
    let headerBg: SwiftUI.Color
    let statusBg: SwiftUI.Color
    let drawerBg: SwiftUI.Color
    let searchBg: SwiftUI.Color
    let tabActiveBg: SwiftUI.Color
    let tabHoverBg: SwiftUI.Color
    let border: SwiftUI.Color
    let textPrimary: SwiftUI.Color
    let textSecondary: SwiftUI.Color
    let textMuted: SwiftUI.Color
    let hoverBg: SwiftUI.Color
    let activeAccentBg: SwiftUI.Color
    let activeAccentText: SwiftUI.Color
    let warnBg: SwiftUI.Color
    let warnText: SwiftUI.Color

    static func resolve(theme: TerminalColorTheme, isSystemDark: Bool) -> TerminalChromePalette {
        let effectiveTheme: TerminalColorTheme
        if theme == .auto {
            effectiveTheme = isSystemDark ? .obsidian : .paperLight
        } else {
            effectiveTheme = theme
        }

        switch effectiveTheme {
        case .obsidian, .auto:
            return TerminalChromePalette(
                isDark: true,
                canvasBg: hex(0x15171C),
                headerBg: hex(0x1A1D24),
                statusBg: hex(0x1A1D24),
                drawerBg: hex(0x171A21),
                searchBg: hex(0x20242E),
                tabActiveBg: hex(0x252A35),
                tabHoverBg: SwiftUI.Color.white.opacity(0.06),
                border: SwiftUI.Color.white.opacity(0.08),
                textPrimary: hex(0xF1F5F9),
                textSecondary: hex(0x9AA5B8),
                textMuted: hex(0x6E788B),
                hoverBg: SwiftUI.Color.white.opacity(0.07),
                activeAccentBg: hex(0x38BDF8).opacity(0.14),
                activeAccentText: hex(0x38BDF8),
                warnBg: hex(0xF59E0B).opacity(0.14),
                warnText: hex(0xFBBF24)
            )

        case .midnight:
            return TerminalChromePalette(
                isDark: true,
                canvasBg: hex(0x0B0D12),
                headerBg: hex(0x11141C),
                statusBg: hex(0x11141C),
                drawerBg: hex(0x0E1118),
                searchBg: hex(0x171B26),
                tabActiveBg: hex(0x1D2230),
                tabHoverBg: SwiftUI.Color.white.opacity(0.06),
                border: SwiftUI.Color.white.opacity(0.08),
                textPrimary: hex(0xEDF2F7),
                textSecondary: hex(0x94A3B8),
                textMuted: hex(0x64748B),
                hoverBg: SwiftUI.Color.white.opacity(0.07),
                activeAccentBg: hex(0x7AA2F7).opacity(0.16),
                activeAccentText: hex(0x7AA2F7),
                warnBg: hex(0xF59E0B).opacity(0.14),
                warnText: hex(0xFBBF24)
            )

        case .nord:
            return TerminalChromePalette(
                isDark: true,
                canvasBg: hex(0x2E3440),
                headerBg: hex(0x272C36),
                statusBg: hex(0x272C36),
                drawerBg: hex(0x2A303C),
                searchBg: hex(0x363D4B),
                tabActiveBg: hex(0x3B4252),
                tabHoverBg: SwiftUI.Color.white.opacity(0.06),
                border: SwiftUI.Color.white.opacity(0.09),
                textPrimary: hex(0xECEFF4),
                textSecondary: hex(0xB8C2D1),
                textMuted: hex(0x8893A6),
                hoverBg: SwiftUI.Color.white.opacity(0.08),
                activeAccentBg: hex(0x88C0D0).opacity(0.16),
                activeAccentText: hex(0x88C0D0),
                warnBg: hex(0xEBCB8B).opacity(0.16),
                warnText: hex(0xEBCB8B)
            )

        case .paperLight:
            return TerminalChromePalette(
                isDark: false,
                canvasBg: hex(0xF8FAFC),
                headerBg: hex(0xF1F4F8),
                statusBg: hex(0xF1F4F8),
                drawerBg: hex(0xF4F6FA),
                searchBg: SwiftUI.Color.white,
                tabActiveBg: SwiftUI.Color.white,
                tabHoverBg: SwiftUI.Color.black.opacity(0.045),
                border: SwiftUI.Color.black.opacity(0.08),
                textPrimary: hex(0x111827),
                textSecondary: hex(0x4B5563),
                textMuted: hex(0x6B7280),
                hoverBg: SwiftUI.Color.black.opacity(0.055),
                activeAccentBg: hex(0x0284C7).opacity(0.11),
                activeAccentText: hex(0x0284C7),
                warnBg: hex(0xF59E0B).opacity(0.12),
                warnText: hex(0xB45309)
            )

        case .solarizedLight:
            return TerminalChromePalette(
                isDark: false,
                canvasBg: hex(0xFDF6E3),
                headerBg: hex(0xF4ECD7),
                statusBg: hex(0xF4ECD7),
                drawerBg: hex(0xF7F0DC),
                searchBg: hex(0xFDF6E3),
                tabActiveBg: hex(0xFDF6E3),
                tabHoverBg: SwiftUI.Color.black.opacity(0.045),
                border: SwiftUI.Color.black.opacity(0.09),
                textPrimary: hex(0x073642),
                textSecondary: hex(0x586E75),
                textMuted: hex(0x839496),
                hoverBg: SwiftUI.Color.black.opacity(0.05),
                activeAccentBg: hex(0x268BD2).opacity(0.12),
                activeAccentText: hex(0x268BD2),
                warnBg: hex(0xB58900).opacity(0.13),
                warnText: hex(0x8F6D00)
            )
        }
    }

    @MainActor
    static func resolve(theme: TerminalColorTheme, appearance: AppAppearanceMode) -> TerminalChromePalette {
        resolve(theme: theme, isSystemDark: appearance.isEffectivelyDark)
    }

    private static func hex(_ value: UInt32) -> SwiftUI.Color {
        let r = Double((value >> 16) & 0xFF) / 255.0
        let g = Double((value >> 8) & 0xFF) / 255.0
        let b = Double(value & 0xFF) / 255.0
        return SwiftUI.Color(red: r, green: g, blue: b)
    }
}

/// Concise human-facing AI guardrail mode label & tint shown in the terminal status bar.
struct TerminalAiModePresentation: Equatable {
    let tier: HostTier
    let shortLabel: String
    let menuTitle: String
    let dotColor: SwiftUI.Color

    static func forTier(_ tier: HostTier) -> TerminalAiModePresentation {
        switch tier {
        case .dev:
            return TerminalAiModePresentation(
                tier: .dev,
                shortLabel: "宽松",
                menuTitle: "宽松 · 开发机 (DEV)",
                dotColor: SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51)
            )
        case .staging:
            return TerminalAiModePresentation(
                tier: .staging,
                shortLabel: "平衡",
                menuTitle: "平衡 · 预发机 (STG)",
                dotColor: SwiftUI.Color(red: 0.22, green: 0.74, blue: 0.97)
            )
        case .prod:
            return TerminalAiModePresentation(
                tier: .prod,
                shortLabel: "严格",
                menuTitle: "严格 · 生产机 (PROD)",
                dotColor: SwiftUI.Color(red: 0.96, green: 0.62, blue: 0.04)
            )
        case .hardware:
            return TerminalAiModePresentation(
                tier: .hardware,
                shortLabel: "真机",
                menuTitle: "真机 · 硬件节点 (HW)",
                dotColor: SwiftUI.Color(red: 0.98, green: 0.45, blue: 0.09)
            )
        case .readOnly:
            return TerminalAiModePresentation(
                tier: .readOnly,
                shortLabel: "只读",
                menuTitle: "只读 · 禁止写入 (RO)",
                dotColor: SwiftUI.Color(red: 0.58, green: 0.64, blue: 0.72)
            )
        }
    }

    static let quickSwitchTiers: [HostTier] = [.dev, .staging, .prod, .readOnly]
}

/// Pure, unit-testable buffer line search helper for `⌘F` inside embedded SwiftTerm sessions.
enum TerminalBufferSearchEngine {
    struct Match: Equatable {
        let row: Int
        let linePreview: String
    }

    static func findMatches(in text: String, query: String, caseSensitive: Bool = false) -> [Match] {
        let needle = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !needle.isEmpty else { return [] }
        let options: String.CompareOptions = caseSensitive ? [] : [.caseInsensitive]
        let lines = text.split(separator: "\n", omittingEmptySubsequences: false)
        var results: [Match] = []
        results.reserveCapacity(32)
        for (idx, lineSub) in lines.enumerated() {
            let line = String(lineSub)
            if line.range(of: needle, options: options) != nil {
                let preview = line.trimmingCharacters(in: .whitespacesAndNewlines)
                results.append(Match(row: idx, linePreview: preview))
            }
        }
        return results
    }
}

/// Native macOS HIG borderless toolbar icon button tailored to the active terminal chrome palette.
struct TerminalBorderlessIconButton: View {
    let systemName: String
    let helpText: String
    let chrome: TerminalChromePalette
    var isActive: Bool = false
    var size: CGFloat = 26
    var iconSize: CGFloat = 12
    let action: () -> Void

    @State private var isHovered = false

    var body: some View {
        Button(action: action) {
            Image(systemName: systemName)
                .font(.system(size: iconSize, weight: .medium))
                .foregroundStyle(
                    isActive
                        ? chrome.activeAccentText
                        : (isHovered ? chrome.textPrimary : chrome.textSecondary)
                )
                .frame(width: size, height: size)
                .background(
                    isActive
                        ? chrome.activeAccentBg
                        : (isHovered ? chrome.hoverBg : SwiftUI.Color.clear),
                    in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                )
                .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
        .help(helpText)
    }
}

/// Floating top-right in-terminal search bar (`⌘F`) that scans live SwiftTerm scrollback
/// and scrolls the viewport directly to the selected match.
struct TerminalSearchOverlayView: View {
    @ObservedObject var session: TerminalSession
    let chrome: TerminalChromePalette
    let onClose: () -> Void

    @State private var query: String = ""
    @State private var matches: [TerminalBufferSearchEngine.Match] = []
    @State private var currentIndex: Int = 0
    @FocusState private var isFieldFocused: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 7) {
                Image(systemName: "magnifyingglass")
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(chrome.textMuted)

                TextField("搜索终端输出…", text: $query)
                    .textFieldStyle(.plain)
                    .font(.system(size: 12))
                    .foregroundStyle(chrome.textPrimary)
                    .focused($isFieldFocused)
                    .frame(width: 170)
                    .onSubmit {
                        stepMatch(delta: 1)
                    }

                if !query.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    Text(matches.isEmpty ? "无结果" : "\(currentIndex + 1)/\(matches.count)")
                        .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                        .foregroundStyle(matches.isEmpty ? chrome.warnText : chrome.textMuted)
                        .fixedSize()
                }

                TerminalBorderlessIconButton(
                    systemName: "chevron.up",
                    helpText: "上一处匹配",
                    chrome: chrome,
                    size: 22,
                    iconSize: 10.5
                ) {
                    stepMatch(delta: -1)
                }
                .disabled(matches.isEmpty)

                TerminalBorderlessIconButton(
                    systemName: "chevron.down",
                    helpText: "下一处匹配",
                    chrome: chrome,
                    size: 22,
                    iconSize: 10.5
                ) {
                    stepMatch(delta: 1)
                }
                .disabled(matches.isEmpty)

                TerminalBorderlessIconButton(
                    systemName: "xmark",
                    helpText: "关闭搜索 (Esc)",
                    chrome: chrome,
                    size: 22,
                    iconSize: 10
                ) {
                    onClose()
                }
            }

            if !matches.isEmpty, currentIndex < matches.count {
                let preview = matches[currentIndex].linePreview
                if !preview.isEmpty {
                    Text(preview)
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundStyle(chrome.textSecondary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .frame(maxWidth: 292, alignment: .leading)
                }
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .background(chrome.searchBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 9, style: .continuous)
                .strokeBorder(chrome.border, lineWidth: 1)
        )
        .shadow(color: SwiftUI.Color.black.opacity(chrome.isDark ? 0.38 : 0.12), radius: 14, x: 0, y: 6)
        .onAppear {
            isFieldFocused = true
            runSearch(jumpToLatest: true)
        }
        .onChange(of: query) { _, _ in
            runSearch(jumpToLatest: true)
        }
        .onExitCommand {
            onClose()
        }
    }

    private func runSearch(jumpToLatest: Bool) {
        let bufferText = session.captureScrollbackText()
        let found = TerminalBufferSearchEngine.findMatches(in: bufferText, query: query)
        matches = found
        if found.isEmpty {
            currentIndex = 0
            return
        }
        currentIndex = jumpToLatest ? (found.count - 1) : 0
        jumpToCurrentMatch()
    }

    private func stepMatch(delta: Int) {
        if matches.isEmpty {
            runSearch(jumpToLatest: true)
            return
        }
        let count = matches.count
        currentIndex = (currentIndex + delta + count) % count
        jumpToCurrentMatch()
    }

    private func jumpToCurrentMatch() {
        guard currentIndex >= 0, currentIndex < matches.count else { return }
        session.scrollToBufferRow(matches[currentIndex].row)
    }
}

/// 28pt pro bottom status bar inside `TerminalWorkspaceView` showing endpoint, live telemetry,
/// one-click AI guardrail tier switch, and SFTP/split toggles.
struct TerminalStatusBarView: View {
    @ObservedObject var store: AppStore
    @ObservedObject var session: TerminalSession
    let chrome: TerminalChromePalette
    let isSplitOpen: Bool
    let isSftpOpen: Bool
    let onToggleSplit: () -> Void
    let onToggleSftp: () -> Void

    @State private var copiedAddress = false

    private var snapshot: HostSnapshot? {
        store.snapshots[session.host.id]
    }

    private var effectiveRttMs: UInt32 {
        snapshot?.active_endpoint?.rtt_ms ?? session.rttMs
    }

    private var statusDotColor: SwiftUI.Color {
        switch session.state {
        case .running: return SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51)
        case .connecting: return chrome.textMuted
        case .exited, .failed: return SwiftUI.Color(red: 0.96, green: 0.62, blue: 0.04)
        }
    }

    private var memoryPercent: Int? {
        guard let mem = snapshot?.memory, mem.total_bytes > 0 else { return nil }
        return Int((Double(mem.used_bytes) / Double(mem.total_bytes) * 100.0).rounded())
    }

    private var currentAiPresentation: TerminalAiModePresentation {
        TerminalAiModePresentation.forTier(store.hostTier(for: session.host.id))
    }

    var body: some View {
        HStack(spacing: 12) {
            // Left: Connection Identity & Live Telemetry
            HStack(spacing: 10) {
                Button {
                    let cmd = session.endpointPort == 22
                        ? "ssh \(session.host.username)@\(session.endpointAddress)"
                        : "ssh -p \(session.endpointPort) \(session.host.username)@\(session.endpointAddress)"
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(cmd, forType: .string)
                    copiedAddress = true
                    Task {
                        try? await Task.sleep(for: .seconds(1.2))
                        copiedAddress = false
                    }
                } label: {
                    HStack(spacing: 5) {
                        Circle()
                            .fill(statusDotColor)
                            .frame(width: 6, height: 6)
                        Text(copiedAddress ? "已复制 SSH 命令" : "\(session.host.username)@\(session.endpointAddress):\(session.endpointPort)")
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundStyle(copiedAddress ? chrome.activeAccentText : chrome.textSecondary)
                            .lineLimit(1)
                    }
                }
                .buttonStyle(.plain)
                .help("点击复制 SSH 连接命令")

                if effectiveRttMs > 0 {
                    statusDivider
                    HStack(spacing: 4) {
                        Text("RTT")
                            .font(.system(size: 10, design: .monospaced))
                            .foregroundStyle(chrome.textMuted)
                        Text("\(effectiveRttMs)ms")
                            .font(.system(size: 11, weight: .medium, design: .monospaced))
                            .foregroundStyle(latencyTint(effectiveRttMs))
                    }
                }

                if let cpu = snapshot?.cpu_percent {
                    statusDivider
                    HStack(spacing: 4) {
                        Text("CPU")
                            .font(.system(size: 10, design: .monospaced))
                            .foregroundStyle(chrome.textMuted)
                        Text("\(Int(cpu.rounded()))%")
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundStyle(cpu >= 85 ? chrome.warnText : chrome.textSecondary)
                    }
                }

                if let memPct = memoryPercent {
                    statusDivider
                    HStack(spacing: 4) {
                        Text("MEM")
                            .font(.system(size: 10, design: .monospaced))
                            .foregroundStyle(chrome.textMuted)
                        Text("\(memPct)%")
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundStyle(memPct >= 88 ? chrome.warnText : chrome.textSecondary)
                    }
                }
            }

            Spacer(minLength: 8)

            // Right: One-click AI Guardrail Preset + Drawer/Split Toggles
            HStack(spacing: 8) {
                Menu {
                    ForEach(TerminalAiModePresentation.quickSwitchTiers, id: \.self) { tier in
                        aiTierMenuButton(tier)
                    }
                } label: {
                    HStack(spacing: 5) {
                        Circle()
                            .fill(currentAiPresentation.dotColor)
                            .frame(width: 5.5, height: 5.5)
                        Text("AI 权限：\(currentAiPresentation.shortLabel)")
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(chrome.textSecondary)
                    }
                    .padding(.horizontal, 7)
                    .padding(.vertical, 2.5)
                    .background(chrome.hoverBg, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                }
                .menuStyle(.borderlessButton)
                .fixedSize()
                .help("快速切换当前主机的 AI 安全护栏等级")

                statusTogglePill(
                    title: "SFTP",
                    isActive: isSftpOpen,
                    help: "展开/收起右侧 SFTP 文件抽屉 (⌘E)",
                    action: onToggleSftp
                )

                statusTogglePill(
                    title: "分屏",
                    isActive: isSplitOpen,
                    help: "并排双终端分屏 (⌘D)",
                    action: onToggleSplit
                )
            }
        }
        .padding(.horizontal, 12)
        .frame(height: 28)
        .background(chrome.statusBg)
        .overlay(alignment: .top) {
            Rectangle().fill(chrome.border).frame(height: 1)
        }
    }

    private func aiTierMenuButton(_ tier: HostTier) -> some View {
        let pres = TerminalAiModePresentation.forTier(tier)
        return Button {
            Task {
                _ = try? await store.updateHostSecurityPolicy(
                    host: session.host.id,
                    tier: tier
                )
            }
        } label: {
            if tier == currentAiPresentation.tier {
                Label(pres.menuTitle, systemImage: "checkmark")
            } else {
                Text(pres.menuTitle)
            }
        }
    }

    private var statusDivider: some View {
        Text("·")
            .font(.system(size: 11, weight: .semibold))
            .foregroundStyle(chrome.textMuted.opacity(0.6))
    }

    private func latencyTint(_ rtt: UInt32) -> SwiftUI.Color {
        if rtt < 60 { return SwiftUI.Color(red: 0.06, green: 0.73, blue: 0.51) }
        if rtt < 180 { return chrome.warnText }
        return SwiftUI.Color(red: 0.97, green: 0.44, blue: 0.44)
    }

    private func statusTogglePill(
        title: String,
        isActive: Bool,
        help: String,
        action: @escaping () -> Void
    ) -> some View {
        Button(action: action) {
            Text(title)
                .font(.system(size: 11, weight: isActive ? .semibold : .regular))
                .foregroundStyle(isActive ? chrome.activeAccentText : chrome.textMuted)
                .padding(.horizontal, 6)
                .padding(.vertical, 2)
                .background(
                    isActive ? chrome.activeAccentBg : SwiftUI.Color.clear,
                    in: RoundedRectangle(cornerRadius: 4, style: .continuous)
                )
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .help(help)
    }
}
