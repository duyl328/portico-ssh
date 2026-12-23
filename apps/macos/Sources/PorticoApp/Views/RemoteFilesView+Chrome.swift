import AppKit
import SwiftUI

/// Pure, unit-testable layout metrics for the Remote Files toolbar.
enum RemoteFilesToolbarLayout {
    static let controlHeight: CGFloat = 26
    static let pathBarMinWidth: CGFloat = 240
    static let compactPathBarMinWidth: CGFloat = 60
    static let compactToolbarThreshold: CGFloat = 680
    static let pathBarSegmentHorizontalPadding: CGFloat = 3.5
    static let pathBarLeadingInset: CGFloat = 4
    static let searchFieldIdleWidth: CGFloat = 136
    static let searchFieldExpandedWidth: CGFloat = 152

    static func usesCompactTwoRowToolbar(forWidth width: CGFloat) -> Bool {
        width < compactToolbarThreshold
    }
}

extension RemoteFilesView {
    // MARK: - Top Toolbar (Apple HIG 3-Group Layout: Nav+Location | View+Search | Actions)
    @ViewBuilder
    func toolbarRow(availableWidth: CGFloat) -> some View {
        let isCompact = RemoteFilesToolbarLayout.usesCompactTwoRowToolbar(forWidth: availableWidth)
        if isCompact {
            VStack(spacing: 6) {
                HStack(spacing: 6) {
                    navBackAndHistoryControl
                    smartPathBar(compact: true)
                    viewModeControl
                    trailingActionControls
                }
                HStack(spacing: 6) {
                    searchBoxControl(flexibleWidth: true)
                    activeEditsBadge
                }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 7)
            .background(PorticoTheme.subBg.opacity(0.65))
        } else {
            HStack(spacing: 8) {
                navBackAndHistoryControl
                smartPathBar(compact: false)
                viewModeControl
                searchBoxControl(flexibleWidth: false)
                trailingActionControls
                activeEditsBadge
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 8)
            .background(PorticoTheme.subBg.opacity(0.65))
        }
    }

    private var navBackAndHistoryControl: some View {
        // Group 1 (Leading): Compact Back + Navigation/History Dropdown
        HStack(spacing: 0) {
                Button {
                    goBack()
                } label: {
                    Image(systemName: "chevron.left")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(backStack.isEmpty ? PorticoTheme.textTertiary.opacity(0.68) : PorticoTheme.textPrimary)
                        .frame(width: 26, height: RemoteFilesToolbarLayout.controlHeight)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(backStack.isEmpty)
                .help("后退 (⌘[)")
                .accessibilityIdentifier("portico-nav-back")

                Rectangle()
                    .fill(PorticoTheme.divider)
                    .frame(width: 1, height: 14)

                Menu {
                    Button {
                        goForward()
                    } label: {
                        Label("前进", systemImage: "chevron.right")
                    }
                    .disabled(forwardStack.isEmpty)

                    Button {
                        navigate(to: parentRemotePath(currentDir), recordHistory: true)
                    } label: {
                        Label("上级目录", systemImage: "chevron.up")
                    }
                    .disabled(currentDir == "/")

                    Button {
                        Task {
                            _ = await coordinator.loadDirectory(host: host, path: currentDir, client: store.client, force: true)
                        }
                    } label: {
                        Label("刷新当前目录 (⌘R)", systemImage: "arrow.clockwise")
                    }

                    if !backStack.isEmpty {
                        Divider()
                        Section("最近访问") {
                            ForEach(Array(backStack.suffix(6).reversed().enumerated()), id: \.offset) { _, histPath in
                                Button(histPath) {
                                    navigate(to: histPath, recordHistory: true)
                                }
                            }
                        }
                    }
                } label: {
                    Image(systemName: "chevron.down")
                        .font(.system(size: 9, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 20, height: RemoteFilesToolbarLayout.controlHeight)
                        .contentShape(Rectangle())
                }
                .menuStyle(.borderlessButton)
                .menuIndicator(.hidden)
                .fixedSize()
                .help("前进 / 上级目录 / 刷新 / 历史")
            }
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            .fixedSize()
    }

    private var viewModeControl: some View {
        // Group 2 (Trailing): View Mode & Sort Popover Button (custom chrome so macOS never strips border/chevron)
        Button {
                showViewSortMenu.toggle()
            } label: {
                HStack(spacing: 4) {
                    Image(systemName: viewMode.symbol)
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Image(systemName: "chevron.down")
                        .font(.system(size: 8.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                .padding(.horizontal, 8)
                .frame(height: RemoteFilesToolbarLayout.controlHeight)
                .background(
                    showViewSortMenu ? PorticoTheme.navActive : PorticoTheme.subBg,
                    in: RoundedRectangle(cornerRadius: 7, style: .continuous)
                )
                .overlay(
                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                        .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                )
                .contentShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
            }
            .buttonStyle(.plain)
            .fixedSize()
            .help("切换视图、排序与显示列：\(viewMode.title) · 按\(sortField.title)")
            .accessibilityIdentifier("portico-view-sort-btn")
            .popover(isPresented: $showViewSortMenu, arrowEdge: .bottom) {
                viewSortPopoverContent
            }
    }

    private func searchBoxControl(flexibleWidth: Bool) -> some View {
        // Search Box — Regex `.*` & Recursive toggle appear ONLY when focused or non-empty
        HStack(spacing: 5) {
            if isSearchingRemote {
                ProgressView().controlSize(.mini)
            } else {
                Image(systemName: "magnifyingglass")
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }

            TextField(recursiveSearch ? "递归查找文件…" : "筛选当前目录…", text: $filterQuery)
                .textFieldStyle(.plain)
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textPrimary)
                .focused($isSearchFocused)
                .onSubmit {
                    if recursiveSearch {
                        runRecursiveSearchNow()
                    }
                }
                .frame(
                    minWidth: flexibleWidth ? 60 : nil,
                    idealWidth: flexibleWidth ? nil : (shouldShowSearchOptions ? RemoteFilesToolbarLayout.searchFieldExpandedWidth : RemoteFilesToolbarLayout.searchFieldIdleWidth),
                    maxWidth: flexibleWidth ? .infinity : nil
                )
                .frame(
                    width: flexibleWidth
                        ? nil
                        : (shouldShowSearchOptions
                            ? RemoteFilesToolbarLayout.searchFieldExpandedWidth
                            : RemoteFilesToolbarLayout.searchFieldIdleWidth)
                )

                if shouldShowSearchOptions {
                    Button {
                        recursiveSearch.toggle()
                    } label: {
                        Text("递归")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundStyle(recursiveSearch ? PorticoTheme.primaryBtnFg : PorticoTheme.textSecondary)
                            .padding(.horizontal, 4.5)
                            .frame(height: 18)
                            .background(
                                recursiveSearch ? PorticoTheme.primaryBtnBg : PorticoTheme.subBg,
                                in: RoundedRectangle(cornerRadius: 4, style: .continuous)
                            )
                            .contentShape(RoundedRectangle(cornerRadius: 4, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .help("在当前目录及所有子目录中按名称查找")
                    .transition(.opacity.combined(with: .scale(scale: 0.9)))

                    Button {
                        useRegexSearch.toggle()
                    } label: {
                        Text(".*")
                            .font(.system(size: 10.5, weight: .semibold, design: .monospaced))
                            .foregroundStyle(useRegexSearch ? PorticoTheme.primaryBtnFg : PorticoTheme.textSecondary)
                            .padding(.horizontal, 4.5)
                            .frame(height: 18)
                            .background(
                                useRegexSearch ? PorticoTheme.primaryBtnBg : PorticoTheme.subBg,
                                in: RoundedRectangle(cornerRadius: 4, style: .continuous)
                            )
                            .contentShape(RoundedRectangle(cornerRadius: 4, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .help(regexIsValid ? "切换正则表达式匹配" : "正则表达式语法无效")
                    .transition(.opacity.combined(with: .scale(scale: 0.9)))
                }

                if isRecursiveResultsActive, let hits = recursiveResults {
                    Text("\(hits.count)\(recursiveTruncated ? "+" : "")")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .fixedSize()
                }

                if !filterQuery.isEmpty {
                    Button {
                        filterQuery = ""
                        clearRecursiveSearch()
                    } label: {
                        Image(systemName: "xmark.circle.fill")
                            .font(.system(size: 10.5))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                    .buttonStyle(.plain)
                }
            }
            .animation(.easeOut(duration: 0.15), value: shouldShowSearchOptions)
            .padding(.horizontal, 8)
            .frame(height: 26)
            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .strokeBorder(
                        !regexIsValid
                            ? PorticoTheme.danger
                            : (isSearchFocused ? PorticoTheme.textSecondary.opacity(0.65) : PorticoTheme.inputBorder),
                        lineWidth: 1
                    )
            )
    }

    @ViewBuilder
    private var trailingActionControls: some View {
        // New Folder / File / Symlink Menu
        Button {
                showCreateMenu.toggle()
            } label: {
                Image(systemName: "plus")
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .frame(width: 26, height: 26)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("新建文件夹、空文件或软链接")
            .popover(isPresented: $showCreateMenu, arrowEdge: .bottom) {
                VStack(alignment: .leading, spacing: 2) {
                    popoverRow("新建文件夹", symbol: "folder.badge.plus") {
                        showCreateMenu = false
                        createTargetDir = nil
                        newFolderName = ""
                        showNewFolderSheet = true
                    }
                    popoverRow("新建空文件", symbol: "doc.badge.plus") {
                        showCreateMenu = false
                        createTargetDir = nil
                        newFileName = ""
                        showNewFileSheet = true
                    }
                    popoverRow("新建软链接 (ln -s)…", symbol: "link.badge.plus") {
                        showCreateMenu = false
                        createTargetDir = nil
                        symlinkTargetDraft = primarySelectedEntry?.path ?? ""
                        symlinkLinkNameDraft = ""
                        showSymlinkSheet = true
                    }
                }
                .padding(6)
                .frame(width: 174)
                .background(PorticoTheme.modalBg)
            }

            toolbarIconBtn("square.and.arrow.up", help: "上传本地文件到此目录") {
                pickLocalFilesToUpload()
            }

            toolbarIconBtn(
                showHidden ? "eye" : "eye.slash",
                help: showHidden ? "隐藏点文件 (⌘⇧.)" : "显示隐藏文件 (⌘⇧.)",
                isActive: showHidden
            ) {
                withAnimation(.easeOut(duration: 0.14)) {
                    showHidden.toggle()
                }
            }

            if viewMode != .columns {
                toolbarIconBtn(
                    "sidebar.right",
                    help: "显示/隐藏文件信息面板 (⌘I)",
                    isActive: showQuickInspector
                ) {
                    withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                        showQuickInspector.toggle()
                    }
                }
            }
    }

    @ViewBuilder
    private var activeEditsBadge: some View {
            if !coordinator.activeEdits.isEmpty {
                Button {
                    showEditsPopover.toggle()
                } label: {
                    HStack(spacing: 4) {
                        Circle().fill(PorticoTheme.healthy).frame(width: 6, height: 6)
                        Text("编辑 \(coordinator.activeEdits.count)")
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .fixedSize()
                    }
                    .padding(.horizontal, 8)
                    .frame(height: 24)
                    .background(PorticoTheme.subBg, in: Capsule())
                    .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                    .contentShape(Capsule())
                }
                .buttonStyle(.plain)
                .popover(isPresented: $showEditsPopover, arrowEdge: .bottom) {
                    activeEditsPopoverContent
                }
            }
    }

    /// Unified Smart Breadcrumb Path Bar:
    /// - Spans the natural toolbar middle cleanly (`minWidth: 240` wide, `60` compact, `maxWidth: .infinity`).
    /// - Click any segment to jump; click anywhere in the blank trailing area (or `⌘L`) to edit inline.
    /// - Press Enter to jump; clicking outside or pressing Esc automatically blurs back to breadcrumb.
    func smartPathBar(compact: Bool) -> some View {
        let minBarWidth = compact ? RemoteFilesToolbarLayout.compactPathBarMinWidth : RemoteFilesToolbarLayout.pathBarMinWidth
        return Group {
            if editingPathMode {
                HStack(spacing: 6) {
                    TextField("/path/to/dir", text: $pathDraft)
                        .textFieldStyle(.plain)
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .focused($isPathFieldFocused)
                        .onSubmit { commitPathJump() }
                        .onExitCommand { collapsePathEditor() }
                        .onChange(of: isPathFieldFocused) { _, focused in
                            if !focused && editingPathMode {
                                collapsePathEditor()
                            }
                        }

                    Button {
                        collapsePathEditor()
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 9.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(width: 18, height: 18)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help("取消编辑 (Esc)")
                }
                .padding(.horizontal, 8)
                .frame(minWidth: minBarWidth, maxWidth: .infinity, alignment: .leading)
                .frame(height: RemoteFilesToolbarLayout.controlHeight)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.textSecondary.opacity(0.75), lineWidth: 1))
            } else {
                let parts = currentDir.split(separator: "/").map(String.init)
                HStack(spacing: 0) {
                    ScrollViewReader { pathProxy in
                        ScrollView(.horizontal, showsIndicators: false) {
                            HStack(spacing: 1) {
                                Button("/") { navigate(to: "/", recordHistory: true) }
                                    .buttonStyle(.plain)
                                    .font(.system(size: 11.5, weight: parts.isEmpty ? .semibold : .regular, design: .monospaced))
                                    .foregroundStyle(parts.isEmpty ? PorticoTheme.textPrimary : PorticoTheme.textTertiary)
                                    .padding(.horizontal, RemoteFilesToolbarLayout.pathBarSegmentHorizontalPadding)
                                    .padding(.vertical, 2)
                                    .background(
                                        parts.isEmpty ? PorticoTheme.cardBg : Color.clear,
                                        in: RoundedRectangle(cornerRadius: 4, style: .continuous)
                                    )
                                    .contentShape(RoundedRectangle(cornerRadius: 4, style: .continuous))

                                ForEach(Array(parts.enumerated()), id: \.offset) { idx, seg in
                                    let target = "/" + parts.prefix(idx + 1).joined(separator: "/")
                                    let isLast = idx == parts.count - 1
                                    if idx > 0 {
                                        Text("/")
                                            .font(PorticoTheme.monoSmall)
                                            .foregroundStyle(PorticoTheme.textTertiary.opacity(0.6))
                                    }
                                    Button(seg) { navigate(to: target, recordHistory: true) }
                                        .buttonStyle(.plain)
                                        .font(.system(size: 11.5, weight: isLast ? .semibold : .regular, design: .monospaced))
                                        .foregroundStyle(isLast ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                        .padding(.horizontal, RemoteFilesToolbarLayout.pathBarSegmentHorizontalPadding)
                                        .padding(.vertical, 2)
                                        .background(
                                            isLast ? PorticoTheme.cardBg : Color.clear,
                                            in: RoundedRectangle(cornerRadius: 4, style: .continuous)
                                        )
                                        .contentShape(RoundedRectangle(cornerRadius: 4, style: .continuous))
                                }

                                Color.clear
                                    .frame(width: 1, height: 1)
                                    .id("path-tail")
                            }
                            .padding(.leading, RemoteFilesToolbarLayout.pathBarLeadingInset)
                            .padding(.trailing, 4)
                        }
                        .onChange(of: currentDir) { _, newPath in
                            if newPath.count > 44 {
                                DispatchQueue.main.async {
                                    pathProxy.scrollTo("path-tail", anchor: .trailing)
                                }
                            }
                        }
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)

                    if isPathBarHovered {
                        Image(systemName: "pencil")
                            .font(.system(size: 9.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .padding(.horizontal, 7)
                            .transition(.opacity)
                    }
                }
                .padding(.horizontal, 2)
                .frame(minWidth: minBarWidth, maxWidth: .infinity, alignment: .leading)
                .frame(height: RemoteFilesToolbarLayout.controlHeight)
                .background(
                    (isPathBarHovered ? PorticoTheme.inputBg : PorticoTheme.subBg.opacity(0.45)),
                    in: RoundedRectangle(cornerRadius: 7, style: .continuous)
                )
                .overlay(
                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                        .strokeBorder(
                            isPathBarHovered ? PorticoTheme.inputBorder : PorticoTheme.divider,
                            lineWidth: 1
                        )
                )
                .contentShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
                .accessibilityIdentifier("portico-path-bar")
                .onTapGesture { beginEditingPath() }
                .onHover { hovering in
                    withAnimation(.easeOut(duration: 0.12)) {
                        isPathBarHovered = hovering
                    }
                }
                .help("点击面包屑跳转目录，点击空白处编辑路径 (⌘L)，右键可复制路径")
                .nativeContextMenu {
                    [
                        .action(title: "编辑路径 (⌘L)", symbol: "pencil") { beginEditingPath() },
                        .action(title: "复制绝对路径", symbol: "doc.on.doc") {
                            store.copyText(currentDir, toast: "已复制路径 \(currentDir)")
                        }
                    ]
                }
            }
        }
        .animation(.spring(response: 0.22, dampingFraction: 0.88), value: editingPathMode)
    }

    var viewSortPopoverContent: some View {
        VStack(alignment: .leading, spacing: 2) {
            Text("显示方式")
                .font(.system(size: 10.5, weight: .semibold))
                .foregroundStyle(PorticoTheme.textTertiary)
                .padding(.horizontal, 10)
                .padding(.top, 4)
                .padding(.bottom, 2)

            ForEach(RemoteFilesViewMode.allCases) { mode in
                Button {
                    showViewSortMenu = false
                    withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                        viewMode = mode
                        coordinator.preferredViewMode = mode
                    }
                } label: {
                    HStack(spacing: 8) {
                        Image(systemName: mode.symbol)
                            .font(.system(size: 11.5))
                            .foregroundStyle(viewMode == mode ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                            .frame(width: 16)
                        Text("\(mode.title)视图")
                            .font(.system(size: 12, weight: viewMode == mode ? .semibold : .regular))
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Spacer()
                        Text(mode.shortcutHint)
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textTertiary)
                        Image(systemName: "checkmark")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .opacity(viewMode == mode ? 1 : 0)
                            .frame(width: 12)
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 5.5)
                    .background(
                        viewMode == mode ? PorticoTheme.navHover : Color.clear,
                        in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                    )
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }

            Rectangle()
                .fill(PorticoTheme.divider)
                .frame(height: 1)
                .padding(.vertical, 4)
                .padding(.horizontal, 6)

            Text("排序方式")
                .font(.system(size: 10.5, weight: .semibold))
                .foregroundStyle(PorticoTheme.textTertiary)
                .padding(.horizontal, 10)
                .padding(.bottom, 2)

            ForEach(RemoteFileSortField.allCases) { field in
                let active = sortField == field
                Button {
                    showViewSortMenu = false
                    withAnimation(.easeOut(duration: 0.16)) {
                        if sortField == field {
                            sortAscending.toggle()
                        } else {
                            sortField = field
                            sortAscending = true
                        }
                    }
                } label: {
                    HStack(spacing: 8) {
                        Text("按\(field.title)")
                            .font(.system(size: 12, weight: active ? .semibold : .regular))
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Spacer()
                        if active {
                            Image(systemName: sortAscending ? "arrow.up" : "arrow.down")
                                .font(.system(size: 9.5, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textSecondary)
                        }
                        Image(systemName: "checkmark")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .opacity(active ? 1 : 0)
                            .frame(width: 12)
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 5.5)
                    .background(
                        active ? PorticoTheme.navHover : Color.clear,
                        in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                    )
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }

            if viewMode == .list {
                let visibleCols = RemoteFilesListColumn.decodeVisible(visibleListColumnsRaw)
                Rectangle()
                    .fill(PorticoTheme.divider)
                    .frame(height: 1)
                    .padding(.vertical, 4)
                    .padding(.horizontal, 6)

                Text("列表显示列（也可右键表头）")
                    .font(.system(size: 10.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .padding(.horizontal, 10)
                    .padding(.bottom, 2)

                ForEach(RemoteFilesListColumn.allCases) { col in
                    let isShown = visibleCols.contains(col)
                    Button {
                        var next = visibleCols
                        if isShown { next.remove(col) } else { next.insert(col) }
                        visibleListColumnsRaw = RemoteFilesListColumn.encodeVisible(next)
                    } label: {
                        HStack(spacing: 8) {
                            Text(col.title)
                                .font(.system(size: 12))
                                .foregroundStyle(PorticoTheme.textPrimary)
                            Spacer()
                            Image(systemName: "checkmark")
                                .font(.system(size: 10, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .opacity(isShown ? 1 : 0)
                                .frame(width: 12)
                        }
                        .padding(.horizontal, 10)
                        .padding(.vertical, 5)
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                }

                Button {
                    visibleListColumnsRaw = RemoteFilesListColumn.defaultStorageValue
                    storedListNameWidth = 0
                    showViewSortMenu = false
                } label: {
                    HStack(spacing: 6) {
                        Image(systemName: "arrow.counterclockwise")
                            .font(.system(size: 10))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        Text("重置默认列与列宽")
                            .font(.system(size: 11.5))
                            .foregroundStyle(PorticoTheme.textSecondary)
                        Spacer()
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 5)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(6)
        .frame(width: 204)
        .background(PorticoTheme.modalBg)
    }

    private func collapsePathEditor() {
        withAnimation(.spring(response: 0.22, dampingFraction: 0.88)) {
            editingPathMode = false
        }
        isPathFieldFocused = false
    }

    func inlineWarningBanner(_ msg: String) -> some View {
        HStack(spacing: 8) {
            Image(systemName: "exclamationmark.triangle")
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.warn)
            Text("实时刷新失败（当前展示本地缓存）：\(msg)")
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textSecondary)
                .lineLimit(1)
            Spacer()
            Button("重试") {
                Task { _ = await coordinator.loadDirectory(host: host, path: currentDir, client: store.client, force: true) }
            }
            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 5)
        .background(PorticoTheme.warnSoft)
    }

    var loadingStateView: some View {
        VStack(spacing: 10) {
            ProgressView().controlSize(.regular)
            Text("正在读取 \(host.name) : \(currentDir)")
                .font(.system(size: 12.5, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    func errorStateView(_ message: String) -> some View {
        VStack(spacing: 10) {
            Image(systemName: "wifi.exclamationmark")
                .font(.system(size: 26, weight: .light))
                .foregroundStyle(PorticoTheme.warn)
            Text("无法读取远端目录")
                .font(.system(size: 13.5, weight: .medium))
                .foregroundStyle(PorticoTheme.textPrimary)
            Text(message)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textSecondary)
                .multilineTextAlignment(.center)
                .frame(maxWidth: 420)
            HStack(spacing: 8) {
                Button("重新加载") {
                    Task { _ = await coordinator.loadDirectory(host: host, path: currentDir, client: store.client, force: true) }
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                if currentDir != "/" {
                    Button("返回默认目录") {
                        navigate(to: coordinator.defaultPath(for: host), recordHistory: true)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
            }
            .padding(.top, 2)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    var emptyDirectoryView: some View {
        VStack(spacing: 10) {
            Image(systemName: filterQuery.isEmpty ? "folder" : "magnifyingglass")
                .font(.system(size: 26, weight: .light))
                .foregroundStyle(PorticoTheme.textTertiary)
            Text(filterQuery.isEmpty ? "当前目录为空" : "没有匹配「\(filterQuery)」的文件")
                .font(.system(size: 13.5, weight: .medium))
                .foregroundStyle(PorticoTheme.textPrimary)
            Text("可直接从 Finder 拖入文件上传，或在其他主机选中文件按 ⌘C / ⌘X 后在此按 ⌘V 粘贴。")
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textSecondary)
            if !filterQuery.isEmpty {
                Button("清空筛选") {
                    filterQuery = ""
                    clearRecursiveSearch()
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .padding(.top, 2)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    var dropOverlay: some View {
        RoundedRectangle(cornerRadius: 10, style: .continuous)
            .strokeBorder(PorticoTheme.textPrimary.opacity(0.45), style: StrokeStyle(lineWidth: 1.5, dash: [6, 4]))
            .background(PorticoTheme.navHover.opacity(0.9), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay {
                VStack(spacing: 6) {
                    Image(systemName: "arrow.down.doc")
                        .font(.system(size: 22, weight: .regular))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("松手传输到 \(host.name) : \(currentDir)")
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                }
                .padding(.horizontal, 16)
                .padding(.vertical, 12)
                .background(PorticoTheme.modalBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            }
            .padding(10)
            .allowsHitTesting(false)
    }

    var activeEditsPopoverContent: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("本机默认软件编辑同步中")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                Text("保存即自动回传")
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ForEach(coordinator.activeEdits) { session in
                HStack(spacing: 10) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(session.fileName)
                            .font(.system(size: 12.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Text("\(session.hostName) · \(session.remotePath)")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .lineLimit(1)
                    }
                    Spacer()
                    Button("打开") {
                        NSWorkspace.shared.open(session.localFileURL)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                    Button {
                        coordinator.stopLocalEdit(session)
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                    .buttonStyle(.plain)
                    .help("停止同步监听")
                }
            }
        }
        .padding(14)
        .frame(width: 410)
        .background(PorticoTheme.modalBg)
    }

}
