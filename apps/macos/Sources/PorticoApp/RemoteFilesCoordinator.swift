import AppKit
import Foundation
import SwiftUI

private struct OkResponse: Decodable {
    let ok: Bool?
}

private struct DiskDirCachePayload: Codable {
    var defaultPaths: [String: String]
    var dirs: [String: [String: CachedDirectoryListing]]
}

/// Shared multi-window coordinator backed by real `porticod` SFTP & resumable transfer RPCs.
/// Provides:
/// - Instant SWR (Stale-While-Revalidate) memory + disk directory cache (`~/Library/Caches/io.portico.portico/dir-cache-v1.json`)
/// - Automatic background host preloading on app launch / refresh
/// - Multi-select clipboard (`⌘C` / `⌘X` / `⌘V`) + Finder pasteboard + cross-window drag-and-drop
/// - Resumable upload, download, and cross-host transfer queue with pause/resume/cancel & conflict policy
/// - Real local default-app file editing (`LocalFileEditWatcher` + SHA256 + remote `sftp.stat` conflict guard)
@MainActor
final class RemoteFilesCoordinator: ObservableObject {
    static let shared = RemoteFilesCoordinator()

    @Published var clipboard: FileClipboardPayload?
    @Published var transfers: [FileTransferJob] = []
    @Published var activeEdits: [ActiveLocalEditSession] = []
    @Published var pendingConflict: RemoteEditConflict?
    @Published var queueExpanded: Bool = false
    @Published var lastAutoSyncToast: String?

    @Published var directTransferPreferred: Bool = {
        UserDefaults.standard.object(forKey: "portico.directTransferPreferred") as? Bool ?? true
    }() {
        didSet {
            UserDefaults.standard.set(directTransferPreferred, forKey: "portico.directTransferPreferred")
        }
    }

    @Published var conflictPolicy: TransferConflictPolicy = {
        TransferConflictPolicy(rawValue: UserDefaults.standard.string(forKey: "portico.transferConflictPolicy") ?? "") ?? .overwrite
    }() {
        didSet {
            UserDefaults.standard.set(conflictPolicy.rawValue, forKey: "portico.transferConflictPolicy")
        }
    }

    @Published var preferredViewMode: RemoteFilesViewMode = {
        RemoteFilesViewMode(rawValue: UserDefaults.standard.string(forKey: "portico.filesViewMode") ?? "") ?? .list
    }() {
        didSet {
            UserDefaults.standard.set(preferredViewMode.rawValue, forKey: "portico.filesViewMode")
        }
    }

    @Published var sftpMissingPolicy: SftpMissingPolicy = {
        SftpMissingPolicy(rawValue: UserDefaults.standard.string(forKey: "portico.sftpMissingPolicy") ?? "") ?? .ask
    }() {
        didSet {
            UserDefaults.standard.set(sftpMissingPolicy.rawValue, forKey: "portico.sftpMissingPolicy")
        }
    }

    @Published var filesystemRevision: Int = 0
    @Published var loadingKeys: Set<String> = []
    @Published var directoryErrors: [String: String] = [:]
    @Published var dirSizes: [String: ComputedDirSize] = [:]
    @Published var computingSizeKeys: Set<String> = []
    @Published var canonicalDefaultPaths: [String: String] = [:]
    @Published var hostTransportModes: [String: String] = [:]
    @Published var bundledHelpers: [WireBundledHelperInfo] = []
    @Published var pendingInjectPrompt: PendingSftpInjectPrompt?
    @Published var injectingHostIds: Set<String> = []
    var dismissedInjectPromptHostIds: Set<String> = []

    /// Per-host pinned directory bookmarks (persisted in UserDefaults).
    @Published private var pinnedPathsByHost: [String: [PinnedRemotePath]] = {
        guard let data = UserDefaults.standard.data(forKey: "portico.pinnedRemotePaths"),
              let decoded = try? JSONDecoder().decode([String: [PinnedRemotePath]].self, from: data)
        else { return [:] }
        return decoded
    }()

    /// Memory SWR directory cache: `[hostId: [normalizedDirPath: CachedDirectoryListing]]`
    private var dirCache: [String: [String: CachedDirectoryListing]] = [:]
    private var inFlightLoads: [String: Task<String?, Never>] = [:]
    private var preloadTask: Task<Void, Never>?
    private var neighborPrefetchTask: Task<Void, Never>?
    private var transferPollTask: Task<Void, Never>?
    private var diskSaveTask: Task<Void, Never>?
    private var editWatchers: [UUID: LocalFileEditWatcher] = [:]
    private weak var lastClient: DaemonClient?
    private var knownCompletedTransferIds: Set<String> = []

    private let cacheDirectoryURL: URL = {
        let base = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
        return base.appendingPathComponent("io.portico.portico", isDirectory: true)
    }()

    private var dirCacheFileURL: URL {
        cacheDirectoryURL.appendingPathComponent("dir-cache-v1.json")
    }

    private var editsBaseURL: URL {
        cacheDirectoryURL.appendingPathComponent("edits", isDirectory: true)
    }

    private init() {
        loadDiskCache()
    }

    var runningTransferCount: Int {
        transfers.filter { $0.status == .running }.count
    }

    var pausedTransferCount: Int {
        transfers.filter { $0.status == .paused }.count
    }

    var totalSpeedBytesPerSec: Double {
        transfers
            .filter { $0.status == .running }
            .reduce(0) { $0 + $1.speedBytesPerSec }
    }

    // MARK: - Cache Helpers & Disk Persistence
    func cacheKey(hostId: String, path: String) -> String {
        "\(hostId):\(normalizeRemotePath(path))"
    }

    func isLoading(hostId: String, path: String) -> Bool {
        loadingKeys.contains(cacheKey(hostId: hostId, path: path))
    }

    func errorMessage(hostId: String, path: String) -> String? {
        directoryErrors[cacheKey(hostId: hostId, path: path)]
    }

    func hasCachedDirectory(hostId: String, path: String) -> Bool {
        dirCache[hostId]?[normalizeRemotePath(path)] != nil
    }

    func cachedTimestamp(hostId: String, path: String) -> Date? {
        dirCache[hostId]?[normalizeRemotePath(path)]?.cachedAt
    }

    func defaultPath(for host: Host) -> String {
        if let resolved = canonicalDefaultPaths[host.id], !resolved.isEmpty {
            return resolved
        }
        if let wd = host.profile.work_dir?.trimmingCharacters(in: .whitespacesAndNewlines),
           !wd.isEmpty,
           wd.hasPrefix("/")
        {
            return normalizeRemotePath(wd)
        }
        if host.username == "root" {
            return "/root"
        }
        return "/home/\(host.username)"
    }

    func entries(for host: Host, at path: String) -> [RemoteFileEntry] {
        let norm = normalizeRemotePath(path)
        return dirCache[host.id]?[norm]?.entries ?? []
    }

    func computedSize(hostId: String, path: String) -> ComputedDirSize? {
        dirSizes[cacheKey(hostId: hostId, path: path)]
    }

    func isComputingSize(hostId: String, path: String) -> Bool {
        computingSizeKeys.contains(cacheKey(hostId: hostId, path: path))
    }

    private func loadDiskCache() {
        guard let data = try? Data(contentsOf: dirCacheFileURL),
              let decoded = try? JSONDecoder().decode(DiskDirCachePayload.self, from: data)
        else { return }
        self.canonicalDefaultPaths = decoded.defaultPaths
        self.dirCache = decoded.dirs
    }

    private func scheduleDiskCacheSave() {
        diskSaveTask?.cancel()
        let snapshot = DiskDirCachePayload(
            defaultPaths: canonicalDefaultPaths,
            dirs: dirCache
        )
        let targetURL = dirCacheFileURL
        let parentURL = cacheDirectoryURL
        diskSaveTask = Task.detached(priority: .utility) {
            try? await Task.sleep(nanoseconds: 800_000_000)
            guard !Task.isCancelled else { return }
            try? FileManager.default.createDirectory(at: parentURL, withIntermediateDirectories: true)
            if let data = try? JSONEncoder().encode(snapshot) {
                try? data.write(to: targetURL, options: .atomic)
            }
        }
    }

    // MARK: - Background Preload & Live Directory Loading (SWR)
    /// Starts preloading default remote directories in background when the app opens or probes finish,
    /// so opening any host's Files tab renders immediately from local cache.
    func preloadHosts(_ hosts: [Host], snapshots: [String: HostSnapshot], client: DaemonClient) {
        lastClient = client
        preloadTask?.cancel()
        let candidates = hosts.filter { host in
            if host.probe_policy.mode == "off" { return false }
            // Only preload SFTP directories for hosts already confirmed reachable & error-free;
            // avoids firing blind sftp.list RPCs against offline, fingerprint-mismatched, or unauthenticated hosts on boot.
            guard let snap = snapshots[host.id] else { return false }
            return snap.reachable && snap.error == nil
        }
        guard !candidates.isEmpty else { return }

        preloadTask = Task { [weak self] in
            guard let self else { return }
            // Keep concurrency modest (up to 3 hosts at once) to avoid saturating SSH handshakes
            let batchSize = 3
            var idx = 0
            while idx < candidates.count {
                if Task.isCancelled { break }
                let end = min(idx + batchSize, candidates.count)
                let slice = candidates[idx..<end]
                await withTaskGroup(of: Void.self) { group in
                    for host in slice {
                        group.addTask { @MainActor in
                            let defPath = self.defaultPath(for: host)
                            if let ts = self.cachedTimestamp(hostId: host.id, path: defPath),
                               Date().timeIntervalSince(ts) < 45
                            {
                                return
                            }
                            _ = await self.loadDirectory(
                                host: host,
                                path: nil,
                                client: client,
                                force: false,
                                silent: true,
                                maxCacheAge: 45
                            )
                        }
                    }
                }
                idx = end
            }
        }
    }

    /// Cancels any active background neighbor prefetch so foreground clicks get immediate
    /// uncontested access to the host's warm SFTP channel.
    func cancelNeighborPrefetch() {
        neighborPrefetchTask?.cancel()
        neighborPrefetchTask = nil
    }

    /// Game-style speculative chunk prefetching: once a directory is rendered, quietly warm
    /// its parent directory and top visible subdirectories in the background so the next click
    /// or Back/Up navigation renders from RAM in <1ms with zero network wait.
    func prefetchNeighbors(
        host: Host,
        around dir: String,
        includeHidden: Bool,
        client: DaemonClient
    ) {
        lastClient = client
        neighborPrefetchTask?.cancel()
        let normDir = normalizeRemotePath(dir)
        let currentEntries = entries(for: host, at: normDir)

        var targets: [String] = []
        if normDir != "/" {
            let parent = parentRemotePath(normDir)
            if !isCacheFresh(hostId: host.id, path: parent, maxAge: 90) {
                targets.append(parent)
            }
        }

        let childDirs = currentEntries
            .filter { $0.isDirectory && (includeHidden || !$0.isHidden) }
            .prefix(12)
            .map(\.path)
        for child in childDirs where !isCacheFresh(hostId: host.id, path: child, maxAge: 90) {
            targets.append(child)
        }

        guard !targets.isEmpty else { return }

        neighborPrefetchTask = Task { [weak self] in
            // Brief debounce so rapid keyboard/click traversal never wastes SFTP bandwidth
            try? await Task.sleep(nanoseconds: 140_000_000)
            guard !Task.isCancelled, let self else { return }

            for target in targets {
                if Task.isCancelled { break }
                if self.isCacheFresh(hostId: host.id, path: target, maxAge: 90) { continue }
                _ = await self.loadDirectory(
                    host: host,
                    path: target,
                    client: client,
                    force: false,
                    silent: true,
                    maxCacheAge: 90
                )
            }
        }
    }

    func isCacheFresh(hostId: String, path: String, maxAge: TimeInterval) -> Bool {
        guard maxAge > 0, let ts = cachedTimestamp(hostId: hostId, path: path) else { return false }
        return Date().timeIntervalSince(ts) < maxAge
    }

    /// Loads a remote directory via `sftp.list` and updates both memory and disk cache.
    /// - `maxCacheAge`: if `> 0` and not `force`, returns immediately with zero RPC when cache is fresh.
    /// - `silent`: avoids flipping `loadingKeys` (zero UI flicker during background SWR/prefetch).
    /// - Diff-aware: only increments `filesystemRevision` when entries actually changed.
    @discardableResult
    func loadDirectory(
        host: Host,
        path: String?,
        client: DaemonClient,
        force: Bool = false,
        silent: Bool = false,
        maxCacheAge: TimeInterval = 0
    ) async -> String? {
        lastClient = client
        let requestedNorm = path.map { normalizeRemotePath($0) }
        let keyPath = requestedNorm ?? defaultPath(for: host)
        let key = cacheKey(hostId: host.id, path: keyPath)

        if !force && maxCacheAge > 0 && isCacheFresh(hostId: host.id, path: keyPath, maxAge: maxCacheAge) {
            return dirCache[host.id]?[keyPath]?.canonicalPath ?? keyPath
        }

        if !silent {
            // Foreground user request takes priority over background neighbor prefetch.
            cancelNeighborPrefetch()
        }

        if !force, let existingTask = inFlightLoads[key] {
            return await existingTask.value
        }

        let alreadyCached = hasCachedDirectory(hostId: host.id, path: keyPath)
        let shouldShowSpinner = !silent && !alreadyCached

        let task = Task<String?, Never> { @MainActor in
            if shouldShowSpinner {
                loadingKeys.insert(key)
            }
            defer {
                if shouldShowSpinner {
                    loadingKeys.remove(key)
                }
                inFlightLoads.removeValue(forKey: key)
            }

            var params: [String: Any] = ["host": host.id]
            if let p = requestedNorm {
                params["path"] = p
            }

            do {
                let res: WireSftpListResult = try await client.call("sftp.list", params: params)
                if let mode = res.transport_mode, !mode.isEmpty {
                    hostTransportModes[host.id] = mode
                    if mode == "shell_fallback" {
                        handleMissingSftpIfNeeded(host: host, foreground: !silent, client: client)
                    }
                }
                let canonical = normalizeRemotePath(res.canonical_path)
                let entries = res.entries.map { $0.toLocal(hostId: host.id) }
                let listing = CachedDirectoryListing(
                    canonicalPath: canonical,
                    entries: entries,
                    cachedAt: Date()
                )

                var hostMap = dirCache[host.id] ?? [:]
                let previousEntries = hostMap[canonical]?.entries
                let changed = (previousEntries == nil) || (previousEntries != entries)

                hostMap[canonical] = listing
                if let req = requestedNorm, req != canonical {
                    hostMap[req] = listing
                }
                if requestedNorm == nil {
                    canonicalDefaultPaths[host.id] = canonical
                }
                dirCache[host.id] = hostMap
                if directoryErrors[key] != nil {
                    directoryErrors.removeValue(forKey: key)
                }
                let canonicalKey = cacheKey(hostId: host.id, path: canonical)
                if directoryErrors[canonicalKey] != nil {
                    directoryErrors.removeValue(forKey: canonicalKey)
                }
                if changed {
                    filesystemRevision += 1
                    scheduleDiskCacheSave()
                }
                return canonical
            } catch {
                ClientLogger.shared.warn(
                    "sftp",
                    "sftp.list_failed",
                    detail: "path=\(keyPath) silent=\(silent) error=\(error.localizedDescription)",
                    host: host.name
                )
                if !silent {
                    directoryErrors[key] = error.localizedDescription
                }
                return nil
            }
        }

        inFlightLoads[key] = task
        return await task.value
    }

    /// Ensures Miller Columns ancestor directories are cached & refreshed cleanly without jitter.
    func ensureColumnsLoaded(host: Host, dirs: [String], client: DaemonClient) {
        lastClient = client
        for dir in dirs {
            let norm = normalizeRemotePath(dir)
            if isCacheFresh(hostId: host.id, path: norm, maxAge: 25) {
                continue
            }
            Task { [weak self] in
                _ = await self?.loadDirectory(
                    host: host,
                    path: norm,
                    client: client,
                    force: false,
                    silent: self?.hasCachedDirectory(hostId: host.id, path: norm) ?? false,
                    maxCacheAge: 25
                )
            }
        }
    }

    // MARK: - Pinned Directory Bookmarks
    func pinnedPaths(for host: Host) -> [PinnedRemotePath] {
        if let saved = pinnedPathsByHost[host.id], !saved.isEmpty {
            return saved
        }
        let work = defaultPath(for: host)
        var defaults: [PinnedRemotePath] = [
            PinnedRemotePath(label: work == "/" ? "/" : URL(fileURLWithPath: work).lastPathComponent, path: work),
            PinnedRemotePath(label: "/etc", path: "/etc"),
            PinnedRemotePath(label: "/tmp", path: "/tmp"),
            PinnedRemotePath(label: "/", path: "/")
        ]
        var seen = Set<String>()
        defaults = defaults.filter { seen.insert($0.path).inserted }
        return defaults
    }

    func isPinned(host: Host, path: String) -> Bool {
        let norm = normalizeRemotePath(path)
        return pinnedPaths(for: host).contains(where: { $0.path == norm })
    }

    func togglePin(host: Host, path: String) -> Bool {
        let norm = normalizeRemotePath(path)
        var current = pinnedPaths(for: host)
        if let idx = current.firstIndex(where: { $0.path == norm }) {
            current.remove(at: idx)
            pinnedPathsByHost[host.id] = current
            persistPinnedPaths()
            return false
        } else {
            let label = norm == "/" ? "/" : URL(fileURLWithPath: norm).lastPathComponent
            current.append(PinnedRemotePath(label: label, path: norm))
            pinnedPathsByHost[host.id] = current
            persistPinnedPaths()
            return true
        }
    }

    private func persistPinnedPaths() {
        if let data = try? JSONEncoder().encode(pinnedPathsByHost) {
            UserDefaults.standard.set(data, forKey: "portico.pinnedRemotePaths")
        }
    }

    // MARK: - Search (Local Filter & Remote Recursive Find)
    static func matchesSearch(entry: RemoteFileEntry, query: String, useRegex: Bool) -> (matched: Bool, regexValid: Bool) {
        let q = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !q.isEmpty else { return (true, true) }
        if useRegex {
            guard let regex = try? NSRegularExpression(pattern: q, options: [.caseInsensitive]) else {
                return (true, false)
            }
            let range = NSRange(entry.name.startIndex..., in: entry.name)
            return (regex.firstMatch(in: entry.name, options: [], range: range) != nil, true)
        } else {
            let lower = q.lowercased()
            let hit = entry.name.lowercased().contains(lower)
                || entry.kindLabel.lowercased().contains(lower)
            return (hit, true)
        }
    }

    func searchRemote(
        host: Host,
        root: String,
        query: String,
        useRegex: Bool,
        client: DaemonClient
    ) async throws -> (entries: [RemoteFileEntry], truncated: Bool) {
        lastClient = client
        let res: WireSftpSearchResult = try await client.call("sftp.search", params: [
            "host": host.id,
            "root": normalizeRemotePath(root),
            "query": query,
            "use_regex": useRegex,
            "max_results": 200
        ])
        return (res.entries.map { $0.toLocal(hostId: host.id) }, res.truncated)
    }

    // MARK: - Real SFTP File Operations
    func createFolder(host: Host, in dir: String, name: String, client: DaemonClient) async throws -> String {
        let clean = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty, !clean.contains("/") else {
            throw DaemonError.rpcError(code: "invalid_input", message: "文件夹名称无效")
        }
        let target = joinRemotePath(dir, clean)
        let _: OkResponse = try await client.call("sftp.mkdir", params: [
            "host": host.id,
            "path": target
        ])
        _ = await loadDirectory(host: host, path: dir, client: client, force: true)
        return target
    }

    func createFile(host: Host, in dir: String, name: String, client: DaemonClient) async throws -> String {
        let clean = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty, !clean.contains("/") else {
            throw DaemonError.rpcError(code: "invalid_input", message: "文件名称无效")
        }
        let target = joinRemotePath(dir, clean)
        let _: OkResponse = try await client.call("sftp.create_file", params: [
            "host": host.id,
            "path": target
        ])
        _ = await loadDirectory(host: host, path: dir, client: client, force: true)
        return target
    }

    func renameEntry(host: Host, in dir: String, entry: RemoteFileEntry, newName: String, client: DaemonClient) async throws -> String {
        let clean = newName.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty, !clean.contains("/"), clean != entry.name else {
            throw DaemonError.rpcError(code: "invalid_input", message: "新名称无效或未更改")
        }
        let newPath = joinRemotePath(parentRemotePath(entry.path), clean)
        let _: OkResponse = try await client.call("sftp.rename", params: [
            "host": host.id,
            "old_path": entry.path,
            "new_path": newPath
        ])
        _ = await loadDirectory(host: host, path: dir, client: client, force: true)
        return newPath
    }

    func updatePermissions(host: Host, in dir: String, entry: RemoteFileEntry, octal: String, client: DaemonClient) async throws {
        let _: OkResponse = try await client.call("sftp.chmod", params: [
            "host": host.id,
            "path": entry.path,
            "mode": octal
        ])
        _ = await loadDirectory(host: host, path: dir, client: client, force: true)
    }

    func deleteEntries(host: Host, in dir: String, entries: [RemoteFileEntry], client: DaemonClient) async throws {
        let paths = entries.map(\.path)
        let _: OkResponse = try await client.call("sftp.delete", params: [
            "host": host.id,
            "paths": paths
        ])
        let pathSet = Set(paths)
        if let clip = clipboard, clip.sourceHostId == host.id {
            let remaining = clip.entries.filter { !pathSet.contains($0.path) }
            clipboard = remaining.isEmpty
                ? nil
                : FileClipboardPayload(
                    operation: clip.operation,
                    sourceHostId: clip.sourceHostId,
                    sourceHostName: clip.sourceHostName,
                    sourceDir: clip.sourceDir,
                    entries: remaining
                )
        }
        _ = await loadDirectory(host: host, path: dir, client: client, force: true)
    }

    func createSymlink(host: Host, in dir: String, targetPath: String, linkName: String, client: DaemonClient) async throws -> String {
        let cleanTarget = targetPath.trimmingCharacters(in: .whitespacesAndNewlines)
        let cleanLink = linkName.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleanTarget.isEmpty, !cleanLink.isEmpty else {
            throw DaemonError.rpcError(code: "invalid_input", message: "目标路径和软链接名称不能为空")
        }
        let linkPath = cleanLink.hasPrefix("/") ? normalizeRemotePath(cleanLink) : joinRemotePath(dir, cleanLink)
        let _: OkResponse = try await client.call("sftp.symlink", params: [
            "host": host.id,
            "target_path": cleanTarget,
            "link_path": linkPath
        ])
        _ = await loadDirectory(host: host, path: dir, client: client, force: true)
        return linkPath
    }

    func resolveSymlink(host: Host, path: String, client: DaemonClient) async throws -> WireSftpReadlinkResult {
        try await client.call("sftp.readlink", params: [
            "host": host.id,
            "path": path
        ])
    }

    func compressEntries(
        host: Host,
        in dir: String,
        entries: [RemoteFileEntry],
        format: String,
        archiveName: String?,
        client: DaemonClient
    ) async throws -> WireSftpArchiveResult {
        var params: [String: Any] = [
            "host": host.id,
            "paths": entries.map(\.path),
            "format": format
        ]
        if let name = archiveName?.trimmingCharacters(in: .whitespacesAndNewlines), !name.isEmpty {
            params["archive_name"] = name
        }
        let res: WireSftpArchiveResult = try await client.call("sftp.compress", params: params)
        _ = await loadDirectory(host: host, path: dir, client: client, force: true)
        return res
    }

    func extractArchive(
        host: Host,
        in dir: String,
        archivePath: String,
        destDir: String? = nil,
        client: DaemonClient
    ) async throws -> WireSftpArchiveResult {
        var params: [String: Any] = [
            "host": host.id,
            "archive_path": archivePath
        ]
        if let dest = destDir?.trimmingCharacters(in: .whitespacesAndNewlines), !dest.isEmpty {
            params["dest_dir"] = normalizeRemotePath(dest)
        }
        let res: WireSftpArchiveResult = try await client.call("sftp.extract", params: params)
        _ = await loadDirectory(host: host, path: dir, client: client, force: true)
        return res
    }

    @discardableResult
    func calculateDirSize(host: Host, path: String, client: DaemonClient) async throws -> ComputedDirSize {
        let key = cacheKey(hostId: host.id, path: path)
        computingSizeKeys.insert(key)
        defer { computingSizeKeys.remove(key) }
        let res: WireSftpDirSizeResult = try await client.call("sftp.dir_size", params: [
            "host": host.id,
            "path": normalizeRemotePath(path)
        ])
        let computed = ComputedDirSize(totalBytes: res.total_bytes, fileCount: res.file_count)
        dirSizes[key] = computed
        filesystemRevision += 1
        return computed
    }

    // MARK: - Multi-Item Clipboard (`⌘C` / `⌘X` / `⌘V`) & Drag-and-Drop Transfers
    func setClipboard(operation: FileClipboardOperation, host: Host, dir: String, entries: [RemoteFileEntry]) {
        guard !entries.isEmpty else { return }
        clipboard = FileClipboardPayload(
            operation: operation,
            sourceHostId: host.id,
            sourceHostName: host.name,
            sourceDir: normalizeRemotePath(dir),
            entries: entries
        )
    }

    func isEntryInClipboard(_ entry: RemoteFileEntry, hostId: String, operation: FileClipboardOperation) -> Bool {
        guard let clip = clipboard, clip.operation == operation, clip.sourceHostId == hostId else {
            return false
        }
        return clip.entries.contains(where: { $0.path == entry.path })
    }

    func paste(
        into targetHost: Host,
        targetDir: String,
        allHosts: [Host],
        client: DaemonClient
    ) async -> String? {
        if let payload = clipboard {
            let msg = await performRemoteTransfer(
                operation: payload.operation,
                sourceHostId: payload.sourceHostId,
                sourceHostName: payload.sourceHostName,
                sourceDir: payload.sourceDir,
                entries: payload.entries,
                targetHost: targetHost,
                targetDir: targetDir,
                allHosts: allHosts,
                client: client
            )
            if payload.operation == .cut {
                clipboard = nil
            }
            return msg
        }

        if let urls = NSPasteboard.general.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL],
           !urls.isEmpty
        {
            return await enqueueLocalUploads(urls: urls, into: targetHost, targetDir: targetDir, client: client)
        }

        return nil
    }

    func handleCrossWindowDrop(
        payload: RemoteFileDragPayload,
        into targetHost: Host,
        targetDir: String,
        allHosts: [Host],
        client: DaemonClient
    ) async -> String {
        await performRemoteTransfer(
            operation: .copy,
            sourceHostId: payload.sourceHostId,
            sourceHostName: payload.sourceHostName,
            sourceDir: payload.sourceDir,
            entries: payload.entries,
            targetHost: targetHost,
            targetDir: targetDir,
            allHosts: allHosts,
            client: client
        )
    }

    func enqueueLocalUploads(urls: [URL], into targetHost: Host, targetDir: String, client: DaemonClient) async -> String {
        lastClient = client
        let normDir = normalizeRemotePath(targetDir)
        var started = 0
        var lastErr: String?
        for url in urls {
            do {
                let job: WireTransferJob = try await client.call("transfer.upload", params: [
                    "host": targetHost.id,
                    "local_path": url.path,
                    "remote_dir": normDir,
                    "conflict_policy": conflictPolicy.rawValue
                ])
                upsertTransfer(job.toLocal())
                started += 1
            } catch {
                lastErr = error.localizedDescription
                ClientLogger.shared.error(
                    "sftp",
                    "transfer.upload_enqueue_failed",
                    detail: "file=\(url.lastPathComponent) dir=\(normDir) error=\(error.localizedDescription)",
                    host: targetHost.name
                )
            }
        }
        if started > 0 {
            withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                queueExpanded = true
            }
            startTransferPolling(client: client, hostsHint: [targetHost])
            return started == 1
                ? "已开始上传「\(urls[0].lastPathComponent)」→ \(targetHost.name)"
                : "已加入 \(started) 个本地项目上传队列 → \(targetHost.name)"
        }
        return "上传失败：\(lastErr ?? "未知错误")"
    }

    func enqueueDownloads(from host: Host, entries: [RemoteFileEntry], client: DaemonClient) async -> String {
        lastClient = client
        let downloadsDir = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first?.path
            ?? (NSHomeDirectory() + "/Downloads")
        var started = 0
        var lastErr: String?
        for entry in entries {
            do {
                let job: WireTransferJob = try await client.call("transfer.download", params: [
                    "host": host.id,
                    "remote_path": entry.path,
                    "local_dir": downloadsDir,
                    "conflict_policy": conflictPolicy.rawValue
                ])
                upsertTransfer(job.toLocal())
                started += 1
            } catch {
                lastErr = error.localizedDescription
                ClientLogger.shared.error(
                    "sftp",
                    "transfer.download_enqueue_failed",
                    detail: "path=\(entry.path) error=\(error.localizedDescription)",
                    host: host.name
                )
            }
        }
        if started > 0 {
            withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                queueExpanded = true
            }
            startTransferPolling(client: client, hostsHint: [host])
            return started == 1
                ? "已开始下载「\(entries[0].name)」到 ~/Downloads"
                : "已开始批量下载 \(started) 个项目到 ~/Downloads"
        }
        return "下载失败：\(lastErr ?? "未知错误")"
    }

    private func performRemoteTransfer(
        operation: FileClipboardOperation,
        sourceHostId: String,
        sourceHostName: String,
        sourceDir: String,
        entries: [RemoteFileEntry],
        targetHost: Host,
        targetDir: String,
        allHosts: [Host],
        client: DaemonClient
    ) async -> String {
        lastClient = client
        let normTarget = normalizeRemotePath(targetDir)
        let normSource = normalizeRemotePath(sourceDir)
        let wireOp = operation == .cut ? "move" : "copy"

        if sourceHostId == targetHost.id {
            if normSource == normTarget && operation == .cut {
                return "所选项目已在当前目录"
            }
            do {
                let _: OkResponse = try await client.call("transfer.same_host", params: [
                    "host": targetHost.id,
                    "sources": entries.map(\.path),
                    "target_dir": normTarget,
                    "operation": wireOp
                ])
                _ = await loadDirectory(host: targetHost, path: normTarget, client: client, force: true)
                if normSource != normTarget && operation == .cut {
                    _ = await loadDirectory(host: targetHost, path: normSource, client: client, force: true)
                }
                let summary = entries.count == 1 ? "「\(entries[0].name)」" : "\(entries.count) 个项目"
                return operation == .cut
                    ? "已在 \(targetHost.name) 内移动 \(summary) → \(normTarget)"
                    : "已在 \(targetHost.name) 内复制 \(summary)"
            } catch {
                ClientLogger.shared.error(
                    "sftp",
                    "transfer.same_host_failed",
                    detail: "op=\(wireOp) target=\(normTarget) error=\(error.localizedDescription)",
                    host: targetHost.name
                )
                return "同机操作失败：\(error.localizedDescription)"
            }
        }

        // Cross-host transfer (server-to-server direct if preferred & reachable, else local stream relay)
        var started = 0
        var lastErr: String?
        for entry in entries {
            do {
                let job: WireTransferJob = try await client.call("transfer.cross_host", params: [
                    "source_host": sourceHostId,
                    "source_path": entry.path,
                    "target_host": targetHost.id,
                    "target_dir": normTarget,
                    "operation": wireOp,
                    "conflict_policy": conflictPolicy.rawValue,
                    "direct_preferred": directTransferPreferred
                ])
                upsertTransfer(job.toLocal())
                started += 1
            } catch {
                lastErr = error.localizedDescription
            }
        }

        if started > 0 {
            withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                queueExpanded = true
            }
            startTransferPolling(client: client, hostsHint: allHosts)
            let summary = entries.count == 1 ? "「\(entries[0].name)」" : "\(entries.count) 个项目"
            return "\(operation == .cut ? "跨机移动" : "跨机传输") \(summary) (\(sourceHostName) → \(targetHost.name))"
        }
        return "跨机传输失败：\(lastErr ?? "未知错误")"
    }

    // MARK: - Transfer Queue Control & Polling
    func syncTransfers(client: DaemonClient, hostsHint: [Host] = []) async {
        lastClient = client
        guard let wireJobs: [WireTransferJob] = try? await client.call("transfer.list") else { return }
        let mapped = wireJobs.map { $0.toLocal() }
        var dirsToRefresh: [(String, String)] = []

        for job in mapped {
            if job.status == .completed && !knownCompletedTransferIds.contains(job.id) {
                knownCompletedTransferIds.insert(job.id)
                if let targetId = job.targetHostId {
                    dirsToRefresh.append((targetId, parentRemotePath(job.targetPath)))
                }
                if job.operation == .cut, let srcId = job.sourceHostId {
                    // Refresh source host cached dirs if we know its parent
                    if let cachedDirs = dirCache[srcId]?.keys {
                        for d in cachedDirs {
                            dirsToRefresh.append((srcId, d))
                        }
                    }
                }
            }
        }
        self.transfers = mapped

        if !dirsToRefresh.isEmpty {
            var seen = Set<String>()
            for (hid, dir) in dirsToRefresh {
                let key = "\(hid):\(dir)"
                guard seen.insert(key).inserted,
                      let host = hostsHint.first(where: { $0.id == hid })
                else { continue }
                _ = await loadDirectory(host: host, path: dir, client: client, force: true)
            }
        }

        if mapped.contains(where: { $0.status == .running }) {
            startTransferPolling(client: client, hostsHint: hostsHint)
        }
    }

    func pauseTransfer(_ id: String, client: DaemonClient) async {
        if let job: WireTransferJob = try? await client.call("transfer.pause", params: ["id": id]) {
            upsertTransfer(job.toLocal())
        }
    }

    func resumeTransfer(_ id: String, client: DaemonClient, hostsHint: [Host] = []) async {
        if let job: WireTransferJob = try? await client.call("transfer.resume", params: ["id": id]) {
            upsertTransfer(job.toLocal())
            startTransferPolling(client: client, hostsHint: hostsHint)
        }
    }

    func cancelTransfer(_ id: String, client: DaemonClient) async {
        if let job: WireTransferJob = try? await client.call("transfer.cancel", params: ["id": id]) {
            upsertTransfer(job.toLocal())
        }
    }

    func clearFinishedTransfers(client: DaemonClient) async {
        let _: OkResponse? = try? await client.call("transfer.clear_finished")
        withAnimation(.easeOut(duration: 0.16)) {
            transfers.removeAll(where: { $0.status != .running && $0.status != .paused })
        }
    }

    private func upsertTransfer(_ job: FileTransferJob) {
        if let idx = transfers.firstIndex(where: { $0.id == job.id }) {
            transfers[idx] = job
        } else {
            transfers.insert(job, at: 0)
        }
    }

    private func startTransferPolling(client: DaemonClient, hostsHint: [Host]) {
        guard transferPollTask == nil else { return }
        transferPollTask = Task { [weak self] in
            defer { self?.transferPollTask = nil }
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 420_000_000)
                guard let self else { break }
                await self.syncTransfers(client: client, hostsHint: hostsHint)
                if !self.transfers.contains(where: { $0.status == .running }) {
                    break
                }
            }
        }
    }

    // MARK: - Real Local Default-App Editing with Auto-Sync & Conflict Guard
    func openForLocalEdit(
        host: Host,
        entry: RemoteFileEntry,
        client: DaemonClient,
        applicationURL: URL? = nil
    ) async throws -> String {
        lastClient = client
        let targetApp = applicationURL ?? LocalOpenWithRegistry.shared.preferredAppURL(forFileName: entry.name)
        let appDisplayName = targetApp.map(LocalOpenWithRegistry.displayName(for:))

        func launchLocalFile(_ url: URL) {
            if let appURL = targetApp {
                let cfg = NSWorkspace.OpenConfiguration()
                cfg.activates = true
                NSWorkspace.shared.open([url], withApplicationAt: appURL, configuration: cfg) { _, _ in }
            } else {
                NSWorkspace.shared.open(url)
            }
        }

        if let existing = activeEdits.first(where: { $0.hostId == host.id && $0.remotePath == entry.path }) {
            launchLocalFile(existing.localFileURL)
            if let appDisplayName {
                return "已用「\(appDisplayName)」唤起「\(existing.fileName)」"
            }
            return "已在系统默认软件中唤起「\(existing.fileName)」"
        }

        let sessionId = UUID()
        let sessionDir = editsBaseURL.appendingPathComponent(sessionId.uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: sessionDir, withIntermediateDirectories: true)

        let job: WireTransferJob = try await client.call("transfer.download", params: [
            "host": host.id,
            "remote_path": entry.path,
            "local_dir": sessionDir.path,
            "conflict_policy": "overwrite"
        ])

        try await waitForTransferCompletion(jobId: job.id, client: client)

        let localURL = sessionDir.appendingPathComponent(entry.name)
        let hash = LocalFileEditWatcher.sha256Hex(of: localURL) ?? ""
        let statRes: WireSftpStatResult? = try? await client.call("sftp.stat", params: [
            "host": host.id,
            "path": entry.path
        ])
        let baselineEntry = statRes?.entry.toLocal(hostId: host.id) ?? entry

        let session = ActiveLocalEditSession(
            id: sessionId,
            hostId: host.id,
            hostName: host.name,
            remotePath: entry.path,
            fileName: entry.name,
            localFileURL: localURL,
            lastSyncedHash: hash,
            baselineModifiedAt: baselineEntry.modifiedAt,
            baselineSizeBytes: baselineEntry.sizeBytes
        )
        activeEdits.insert(session, at: 0)

        let watcher = LocalFileEditWatcher(directoryURL: sessionDir) { [weak self] in
            Task { @MainActor [weak self] in
                await self?.handleLocalEditFileSaved(sessionId: sessionId, host: host, client: client)
            }
        }
        editWatchers[sessionId] = watcher

        launchLocalFile(localURL)
        if let appDisplayName {
            return "已用「\(appDisplayName)」打开「\(entry.name)」，保存后将自动校验冲突并回传"
        }
        return "已用系统默认软件打开「\(entry.name)」，保存后将自动校验冲突并回传"
    }

    private func handleLocalEditFileSaved(sessionId: UUID, host: Host, client: DaemonClient) async {
        guard let idx = activeEdits.firstIndex(where: { $0.id == sessionId }) else { return }
        let session = activeEdits[idx]
        guard let newHash = LocalFileEditWatcher.sha256Hex(of: session.localFileURL),
              newHash != session.lastSyncedHash
        else { return }

        // Check remote stat before uploading to guard against silent overwrites
        if let statRes: WireSftpStatResult = try? await client.call("sftp.stat", params: [
            "host": session.hostId,
            "path": session.remotePath
        ]) {
            let remoteNow = statRes.entry.toLocal(hostId: session.hostId)
            let mtimeChanged = abs(remoteNow.modifiedAt.timeIntervalSince(session.baselineModifiedAt)) > 1.5
            let sizeChanged = remoteNow.sizeBytes != session.baselineSizeBytes
            if mtimeChanged || sizeChanged {
                ClientLogger.shared.warn(
                    "watcher",
                    "local_edit.conflict_detected",
                    detail: "path=\(session.remotePath) baselineSize=\(session.baselineSizeBytes) remoteSize=\(remoteNow.sizeBytes)",
                    host: session.hostName
                )
                pendingConflict = RemoteEditConflict(
                    session: session,
                    remoteLatestModifiedAt: remoteNow.modifiedAt,
                    remoteLatestSizeBytes: remoteNow.sizeBytes
                )
                return
            }
        }

        await uploadEditedFile(sessionIndex: idx, host: host, newHash: newHash, client: client)
    }

    private func uploadEditedFile(sessionIndex: Int, host: Host, newHash: String, client: DaemonClient) async {
        guard activeEdits.indices.contains(sessionIndex) else { return }
        let session = activeEdits[sessionIndex]
        do {
            let job: WireTransferJob = try await client.call("transfer.upload", params: [
                "host": session.hostId,
                "local_path": session.localFileURL.path,
                "remote_dir": parentRemotePath(session.remotePath),
                "conflict_policy": "overwrite"
            ])
            try await waitForTransferCompletion(jobId: job.id, client: client)
            if let statRes: WireSftpStatResult = try? await client.call("sftp.stat", params: [
                "host": session.hostId,
                "path": session.remotePath
            ]), let idx = activeEdits.firstIndex(where: { $0.id == session.id }) {
                let updated = statRes.entry.toLocal(hostId: session.hostId)
                activeEdits[idx].lastSyncedHash = newHash
                activeEdits[idx].baselineModifiedAt = updated.modifiedAt
                activeEdits[idx].baselineSizeBytes = updated.sizeBytes
            }
            _ = await loadDirectory(host: host, path: parentRemotePath(session.remotePath), client: client, force: true)
            ClientLogger.shared.info(
                "watcher",
                "local_edit.upload_ok",
                detail: "path=\(session.remotePath)",
                host: session.hostName
            )
            lastAutoSyncToast = "已自动回传「\(session.fileName)」→ \(session.hostName)"
        } catch {
            ClientLogger.shared.error(
                "watcher",
                "local_edit.upload_failed",
                detail: "path=\(session.remotePath) error=\(error.localizedDescription)",
                host: session.hostName
            )
            lastAutoSyncToast = "回传「\(session.fileName)」失败：\(error.localizedDescription)"
        }
    }

    func resolveConflict(
        _ conflict: RemoteEditConflict,
        decision: RemoteConflictDecision,
        host: Host?,
        client: DaemonClient
    ) async -> String {
        pendingConflict = nil
        let session = conflict.session
        let newHash = LocalFileEditWatcher.sha256Hex(of: session.localFileURL) ?? session.lastSyncedHash
        let remoteDir = parentRemotePath(session.remotePath)

        switch decision {
        case .overwrite:
            do {
                let job: WireTransferJob = try await client.call("transfer.upload", params: [
                    "host": session.hostId,
                    "local_path": session.localFileURL.path,
                    "remote_dir": remoteDir,
                    "conflict_policy": "overwrite"
                ])
                try await waitForTransferCompletion(jobId: job.id, client: client)
                if let statRes: WireSftpStatResult = try? await client.call("sftp.stat", params: [
                    "host": session.hostId,
                    "path": session.remotePath
                ]), let idx = activeEdits.firstIndex(where: { $0.id == session.id }) {
                    let updated = statRes.entry.toLocal(hostId: session.hostId)
                    activeEdits[idx].lastSyncedHash = newHash
                    activeEdits[idx].baselineModifiedAt = updated.modifiedAt
                    activeEdits[idx].baselineSizeBytes = updated.sizeBytes
                }
                if let host { _ = await loadDirectory(host: host, path: remoteDir, client: client, force: true) }
                ClientLogger.shared.info(
                    "watcher",
                    "local_edit.conflict_resolved",
                    detail: "decision=overwrite path=\(session.remotePath)",
                    host: session.hostName
                )
                return "已覆盖远端「\(session.fileName)」并刷新基线"
            } catch {
                ClientLogger.shared.error(
                    "watcher",
                    "local_edit.conflict_resolve_failed",
                    detail: "decision=overwrite path=\(session.remotePath) error=\(error.localizedDescription)",
                    host: session.hostName
                )
                return "覆盖上传失败：\(error.localizedDescription)"
            }

        case .saveAsCopy:
            let origURL = session.localFileURL
            let ext = origURL.pathExtension
            let stem = origURL.deletingPathExtension().lastPathComponent
            let copyName = ext.isEmpty ? "\(stem).local" : "\(stem).local.\(ext)"
            let copyURL = origURL.deletingLastPathComponent().appendingPathComponent(copyName)
            do {
                try? FileManager.default.removeItem(at: copyURL)
                try FileManager.default.copyItem(at: origURL, to: copyURL)
                let job: WireTransferJob = try await client.call("transfer.upload", params: [
                    "host": session.hostId,
                    "local_path": copyURL.path,
                    "remote_dir": remoteDir,
                    "conflict_policy": "rename"
                ])
                try await waitForTransferCompletion(jobId: job.id, client: client)
                if let idx = activeEdits.firstIndex(where: { $0.id == session.id }) {
                    activeEdits[idx].lastSyncedHash = newHash
                }
                if let host { _ = await loadDirectory(host: host, path: remoteDir, client: client, force: true) }
                ClientLogger.shared.info(
                    "watcher",
                    "local_edit.conflict_resolved",
                    detail: "decision=save_as_copy copy=\(copyName)",
                    host: session.hostName
                )
                return "已另存为远端副本「\(copyName)」"
            } catch {
                ClientLogger.shared.error(
                    "watcher",
                    "local_edit.conflict_resolve_failed",
                    detail: "decision=save_as_copy path=\(session.remotePath) error=\(error.localizedDescription)",
                    host: session.hostName
                )
                return "另存副本失败：\(error.localizedDescription)"
            }

        case .discard:
            if let idx = activeEdits.firstIndex(where: { $0.id == session.id }) {
                activeEdits[idx].lastSyncedHash = newHash
                activeEdits[idx].baselineModifiedAt = conflict.remoteLatestModifiedAt
                activeEdits[idx].baselineSizeBytes = conflict.remoteLatestSizeBytes
            }
            return "已放弃本次回传，保留远端最新版本"
        }
    }

    func stopLocalEdit(_ session: ActiveLocalEditSession) {
        editWatchers.removeValue(forKey: session.id)?.stop()
        activeEdits.removeAll(where: { $0.id == session.id })
        try? FileManager.default.removeItem(at: session.localFileURL.deletingLastPathComponent())
    }

    private func waitForTransferCompletion(jobId: String, client: DaemonClient) async throws {
        for _ in 0..<750 { // up to 60s
            let job: WireTransferJob = try await client.call("transfer.get", params: ["id": jobId])
            switch job.status.state {
            case "completed":
                return
            case "failed":
                throw DaemonError.rpcError(code: "transfer_failed", message: job.status.message ?? "传输失败")
            case "cancelled":
                throw DaemonError.rpcError(code: "transfer_cancelled", message: "传输已取消")
            default:
                try await Task.sleep(nanoseconds: 80_000_000)
            }
        }
        throw DaemonError.rpcError(code: "timeout", message: "等待文件同步超时")
    }
}
