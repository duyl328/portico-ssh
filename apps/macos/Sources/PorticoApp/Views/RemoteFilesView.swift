import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// Production macOS Finder-grade remote file workspace embedded inside Host Detail (`概览 | 文件`).
/// Backed by real `porticod` SFTP + resumable transfer RPCs with instant local SWR disk caching.
struct RemoteFilesView: View {
    @ObservedObject var store: AppStore
    @ObservedObject var coordinator: RemoteFilesCoordinator
    let host: Host
    var initialPath: String? = nil
    var onOpenNewWindow: ((String, String) -> Void)? = nil

    @State var currentDir: String = "/"
    @State var backStack: [String] = []
    @State var forwardStack: [String] = []
    @State var viewMode: RemoteFilesViewMode = RemoteFilesCoordinator.shared.preferredViewMode
    @State var sortField: RemoteFileSortField = .name
    @State var sortAscending: Bool = true
    @State var showHidden: Bool = false

    @State var filterQuery: String = ""
    @State var useRegexSearch: Bool = false
    @State var recursiveSearch: Bool = false
    @State var recursiveResults: [RemoteFileEntry]? = nil
    @State var recursiveTruncated: Bool = false
    @State var isSearchingRemote: Bool = false
    @State var searchDebounceTask: Task<Void, Never>?
    @FocusState var isSearchFocused: Bool

    @State var selectedPaths: Set<String> = []
    @State var primarySelectedPath: String?
    @State var gridColumnCount: Int = 5
    @State var showQuickInspector: Bool = false

    @State var editingPathMode: Bool = false
    @State var isPathBarHovered: Bool = false
    @State var pathDraft: String = ""
    @FocusState var isPathFieldFocused: Bool
    @State var isDropTargeted: Bool = false

    @AppStorage("portico.files.visibleListColumns") var visibleListColumnsRaw: String = RemoteFilesListColumn.defaultStorageValue
    @AppStorage("portico.listCol.name") var storedListNameWidth: Double = 0

    @State var showViewSortMenu = false
    @State var showCreateMenu = false
    @State var createTargetDir: String? = nil
    @State var showNewFolderSheet = false
    @State var newFolderName = ""
    @State var showNewFileSheet = false
    @State var newFileName = ""
    @State var showSymlinkSheet = false
    @State var symlinkTargetDraft = ""
    @State var symlinkLinkNameDraft = ""
    @State var archiveTargets: [RemoteFileEntry] = []
    @State var archiveFormat = "tar_gz"
    @State var archiveNameDraft = ""
    @State var renamingEntry: RemoteFileEntry?
    @State var renameDraft = ""
    @State var chmodEntry: RemoteFileEntry?
    @State var deletingEntries: [RemoteFileEntry] = []
    @State var showEditsPopover = false

    private struct CompactLayoutFlags: Equatable {
        var compactToolbar: Bool = false
        var compactStatus: Bool = false
    }

    @State var hostingWindow: NSWindow?
    @State var keyMonitor: Any?
    @State var mouseMonitor: Any?
    @State private var compactFlags = CompactLayoutFlags()

    var rawEntries: [RemoteFileEntry] {
        _ = coordinator.filesystemRevision
        return coordinator.entries(for: host, at: currentDir)
    }

    var isRecursiveResultsActive: Bool {
        recursiveSearch && !filterQuery.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && recursiveResults != nil
    }

    var regexIsValid: Bool {
        let q = filterQuery.trimmingCharacters(in: .whitespacesAndNewlines)
        guard useRegexSearch && !q.isEmpty else { return true }
        return (try? NSRegularExpression(pattern: q, options: [.caseInsensitive])) != nil
    }

    var displayedEntries: [RemoteFileEntry] {
        let source: [RemoteFileEntry]
        if isRecursiveResultsActive, let remoteHits = recursiveResults {
            source = remoteHits.filter { showHidden || !$0.isHidden }
        } else {
            source = rawEntries.filter { item in
                if item.isHidden && !showHidden { return false }
                return RemoteFilesCoordinator.matchesSearch(entry: item, query: filterQuery, useRegex: useRegexSearch).matched
            }
        }
        return source.sorted { lhs, rhs in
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

    var selectedEntries: [RemoteFileEntry] {
        let inCurrent = displayedEntries.filter { selectedPaths.contains($0.path) }
        if !inCurrent.isEmpty { return inCurrent }
        if let primary = primarySelectedEntry { return [primary] }
        return []
    }

    var primarySelectedEntry: RemoteFileEntry? {
        guard let p = primarySelectedPath else { return nil }
        if let hit = displayedEntries.first(where: { $0.path == p }) { return hit }
        if let hit = rawEntries.first(where: { $0.path == p }) { return hit }
        return coordinator.entries(for: host, at: parentRemotePath(p)).first(where: { $0.path == p })
    }

    var shouldShowSearchOptions: Bool {
        isSearchFocused || !filterQuery.isEmpty
    }

    var isCurrentDirLoading: Bool {
        coordinator.isLoading(hostId: host.id, path: currentDir)
    }

    var currentDirError: String? {
        coordinator.errorMessage(hostId: host.id, path: currentDir)
    }

    var hostFreeDiskSummary: String? {
        guard let snap = store.snapshots[host.id], !snap.disks.isEmpty else { return nil }
        let realDisks = snap.disks.filter { $0.mount_point != "/boot/efi" && !$0.mount_point.hasPrefix("/boot/efi/") }
        let total = realDisks.reduce(UInt64(0)) { $0 + $1.total_bytes }
        let used = realDisks.reduce(UInt64(0)) { $0 + $1.used_bytes }
        guard total > 0 else { return nil }
        let free = total > used ? total - used : 0
        return "磁盘可用 \(formatBytes(free))"
    }

    var body: some View {
        VStack(spacing: 0) {
            toolbarRow(availableWidth: compactFlags.compactToolbar ? 480 : 900)
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            if let err = currentDirError, !rawEntries.isEmpty {
                inlineWarningBanner(err)
            }

            HStack(spacing: 0) {
                ZStack {
                    if let err = currentDirError, rawEntries.isEmpty, !isCurrentDirLoading {
                        errorStateView(err)
                            .transition(.opacity)
                    } else if isCurrentDirLoading && rawEntries.isEmpty && viewMode != .columns {
                        loadingStateView
                            .transition(.opacity)
                    } else if displayedEntries.isEmpty && viewMode != .columns && !isSearchingRemote {
                        emptyDirectoryView
                            .transition(.opacity)
                    } else {
                        Group {
                            switch viewMode {
                            case .grid:
                                RemoteFilesGridModeView(
                                    entries: displayedEntries,
                                    currentDir: currentDir,
                                    primarySelectedPath: primarySelectedPath,
                                    highlightQuery: filterQuery,
                                    highlightUseRegex: useRegexSearch,
                                    callbacks: rowCallbacks,
                                    onGridColumnCountChange: { count in
                                        gridColumnCount = max(1, count)
                                    }
                                )
                            case .list:
                                RemoteFilesListModeView(
                                    entries: displayedEntries,
                                    currentDir: currentDir,
                                    primarySelectedPath: primarySelectedPath,
                                    showRelativePathHint: isRecursiveResultsActive,
                                    highlightQuery: filterQuery,
                                    highlightUseRegex: useRegexSearch,
                                    sortField: $sortField,
                                    sortAscending: $sortAscending,
                                    callbacks: rowCallbacks
                                )
                            case .columns:
                                RemoteFilesColumnsModeView(
                                    host: host,
                                    currentDir: currentDir,
                                    showHidden: showHidden,
                                    filterQuery: filterQuery,
                                    useRegex: useRegexSearch,
                                    sortField: sortField,
                                    sortAscending: sortAscending,
                                    selectedEntry: primarySelectedEntry,
                                    coordinator: coordinator,
                                    client: store.client,
                                    callbacks: rowCallbacks,
                                    onNavigateToDir: { dir in navigate(to: dir, recordHistory: true) },
                                    onCopyAbsolutePath: { p in store.copyText(p, toast: "已复制路径 \(p)") },
                                    onOpenTerminalAt: { dir in
                                        Task { await store.launchTerminal(for: host, workingDir: dir, docked: true) }
                                    }
                                )
                            }
                        }
                        .id(viewMode.rawValue)
                        .transition(.opacity)
                    }

                    if isDropTargeted {
                        dropOverlay
                    }
                }
                .animation(.easeOut(duration: 0.16), value: viewMode)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .onDrop(
                    of: [RemoteFileDragPayload.utType, UTType.fileURL, UTType.utf8PlainText],
                    isTargeted: $isDropTargeted,
                    perform: handleDrop(providers:)
                )

                // Quick Info Inspector Sidebar (⌘I) for Grid & List modes
                if showQuickInspector && viewMode != .columns, let entry = primarySelectedEntry {
                    Rectangle().fill(PorticoTheme.divider).frame(width: 1)
                    RemoteFileMetadataInspectorView(
                        file: entry,
                        computedDirSize: rowCallbacks.computedDirSize(entry),
                        isComputingDirSize: rowCallbacks.isComputingDirSize(entry),
                        fillRemainingCentered: false,
                        onClose: {
                            withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                                showQuickInspector = false
                            }
                        },
                        onEdit: { rowCallbacks.onOpen(entry) },
                        onOpenWithApp: { appURL in rowCallbacks.onOpenWithApp(entry, appURL) },
                        onCopy: { rowCallbacks.onCopy(entry) },
                        onCut: { rowCallbacks.onCut(entry) },
                        onDownload: { rowCallbacks.onDownload(entry) },
                        onChmod: { rowCallbacks.onChmod(entry) },
                        onComputeDirSize: { rowCallbacks.onComputeDirSize(entry) },
                        onFollowSymlink: { rowCallbacks.onFollowSymlink(entry) },
                        onExtractArchive: { rowCallbacks.onExtractArchive(entry) },
                        onCopyPath: { store.copyText(entry.path, toast: "已复制路径 \(entry.path)") },
                        onOpenTerminal: {
                            let dir = entry.isDirectory ? entry.path : parentRemotePath(entry.path)
                            Task { await store.launchTerminal(for: host, workingDir: dir, docked: true) }
                        }
                    )
                    .transition(.move(edge: .trailing).combined(with: .opacity))
                }
            }
            .animation(.spring(response: 0.28, dampingFraction: 0.88), value: showQuickInspector)

            TransferStatusStripView(
                store: store,
                coordinator: coordinator,
                host: host,
                currentDir: currentDir,
                totalItemCount: displayedEntries.count,
                compactWidth: compactFlags.compactStatus,
                selectedEntries: selectedEntries,
                onPasteHere: { performPaste() },
                onBatchCopy: { copyEntries(selectedEntries) },
                onBatchCut: { cutEntries(selectedEntries) },
                onBatchDelete: { deletingEntries = selectedEntries }
            )
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .clipped()
        .background(PorticoTheme.workspaceBg)
        .onGeometryChange(for: CompactLayoutFlags.self) { proxy in
            let w = proxy.size.width
            return CompactLayoutFlags(
                compactToolbar: RemoteFilesToolbarLayout.usesCompactTwoRowToolbar(forWidth: w),
                compactStatus: w < 560
            )
        } action: { newFlags in
            compactFlags = newFlags
        }
        .background(WindowAccessorView { win in
            self.hostingWindow = win
        })
        .onAppear {
            bootstrapCurrentDirectory(explicitPath: initialPath)
            installKeyboardMonitor()
            Task { await coordinator.syncTransfers(client: store.client, hostsHint: store.hosts) }
        }
        .onChange(of: host.id) { _, _ in
            backStack.removeAll()
            forwardStack.removeAll()
            selectedPaths.removeAll()
            primarySelectedPath = nil
            clearRecursiveSearch()
            bootstrapCurrentDirectory(explicitPath: nil)
        }
        .onChange(of: filterQuery) { _, _ in scheduleRecursiveSearchIfNeeded() }
        .onChange(of: recursiveSearch) { _, isOn in
            if isOn {
                scheduleRecursiveSearchIfNeeded()
            } else {
                recursiveResults = nil
                recursiveTruncated = false
            }
        }
        .onChange(of: useRegexSearch) { _, _ in scheduleRecursiveSearchIfNeeded() }
        .onChange(of: coordinator.lastAutoSyncToast) { _, msg in
            if let msg, !msg.isEmpty {
                store.showToast(msg)
                coordinator.lastAutoSyncToast = nil
            }
        }
        .onDisappear {
            searchDebounceTask?.cancel()
            if let keyMonitor {
                NSEvent.removeMonitor(keyMonitor)
                self.keyMonitor = nil
            }
            if let mouseMonitor {
                NSEvent.removeMonitor(mouseMonitor)
                self.mouseMonitor = nil
            }
        }
        .sheet(isPresented: $showNewFolderSheet) {
            RemoteSingleInputSheet(
                title: "新建文件夹",
                subtitle: "\(host.name) : \(createTargetDir ?? currentDir)",
                placeholder: "输入文件夹名称",
                confirmLabel: "创建",
                text: $newFolderName,
                onCancel: { showNewFolderSheet = false; createTargetDir = nil },
                onConfirm: { submitCreateFolder() }
            )
        }
        .sheet(isPresented: $showNewFileSheet) {
            RemoteSingleInputSheet(
                title: "新建空文件",
                subtitle: "\(host.name) : \(createTargetDir ?? currentDir)",
                placeholder: "例如 config.yaml 或 deploy.sh",
                confirmLabel: "创建",
                text: $newFileName,
                onCancel: { showNewFileSheet = false; createTargetDir = nil },
                onConfirm: { submitCreateFile() }
            )
        }
        .sheet(isPresented: $showSymlinkSheet) {
            RemoteSymlinkSheet(
                hostName: host.name,
                currentDir: createTargetDir ?? currentDir,
                targetPath: $symlinkTargetDraft,
                linkName: $symlinkLinkNameDraft,
                onCancel: { showSymlinkSheet = false; createTargetDir = nil },
                onConfirm: { submitCreateSymlink() }
            )
        }
        .sheet(isPresented: Binding(
            get: { !archiveTargets.isEmpty },
            set: { if !$0 { archiveTargets = [] } }
        )) {
            RemoteArchiveSheet(
                hostName: host.name,
                entries: archiveTargets,
                format: $archiveFormat,
                archiveName: $archiveNameDraft,
                onCancel: { archiveTargets = [] },
                onConfirm: { submitCompressArchive() }
            )
        }
        .sheet(item: $renamingEntry) { entry in
            RemoteSingleInputSheet(
                title: "重命名",
                subtitle: entry.path,
                placeholder: "输入新名称",
                confirmLabel: "保存",
                text: $renameDraft,
                onCancel: { renamingEntry = nil },
                onConfirm: { submitRename(entry) }
            )
        }
        .sheet(item: $chmodEntry) { entry in
            RemoteChmodSheet(entry: entry) { octal in
                chmodEntry = nil
                Task {
                    do {
                        try await coordinator.updatePermissions(
                            host: host,
                            in: parentRemotePath(entry.path),
                            entry: entry,
                            octal: octal,
                            client: store.client
                        )
                        store.showToast("已更新「\(entry.name)」权限为 0\(octal)")
                    } catch {
                        store.showToast("修改权限失败：\(error.localizedDescription)")
                    }
                }
            }
        }
        .sheet(item: $coordinator.pendingConflict) { conflict in
            RemoteEditConflictSheet(conflict: conflict) { decision in
                Task {
                    let msg = await coordinator.resolveConflict(
                        conflict,
                        decision: decision,
                        host: store.hosts.first(where: { $0.id == conflict.session.hostId }),
                        client: store.client
                    )
                    store.showToast(msg)
                }
            }
        }
        .sheet(item: $coordinator.pendingInjectPrompt) { prompt in
            SftpHelperInjectSheet(
                prompt: prompt,
                isInjecting: coordinator.injectingHostIds.contains(prompt.host.id),
                onInject: { rememberAuto in
                    if rememberAuto {
                        coordinator.sftpMissingPolicy = .autoInject
                    }
                    Task {
                        let msg = await coordinator.injectSftpHelper(
                            for: prompt.host,
                            refreshPath: currentDir,
                            client: store.client
                        )
                        store.showToast(msg)
                    }
                },
                onSkip: {
                    coordinator.dismissInjectPrompt(for: prompt.host.id)
                }
            )
        }
        .confirmationDialog(
            deletingEntries.count == 1
                ? "确定删除「\(deletingEntries[0].name)」？"
                : "确定删除已选的 \(deletingEntries.count) 个项目？",
            isPresented: Binding(
                get: { !deletingEntries.isEmpty },
                set: { if !$0 { deletingEntries = [] } }
            ),
            titleVisibility: .visible
        ) {
            Button("删除", role: .destructive) {
                let targets = deletingEntries
                deletingEntries = []
                Task {
                    do {
                        try await coordinator.deleteEntries(host: host, in: currentDir, entries: targets, client: store.client)
                        for t in targets { selectedPaths.remove(t.path) }
                        if let p = primarySelectedPath, targets.contains(where: { $0.path == p }) {
                            primarySelectedPath = nil
                        }
                        store.showToast(targets.count == 1 ? "已删除「\(targets[0].name)」" : "已删除 \(targets.count) 个项目")
                    } catch {
                        store.showToast("删除失败：\(error.localizedDescription)")
                    }
                }
            }
            Button("取消", role: .cancel) { deletingEntries = [] }
        } message: {
            Text("删除后无法从远端恢复，目录将递归删除其下全部内容。")
        }
    }

}
