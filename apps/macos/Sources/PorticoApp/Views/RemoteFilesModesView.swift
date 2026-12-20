import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// Shared interaction callbacks passed into Grid / List / Columns renderers.
struct RemoteFileRowCallbacks {
    let isSelected: (RemoteFileEntry) -> Bool
    let isCut: (RemoteFileEntry) -> Bool
    let isCopied: (RemoteFileEntry) -> Bool
    let isEditing: (RemoteFileEntry) -> Bool
    let computedDirSize: (RemoteFileEntry) -> ComputedDirSize?
    let isComputingDirSize: (RemoteFileEntry) -> Bool
    let onSelect: (RemoteFileEntry, NSEvent.ModifierFlags) -> Void
    let onClearSelection: () -> Void
    let onOpen: (RemoteFileEntry) -> Void
    let onOpenWithApp: (RemoteFileEntry, URL?) -> Void
    let onCopy: (RemoteFileEntry) -> Void
    let onCut: (RemoteFileEntry) -> Void
    let onDownload: (RemoteFileEntry) -> Void
    let onChmod: (RemoteFileEntry) -> Void
    let onComputeDirSize: (RemoteFileEntry) -> Void
    let onFollowSymlink: (RemoteFileEntry) -> Void
    let onExtractArchive: (RemoteFileEntry) -> Void
    let onDragProvider: (RemoteFileEntry, String) -> NSItemProvider
    let onContextMenu: (RemoteFileEntry, String) -> [NativeMenuEntry]
    let onDirectoryContextMenu: (String) -> [NativeMenuEntry]
}

/// Renders a filename with subtle high-contrast highlight spans on any substring/regex match.
func highlightedFilenameText(
    _ name: String,
    query: String,
    useRegex: Bool,
    baseColor: Color
) -> Text {
    let trimmed = query.trimmingCharacters(in: .whitespacesAndNewlines)
    guard !trimmed.isEmpty else {
        return Text(name).foregroundStyle(baseColor)
    }

    var attr = AttributedString(name)
    attr.foregroundColor = baseColor

    var ranges: [Range<String.Index>] = []
    if useRegex {
        if let regex = try? NSRegularExpression(pattern: trimmed, options: [.caseInsensitive]) {
            let nsRange = NSRange(name.startIndex..., in: name)
            for match in regex.matches(in: name, options: [], range: nsRange) {
                if match.range.length > 0, let r = Range(match.range, in: name) {
                    ranges.append(r)
                }
            }
        }
    } else {
        var searchStart = name.startIndex
        while searchStart < name.endIndex,
              let r = name.range(of: trimmed, options: [.caseInsensitive], range: searchStart..<name.endIndex)
        {
            ranges.append(r)
            searchStart = r.upperBound
        }
    }

    for r in ranges {
        if let lower = AttributedString.Index(r.lowerBound, within: attr),
           let upper = AttributedString.Index(r.upperBound, within: attr)
        {
            attr[lower..<upper].backgroundColor = PorticoTheme.warn.opacity(0.32)
            attr[lower..<upper].foregroundColor = PorticoTheme.textPrimary
        }
    }
    return Text(attr)
}

// MARK: - 1. Finder-Style Icon Grid View (⌘1)
struct RemoteFilesGridModeView: View {
    let entries: [RemoteFileEntry]
    let currentDir: String
    let primarySelectedPath: String?
    var highlightQuery: String = ""
    var highlightUseRegex: Bool = false
    let callbacks: RemoteFileRowCallbacks
    let onGridColumnCountChange: (Int) -> Void

    private let tileWidth: CGFloat = 128
    private let gridSpacing: CGFloat = 12
    private let horizontalPadding: CGFloat = 18

    var body: some View {
        GeometryReader { geo in
            let usable = max(tileWidth, geo.size.width - horizontalPadding * 2)
            let colCount = max(1, Int((usable + gridSpacing) / (tileWidth + gridSpacing)))
            let columns = Array(repeating: GridItem(.flexible(minimum: 112, maximum: 156), spacing: gridSpacing), count: colCount)

            ScrollViewReader { proxy in
                ScrollView {
                    LazyVGrid(columns: columns, spacing: 14) {
                        ForEach(entries) { entry in
                            GridFileTile(
                                entry: entry,
                                highlightQuery: highlightQuery,
                                highlightUseRegex: highlightUseRegex,
                                isSelected: callbacks.isSelected(entry),
                                isCut: callbacks.isCut(entry),
                                isCopied: callbacks.isCopied(entry),
                                isEditing: callbacks.isEditing(entry),
                                computedSize: callbacks.computedDirSize(entry),
                                isComputingSize: callbacks.isComputingDirSize(entry),
                                onSelect: { mods in callbacks.onSelect(entry, mods) },
                                onOpen: { callbacks.onOpen(entry) },
                                onDragProvider: { callbacks.onDragProvider(entry, currentDir) },
                                onContextMenu: { callbacks.onContextMenu(entry, currentDir) }
                            )
                            .id(entry.path)
                        }
                    }
                    .padding(.horizontal, horizontalPadding)
                    .padding(.vertical, 16)
                    .frame(minWidth: geo.size.width, minHeight: geo.size.height, alignment: .topLeading)
                    .contentShape(Rectangle())
                    .onTapGesture { callbacks.onClearSelection() }
                }
                .nativeContextMenu { callbacks.onDirectoryContextMenu(currentDir) }
                .onAppear { onGridColumnCountChange(colCount) }
                .onChange(of: colCount) { _, newVal in onGridColumnCountChange(newVal) }
                .onChange(of: primarySelectedPath) { _, newPath in
                    if let newPath {
                        withAnimation(.easeOut(duration: 0.14)) {
                            proxy.scrollTo(newPath, anchor: .center)
                        }
                    }
                }
            }
        }
    }
}

private struct GridFileTile: View {
    let entry: RemoteFileEntry
    let highlightQuery: String
    let highlightUseRegex: Bool
    let isSelected: Bool
    let isCut: Bool
    let isCopied: Bool
    let isEditing: Bool
    let computedSize: ComputedDirSize?
    let isComputingSize: Bool
    let onSelect: (NSEvent.ModifierFlags) -> Void
    let onOpen: () -> Void
    let onDragProvider: () -> NSItemProvider
    let onContextMenu: () -> [NativeMenuEntry]

    @State private var isHovered = false

    private var subtitleText: String {
        if entry.isDirectory {
            if isComputingSize { return "计算中…" }
            if let computed = computedSize { return formatFileSize(computed.totalBytes) }
            return entry.isSymlink ? "链接目录" : "文件夹"
        }
        return formatFileSize(entry.sizeBytes)
    }

    var body: some View {
        VStack(spacing: 7) {
            ZStack(alignment: .topTrailing) {
                FileTypeIconView(entry: entry, size: 52, showLargeBadge: true)
                    .padding(3)

                if isEditing {
                    Circle().fill(PorticoTheme.healthy).frame(width: 7, height: 7).offset(x: -1, y: 1)
                } else if isCut {
                    Circle().fill(PorticoTheme.warn).frame(width: 7, height: 7).offset(x: -1, y: 1)
                } else if isCopied {
                    Circle().fill(PorticoTheme.textSecondary).frame(width: 6, height: 6).offset(x: -1, y: 1)
                }
            }

            VStack(spacing: 2) {
                highlightedFilenameText(
                    entry.name,
                    query: highlightQuery,
                    useRegex: highlightUseRegex,
                    baseColor: entry.isHidden ? PorticoTheme.textSecondary : PorticoTheme.textPrimary
                )
                    .font(.system(size: 11.5, weight: isSelected || entry.isDirectory ? .medium : .regular))
                    .lineLimit(2)
                    .multilineTextAlignment(.center)
                    .truncationMode(.middle)
                    .padding(.horizontal, 5)
                    .padding(.vertical, 1.5)
                    .background(
                        RoundedRectangle(cornerRadius: 5, style: .continuous)
                            .fill(isSelected ? PorticoTheme.navActive : Color.clear)
                    )

                Text(subtitleText)
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(1)
            }
        }
        .frame(maxWidth: .infinity)
        .frame(height: 112, alignment: .top)
        .padding(.vertical, 6)
        .padding(.horizontal, 4)
        .background(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .fill(isSelected ? PorticoTheme.navHover : (isHovered ? PorticoTheme.navHover.opacity(0.6) : Color.clear))
        )
        .opacity(isCut ? 0.45 : 1.0)
        .contentShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        .onHover { isHovered = $0 }
        .onTapGesture {
            let ev = NSApp.currentEvent
            let mods = ev?.modifierFlags ?? []
            onSelect(mods)
            if (ev?.clickCount ?? 1) >= 2 && mods.intersection([.command, .shift]).isEmpty {
                onOpen()
            }
        }
        .onDrag(onDragProvider)
        .nativeContextMenu(onContextMenu)
    }
}

// MARK: - 3. Resizable & Animated Finder-Style Miller Columns View (⌘3)
struct RemoteFilesColumnsModeView: View {
    let host: Host
    let currentDir: String
    let showHidden: Bool
    let filterQuery: String
    let useRegex: Bool
    let sortField: RemoteFileSortField
    let sortAscending: Bool
    let selectedEntry: RemoteFileEntry?
    @ObservedObject var coordinator: RemoteFilesCoordinator
    let client: DaemonClient
    let callbacks: RemoteFileRowCallbacks
    let onNavigateToDir: (String) -> Void
    let onCopyAbsolutePath: (String) -> Void
    let onOpenTerminalAt: (String) -> Void

    private let defaultColumnWidth: CGFloat = 228
    @State private var columnWidths: [String: CGFloat] = [:]

    private func widthBinding(for dirPath: String) -> Binding<CGFloat> {
        Binding(
            get: { columnWidths[dirPath] ?? defaultColumnWidth },
            set: { columnWidths[dirPath] = $0 }
        )
    }

    private var columnDirs: [String] {
        let base = coordinator.defaultPath(for: host)
        let normCurrent = normalizeRemotePath(currentDir)

        var dirs: [String] = []
        let isUnderBase = (normCurrent == base) || normCurrent.hasPrefix(base == "/" ? "/" : base + "/")
        if isUnderBase {
            dirs.append(base)
            if normCurrent != base {
                let tail = String(normCurrent.dropFirst(base == "/" ? 1 : base.count + 1))
                var acc = base
                for part in tail.split(separator: "/") {
                    acc = joinRemotePath(acc, String(part))
                    dirs.append(acc)
                }
            }
        } else {
            let parts = normCurrent.split(separator: "/")
            var acc = ""
            dirs.append("/")
            for part in parts {
                acc += "/\(part)"
                dirs.append(acc)
            }
        }
        if let sel = selectedEntry, sel.isDirectory {
            let normSel = normalizeRemotePath(sel.path)
            if !dirs.contains(normSel) {
                dirs.append(normSel)
            }
        }
        return dirs
    }

    private func sortedColumnItems(_ items: [RemoteFileEntry]) -> [RemoteFileEntry] {
        items.sorted { lhs, rhs in
            if lhs.isDirectory != rhs.isDirectory {
                return lhs.isDirectory
            }
            let ordered: Bool
            switch sortField {
            case .name:
                ordered = lhs.name.localizedCaseInsensitiveCompare(rhs.name) == .orderedAscending
            case .permissions:
                ordered = lhs.permissions < rhs.permissions
            case .owner:
                ordered = "\(lhs.owner):\(lhs.group)".localizedCaseInsensitiveCompare("\(rhs.owner):\(rhs.group)") == .orderedAscending
            case .size:
                let ls = lhs.isDirectory ? (coordinator.computedSize(hostId: host.id, path: lhs.path)?.totalBytes ?? 0) : lhs.sizeBytes
                let rs = rhs.isDirectory ? (coordinator.computedSize(hostId: host.id, path: rhs.path)?.totalBytes ?? 0) : rhs.sizeBytes
                ordered = ls < rs
            case .modified:
                ordered = lhs.modifiedAt < rhs.modifiedAt
            case .kind:
                ordered = lhs.kindLabel.localizedCaseInsensitiveCompare(rhs.kindLabel) == .orderedAscending
            }
            return sortAscending ? ordered : !ordered
        }
    }

    var body: some View {
        GeometryReader { geo in
            let dirs = columnDirs
            let colsTotalWidth = dirs.reduce(CGFloat(0)) { $0 + (columnWidths[$1] ?? defaultColumnWidth) + 7 }
            let remainingPreviewWidth = max(340, geo.size.width - colsTotalWidth)

            ScrollViewReader { hProxy in
                ScrollView(.horizontal, showsIndicators: true) {
                    HStack(spacing: 0) {
                        ForEach(Array(dirs.enumerated()), id: \.element) { idx, dirPath in
                            let rawItems = coordinator.entries(for: host, at: dirPath)
                            let isLoadingCol = coordinator.isLoading(hostId: host.id, path: dirPath) && rawItems.isEmpty
                            let nextDir = (idx + 1 < dirs.count) ? dirs[idx + 1] : nil
                            let isLastColumn = (idx == dirs.count - 1)
                            let filtered = rawItems.filter { item in
                                if item.isHidden && !showHidden { return false }
                                if isLastColumn && !filterQuery.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                                    return RemoteFilesCoordinator.matchesSearch(entry: item, query: filterQuery, useRegex: useRegex).matched
                                }
                                return true
                            }
                            let visible = sortedColumnItems(filtered)

                            HStack(spacing: 0) {
                                millerColumn(
                                    dirPath: dirPath,
                                    width: columnWidths[dirPath] ?? defaultColumnWidth,
                                    bodyMinHeight: max(200, geo.size.height),
                                    items: visible,
                                    isLoading: isLoadingCol,
                                    highlightedPath: nextDir ?? selectedEntry?.path
                                )
                                ColumnResizeHandle(
                                    width: widthBinding(for: dirPath),
                                    minWidth: 150,
                                    maxWidth: 460,
                                    defaultWidth: defaultColumnWidth
                                )
                            }
                            .id(dirPath)
                            .transition(.asymmetric(
                                insertion: .move(edge: .trailing).combined(with: .opacity),
                                removal: .move(edge: .trailing).combined(with: .opacity)
                            ))
                        }

                        if let file = selectedEntry, !file.isDirectory {
                            RemoteFileMetadataInspectorView(
                                file: file,
                                computedDirSize: callbacks.computedDirSize(file),
                                isComputingDirSize: callbacks.isComputingDirSize(file),
                                fillRemainingCentered: true,
                                onEdit: { callbacks.onOpen(file) },
                                onOpenWithApp: { appURL in callbacks.onOpenWithApp(file, appURL) },
                                onCopy: { callbacks.onCopy(file) },
                                onCut: { callbacks.onCut(file) },
                                onDownload: { callbacks.onDownload(file) },
                                onChmod: { callbacks.onChmod(file) },
                                onComputeDirSize: { callbacks.onComputeDirSize(file) },
                                onFollowSymlink: { callbacks.onFollowSymlink(file) },
                                onExtractArchive: { callbacks.onExtractArchive(file) },
                                onCopyPath: { onCopyAbsolutePath(file.path) },
                                onOpenTerminal: { onOpenTerminalAt(parentRemotePath(file.path)) }
                            )
                            .frame(width: remainingPreviewWidth)
                            .frame(maxHeight: .infinity)
                            .id("inspector-\(file.path)")
                            .onAppear {
                                DispatchQueue.main.async {
                                    withAnimation(.spring(response: 0.25, dampingFraction: 0.88)) {
                                        hProxy.scrollTo("miller-trailing-end", anchor: .trailing)
                                    }
                                }
                            }
                            .transition(.asymmetric(
                                insertion: .move(edge: .trailing).combined(with: .opacity),
                                removal: .opacity
                            ))
                        }

                        Color.clear
                            .frame(width: 1, height: 1)
                            .id("miller-trailing-end")
                    }
                    .animation(.spring(response: 0.25, dampingFraction: 0.88), value: dirs)
                    .animation(.easeOut(duration: 0.18), value: selectedEntry?.path)
                    .frame(minWidth: geo.size.width, minHeight: geo.size.height, alignment: .leading)
                }
                .onAppear {
                    coordinator.ensureColumnsLoaded(host: host, dirs: dirs, client: client)
                    DispatchQueue.main.async {
                        hProxy.scrollTo("miller-trailing-end", anchor: .trailing)
                    }
                }
                .onChange(of: dirs) { _, newDirs in
                    coordinator.ensureColumnsLoaded(host: host, dirs: newDirs, client: client)
                    DispatchQueue.main.async {
                        withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                            hProxy.scrollTo("miller-trailing-end", anchor: .trailing)
                        }
                    }
                }
                .onChange(of: currentDir) { _, _ in
                    coordinator.ensureColumnsLoaded(host: host, dirs: columnDirs, client: client)
                    DispatchQueue.main.async {
                        withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                            hProxy.scrollTo("miller-trailing-end", anchor: .trailing)
                        }
                    }
                }
                .onChange(of: selectedEntry?.path) { _, newPath in
                    guard let p = newPath, let entry = selectedEntry else { return }
                    if entry.isDirectory {
                        let norm = normalizeRemotePath(p)
                        coordinator.ensureColumnsLoaded(host: host, dirs: columnDirs, client: client)
                        coordinator.prefetchNeighbors(host: host, around: norm, includeHidden: showHidden, client: client)
                    }
                    DispatchQueue.main.async {
                        withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                            hProxy.scrollTo("miller-trailing-end", anchor: .trailing)
                        }
                    }
                }
            }
        }
    }

    private func millerColumn(
        dirPath: String,
        width: CGFloat,
        bodyMinHeight: CGFloat,
        items: [RemoteFileEntry],
        isLoading: Bool,
        highlightedPath: String?
    ) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            ScrollViewReader { vProxy in
                ScrollView {
                    LazyVStack(spacing: 1) {
                        if isLoading {
                            HStack(spacing: 6) {
                                ProgressView().controlSize(.small)
                                Text("读取中…")
                                    .font(.system(size: 11.5))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 28)
                        } else if items.isEmpty {
                            Text("空目录")
                                .font(.system(size: 11.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 28)
                        } else {
                            ForEach(items) { item in
                                let active = highlightedPath == item.path || callbacks.isSelected(item)
                                let cut = callbacks.isCut(item)
                                HStack(spacing: 7) {
                                    FileTypeIconView(entry: item, size: 13)

                                    highlightedFilenameText(
                                        item.name,
                                        query: filterQuery,
                                        useRegex: useRegex,
                                        baseColor: item.isHidden ? PorticoTheme.textSecondary : PorticoTheme.textPrimary
                                    )
                                        .font(.system(size: 12.5, weight: active ? .medium : .regular))
                                        .lineLimit(1)
                                        .truncationMode(.middle)

                                    Spacer(minLength: 4)

                                    if item.isDirectory {
                                        Image(systemName: "chevron.right")
                                            .font(.system(size: 9.5, weight: .semibold))
                                            .foregroundStyle(PorticoTheme.textTertiary)
                                    }
                                }
                                .padding(.horizontal, 9)
                                .frame(height: 28)
                                .background(
                                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                                        .fill(active ? PorticoTheme.navActive : Color.clear)
                                )
                                .opacity(cut ? 0.45 : 1.0)
                                .contentShape(Rectangle())
                                .id(item.path)
                                .accessibilityElement(children: .combine)
                                .accessibilityLabel(item.name)
                                .accessibilityAddTraits(.isButton)
                                .accessibilityAction {
                                    callbacks.onSelect(item, [])
                                    withAnimation(.spring(response: 0.25, dampingFraction: 0.88)) {
                                        if item.isDirectory {
                                            onNavigateToDir(item.path)
                                        } else {
                                            onNavigateToDir(dirPath)
                                        }
                                    }
                                }
                                .onTapGesture {
                                    let ev = NSApp.currentEvent
                                    let mods = ev?.modifierFlags ?? []
                                    callbacks.onSelect(item, mods)
                                    if (ev?.clickCount ?? 1) >= 2 && mods.intersection([.command, .shift]).isEmpty {
                                        callbacks.onOpen(item)
                                    } else {
                                        withAnimation(.spring(response: 0.25, dampingFraction: 0.88)) {
                                            if item.isDirectory {
                                                onNavigateToDir(item.path)
                                            } else {
                                                onNavigateToDir(dirPath)
                                            }
                                        }
                                    }
                                }
                                .onDrag { callbacks.onDragProvider(item, dirPath) }
                                .nativeContextMenu { callbacks.onContextMenu(item, dirPath) }
                            }
                        }
                    }
                    .padding(6)
                    .frame(maxWidth: .infinity, minHeight: bodyMinHeight, alignment: .top)
                    .contentShape(Rectangle())
                    .onTapGesture { callbacks.onClearSelection() }
                }
                .nativeContextMenu { callbacks.onDirectoryContextMenu(dirPath) }
                .onChange(of: highlightedPath) { _, newPath in
                    if let newPath {
                        withAnimation(.easeOut(duration: 0.14)) {
                            vProxy.scrollTo(newPath, anchor: .center)
                        }
                    }
                }
            }
        }
        .frame(width: width)
        .frame(maxHeight: .infinity)
    }
}

// MARK: - Reusable File Metadata Inspector with IDEA-Style Icons on Every Attribute & Action
struct RemoteFileMetadataInspectorView: View {
    let file: RemoteFileEntry
    var computedDirSize: ComputedDirSize? = nil
    var isComputingDirSize: Bool = false
    var fillRemainingCentered: Bool = false
    var onClose: (() -> Void)? = nil
    let onEdit: () -> Void
    var onOpenWithApp: ((URL?) -> Void)? = nil
    let onCopy: () -> Void
    let onCut: () -> Void
    let onDownload: () -> Void
    let onChmod: () -> Void
    let onComputeDirSize: () -> Void
    let onFollowSymlink: () -> Void
    let onExtractArchive: () -> Void
    let onCopyPath: () -> Void
    let onOpenTerminal: () -> Void

    @State private var showOpenWithPopover = false
    @State private var openWithRevision = 0

    var body: some View {
        if fillRemainingCentered {
            ScrollView {
                VStack {
                    Spacer(minLength: 18)
                    inspectorCardContent
                        .padding(22)
                        .frame(maxWidth: 440)
                        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 14, style: .continuous)
                                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                        )
                    Spacer(minLength: 18)
                }
                .frame(maxWidth: .infinity)
                .padding(.horizontal, 28)
                .padding(.vertical, 16)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(PorticoTheme.workspaceBg)
        } else {
            ScrollView {
                inspectorCardContent
                    .padding(16)
            }
            .frame(width: 276)
            .frame(maxHeight: .infinity)
            .background(PorticoTheme.workspaceBg)
        }
    }

    private var inspectorCardContent: some View {
        VStack(alignment: .leading, spacing: 14) {
            if fillRemainingCentered {
                VStack(spacing: 11) {
                    FileTypeIconView(entry: file, size: 68, showLargeBadge: true)
                        .padding(4)

                    VStack(spacing: 3) {
                        Text(file.name)
                            .font(.system(size: 15, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .multilineTextAlignment(.center)
                            .textSelection(.enabled)

                        Text("\(file.kindLabel) · \(formatFileSize(file.sizeBytes, isDirectory: file.isDirectory))")
                            .font(.system(size: 12))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                }
                .frame(maxWidth: .infinity)
            } else {
                HStack(alignment: .top) {
                    FileTypeIconView(entry: file, size: 46, showLargeBadge: true)
                    Spacer()
                    if let onClose {
                        Button(action: onClose) {
                            Image(systemName: "xmark")
                                .font(.system(size: 10, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .frame(width: 22, height: 22)
                                .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .help("关闭信息面板 (⌘I)")
                    }
                }

                VStack(alignment: .leading, spacing: 3) {
                    Text(file.name)
                        .font(.system(size: 13.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .textSelection(.enabled)

                    Text(file.kindLabel)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(alignment: .leading, spacing: 9) {
                HStack {
                    metaLabel("internaldrive", "大小")
                    Spacer()
                    if file.isDirectory {
                        if isComputingDirSize {
                            HStack(spacing: 5) {
                                ProgressView().controlSize(.mini)
                                Text("计算中…")
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textSecondary)
                            }
                        } else if let computed = computedDirSize {
                            let suffix = computed.fileCount.map { " · \($0) 项" } ?? ""
                            HStack(spacing: 6) {
                                Text("\(formatFileSize(computed.totalBytes))\(suffix)")
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                Button("重算", action: onComputeDirSize)
                                    .buttonStyle(.plain)
                                    .font(.system(size: 10.5))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                        } else {
                            Button("计算大小 (du)", action: onComputeDirSize)
                                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }
                    } else {
                        Text(formatFileSize(file.sizeBytes))
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textPrimary)
                    }
                }

                HStack {
                    metaLabel("lock.shield", "权限")
                    Spacer()
                    Button(action: onChmod) {
                        HStack(spacing: 4) {
                            Text("\(file.permissions) (\(PosixPermissionCodec.toOctal(file.permissions)))")
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textPrimary)
                            Image(systemName: "pencil")
                                .font(.system(size: 9))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help("修改权限 (chmod)")
                }

                metaRow("person", "所有者", file.group == "-" ? file.owner : "\(file.owner):\(file.group)", mono: true)
                metaRow("clock", "修改时间", formatRelativeFileDate(file.modifiedAt), mono: true)

                if let target = file.symlinkTarget {
                    HStack {
                        metaLabel("link", "软链接指向")
                        Spacer()
                        Button(action: onFollowSymlink) {
                            HStack(spacing: 4) {
                                Text(target)
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .lineLimit(1)
                                    .truncationMode(.middle)
                                Image(systemName: "arrow.right.circle")
                                    .font(.system(size: 10))
                                    .foregroundStyle(PorticoTheme.textSecondary)
                            }
                        }
                        .buttonStyle(.plain)
                        .help("跳转到真实目标路径")
                    }
                }

                VStack(alignment: .leading, spacing: 3) {
                    metaLabel("folder", "绝对路径")
                    Text(file.path)
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .textSelection(.enabled)
                        .padding(.leading, 18)
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(spacing: 7) {
                if !file.isDirectory {
                    let _ = openWithRevision
                    let preferredName = LocalOpenWithRegistry.shared.preferredAppName(forFileName: file.name)
                    HStack(spacing: 6) {
                        Button(action: onEdit) {
                            Label(
                                preferredName.map { "用 \($0) 打开编辑" } ?? "用系统默认软件打开编辑",
                                systemImage: "square.and.pencil"
                            )
                            .lineLimit(1)
                            .truncationMode(.middle)
                            .frame(maxWidth: .infinity)
                        }
                        .buttonStyle(TahoePrimaryButtonStyle(compact: true))

                        if let onOpenWithApp {
                            Button {
                                showOpenWithPopover.toggle()
                            } label: {
                                Image(systemName: "chevron.down")
                                    .font(.system(size: 10, weight: .semibold))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .frame(width: 28, height: 28)
                                    .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                                    .overlay(
                                        RoundedRectangle(cornerRadius: 7, style: .continuous)
                                            .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                                    )
                                    .contentShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
                            }
                            .buttonStyle(.plain)
                            .help("指定其他本机应用打开或设为默认")
                            .accessibilityIdentifier("portico-open-with-btn")
                            .popover(isPresented: $showOpenWithPopover, arrowEdge: .bottom) {
                                openWithPopoverContent(onOpenWithApp: onOpenWithApp)
                            }
                        }
                    }
                }

                if file.isExtractableArchive {
                    Button(action: onExtractArchive) {
                        Label("解压到当前目录", systemImage: "archivebox")
                            .frame(maxWidth: .infinity)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }

                HStack(spacing: 6) {
                    Button(action: onCopy) {
                        Label("复制", systemImage: "doc.on.doc")
                            .frame(maxWidth: .infinity)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    Button(action: onCut) {
                        Label("剪切", systemImage: "scissors")
                            .frame(maxWidth: .infinity)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }

                HStack(spacing: 6) {
                    Button(action: onCopyPath) {
                        Label("复制路径", systemImage: "link")
                            .frame(maxWidth: .infinity)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    Button(action: onDownload) {
                        Label("下载", systemImage: "arrow.down.circle")
                            .frame(maxWidth: .infinity)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }

                Button(action: onOpenTerminal) {
                    Label("在此目录打开终端", systemImage: "apple.terminal")
                        .frame(maxWidth: .infinity)
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
        }
    }

    private func openWithPopoverContent(onOpenWithApp: @escaping (URL?) -> Void) -> some View {
        let apps = LocalOpenWithRegistry.shared.candidateApps(forFileName: file.name)
        let preferredURL = LocalOpenWithRegistry.shared.preferredAppURL(forFileName: file.name)
        let extLabel = file.fileExtension.isEmpty ? "此类无后缀文件" : ".\(file.fileExtension)"

        return VStack(alignment: .leading, spacing: 2) {
            Text("指定本机应用打开（保存仍自动回传）")
                .font(.system(size: 10.5, weight: .semibold))
                .foregroundStyle(PorticoTheme.textTertiary)
                .padding(.horizontal, 10)
                .padding(.top, 4)
                .padding(.bottom, 2)

            Button {
                showOpenWithPopover = false
                LocalOpenWithRegistry.shared.setPreferredApp(nil, forFileName: file.name)
                openWithRevision += 1
                onOpenWithApp(nil)
            } label: {
                HStack(spacing: 8) {
                    Image(systemName: "macwindow")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 16)
                    Text("系统默认应用")
                        .font(.system(size: 12, weight: preferredURL == nil ? .semibold : .regular))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Spacer()
                    if preferredURL == nil {
                        Image(systemName: "checkmark")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                    }
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 5.5)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)

            if !apps.isEmpty {
                Rectangle().fill(PorticoTheme.divider).frame(height: 1).padding(.vertical, 3).padding(.horizontal, 6)

                ForEach(apps) { app in
                    let isPreferred = preferredURL?.standardizedFileURL == app.url.standardizedFileURL
                    HStack(spacing: 6) {
                        Button {
                            showOpenWithPopover = false
                            onOpenWithApp(app.url)
                        } label: {
                            HStack(spacing: 8) {
                                Image(nsImage: NSWorkspace.shared.icon(forFile: app.url.path))
                                    .resizable()
                                    .frame(width: 16, height: 16)
                                Text(app.name)
                                    .font(.system(size: 12, weight: isPreferred ? .semibold : .regular))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .lineLimit(1)
                                Spacer()
                            }
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)

                        Button {
                            LocalOpenWithRegistry.shared.setPreferredApp(isPreferred ? nil : app.url, forFileName: file.name)
                            openWithRevision += 1
                        } label: {
                            Text(isPreferred ? "默认" : "设为默认")
                                .font(.system(size: 10, weight: .medium))
                                .foregroundStyle(isPreferred ? PorticoTheme.healthy : PorticoTheme.textTertiary)
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background(PorticoTheme.subBg, in: Capsule())
                        }
                        .buttonStyle(.plain)
                        .help(isPreferred ? "取消 \(extLabel) 默认应用" : "始终用 \(app.name) 打开 \(extLabel)")
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 4.5)
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1).padding(.vertical, 3).padding(.horizontal, 6)

            Button {
                showOpenWithPopover = false
                if let picked = LocalOpenWithRegistry.pickApplicationPanel() {
                    LocalOpenWithRegistry.shared.setPreferredApp(picked, forFileName: file.name)
                    openWithRevision += 1
                    onOpenWithApp(picked)
                }
            } label: {
                HStack(spacing: 8) {
                    Image(systemName: "app.badge.plus")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 16)
                    Text("选择其他本机应用（并设为 \(extLabel) 默认）…")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .lineLimit(1)
                    Spacer()
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
        }
        .padding(6)
        .frame(width: 288)
        .background(PorticoTheme.modalBg)
    }

    private func metaLabel(_ symbol: String, _ label: String) -> some View {
        HStack(spacing: 6) {
            Image(systemName: symbol)
                .font(.system(size: 10.5))
                .foregroundStyle(PorticoTheme.textTertiary)
                .frame(width: 12, alignment: .center)
            Text(label)
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textTertiary)
        }
    }

    private func metaRow(_ symbol: String, _ label: String, _ value: String, mono: Bool = false) -> some View {
        HStack {
            metaLabel(symbol, label)
            Spacer()
            Text(value)
                .font(mono ? PorticoTheme.monoSmall : .system(size: 11.5))
                .foregroundStyle(PorticoTheme.textPrimary)
                .lineLimit(1)
        }
    }
}
