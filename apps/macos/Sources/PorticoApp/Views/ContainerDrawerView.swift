import SwiftUI

/// Renders text with real-time case-insensitive substring highlight for live filtering.
struct HighlightedMatchText: View {
    let text: String
    let query: String
    let font: Font
    let baseColor: Color

    var body: some View {
        Text(buildAttributed())
            .font(font)
    }

    private func buildAttributed() -> AttributedString {
        var attributed = AttributedString(text)
        attributed.foregroundColor = baseColor

        let q = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !q.isEmpty else { return attributed }

        var searchRange = attributed.startIndex..<attributed.endIndex
        while let range = attributed[searchRange].range(of: q, options: [.caseInsensitive, .diacriticInsensitive]) {
            attributed[range].backgroundColor = Color.orange.opacity(0.24)
            attributed[range].foregroundColor = PorticoTheme.textPrimary
            attributed[range].inlinePresentationIntent = .stronglyEmphasized
            searchRange = range.upperBound..<attributed.endIndex
        }
        return attributed
    }
}

/// Bottom-docked resizable multi-tab drawer inside `ContainersView` for real-time container logs
/// and interactive `docker exec` shells (reuses native AppKit resize handle & Metal SwiftTerm).
struct DockedContainerTerminalView: View {
    @ObservedObject var store: AppStore
    let sessions: [TerminalSession]
    let activeSession: TerminalSession
    @Binding var height: CGFloat
    var maxHeight: CGFloat = 760
    var onCommitHeight: ((CGFloat) -> Void)? = nil

    var body: some View {
        VStack(spacing: 0) {
            // Native AppKit Draggable Resize Handle
            ZStack {
                Rectangle()
                    .fill(PorticoTheme.divider)
                    .frame(height: 1)
                Capsule()
                    .fill(PorticoTheme.textTertiary.opacity(0.35))
                    .frame(width: 34, height: 3.5)
                TerminalResizeHandle(
                    height: $height,
                    minHeight: 160,
                    maxHeight: maxHeight,
                    onCommit: onCommitHeight
                )
            }
            .frame(height: 12)
            .frame(maxWidth: .infinity)

            // Multi-Tab Container Drawer Bar
            HStack(spacing: 8) {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 5) {
                        ForEach(sessions) { session in
                            TerminalSessionTab(
                                session: session,
                                isActive: session.id == activeSession.id,
                                compact: true,
                                onSelect: { store.selectContainerDrawerSession(session.id) },
                                onClose: { store.closeTerminalSession(session.id) }
                            )
                        }
                    }
                }

                Spacer(minLength: 6)

                HStack(spacing: 4) {
                    Button {
                        Task { await store.reconnectTerminalSession(activeSession) }
                    } label: {
                        Image(systemName: "arrow.clockwise")
                            .font(.system(size: 10.5))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(width: 24, height: 24)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help("重新连接")

                    Button {
                        store.expandTerminalToFullWorkspace(activeSession)
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "arrow.up.left.and.arrow.down.right")
                                .font(.system(size: 10))
                            Text("全屏终端")
                                .font(.system(size: 11, weight: .medium))
                        }
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 4)
                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 6, style: .continuous)
                                .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                        )
                    }
                    .buttonStyle(.plain)
                    .help("放大进入全屏终端页 (⇧⌘F)")

                    Button {
                        store.hideContainerDrawer()
                    } label: {
                        Image(systemName: "chevron.down")
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(width: 24, height: 24)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help("收起抽屉（日志与终端会话继续在后台运行）")
                }
            }
            .padding(.horizontal, 14)
            .frame(height: 36)
            .background(PorticoTheme.subBg.opacity(0.85))

            if case .exited(let code) = activeSession.state {
                HStack(spacing: 10) {
                    Image(systemName: "bolt.slash")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.warn)
                    Text("容器会话已中断（退出码 \(code.map(String.init) ?? "-")）")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.warn)
                    Spacer()
                    Button("重新连接") {
                        Task { await store.reconnectTerminalSession(activeSession) }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    Button("关闭") {
                        store.closeTerminalSession(activeSession.id)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
                .padding(.horizontal, 14)
                .padding(.vertical, 6)
                .background(PorticoTheme.warnSoft)
            }

            EmbeddedTerminalHostView(session: activeSession)
                .id(activeSession.id)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                )
                .padding(.horizontal, 10)
                .padding(.bottom, 10)
                .padding(.top, 4)
                .background(PorticoTheme.workspaceBg)
        }
        .frame(height: height)
        .background(PorticoTheme.workspaceBg)
    }
}
