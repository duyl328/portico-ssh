import AppKit
import SwiftUI
import UniformTypeIdentifiers

extension RemoteFilesView {
    // MARK: - Directory Bootstrap & Async SFTP Actions
    func bootstrapCurrentDirectory(explicitPath: String?) {
        let start = explicitPath.map(normalizeRemotePath) ?? coordinator.defaultPath(for: host)
        currentDir = start
        pathDraft = start
        // If background preload already detected missing SFTP on this host, trigger the user policy immediately on foreground open.
        if coordinator.hostTransportModes[host.id] == "shell_fallback" {
            coordinator.handleMissingSftpIfNeeded(host: host, foreground: true, client: store.client)
        }
        Task {
            let hasCache = coordinator.hasCachedDirectory(hostId: host.id, path: start)
            if hasCache {
                coordinator.prefetchNeighbors(host: host, around: start, includeHidden: showHidden, client: store.client)
            }
            if let resolved = await coordinator.loadDirectory(
                host: host,
                path: explicitPath,
                client: store.client,
                force: false,
                silent: hasCache,
                maxCacheAge: 15
            ) {
                if resolved != currentDir {
                    currentDir = resolved
                    pathDraft = resolved
                }
                // On minimal root devices (e.g. OpenWrt routers where `/root` only contains dotfiles),
                // automatically step up to `/` so the user immediately sees `/etc`, `/tmp`, `/overlay`, etc.
                let hasCustomWorkDir = !(host.profile.work_dir?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ?? true)
                if explicitPath == nil && !hasCustomWorkDir && resolved == "/root" {
                    let visibleCount = coordinator.entries(for: host, at: resolved).filter { showHidden || !$0.isHidden }.count
                    if visibleCount == 0 {
                        currentDir = "/"
                        pathDraft = "/"
                        _ = await coordinator.loadDirectory(host: host, path: "/", client: store.client, force: false, silent: coordinator.hasCachedDirectory(hostId: host.id, path: "/"), maxCacheAge: 15)
                        coordinator.prefetchNeighbors(host: host, around: "/", includeHidden: showHidden, client: store.client)
                    } else {
                        coordinator.prefetchNeighbors(host: host, around: resolved, includeHidden: showHidden, client: store.client)
                    }
                } else {
                    coordinator.prefetchNeighbors(host: host, around: resolved, includeHidden: showHidden, client: store.client)
                }
            }
            if coordinator.hostTransportModes[host.id] == "shell_fallback" {
                coordinator.handleMissingSftpIfNeeded(host: host, foreground: true, client: store.client)
            }
        }
    }

    func beginEditingPath() {
        pathDraft = currentDir
        editingPathMode = true
        DispatchQueue.main.async {
            isPathFieldFocused = true
        }
    }

    func clearRecursiveSearch() {
        searchDebounceTask?.cancel()
        recursiveResults = nil
        recursiveTruncated = false
        isSearchingRemote = false
    }

    func scheduleRecursiveSearchIfNeeded() {
        searchDebounceTask?.cancel()
        let q = filterQuery.trimmingCharacters(in: .whitespacesAndNewlines)
        guard recursiveSearch, !q.isEmpty, regexIsValid else {
            recursiveResults = nil
            recursiveTruncated = false
            isSearchingRemote = false
            return
        }
        searchDebounceTask = Task {
            try? await Task.sleep(nanoseconds: 350_000_000)
            guard !Task.isCancelled else { return }
            await executeRecursiveSearch(query: q)
        }
    }

    func runRecursiveSearchNow() {
        let q = filterQuery.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !q.isEmpty, regexIsValid else { return }
        searchDebounceTask?.cancel()
        Task { await executeRecursiveSearch(query: q) }
    }

    func executeRecursiveSearch(query: String) async {
        isSearchingRemote = true
        defer { isSearchingRemote = false }
        do {
            let res = try await coordinator.searchRemote(
                host: host,
                root: currentDir,
                query: query,
                useRegex: useRegexSearch,
                client: store.client
            )
            recursiveResults = res.entries
            recursiveTruncated = res.truncated
        } catch {
            store.showToast("递归查找失败：\(error.localizedDescription)")
        }
    }

    func submitCreateFolder() {
        let name = newFolderName
        let targetDir = createTargetDir ?? currentDir
        showNewFolderSheet = false
        createTargetDir = nil
        Task {
            do {
                let path = try await coordinator.createFolder(host: host, in: targetDir, name: name, client: store.client)
                selectedPaths = [path]
                primarySelectedPath = path
                store.showToast("已创建文件夹「\(name.trimmingCharacters(in: .whitespacesAndNewlines))」")
            } catch {
                store.showToast("创建文件夹失败：\(error.localizedDescription)")
            }
        }
    }

    func submitCreateFile() {
        let name = newFileName
        let targetDir = createTargetDir ?? currentDir
        showNewFileSheet = false
        createTargetDir = nil
        Task {
            do {
                let path = try await coordinator.createFile(host: host, in: targetDir, name: name, client: store.client)
                selectedPaths = [path]
                primarySelectedPath = path
                store.showToast("已创建文件「\(name.trimmingCharacters(in: .whitespacesAndNewlines))」")
            } catch {
                store.showToast("创建文件失败：\(error.localizedDescription)")
            }
        }
    }

    func submitCreateSymlink() {
        let target = symlinkTargetDraft
        let link = symlinkLinkNameDraft
        let targetDir = createTargetDir ?? currentDir
        showSymlinkSheet = false
        createTargetDir = nil
        Task {
            do {
                let path = try await coordinator.createSymlink(
                    host: host,
                    in: targetDir,
                    targetPath: target,
                    linkName: link,
                    client: store.client
                )
                selectedPaths = [path]
                primarySelectedPath = path
                store.showToast("已创建软链接 → \(target)")
            } catch {
                store.showToast("创建软链接失败：\(error.localizedDescription)")
            }
        }
    }

    func submitCompressArchive() {
        let targets = archiveTargets
        let fmt = archiveFormat
        let customName = archiveNameDraft
        archiveTargets = []
        guard !targets.isEmpty else { return }
        store.showToast("正在远端压缩归档…")
        Task {
            do {
                let res = try await coordinator.compressEntries(
                    host: host,
                    in: currentDir,
                    entries: targets,
                    format: fmt,
                    archiveName: customName.isEmpty ? nil : customName,
                    client: store.client
                )
                let baseName = URL(fileURLWithPath: res.archive_path).lastPathComponent
                store.showToast("已创建归档「\(baseName)」")
            } catch {
                store.showToast("远端压缩失败：\(error.localizedDescription)")
            }
        }
    }

    func submitRename(_ entry: RemoteFileEntry) {
        let draft = renameDraft
        renamingEntry = nil
        Task {
            do {
                let newPath = try await coordinator.renameEntry(
                    host: host,
                    in: currentDir,
                    entry: entry,
                    newName: draft,
                    client: store.client
                )
                selectedPaths = [newPath]
                primarySelectedPath = newPath
                store.showToast("已重命名为「\(draft.trimmingCharacters(in: .whitespacesAndNewlines))」")
            } catch {
                store.showToast("重命名失败：\(error.localizedDescription)")
            }
        }
    }

    // MARK: - Selection, Callbacks & Context Menu
    func selectSingle(_ entry: RemoteFileEntry) {
        selectedPaths = [entry.path]
        primarySelectedPath = entry.path
    }

    func handleSelection(_ entry: RemoteFileEntry, modifiers: NSEvent.ModifierFlags) {
        if modifiers.contains(.command) {
            if selectedPaths.contains(entry.path) {
                selectedPaths.remove(entry.path)
                if primarySelectedPath == entry.path {
                    primarySelectedPath = selectedPaths.first
                }
            } else {
                selectedPaths.insert(entry.path)
                primarySelectedPath = entry.path
            }
        } else if modifiers.contains(.shift),
                  let anchor = primarySelectedPath,
                  let aIdx = displayedEntries.firstIndex(where: { $0.path == anchor }),
                  let bIdx = displayedEntries.firstIndex(where: { $0.path == entry.path })
        {
            let range = min(aIdx, bIdx)...max(aIdx, bIdx)
            for idx in range {
                selectedPaths.insert(displayedEntries[idx].path)
            }
            primarySelectedPath = entry.path
        } else {
            selectSingle(entry)
        }
    }

    func copyEntries(_ list: [RemoteFileEntry]) {
        guard !list.isEmpty else { return }
        coordinator.setClipboard(operation: .copy, host: host, dir: parentRemotePath(list[0].path), entries: list)
        let label = list.count == 1 ? "「\(list[0].name)」" : "\(list.count) 个项目"
        store.showToast("已复制 \(label) · 切到任意主机或另一窗口按 ⌘V 粘贴")
    }

    func cutEntries(_ list: [RemoteFileEntry]) {
        guard !list.isEmpty else { return }
        coordinator.setClipboard(operation: .cut, host: host, dir: parentRemotePath(list[0].path), entries: list)
        let label = list.count == 1 ? "「\(list[0].name)」" : "\(list.count) 个项目"
        store.showToast("已剪切 \(label) · 切到任意主机或另一窗口按 ⌘V 移动")
    }

    func openFileInDefaultApp(_ entry: RemoteFileEntry, applicationURL: URL? = nil) {
        let maxLocalEditBytes: UInt64 = 25 * 1024 * 1024
        if entry.sizeBytes > maxLocalEditBytes {
            store.showToast("「\(entry.name)」体积较大（\(formatFileSize(entry.sizeBytes))），请右键选择「下载到 ~/Downloads」")
            return
        }
        let targetApp = applicationURL ?? LocalOpenWithRegistry.shared.preferredAppURL(forFileName: entry.name)
        let appNote = targetApp.map { "（\(LocalOpenWithRegistry.displayName(for: $0))）" } ?? ""
        store.showToast("正在拉取「\(entry.name)」到本地编辑\(appNote)…")
        Task {
            do {
                let msg = try await coordinator.openForLocalEdit(
                    host: host,
                    entry: entry,
                    client: store.client,
                    applicationURL: applicationURL
                )
                store.showToast(msg)
            } catch {
                store.showToast("打开本地编辑失败：\(error.localizedDescription)")
            }
        }
    }

    func pickCustomAppAndOpen(_ entry: RemoteFileEntry) {
        if let appURL = LocalOpenWithRegistry.pickApplicationPanel() {
            LocalOpenWithRegistry.shared.setPreferredApp(appURL, forFileName: entry.name)
            openFileInDefaultApp(entry, applicationURL: appURL)
        }
    }

    func followSymlink(_ entry: RemoteFileEntry) {
        Task {
            do {
                let res = try await coordinator.resolveSymlink(host: host, path: entry.path, client: store.client)
                let resolved = normalizeRemotePath(res.resolved)
                if entry.isDirectory {
                    navigate(to: resolved, recordHistory: true)
                } else {
                    let parent = parentRemotePath(resolved)
                    navigate(to: parent, recordHistory: true)
                    selectedPaths = [resolved]
                    primarySelectedPath = resolved
                }
                store.showToast("已跳转至软链接目标 \(resolved)")
            } catch {
                store.showToast("解析软链接失败：\(error.localizedDescription)")
            }
        }
    }

    func extractArchive(_ entry: RemoteFileEntry) {
        store.showToast("正在解压「\(entry.name)」…")
        Task {
            do {
                let res = try await coordinator.extractArchive(
                    host: host,
                    in: parentRemotePath(entry.path),
                    archivePath: entry.path,
                    client: store.client
                )
                store.showToast("已解压到 \(res.target_dir)")
            } catch {
                store.showToast("远端解压失败：\(error.localizedDescription)")
            }
        }
    }

    func computeDirSize(_ entry: RemoteFileEntry) {
        Task {
            do {
                let res = try await coordinator.calculateDirSize(host: host, path: entry.path, client: store.client)
                store.showToast("「\(entry.name)」占用 \(formatFileSize(res.totalBytes))")
            } catch {
                store.showToast("统计目录大小失败：\(error.localizedDescription)")
            }
        }
    }

    var rowCallbacks: RemoteFileRowCallbacks {
        RemoteFileRowCallbacks(
            isSelected: { entry in selectedPaths.contains(entry.path) || primarySelectedPath == entry.path },
            isCut: { entry in coordinator.isEntryInClipboard(entry, hostId: host.id, operation: .cut) },
            isCopied: { entry in coordinator.isEntryInClipboard(entry, hostId: host.id, operation: .copy) },
            isEditing: { entry in coordinator.activeEdits.contains(where: { $0.hostId == host.id && $0.remotePath == entry.path }) },
            computedDirSize: { entry in coordinator.computedSize(hostId: host.id, path: entry.path) },
            isComputingDirSize: { entry in coordinator.isComputingSize(hostId: host.id, path: entry.path) },
            onSelect: { entry, mods in
                resignTerminalFocusIfNeeded()
                if editingPathMode { editingPathMode = false; isPathFieldFocused = false }
                if isSearchFocused { isSearchFocused = false }
                handleSelection(entry, modifiers: mods)
            },
            onClearSelection: {
                resignTerminalFocusIfNeeded()
                selectedPaths.removeAll()
                primarySelectedPath = nil
                if editingPathMode {
                    withAnimation(.spring(response: 0.22, dampingFraction: 0.88)) {
                        editingPathMode = false
                    }
                    isPathFieldFocused = false
                }
                if isSearchFocused {
                    isSearchFocused = false
                }
            },
            onOpen: { entry in
                if entry.isDirectory {
                    navigate(to: entry.path, recordHistory: true)
                } else {
                    openFileInDefaultApp(entry)
                }
            },
            onOpenWithApp: { entry, appURL in
                if entry.isDirectory {
                    navigate(to: entry.path, recordHistory: true)
                } else {
                    openFileInDefaultApp(entry, applicationURL: appURL)
                }
            },
            onCopy: { entry in
                let targets = selectedPaths.contains(entry.path) && selectedEntries.count > 1 ? selectedEntries : [entry]
                copyEntries(targets)
            },
            onCut: { entry in
                let targets = selectedPaths.contains(entry.path) && selectedEntries.count > 1 ? selectedEntries : [entry]
                cutEntries(targets)
            },
            onDownload: { entry in
                let targets = selectedPaths.contains(entry.path) && selectedEntries.count > 1 ? selectedEntries : [entry]
                Task {
                    let msg = await coordinator.enqueueDownloads(from: host, entries: targets, client: store.client)
                    store.showToast(msg)
                }
            },
            onChmod: { entry in chmodEntry = entry },
            onComputeDirSize: { entry in computeDirSize(entry) },
            onFollowSymlink: { entry in followSymlink(entry) },
            onExtractArchive: { entry in extractArchive(entry) },
            onDragProvider: { entry, dir in
                let targets = selectedPaths.contains(entry.path) && selectedEntries.count > 1 ? selectedEntries : [entry]
                let payload = RemoteFileDragPayload(
                    sourceHostId: host.id,
                    sourceHostName: host.name,
                    sourceDir: dir,
                    entries: targets
                )
                let provider = NSItemProvider()
                if let data = try? JSONEncoder().encode(payload) {
                    provider.registerDataRepresentation(forTypeIdentifier: RemoteFileDragPayload.utType.identifier, visibility: .all) { completion in
                        completion(data, nil)
                        return nil
                    }
                    if let text = String(data: data, encoding: .utf8) {
                        provider.registerObject(text as NSString, visibility: .all)
                    }
                }
                return provider
            },
            onContextMenu: { entry, dir in buildContextMenu(for: entry, in: dir) },
            onDirectoryContextMenu: { dir in buildDirectoryContextMenu(for: dir) }
        )
    }

    // MARK: - Navigation, Arrow-Key Movement & Drop
    func navigate(to path: String, recordHistory: Bool) {
        let norm = normalizeRemotePath(path)
        coordinator.cancelNeighborPrefetch()
        if norm != currentDir {
            let previousDir = currentDir
            let returnedChild = childPathToHighlightWhenReturning(from: previousDir, to: norm)
            let applyNav = {
                if recordHistory {
                    backStack.append(previousDir)
                    forwardStack.removeAll()
                }
                currentDir = norm
                pathDraft = norm
                if viewMode != .columns {
                    if let child = returnedChild {
                        selectedPaths = [child]
                        primarySelectedPath = child
                    } else {
                        selectedPaths.removeAll()
                        primarySelectedPath = nil
                    }
                } else if let sel = primarySelectedPath, sel != norm && !sel.hasPrefix(norm == "/" ? "/" : norm + "/") {
                    // Navigating to an ancestor directory collapses child columns cleanly
                    selectedPaths.removeAll()
                    primarySelectedPath = nil
                }
                if recursiveSearch {
                    clearRecursiveSearch()
                }
            }
            if viewMode == .columns {
                withAnimation(.spring(response: 0.25, dampingFraction: 0.88)) { applyNav() }
            } else {
                applyNav()
            }
        }
        let hasCache = coordinator.hasCachedDirectory(hostId: host.id, path: norm)
        Task {
            _ = await coordinator.loadDirectory(
                host: host,
                path: norm,
                client: store.client,
                force: false,
                silent: hasCache,
                maxCacheAge: 15
            )
            coordinator.prefetchNeighbors(host: host, around: norm, includeHidden: showHidden, client: store.client)
        }
    }

    func goBack() {
        guard let prev = backStack.popLast() else { return }
        coordinator.cancelNeighborPrefetch()
        let previousDir = currentDir
        let returnedChild = childPathToHighlightWhenReturning(from: previousDir, to: prev)
        let applyBack = {
            forwardStack.append(previousDir)
            currentDir = prev
            pathDraft = prev
            if viewMode == .columns {
                selectedPaths.removeAll()
                primarySelectedPath = nil
            } else if let child = returnedChild {
                selectedPaths = [child]
                primarySelectedPath = child
            } else {
                selectedPaths.removeAll()
                primarySelectedPath = nil
            }
        }
        if viewMode == .columns {
            withAnimation(.spring(response: 0.25, dampingFraction: 0.88)) { applyBack() }
        } else {
            applyBack()
        }
        let hasCache = coordinator.hasCachedDirectory(hostId: host.id, path: prev)
        Task {
            _ = await coordinator.loadDirectory(
                host: host,
                path: prev,
                client: store.client,
                force: false,
                silent: hasCache,
                maxCacheAge: 20
            )
            coordinator.prefetchNeighbors(host: host, around: prev, includeHidden: showHidden, client: store.client)
        }
    }

    func goForward() {
        guard let next = forwardStack.popLast() else { return }
        coordinator.cancelNeighborPrefetch()
        let previousDir = currentDir
        let returnedChild = childPathToHighlightWhenReturning(from: previousDir, to: next)
        let applyForward = {
            backStack.append(previousDir)
            currentDir = next
            pathDraft = next
            if viewMode == .columns {
                selectedPaths.removeAll()
                primarySelectedPath = nil
            } else if let child = returnedChild {
                selectedPaths = [child]
                primarySelectedPath = child
            } else {
                selectedPaths.removeAll()
                primarySelectedPath = nil
            }
        }
        if viewMode == .columns {
            withAnimation(.spring(response: 0.25, dampingFraction: 0.88)) { applyForward() }
        } else {
            applyForward()
        }
        let hasCache = coordinator.hasCachedDirectory(hostId: host.id, path: next)
        Task {
            _ = await coordinator.loadDirectory(
                host: host,
                path: next,
                client: store.client,
                force: false,
                silent: hasCache,
                maxCacheAge: 20
            )
            coordinator.prefetchNeighbors(host: host, around: next, includeHidden: showHidden, client: store.client)
        }
    }

    func commitPathJump() {
        editingPathMode = false
        isPathFieldFocused = false
        navigate(to: normalizeRemotePath(pathDraft), recordHistory: true)
    }

    private func sortedEntriesForDirectory(_ dir: String) -> [RemoteFileEntry] {
        let raw = coordinator.entries(for: host, at: dir).filter { showHidden || !$0.isHidden }
        return raw.sorted { lhs, rhs in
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

    func moveSelectionBy(delta: Int, extend: Bool) {
        let list: [RemoteFileEntry]
        if viewMode == .columns, let p = primarySelectedPath {
            let siblingDir = parentRemotePath(p)
            let siblings = sortedEntriesForDirectory(siblingDir)
            list = siblings.isEmpty ? displayedEntries : siblings
        } else {
            list = displayedEntries
        }
        guard !list.isEmpty else { return }
        let currentIdx = primarySelectedPath.flatMap { p in list.firstIndex(where: { $0.path == p }) }
        let nextIdx: Int
        if let idx = currentIdx {
            nextIdx = min(max(0, idx + delta), list.count - 1)
        } else {
            nextIdx = delta >= 0 ? 0 : list.count - 1
        }
        let target = list[nextIdx]
        if extend {
            selectedPaths.insert(target.path)
            primarySelectedPath = target.path
        } else {
            selectSingle(target)
            if viewMode == .columns {
                if target.isDirectory {
                    navigate(to: target.path, recordHistory: false)
                } else {
                    let parent = parentRemotePath(target.path)
                    if parent != currentDir {
                        navigate(to: parent, recordHistory: false)
                    }
                }
            }
        }
    }

    func handleArrowKey(keyCode: UInt16, extend: Bool) -> Bool {
        switch viewMode {
        case .grid:
            switch keyCode {
            case 123: moveSelectionBy(delta: -1, extend: extend); return true
            case 124: moveSelectionBy(delta: 1, extend: extend); return true
            case 126: moveSelectionBy(delta: -max(1, gridColumnCount), extend: extend); return true
            case 125: moveSelectionBy(delta: max(1, gridColumnCount), extend: extend); return true
            default: return false
            }
        case .list:
            switch keyCode {
            case 126: moveSelectionBy(delta: -1, extend: extend); return true
            case 125: moveSelectionBy(delta: 1, extend: extend); return true
            case 123:
                if currentDir != "/" { navigate(to: parentRemotePath(currentDir), recordHistory: true) }
                return true
            case 124:
                if let entry = primarySelectedEntry, entry.isDirectory {
                    navigate(to: entry.path, recordHistory: true)
                    if let first = sortedEntriesForDirectory(entry.path).first {
                        selectSingle(first)
                    }
                }
                return true
            default: return false
            }
        case .columns:
            switch keyCode {
            case 126: moveSelectionBy(delta: -1, extend: extend); return true
            case 125: moveSelectionBy(delta: 1, extend: extend); return true
            case 123:
                let activeDir = primarySelectedPath.map(parentRemotePath) ?? currentDir
                if activeDir != "/" {
                    let parent = parentRemotePath(activeDir)
                    withAnimation(.spring(response: 0.25, dampingFraction: 0.88)) {
                        if let folderEntry = sortedEntriesForDirectory(parent).first(where: { $0.path == activeDir }) {
                            selectSingle(folderEntry)
                        } else {
                            selectedPaths = [activeDir]
                            primarySelectedPath = activeDir
                        }
                    }
                    navigate(to: activeDir, recordHistory: false)
                }
                return true
            case 124:
                if let entry = primarySelectedEntry, entry.isDirectory {
                    navigate(to: entry.path, recordHistory: true)
                    if let first = sortedEntriesForDirectory(entry.path).first {
                        withAnimation(.spring(response: 0.25, dampingFraction: 0.88)) {
                            selectSingle(first)
                        }
                        if first.isDirectory {
                            navigate(to: first.path, recordHistory: false)
                        }
                    }
                }
                return true
            default: return false
            }
        }
    }

    func toggleSort(_ field: RemoteFileSortField) {
        withAnimation(.easeOut(duration: 0.16)) {
            if sortField == field {
                sortAscending.toggle()
            } else {
                sortField = field
                sortAscending = true
            }
        }
    }

    func performPaste() {
        Task {
            if let msg = await coordinator.paste(
                into: host,
                targetDir: currentDir,
                allHosts: store.hosts,
                client: store.client
            ) {
                store.showToast(msg)
            } else {
                store.showToast("剪贴板暂无可粘贴的远程或本机文件")
            }
        }
    }

    func pickLocalFilesToUpload(into targetDir: String? = nil) {
        let dir = targetDir ?? currentDir
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = true
        panel.prompt = "上传到 \(host.name)"
        if panel.runModal() == .OK, !panel.urls.isEmpty {
            let urls = panel.urls
            Task {
                let msg = await coordinator.enqueueLocalUploads(urls: urls, into: host, targetDir: dir, client: store.client)
                store.showToast(msg)
            }
        }
    }

    func handleDrop(providers: [NSItemProvider]) -> Bool {
        var handled = false
        for provider in providers {
            if provider.hasItemConformingToTypeIdentifier(RemoteFileDragPayload.utType.identifier) {
                handled = true
                provider.loadDataRepresentation(forTypeIdentifier: RemoteFileDragPayload.utType.identifier) { data, _ in
                    guard let data, let payload = try? JSONDecoder().decode(RemoteFileDragPayload.self, from: data) else { return }
                    Task { @MainActor in
                        let msg = await coordinator.handleCrossWindowDrop(
                            payload: payload,
                            into: host,
                            targetDir: currentDir,
                            allHosts: store.hosts,
                            client: store.client
                        )
                        store.showToast(msg)
                    }
                }
            } else if provider.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) {
                handled = true
                provider.loadItem(forTypeIdentifier: UTType.fileURL.identifier, options: nil) { item, _ in
                    let url: URL? = (item as? URL) ?? (item as? Data).flatMap { URL(dataRepresentation: $0, relativeTo: nil) }
                    guard let url else { return }
                    Task { @MainActor in
                        let msg = await coordinator.enqueueLocalUploads(urls: [url], into: host, targetDir: currentDir, client: store.client)
                        store.showToast(msg)
                    }
                }
            } else if provider.hasItemConformingToTypeIdentifier(UTType.utf8PlainText.identifier) {
                handled = true
                provider.loadObject(ofClass: NSString.self) { obj, _ in
                    guard let str = obj as? String,
                          let data = str.data(using: .utf8),
                          let payload = try? JSONDecoder().decode(RemoteFileDragPayload.self, from: data)
                    else { return }
                    Task { @MainActor in
                        let msg = await coordinator.handleCrossWindowDrop(
                            payload: payload,
                            into: host,
                            targetDir: currentDir,
                            allHosts: store.hosts,
                            client: store.client
                        )
                        store.showToast(msg)
                    }
                }
            }
        }
        return handled
    }

    // MARK: - Window-Scoped Keyboard Shortcuts & Click-Outside Blur Monitor
    /// Resigns AppKit `firstResponder` when the embedded `LocalProcessTerminalView` still holds focus
    /// so keyboard shortcuts (`↑↓←→`, `Enter`, `F2`, `⌘C/V`, `Delete`) work immediately inside the file tree.
    func resignTerminalFocusIfNeeded() {
        guard let myWin = hostingWindow, let responder = myWin.firstResponder else { return }
        let responderName = String(describing: type(of: responder))
        if responderName.contains("TerminalView") {
            myWin.makeFirstResponder(nil)
        }
    }

    private func isViewInsideTerminal(_ view: NSView?) -> Bool {
        var cursor = view
        while let current = cursor {
            if String(describing: type(of: current)).contains("TerminalView") {
                return true
            }
            cursor = current.superview
        }
        return false
    }

    func installKeyboardMonitor() {
        if mouseMonitor == nil {
            mouseMonitor = NSEvent.addLocalMonitorForEvents(matching: .leftMouseDown) { event in
                guard let myWin = hostingWindow, event.window === myWin else { return event }
                let hitView = myWin.contentView?.hitTest(event.locationInWindow)
                let responderName = myWin.firstResponder.map { String(describing: type(of: $0)) } ?? ""

                // Clicking anywhere outside the terminal resigns terminal firstResponder so the left
                // file browser (or overview/toolbar) immediately receives keyboard navigation.
                if responderName.contains("TerminalView"), !isViewInsideTerminal(hitView) {
                    let isTextControl = hitView is NSTextView || hitView is NSTextField
                    if !isTextControl {
                        myWin.makeFirstResponder(nil)
                    }
                }

                if editingPathMode || isSearchFocused {
                    if let hitView {
                        let isTextControl = hitView is NSTextView || hitView is NSTextField
                        if !isTextControl {
                            DispatchQueue.main.async {
                                myWin.makeFirstResponder(nil)
                                if editingPathMode {
                                    withAnimation(.spring(response: 0.22, dampingFraction: 0.88)) {
                                        editingPathMode = false
                                    }
                                    isPathFieldFocused = false
                                }
                                if isSearchFocused {
                                    isSearchFocused = false
                                }
                            }
                        }
                    }
                }
                return event
            }
        }
        guard keyMonitor == nil else { return }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            guard let myWin = hostingWindow, NSApp.keyWindow === myWin else { return event }
            let responder = myWin.firstResponder
            let responderName = responder.map { String(describing: type(of: $0)) } ?? ""
            if responder is NSTextView || responderName.contains("TerminalView") {
                return event
            }

            let mods = event.modifierFlags.intersection([.command, .option, .control, .shift])
            let key = event.charactersIgnoringModifiers?.lowercased() ?? ""

            if [123, 124, 125, 126].contains(event.keyCode) && (mods.isEmpty || mods == [.shift]) {
                let extend = mods == [.shift]
                DispatchQueue.main.async { _ = handleArrowKey(keyCode: event.keyCode, extend: extend) }
                return nil
            }

            if event.keyCode == 36 && mods.isEmpty, let entry = primarySelectedEntry {
                DispatchQueue.main.async { rowCallbacks.onOpen(entry) }
                return nil
            }

            if event.keyCode == 120 && mods.isEmpty, let entry = primarySelectedEntry { // F2 Rename
                DispatchQueue.main.async {
                    renameDraft = entry.name
                    renamingEntry = entry
                }
                return nil
            }

            if event.keyCode == 49 && mods.isEmpty && primarySelectedEntry != nil && viewMode != .columns {
                DispatchQueue.main.async {
                    withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                        showQuickInspector.toggle()
                    }
                }
                return nil
            }

            if event.keyCode == 53 && mods.isEmpty { // Esc: clear search / close inspector / clear selection
                if !filterQuery.isEmpty || showQuickInspector || !selectedPaths.isEmpty {
                    DispatchQueue.main.async {
                        if !filterQuery.isEmpty {
                            filterQuery = ""
                            clearRecursiveSearch()
                        } else if showQuickInspector {
                            withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                                showQuickInspector = false
                            }
                        } else {
                            selectedPaths.removeAll()
                            primarySelectedPath = nil
                        }
                    }
                    return nil
                }
            }

            if mods == [.command] {
                if event.keyCode == 126 { // ⌘↑: Go to Parent Directory (auto-selects exited folder)
                    if currentDir != "/" {
                        DispatchQueue.main.async {
                            navigate(to: parentRemotePath(currentDir), recordHistory: true)
                        }
                        return nil
                    }
                }
                if event.keyCode == 125, let entry = primarySelectedEntry { // ⌘↓: Open selected folder/file
                    DispatchQueue.main.async { rowCallbacks.onOpen(entry) }
                    return nil
                }
                switch key {
                case "[":
                    if !backStack.isEmpty {
                        DispatchQueue.main.async { goBack() }
                        return nil
                    }
                case "]":
                    if !forwardStack.isEmpty {
                        DispatchQueue.main.async { goForward() }
                        return nil
                    }
                case "f":
                    DispatchQueue.main.async { isSearchFocused = true }
                    return nil
                case "1":
                    DispatchQueue.main.async {
                        withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                            viewMode = .grid
                            coordinator.preferredViewMode = .grid
                        }
                    }
                    return nil
                case "2":
                    DispatchQueue.main.async {
                        withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                            viewMode = .list
                            coordinator.preferredViewMode = .list
                        }
                    }
                    return nil
                case "3":
                    DispatchQueue.main.async {
                        withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                            viewMode = .columns
                            coordinator.preferredViewMode = .columns
                        }
                    }
                    return nil
                case "r":
                    DispatchQueue.main.async {
                        Task { _ = await coordinator.loadDirectory(host: host, path: currentDir, client: store.client, force: true) }
                    }
                    return nil
                case "a":
                    DispatchQueue.main.async {
                        selectedPaths = Set(displayedEntries.map(\.path))
                        primarySelectedPath = displayedEntries.first?.path
                    }
                    return nil
                case "i":
                    if viewMode != .columns {
                        DispatchQueue.main.async {
                            withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                                showQuickInspector.toggle()
                            }
                        }
                        return nil
                    }
                case "l":
                    DispatchQueue.main.async { beginEditingPath() }
                    return nil
                case "c":
                    if !selectedEntries.isEmpty {
                        DispatchQueue.main.async { copyEntries(selectedEntries) }
                        return nil
                    }
                case "x":
                    if !selectedEntries.isEmpty {
                        DispatchQueue.main.async { cutEntries(selectedEntries) }
                        return nil
                    }
                case "v":
                    DispatchQueue.main.async { performPaste() }
                    return nil
                default:
                    if event.keyCode == 51 && !selectedEntries.isEmpty {
                        DispatchQueue.main.async { deletingEntries = selectedEntries }
                        return nil
                    }
                }
            } else if mods == [.command, .shift] && key == "." {
                DispatchQueue.main.async {
                    withAnimation(.easeOut(duration: 0.14)) { showHidden.toggle() }
                }
                return nil
            } else if mods == [.command, .shift] && key == "n" { // ⌘⇧N: New Folder
                DispatchQueue.main.async {
                    createTargetDir = nil
                    newFolderName = ""
                    showNewFolderSheet = true
                }
                return nil
            }
            return event
        }
    }

    func toolbarIconBtn(_ symbol: String, help: String, disabled: Bool = false, isActive: Bool = false, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: symbol)
                .font(.system(size: 11.5, weight: .medium))
                .foregroundStyle(disabled ? PorticoTheme.textTertiary.opacity(0.45) : (isActive ? PorticoTheme.textPrimary : PorticoTheme.textSecondary))
                .frame(width: 26, height: 26)
                .background(isActive ? PorticoTheme.navActive : Color.clear, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(disabled)
        .help(help)
    }

    func popoverRow(_ title: String, symbol: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 8) {
                Image(systemName: symbol)
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .frame(width: 16)
                Text(title)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }
}
