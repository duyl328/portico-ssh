import SwiftUI

/// Compact 256pt right-side SFTP slide-over drawer (`⌘E`) powered by `RemoteFilesCoordinator.shared`,
/// letting users browse files, `cd`, download, or insert paths into the live terminal without leaving the shell.
struct TerminalSlideOverSftpDrawer: View {
    @ObservedObject var store: AppStore
    @ObservedObject var coordinator: RemoteFilesCoordinator
    @ObservedObject var session: TerminalSession
    let chrome: TerminalChromePalette
    let onClose: () -> Void
    let onOpenFullFiles: () -> Void

    @State private var currentDir: String = "/"
    @State private var hoveredPath: String?
    @State private var toastText: String?

    private var entries: [RemoteFileEntry] {
        _ = coordinator.filesystemRevision
        return coordinator.entries(for: session.host, at: currentDir)
            .sorted { lhs, rhs in
                if lhs.isDirectory != rhs.isDirectory { return lhs.isDirectory }
                return lhs.name.localizedCaseInsensitiveCompare(rhs.name) == .orderedAscending
            }
    }

    private var isLoading: Bool {
        coordinator.isLoading(hostId: session.host.id, path: currentDir)
    }

    private var errorText: String? {
        coordinator.errorMessage(hostId: session.host.id, path: currentDir)
    }

    var body: some View {
        VStack(spacing: 0) {
            // Drawer Header
            HStack(spacing: 6) {
                Image(systemName: "folder")
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(chrome.textSecondary)

                Text(currentDir)
                    .font(.system(size: 11, weight: .medium, design: .monospaced))
                    .foregroundStyle(chrome.textPrimary)
                    .lineLimit(1)
                    .truncationMode(.head)

                Spacer(minLength: 4)

                if currentDir != "/" {
                    TerminalBorderlessIconButton(
                        systemName: "arrow.up",
                        helpText: "返回上级目录",
                        chrome: chrome,
                        size: 22,
                        iconSize: 10.5
                    ) {
                        navigate(to: parentRemotePath(currentDir))
                    }
                }

                TerminalBorderlessIconButton(
                    systemName: "arrow.clockwise",
                    helpText: "刷新目录",
                    chrome: chrome,
                    size: 22,
                    iconSize: 10.5
                ) {
                    Task { await reload(force: true) }
                }

                TerminalBorderlessIconButton(
                    systemName: "xmark",
                    helpText: "关闭 SFTP 抽屉 (⌘E)",
                    chrome: chrome,
                    size: 22,
                    iconSize: 10
                ) {
                    onClose()
                }
            }
            .padding(.horizontal, 10)
            .frame(height: 36)

            Rectangle().fill(chrome.border).frame(height: 1)

            // Directory Listing
            if isLoading && entries.isEmpty {
                VStack(spacing: 8) {
                    ProgressView()
                        .controlSize(.small)
                    Text("正在读取远程目录…")
                        .font(.system(size: 11))
                        .foregroundStyle(chrome.textMuted)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if let err = errorText, entries.isEmpty {
                VStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle")
                        .font(.system(size: 16))
                        .foregroundStyle(chrome.warnText)
                    Text(err)
                        .font(.system(size: 11))
                        .foregroundStyle(chrome.textSecondary)
                        .multilineTextAlignment(.center)
                        .padding(.horizontal, 12)
                    Button("重试") {
                        Task { await reload(force: true) }
                    }
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(chrome.activeAccentText)
                    .buttonStyle(.plain)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if entries.isEmpty {
                VStack(spacing: 6) {
                    Text("目录为空")
                        .font(.system(size: 11.5))
                        .foregroundStyle(chrome.textMuted)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                ScrollView(.vertical, showsIndicators: true) {
                    LazyVStack(spacing: 1) {
                        ForEach(entries) { entry in
                            drawerRow(entry)
                        }
                    }
                    .padding(.vertical, 5)
                    .padding(.horizontal, 6)
                }
            }

            Rectangle().fill(chrome.border).frame(height: 1)

            // Compact Footer
            HStack(spacing: 8) {
                if let toastText {
                    Text(toastText)
                        .font(.system(size: 10.5))
                        .foregroundStyle(chrome.activeAccentText)
                        .lineLimit(1)
                } else {
                    Button {
                        session.sendText("cd \(shellQuoted(currentDir))\n")
                        flashToast("已在终端切换目录")
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "terminal")
                                .font(.system(size: 10))
                            Text("终端 cd 到此处")
                                .font(.system(size: 10.5, weight: .medium))
                        }
                        .foregroundStyle(chrome.textSecondary)
                    }
                    .buttonStyle(.plain)
                }

                Spacer(minLength: 4)

                Button {
                    onOpenFullFiles()
                } label: {
                    Text("完整文件页")
                        .font(.system(size: 10.5, weight: .medium))
                        .foregroundStyle(chrome.activeAccentText)
                }
                .buttonStyle(.plain)
            }
            .padding(.horizontal, 10)
            .frame(height: 30)
        }
        .frame(width: 256)
        .background(chrome.drawerBg)
        .overlay(alignment: .leading) {
            Rectangle().fill(chrome.border).frame(width: 1)
        }
        .task(id: session.host.id) {
            let initial = session.workingDir ?? coordinator.defaultPath(for: session.host)
            currentDir = normalizeRemotePath(initial)
            await reload(force: false)
        }
    }

    private func drawerRow(_ entry: RemoteFileEntry) -> some View {
        TerminalSftpDrawerRow(
            entry: entry,
            chrome: chrome,
            isHovered: hoveredPath == entry.path,
            onHoverChanged: { isHover in
                hoveredPath = isHover ? entry.path : (hoveredPath == entry.path ? nil : hoveredPath)
            },
            onTap: {
                if entry.isDirectory {
                    navigate(to: entry.path)
                } else {
                    session.sendText(shellQuoted(entry.path))
                    flashToast("已插入路径")
                }
            },
            onInsertPath: {
                session.sendText(shellQuoted(entry.path))
                flashToast("已插入路径")
            },
            onDownload: entry.isDirectory ? nil : {
                Task {
                    _ = await coordinator.enqueueDownloads(
                        from: session.host,
                        entries: [entry],
                        client: store.client
                    )
                    flashToast("已加入下载队列")
                }
            }
        )
    }

    private func navigate(to path: String) {
        currentDir = normalizeRemotePath(path)
        Task { await reload(force: false) }
    }

    private func reload(force: Bool) async {
        if let resolved = await coordinator.loadDirectory(
            host: session.host,
            path: currentDir,
            client: store.client,
            force: force,
            silent: !force && coordinator.hasCachedDirectory(hostId: session.host.id, path: currentDir),
            maxCacheAge: force ? 0 : 12
        ) {
            currentDir = resolved
        }
    }

    private func flashToast(_ text: String) {
        toastText = text
        Task {
            try? await Task.sleep(for: .seconds(1.5))
            if toastText == text {
                toastText = nil
            }
        }
    }

    private func shellQuoted(_ path: String) -> String {
        if path.rangeOfCharacter(from: .whitespacesAndNewlines) == nil && !path.contains("'") {
            return path
        }
        return "'" + path.replacingOccurrences(of: "'", with: "'\\''") + "'"
    }
}

/// Fixed-height (`28pt`) SFTP drawer file row with zero vertical or horizontal layout shift on hover.
struct TerminalSftpDrawerRow: View {
    let entry: RemoteFileEntry
    let chrome: TerminalChromePalette
    let isHovered: Bool
    let onHoverChanged: (Bool) -> Void
    let onTap: () -> Void
    let onInsertPath: () -> Void
    let onDownload: (() -> Void)?

    var body: some View {
        HStack(spacing: 7) {
            Image(systemName: entry.isDirectory ? "folder.fill" : "doc.text")
                .font(.system(size: 11))
                .foregroundStyle(entry.isDirectory ? chrome.activeAccentText.opacity(0.9) : chrome.textMuted)
                .frame(width: 14)

            Text(entry.name)
                .font(.system(size: 11.5))
                .foregroundStyle(chrome.textPrimary)
                .lineLimit(1)
                .truncationMode(.middle)

            Spacer(minLength: 4)

            if !entry.isDirectory {
                Text(Self.formatCompactBytes(entry.sizeBytes))
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundStyle(chrome.textMuted)
                    .lineLimit(1)
                    .fixedSize()
                    .opacity(isHovered ? 0 : 1)
            }
        }
        .padding(.horizontal, 7)
        .frame(height: 28)
        .background(isHovered ? chrome.hoverBg : SwiftUI.Color.clear, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
        .overlay(alignment: .trailing) {
            HStack(spacing: 2) {
                Button(action: onInsertPath) {
                    Image(systemName: "text.insert")
                        .font(.system(size: 10))
                        .foregroundStyle(chrome.textSecondary)
                        .frame(width: 18, height: 18)
                }
                .buttonStyle(.plain)
                .help("将路径插入终端光标处")

                if let onDownload {
                    Button(action: onDownload) {
                        Image(systemName: "arrow.down.circle")
                            .font(.system(size: 10.5))
                            .foregroundStyle(chrome.textSecondary)
                            .frame(width: 18, height: 18)
                    }
                    .buttonStyle(.plain)
                    .help("下载到本地")
                }
            }
            .padding(.leading, 10)
            .padding(.trailing, 5)
            .frame(height: 24)
            .background(
                LinearGradient(
                    colors: [chrome.hoverBg.opacity(0), chrome.hoverBg.opacity(0.95), chrome.hoverBg],
                    startPoint: .leading,
                    endPoint: .trailing
                )
                .clipShape(RoundedRectangle(cornerRadius: 5, style: .continuous))
            )
            .opacity(isHovered ? 1 : 0)
            .allowsHitTesting(isHovered)
        }
        .contentShape(Rectangle())
        .onHover(perform: onHoverChanged)
        .onTapGesture(perform: onTap)
    }

    private static func formatCompactBytes(_ bytes: UInt64) -> String {
        if bytes < 1024 { return "\(bytes)B" }
        let kb = Double(bytes) / 1024.0
        if kb < 1024 { return String(format: "%.0fK", kb) }
        let mb = kb / 1024.0
        if mb < 1024 { return String(format: "%.1fM", mb) }
        return String(format: "%.1fG", mb / 1024.0)
    }
}
