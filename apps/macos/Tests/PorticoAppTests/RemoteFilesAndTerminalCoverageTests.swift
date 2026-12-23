import AppKit
import Foundation
import SwiftTerm
import SwiftUI
import XCTest
@testable import PorticoApp

@MainActor
final class RemoteFilesAndTerminalCoverageTests: XCTestCase {
    // MARK: - Class-Level Disk Cache Preservation

    private static var savedDirCacheData: Data?
    private static var dirCacheExistedBeforeSuite = false

    private static var dirCacheFileURL: URL {
        let base = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
        return base.appendingPathComponent("io.portico.portico", isDirectory: true).appendingPathComponent("dir-cache-v1.json")
    }

    override class func setUp() {
        super.setUp()
        let url = dirCacheFileURL
        dirCacheExistedBeforeSuite = FileManager.default.fileExists(atPath: url.path)
        savedDirCacheData = try? Data(contentsOf: url)
    }

    override class func tearDown() {
        // Allow RemoteFilesCoordinator's 800ms debounced disk cache write (if scheduled) to flush before restoring.
        Thread.sleep(forTimeInterval: 0.95)
        let url = dirCacheFileURL
        if dirCacheExistedBeforeSuite, let data = savedDirCacheData {
            try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try? data.write(to: url, options: .atomic)
        } else if !dirCacheExistedBeforeSuite {
            try? FileManager.default.removeItem(at: url)
        }
        super.tearDown()
    }

    // MARK: - Per-Test Isolation & Cleanup

    private var defaultsSnapshot: UserDefaultsSnapshot?
    private var trackedSessions: [TerminalSession] = []

    private struct CoordinatorStateBackup {
        let clipboard: FileClipboardPayload?; let transfers: [FileTransferJob]; let pendingConflict: RemoteEditConflict?
        let queueExpanded: Bool; let lastAutoSyncToast: String?; let directTransferPreferred: Bool
        let conflictPolicy: TransferConflictPolicy; let preferredViewMode: RemoteFilesViewMode; let sftpMissingPolicy: SftpMissingPolicy
        let loadingKeys: Set<String>; let directoryErrors: [String: String]; let dirSizes: [String: ComputedDirSize]
        let computingSizeKeys: Set<String>; let canonicalDefaultPaths: [String: String]; let hostTransportModes: [String: String]
        let bundledHelpers: [WireBundledHelperInfo]; let pendingInjectPrompt: PendingSftpInjectPrompt?
        let injectingHostIds: Set<String>; let dismissedInjectPromptHostIds: Set<String>

        @MainActor static func capture(_ c: RemoteFilesCoordinator) -> Self {
            Self(clipboard: c.clipboard, transfers: c.transfers, pendingConflict: c.pendingConflict, queueExpanded: c.queueExpanded, lastAutoSyncToast: c.lastAutoSyncToast, directTransferPreferred: c.directTransferPreferred, conflictPolicy: c.conflictPolicy, preferredViewMode: c.preferredViewMode, sftpMissingPolicy: c.sftpMissingPolicy, loadingKeys: c.loadingKeys, directoryErrors: c.directoryErrors, dirSizes: c.dirSizes, computingSizeKeys: c.computingSizeKeys, canonicalDefaultPaths: c.canonicalDefaultPaths, hostTransportModes: c.hostTransportModes, bundledHelpers: c.bundledHelpers, pendingInjectPrompt: c.pendingInjectPrompt, injectingHostIds: c.injectingHostIds, dismissedInjectPromptHostIds: c.dismissedInjectPromptHostIds)
        }

        @MainActor func restore(into c: RemoteFilesCoordinator) {
            c.clipboard = clipboard; c.transfers = transfers; c.pendingConflict = pendingConflict; c.queueExpanded = queueExpanded; c.lastAutoSyncToast = lastAutoSyncToast; c.directTransferPreferred = directTransferPreferred; c.conflictPolicy = conflictPolicy; c.preferredViewMode = preferredViewMode; c.sftpMissingPolicy = sftpMissingPolicy; c.loadingKeys = loadingKeys; c.directoryErrors = directoryErrors; c.dirSizes = dirSizes; c.computingSizeKeys = computingSizeKeys; c.canonicalDefaultPaths = canonicalDefaultPaths; c.hostTransportModes = hostTransportModes; c.bundledHelpers = bundledHelpers; c.pendingInjectPrompt = pendingInjectPrompt; c.injectingHostIds = injectingHostIds; c.dismissedInjectPromptHostIds = dismissedInjectPromptHostIds
        }
    }

    private var coordinatorBackup: CoordinatorStateBackup?

    override func setUp() async throws {
        try await super.setUp()
        defaultsSnapshot = UserDefaultsSnapshot(clearDuringTest: true)
        let c = RemoteFilesCoordinator.shared
        coordinatorBackup = CoordinatorStateBackup.capture(c)
        c.cancelNeighborPrefetch()
        c.clipboard = nil; c.transfers = []; c.pendingConflict = nil; c.queueExpanded = false
        c.lastAutoSyncToast = nil; c.loadingKeys = []; c.directoryErrors = [:]; c.dirSizes = [:]
        c.computingSizeKeys = []; c.bundledHelpers = []; c.pendingInjectPrompt = nil
        c.injectingHostIds = []; c.dismissedInjectPromptHostIds = []
    }

    override func tearDown() async throws {
        for session in trackedSessions { session.terminate() }
        trackedSessions.removeAll()
        let c = RemoteFilesCoordinator.shared
        c.cancelNeighborPrefetch()
        for edit in c.activeEdits { c.stopLocalEdit(edit) }
        coordinatorBackup?.restore(into: c)
        coordinatorBackup = nil
        defaultsSnapshot?.restore()
        defaultsSnapshot = nil
        try await super.tearDown()
    }

    // MARK: - Local Factories

    private func makeUniqueHost(name: String = "lab-gpu", username: String = "dev", workDir: String? = "/home/dev/src", probeMode: String = "focus_auto") -> PorticoHost {
        TestFixtures.host(id: "test-rft-\(UUID().uuidString)", name: name, profile: TestFixtures.hostProfile(workDir: workDir), username: username, probePolicy: ProbePolicy(mode: probeMode, interval_secs: 5, collect_docker: true, collect_gpu: true))
    }

    private func makeWireEntry(name: String, dir: String = "/home/dev", isDir: Bool = false, isSymlink: Bool = false, symlinkTarget: String? = nil, permissions: String? = nil, mode: UInt32 = 0o644, sizeBytes: UInt64 = 1024, modifiedAt: String? = "2026-12-23T08:00:00Z", owner: String = "dev", group: String = "dev") -> WireRemoteFileEntry {
        let perms = permissions ?? (isSymlink ? "lrwxrwxrwx" : (isDir ? "drwxr-xr-x" : "-rw-r--r--"))
        return WireRemoteFileEntry(name: name, path: joinRemotePath(dir, name), is_dir: isDir, is_symlink: isSymlink, symlink_target: symlinkTarget, permissions: perms, mode: mode, size_bytes: isDir ? 4096 : sizeBytes, modified_at: modifiedAt, owner: owner, group: group)
    }

    private func makeWireTransfer(id: String = "tx-1", fileName: String = "weights.safetensors", sourceLabel: String = "本机", targetLabel: String = "lab-gpu", sourceHostId: String? = nil, sourcePath: String = "/tmp/weights.safetensors", targetHostId: String? = "host-lab-gpu", targetPath: String = "/home/dev/models/weights.safetensors", direction: String = "upload", operation: String = "copy", mode: String = "sftp", conflictPolicy: String = "overwrite", totalBytes: UInt64 = 10_000_000, completedBytes: UInt64 = 4_500_000, speedBytesPerSec: Double = 25_000_000, resumedFromBytes: UInt64 = 0, state: String = "running", message: String? = nil) -> WireTransferJob {
        WireTransferJob(id: id, file_name: fileName, source_label: sourceLabel, target_label: targetLabel, source_host_id: sourceHostId, source_path: sourcePath, target_host_id: targetHostId, target_path: targetPath, direction: direction, operation: operation, mode: mode, conflict_policy: conflictPolicy, total_bytes: totalBytes, completed_bytes: completedBytes, speed_bytes_per_sec: speedBytesPerSec, resumed_from_bytes: resumedFromBytes, status: WireTransferStatus(state: state, message: message))
    }

    private func makeDiverseWireEntries(in dir: String) -> [WireRemoteFileEntry] {
        [
            makeWireEntry(name: "src", dir: dir, isDir: true, permissions: "drwxr-xr-x", modifiedAt: "2026-12-23T07:00:00Z"),
            makeWireEntry(name: "current", dir: dir, isDir: true, isSymlink: true, symlinkTarget: "/opt/releases/v2", permissions: "lrwxrwxrwx", modifiedAt: "2026-12-23T07:30:00Z"),
            makeWireEntry(name: ".env.local", dir: dir, permissions: "-rw-------", sizeBytes: 312, modifiedAt: "2026-12-22T20:00:00Z"),
            makeWireEntry(name: "Dockerfile", dir: dir, sizeBytes: 1_840, modifiedAt: "2026-12-23T06:00:00Z"),
            makeWireEntry(name: "config.yaml", dir: dir, sizeBytes: 4_096, modifiedAt: "2026-12-23T08:00:00Z"),
            makeWireEntry(name: "main.rs", dir: dir, sizeBytes: 18_240, modifiedAt: "2026-12-23T05:00:00Z"),
            makeWireEntry(name: "train.py", dir: dir, permissions: "-rwxr-xr-x", sizeBytes: 9_620, modifiedAt: "2026-12-23T04:00:00Z", owner: "root", group: "wheel"),
            makeWireEntry(name: "release.tar.gz", dir: dir, sizeBytes: 48_000_000, modifiedAt: "2026-12-21T12:00:00Z"),
            makeWireEntry(name: "model.onnx", dir: dir, sizeBytes: 2_400_000_000, modifiedAt: "2026-12-20T12:00:00Z"),
            makeWireEntry(name: "latest.log", dir: dir, isSymlink: true, symlinkTarget: "/var/log/app.log", permissions: "lrwxrwxrwx", sizeBytes: 64, modifiedAt: "2026-12-23T08:10:00Z")
        ]
    }

    private func makeNoopCallbacks(
        selectedPaths: Set<String> = [], cutPaths: Set<String> = [], copiedPaths: Set<String> = [],
        editingPaths: Set<String> = [], computedSizes: [String: ComputedDirSize] = [:],
        computingPaths: Set<String> = []
    ) -> RemoteFileRowCallbacks {
        RemoteFileRowCallbacks(
            isSelected: { selectedPaths.contains($0.path) }, isCut: { cutPaths.contains($0.path) },
            isCopied: { copiedPaths.contains($0.path) }, isEditing: { editingPaths.contains($0.path) },
            computedDirSize: { computedSizes[$0.path] }, isComputingDirSize: { computingPaths.contains($0.path) },
            onSelect: { _, _ in }, onClearSelection: {}, onOpen: { _ in }, onOpenWithApp: { _, _ in },
            onCopy: { _ in }, onCut: { _ in }, onDownload: { _ in }, onChmod: { _ in },
            onComputeDirSize: { _ in }, onFollowSymlink: { _ in }, onExtractArchive: { _ in },
            onDragProvider: { _, _ in NSItemProvider() }, onContextMenu: { _, _ in [] }, onDirectoryContextMenu: { _ in [] }
        )
    }

    /// Creates a `ConnectPlan` whose `ssh_args` (`["-V"]`) prints the local OpenSSH version and exits 0 immediately
    /// without opening any network socket or real SSH session.
    private func makeNonNetworkConnectPlan(
        for host: PorticoHost, rttMs: UInt32 = 4, tmuxSession: String? = "portico-main"
    ) -> ConnectPlan {
        let ep = host.endpoints.first ?? TestFixtures.endpoint()
        return ConnectPlan(
            host_id: host.id, host_name: host.name, username: host.username,
            endpoint: EndpointProbeResult(
                endpoint_id: ep.id, label: ep.label, address: ep.address, port: ep.port,
                priority: ep.priority, locked: ep.locked, reachable: true, rtt_ms: rttMs,
                ssh_banner: "SSH-2.0-OpenSSH_9.6", error: nil
            ),
            host_key_alias: host.name, agent_socket: nil, askpass_token: nil, identity_file: nil,
            proxy_jump: nil, ssh_args: ["-V"], tmux_session: tmuxSession
        )
    }

    private func makeIsolatedTerminalSession(
        host: PorticoHost, store: AppStore, title: String? = nil,
        workingDir: String? = "/home/dev/src", remoteCommand: String? = nil,
        rttMs: UInt32 = 4, onProcessExit: ((UUID, Int32?) -> Void)? = nil
    ) -> TerminalSession {
        let session = TerminalSession(
            host: host, plan: makeNonNetworkConnectPlan(for: host, rttMs: rttMs),
            title: title ?? host.name, workingDir: workingDir, remoteCommand: remoteCommand,
            porticoBin: "/usr/bin/true", dataDir: store.client.dataDir,
            socketPath: store.client.socketPath, onProcessExit: onProcessExit
        )
        trackedSessions.append(session)
        return session
    }

    // MARK: - 1. RemoteFilesModels & Semantic Icons

    func testRemoteFilesModelsEnumsWireMappingAndFormatting() {
        XCTAssertEqual(HostDetailTab.overview.title, "概览")
        XCTAssertEqual(HostDetailTab.files.symbol, "folder")
        XCTAssertEqual(HostServicesSubTab.hostServices.title, "主机服务")
        XCTAssertEqual(HostServicesSubTab.containers.title, "Docker 容器")
        XCTAssertEqual(RemoteFilesViewMode.allCases.map(\.shortcutHint), ["⌘1", "⌘2", "⌘3"])
        XCTAssertEqual(RemoteFilesViewMode.columns.title, "分栏")
        XCTAssertEqual(RemoteFilesViewMode.grid.symbol, "square.grid.2x2")

        XCTAssertEqual(RemoteFileSortField.allCases.count, 6)
        for col in RemoteFilesListColumn.allCases {
            XCTAssertGreaterThan(col.defaultWidth, Double(col.minWidth))
            XCTAssertLessThan(col.defaultWidth, Double(col.maxWidth))
            XCTAssertEqual(col.title, col.sortField.title)
        }
        XCTAssertEqual(RemoteFilesListColumn.decodeVisible("   "), Set(RemoteFilesListColumn.allCases.filter(\.defaultVisible)))

        XCTAssertEqual(TransferConflictPolicy.allCases.map(\.title), ["覆盖同名", "跳过同名", "自动重命名"])
        XCTAssertEqual(SftpMissingPolicy.allCases.map(\.title), ["弹窗询问", "自动注入", "仅兼容模式"])
        XCTAssertFalse(SftpMissingPolicy.autoInject.descriptionText.isEmpty)
        XCTAssertEqual(FileClipboardOperation.copy.verbLabel, "复制")
        XCTAssertEqual(FileClipboardOperation.cut.verbLabel, "剪切")
        XCTAssertEqual(FileTransferMode.sftp.badgeTitle, "SFTP")
        XCTAssertEqual(FileTransferMode.directServerToServer.badgeTitle, "服务端直连")
        XCTAssertEqual(FileTransferMode.localStreamRelay.badgeTitle, "本机流式转发")

        let fracEntry = makeWireEntry(name: ".bashrc", dir: "/home/dev", sizeBytes: 512, modifiedAt: "2026-12-23T08:00:00.250Z").toLocal(hostId: "h1")
        XCTAssertEqual(fracEntry.id, "h1:/home/dev/.bashrc")
        XCTAssertTrue(fracEntry.isHidden)
        XCTAssertGreaterThan(fracEntry.modifiedAt.timeIntervalSince1970, 1_700_000_000)

        let nilDateEntry = makeWireEntry(name: "README", dir: "/home/dev", modifiedAt: nil).toLocal(hostId: "h1")
        XCTAssertEqual(nilDateEntry.modifiedAt.timeIntervalSince1970, 0)
        XCTAssertEqual(formatRelativeFileDate(nilDateEntry.modifiedAt), "—")
        XCTAssertTrue(formatRelativeFileDate(Date()).hasPrefix("今天"))
        XCTAssertTrue(formatRelativeFileDate(Date().addingTimeInterval(-86_400)).hasPrefix("昨天"))
        XCTAssertEqual(formatFileSize(4096, isDirectory: true), "—")
        XCTAssertEqual(formatFileSize(512), "512 B")
        XCTAssertEqual(formatFileSize(2_048), "2.0 KB")
        XCTAssertEqual(formatFileSize(3 * 1024 * 1024), "3.0 MB")
        XCTAssertEqual(formatFileSize(2 * 1024 * 1024 * 1024), "2.00 GB")

        let runningDirect = makeWireTransfer(operation: "move", mode: "direct_server_to_server", totalBytes: 1000, completedBytes: 250, state: "queued").toLocal()
        XCTAssertEqual(runningDirect.mode, .directServerToServer)
        XCTAssertEqual(runningDirect.operation, .cut)
        XCTAssertEqual(runningDirect.status, .running)
        XCTAssertEqual(runningDirect.progress, 0.25, accuracy: 0.001)
        XCTAssertFalse(runningDirect.isDownload)

        let pausedRelay = makeWireTransfer(direction: "download", mode: "local_stream_relay", totalBytes: 0, completedBytes: 0, state: "paused").toLocal()
        XCTAssertEqual(pausedRelay.mode, .localStreamRelay)
        XCTAssertEqual(pausedRelay.status, .paused)
        XCTAssertEqual(pausedRelay.progress, 0.0)
        XCTAssertTrue(pausedRelay.isDownload)

        XCTAssertEqual(makeWireTransfer(totalBytes: 0, completedBytes: 0, state: "completed").toLocal().progress, 1.0)
        XCTAssertEqual(makeWireTransfer(state: "cancelled").toLocal().status, .cancelled)
        XCTAssertEqual(makeWireTransfer(state: "failed", message: nil).toLocal().status, .failed("传输失败"))
        XCTAssertEqual(makeWireTransfer(state: "failed", message: "disk full").toLocal().status, .failed("disk full"))

        for name in ["a.tar.gz", "b.tgz", "c.tar.xz", "d.tar.bz2", "e.tar", "f.zip", "g.gz"] {
            XCTAssertTrue(TestFixtures.remoteFileEntry(name: name).isExtractableArchive)
        }
        XCTAssertFalse(TestFixtures.remoteFileEntry(name: "dir.tar.gz", isDirectory: true).isExtractableArchive)
        XCTAssertFalse(TestFixtures.remoteFileEntry(name: "notes.txt").isExtractableArchive)
        XCTAssertEqual(TestFixtures.remoteFileEntry(name: "dir.rs", isDirectory: true).fileExtension, "")

        let kindSamples: [(String, Bool, Bool, String)] = [
            ("link", false, true, "符号链接"), ("folder", true, false, "文件夹"),
            ("app.yaml", false, false, "YAML 配置"), ("pkg.json", false, false, "JSON"),
            ("nginx.conf", false, false, "配置文件"), ("run.sh", false, false, "Shell 脚本"),
            ("train.py", false, false, "Python"), ("lib.rs", false, false, "Rust 源码"),
            ("App.swift", false, false, "Swift 源码"), ("server.log", false, false, "日志"),
            ("model.onnx", false, false, "模型 / 二进制"), ("bundle.tgz", false, false, "归档包"),
            ("lidar.mcap", false, false, "传感器数据"), ("plain", false, false, "文件"),
            ("photo.webp", false, false, "WEBP")
        ]
        for (name, isDir, isSym, expectedKind) in kindSamples {
            let entry = TestFixtures.remoteFileEntry(name: name, isDirectory: isDir, isSymlink: isSym)
            XCTAssertEqual(entry.kindLabel, expectedKind)
            XCTAssertFalse(entry.symbolName.isEmpty)
        }

        let e1 = TestFixtures.remoteFileEntry(name: "one.txt")
        let e2 = TestFixtures.remoteFileEntry(name: "two.txt")
        XCTAssertEqual(FileClipboardPayload(operation: .copy, sourceHostId: "h1", sourceHostName: "lab", sourceDir: "/", entries: [e1]).summaryName, "one.txt")
        XCTAssertEqual(FileClipboardPayload(operation: .cut, sourceHostId: "h1", sourceHostName: "lab", sourceDir: "/", entries: [e1, e2]).summaryName, "2 个项目")
        XCTAssertEqual(PinnedRemotePath(label: "etc", path: "/etc//nginx/..").path, "/etc")

        let iconCases: [(String, String?)] = [
            ("Dockerfile.prod", "DOCKER"), ("Makefile", "BUILD"), (".gitignore", "GIT"), (".env.prod", "ENV"),
            ("style.scss", "SCSS"), ("app.ts", "TS"), ("App.tsx", "TSX"), ("Home.vue", "VUE"),
            ("App.swift", "SWIFT"), ("train.py", "PY"), ("server.go", "GO"), ("kernel.cpp", "C++"),
            ("Main.java", "JAVA"), ("script.lua", "LUA"), ("deploy.sh", "SH"), ("data.json", "JSON"),
            ("config.yaml", "YAML"), ("nginx.conf", "CONF"), ("robot.urdf", "URDF"), ("schema.sql", "SQL"),
            ("metrics.csv", "CSV"), ("README.md", "MD"), ("notes.txt", "TXT"), ("spec.pdf", "PDF"),
            ("error.log", "LOG"), ("shot.png", "PNG"), ("demo.mp4", "MP4"), ("clip.wav", "WAV"),
            ("backup.tar", "TAR"), ("tls.pem", "PEM"), ("llm.safetensors", "SAFETENSORS"),
            ("bag.mcap", "MCAP"), ("custom.abcdef", "ABCDE"), ("LICENSE", nil)
        ]
        for (name, expectedBadge) in iconCases {
            XCTAssertEqual(SemanticFileIconSpec.resolve(for: TestFixtures.remoteFileEntry(name: name)).badgeText, expectedBadge, "Icon badge mismatch for \(name)")
        }
    }

    // MARK: - 2. RemoteFilesCoordinator Directory Loading, SWR Cache & Errors

    func testCoordinatorLoadDirectoryCacheSWRAndErrorHandling() async {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "gpu-swr", username: "dev", workDir: "/home/dev/work")
        let rootHost = makeUniqueHost(name: "router-root", username: "root", workDir: nil)
        let plainHost = makeUniqueHost(name: "edge-user", username: "alice", workDir: nil)
        let store = makeIsolatedStore(router: router)
        let coord = RemoteFilesCoordinator.shared

        XCTAssertEqual(coord.defaultPath(for: host), "/home/dev/work")
        XCTAssertEqual(coord.defaultPath(for: rootHost), "/root")
        XCTAssertEqual(coord.defaultPath(for: plainHost), "/home/alice")

        var currentWireEntries = [
            makeWireEntry(name: "alpha.txt", dir: "/home/dev/work", sizeBytes: 120),
            makeWireEntry(name: "src", dir: "/home/dev/work", isDir: true)
        ]
        router.registerEncodable("sftp.list") { params -> WireSftpListResult in
            let reqPath = params["path"] as? String ?? "/home/dev/work"
            return WireSftpListResult(
                host_id: host.id, path: reqPath, canonical_path: reqPath,
                entries: currentWireEntries, fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"
            )
        }

        let rev0 = coord.filesystemRevision
        let resolved = await coord.loadDirectory(host: host, path: nil, client: store.client)
        XCTAssertEqual(resolved, "/home/dev/work")
        XCTAssertEqual(coord.canonicalDefaultPaths[host.id], "/home/dev/work")
        XCTAssertEqual(coord.hostTransportModes[host.id], "sftp")
        XCTAssertTrue(coord.hasCachedDirectory(hostId: host.id, path: "/home/dev/work"))
        XCTAssertNotNil(coord.cachedTimestamp(hostId: host.id, path: "/home/dev/work"))
        XCTAssertTrue(coord.isCacheFresh(hostId: host.id, path: "/home/dev/work", maxAge: 60))
        XCTAssertEqual(coord.entries(for: host, at: "/home/dev/work").count, 2)
        XCTAssertEqual(coord.filesystemRevision, rev0 + 1)
        XCTAssertEqual(router.callCount(for: "sftp.list"), 1)

        // Fresh cache hit skips RPC when maxCacheAge > 0 and force == false
        let cachedRes = await coord.loadDirectory(host: host, path: "/home/dev/work", client: store.client, force: false, maxCacheAge: 60)
        XCTAssertEqual(cachedRes, "/home/dev/work")
        XCTAssertEqual(router.callCount(for: "sftp.list"), 1)

        // Identical re-fetch does not bump revision; changed entries bump revision
        let rev1 = coord.filesystemRevision
        _ = await coord.loadDirectory(host: host, path: "/home/dev/work", client: store.client, force: true)
        XCTAssertEqual(router.callCount(for: "sftp.list"), 2)
        XCTAssertEqual(coord.filesystemRevision, rev1)

        currentWireEntries.append(makeWireEntry(name: "beta.py", dir: "/home/dev/work", sizeBytes: 400))
        _ = await coord.loadDirectory(host: host, path: "/home/dev/work", client: store.client, force: true)
        XCTAssertEqual(coord.entries(for: host, at: "/home/dev/work").count, 3)
        XCTAssertEqual(coord.filesystemRevision, rev1 + 1)

        // Silent failure skips directoryErrors; foreground failure records error; recovery clears it
        router.registerError("sftp.list", code: "sftp_denied", message: "permission denied")
        let silentFail = await coord.loadDirectory(host: host, path: "/root/secret", client: store.client, force: true, silent: true)
        XCTAssertNil(silentFail)
        XCTAssertNil(coord.errorMessage(hostId: host.id, path: "/root/secret"))

        let fgFail = await coord.loadDirectory(host: host, path: "/root/secret", client: store.client, force: true, silent: false)
        XCTAssertNil(fgFail)
        XCTAssertEqual(coord.errorMessage(hostId: host.id, path: "/root/secret")?.contains("permission denied"), true)

        router.registerEncodable("sftp.list", value: WireSftpListResult(
            host_id: host.id, path: "/root/secret", canonical_path: "/root/secret",
            entries: [], fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"
        ))
        let recovered = await coord.loadDirectory(host: host, path: "/root/secret", client: store.client, force: true, silent: false)
        XCTAssertEqual(recovered, "/root/secret")
        XCTAssertNil(coord.errorMessage(hostId: host.id, path: "/root/secret"))
    }

    func testCoordinatorPreloadHostsFiltersUnreachableAndDisabledHosts() async throws {
        let router = MockDaemonRouter()
        let okHost = makeUniqueHost(name: "preload-ok", workDir: "/srv/ok")
        let offHost = makeUniqueHost(name: "preload-off", workDir: "/srv/off", probeMode: "off")
        let offlineHost = makeUniqueHost(name: "preload-offline", workDir: "/srv/offline")
        let authErrHost = makeUniqueHost(name: "preload-auth-err", workDir: "/srv/auth")
        let store = makeIsolatedStore(router: router)
        let coord = RemoteFilesCoordinator.shared

        var listedHosts: [String] = []
        router.registerEncodable("sftp.list") { params -> WireSftpListResult in
            let hid = params["host"] as? String ?? ""
            listedHosts.append(hid)
            return WireSftpListResult(
                host_id: hid, path: "/srv/ok", canonical_path: "/srv/ok",
                entries: [self.makeWireEntry(name: "ready.txt", dir: "/srv/ok")],
                fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"
            )
        }

        let snapshots: [String: HostSnapshot] = [
            okHost.id: TestFixtures.onlineSnapshot(hostId: okHost.id),
            offHost.id: TestFixtures.onlineSnapshot(hostId: offHost.id),
            offlineHost.id: TestFixtures.offlineSnapshot(hostId: offlineHost.id),
            authErrHost.id: TestFixtures.authGuidanceSnapshot(hostId: authErrHost.id)
        ]

        coord.preloadHosts([okHost, offHost, offlineHost, authErrHost], snapshots: snapshots, client: store.client)
        try await Task.sleep(nanoseconds: 120_000_000)

        XCTAssertEqual(listedHosts, [okHost.id])
        XCTAssertTrue(coord.hasCachedDirectory(hostId: okHost.id, path: "/srv/ok"))
        XCTAssertFalse(coord.hasCachedDirectory(hostId: offHost.id, path: "/srv/off"))
        XCTAssertFalse(coord.hasCachedDirectory(hostId: offlineHost.id, path: "/srv/offline"))
        XCTAssertFalse(coord.hasCachedDirectory(hostId: authErrHost.id, path: "/srv/auth"))
    }

    // MARK: - 3. RemoteFilesCoordinator Mutations, Search & Bookmarks

    func testCoordinatorPinnedPathsSearchAndFileMutationRpcs() async throws {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "gpu-ops", workDir: "/home/dev/project")
        let store = makeIsolatedStore(router: router)
        let coord = RemoteFilesCoordinator.shared
        let dir = "/home/dev/project"

        XCTAssertTrue(coord.pinnedPaths(for: host).contains(where: { $0.path == dir }))
        XCTAssertTrue(coord.isPinned(host: host, path: "/etc"))
        XCTAssertFalse(coord.isPinned(host: host, path: "/var/log"))
        XCTAssertTrue(coord.togglePin(host: host, path: "/var/log"))
        XCTAssertTrue(coord.isPinned(host: host, path: "/var/log"))
        XCTAssertFalse(coord.togglePin(host: host, path: "/var/log"))
        XCTAssertFalse(coord.isPinned(host: host, path: "/var/log"))

        let yamlEntry = TestFixtures.remoteFileEntry(hostId: host.id, name: "deploy.yaml", path: "\(dir)/deploy.yaml")
        XCTAssertTrue(RemoteFilesCoordinator.matchesSearch(entry: yamlEntry, query: "   ", useRegex: false).matched)
        XCTAssertTrue(RemoteFilesCoordinator.matchesSearch(entry: yamlEntry, query: "YAML", useRegex: false).matched)
        XCTAssertTrue(RemoteFilesCoordinator.matchesSearch(entry: yamlEntry, query: "^deploy\\.ya?ml$", useRegex: true).matched)
        XCTAssertFalse(RemoteFilesCoordinator.matchesSearch(entry: yamlEntry, query: "^other", useRegex: true).matched)
        let badRegex = RemoteFilesCoordinator.matchesSearch(entry: yamlEntry, query: "(unclosed", useRegex: true)
        XCTAssertFalse(badRegex.regexValid)
        XCTAssertTrue(badRegex.matched)

        router.registerEncodable("sftp.list") { params -> WireSftpListResult in
            let p = params["path"] as? String ?? dir
            return WireSftpListResult(
                host_id: host.id, path: p, canonical_path: p,
                entries: [self.makeWireEntry(name: "deploy.yaml", dir: p)],
                fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"
            )
        }
        router.registerEncodable("sftp.search", value: WireSftpSearchResult(
            host_id: host.id, root: dir, query: "yaml",
            entries: [makeWireEntry(name: "deploy.yaml", dir: "\(dir)/k8s")], truncated: true
        ))
        for m in ["sftp.mkdir", "sftp.create_file", "sftp.rename", "sftp.chmod", "sftp.delete", "sftp.symlink"] {
            router.registerEncodable(m, value: SimpleOkResult(ok: true))
        }
        router.registerEncodable("sftp.readlink", value: WireSftpReadlinkResult(target: "../v2", resolved: "/opt/v2"))
        router.registerEncodable("sftp.compress", value: WireSftpArchiveResult(host_id: host.id, archive_path: "\(dir)/bundle.tar.gz", target_dir: dir))
        router.registerEncodable("sftp.extract", value: WireSftpArchiveResult(host_id: host.id, archive_path: "\(dir)/bundle.tar.gz", target_dir: "\(dir)/out"))
        router.registerEncodable("sftp.dir_size", value: WireSftpDirSizeResult(host_id: host.id, path: dir, total_bytes: 8_388_608, file_count: 42))

        let searchRes = try await coord.searchRemote(host: host, root: dir, query: "yaml", useRegex: true, client: store.client)
        XCTAssertEqual(searchRes.entries.count, 1)
        XCTAssertTrue(searchRes.truncated)
        XCTAssertEqual(router.lastParams(for: "sftp.search")?["use_regex"] as? Bool, true)

        let madeDir = try await coord.createFolder(host: host, in: dir, name: "builds", client: store.client)
        XCTAssertEqual(madeDir, "\(dir)/builds")
        XCTAssertEqual(router.lastParams(for: "sftp.mkdir")?["path"] as? String, "\(dir)/builds")
        do { _ = try await coord.createFolder(host: host, in: dir, name: "bad/name", client: store.client); XCTFail() }
        catch let DaemonError.rpcError(code, _) { XCTAssertEqual(code, "invalid_input") }

        let madeFile = try await coord.createFile(host: host, in: dir, name: "notes.md", client: store.client)
        XCTAssertEqual(madeFile, "\(dir)/notes.md")
        do { _ = try await coord.createFile(host: host, in: dir, name: "   ", client: store.client); XCTFail() }
        catch let DaemonError.rpcError(code, _) { XCTAssertEqual(code, "invalid_input") }

        let renamed = try await coord.renameEntry(host: host, in: dir, entry: yamlEntry, newName: "deploy.prod.yaml", client: store.client)
        XCTAssertEqual(renamed, "\(dir)/deploy.prod.yaml")
        XCTAssertEqual(router.lastParams(for: "sftp.rename")?["old_path"] as? String, yamlEntry.path)
        do { _ = try await coord.renameEntry(host: host, in: dir, entry: yamlEntry, newName: "deploy.yaml", client: store.client); XCTFail() }
        catch let DaemonError.rpcError(code, _) { XCTAssertEqual(code, "invalid_input") }

        try await coord.updatePermissions(host: host, in: dir, entry: yamlEntry, octal: "755", client: store.client)
        XCTAssertEqual(router.lastParams(for: "sftp.chmod")?["mode"] as? String, "755")

        let keepEntry = TestFixtures.remoteFileEntry(hostId: host.id, name: "keep.txt", path: "\(dir)/keep.txt")
        coord.setClipboard(operation: .copy, host: host, dir: dir, entries: [yamlEntry, keepEntry])
        try await coord.deleteEntries(host: host, in: dir, entries: [yamlEntry], client: store.client)
        XCTAssertEqual(coord.clipboard?.entries.map(\.path), [keepEntry.path])
        try await coord.deleteEntries(host: host, in: dir, entries: [keepEntry], client: store.client)
        XCTAssertNil(coord.clipboard)

        let relLink = try await coord.createSymlink(host: host, in: dir, targetPath: "/opt/v2", linkName: "current", client: store.client)
        XCTAssertEqual(relLink, "\(dir)/current")
        let absLink = try await coord.createSymlink(host: host, in: dir, targetPath: "/opt/v2", linkName: "/tmp/link", client: store.client)
        XCTAssertEqual(absLink, "/tmp/link")
        do { _ = try await coord.createSymlink(host: host, in: dir, targetPath: "", linkName: "x", client: store.client); XCTFail() }
        catch let DaemonError.rpcError(code, _) { XCTAssertEqual(code, "invalid_input") }
        let linkRes = try await coord.resolveSymlink(host: host, path: relLink, client: store.client)
        XCTAssertEqual(linkRes.resolved, "/opt/v2")

        let compressed = try await coord.compressEntries(host: host, in: dir, entries: [yamlEntry], format: "tar_gz", archiveName: "bundle.tar.gz", client: store.client)
        XCTAssertEqual(compressed.archive_path, "\(dir)/bundle.tar.gz")
        let extracted = try await coord.extractArchive(host: host, in: dir, archivePath: compressed.archive_path, destDir: "\(dir)/out", client: store.client)
        XCTAssertEqual(extracted.target_dir, "\(dir)/out")

        let revBeforeSize = coord.filesystemRevision
        let dirSize = try await coord.calculateDirSize(host: host, path: dir, client: store.client)
        XCTAssertEqual(dirSize, ComputedDirSize(totalBytes: 8_388_608, fileCount: 42))
        XCTAssertEqual(coord.computedSize(hostId: host.id, path: dir), dirSize)
        XCTAssertFalse(coord.isComputingSize(hostId: host.id, path: dir))
        XCTAssertEqual(coord.filesystemRevision, revBeforeSize + 1)
    }

    // MARK: - 4. RemoteFilesCoordinator Clipboard & Transfer Queue

    func testCoordinatorClipboardSameHostCrossHostAndTransferLifecycle() async {
        let router = MockDaemonRouter()
        let hostA = makeUniqueHost(name: "node-a", workDir: "/srv/a")
        let hostB = makeUniqueHost(name: "node-b", workDir: "/srv/b")
        let store = makeIsolatedStore(router: router)
        let coord = RemoteFilesCoordinator.shared
        let fileA = TestFixtures.remoteFileEntry(hostId: hostA.id, name: "dataset.tar.gz", path: "/srv/a/dataset.tar.gz", sizeBytes: 5_000_000)

        router.registerEncodable("sftp.list") { params -> WireSftpListResult in
            let hid = params["host"] as? String ?? hostA.id
            let p = params["path"] as? String ?? "/srv/a"
            return WireSftpListResult(host_id: hid, path: p, canonical_path: p, entries: [], fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp")
        }
        router.registerEncodable("transfer.same_host", value: SimpleOkResult(ok: true))

        coord.setClipboard(operation: .copy, host: hostA, dir: "/srv/a", entries: [fileA])
        XCTAssertTrue(coord.isEntryInClipboard(fileA, hostId: hostA.id, operation: .copy))
        XCTAssertFalse(coord.isEntryInClipboard(fileA, hostId: hostA.id, operation: .cut))
        XCTAssertFalse(coord.isEntryInClipboard(fileA, hostId: hostB.id, operation: .copy))

        let sameCopyMsg = await coord.paste(into: hostA, targetDir: "/srv/a/dest", allHosts: [hostA, hostB], client: store.client)
        XCTAssertEqual(sameCopyMsg?.contains("复制"), true)
        XCTAssertEqual(router.lastParams(for: "transfer.same_host")?["operation"] as? String, "copy")
        XCTAssertNotNil(coord.clipboard)

        router.resetCalls()
        coord.setClipboard(operation: .cut, host: hostA, dir: "/srv/a", entries: [fileA])
        let sameDirCutMsg = await coord.paste(into: hostA, targetDir: "/srv/a", allHosts: [hostA, hostB], client: store.client)
        XCTAssertEqual(sameDirCutMsg, "所选项目已在当前目录")
        XCTAssertEqual(router.callCount(for: "transfer.same_host"), 0)
        XCTAssertNil(coord.clipboard)

        coord.setClipboard(operation: .cut, host: hostA, dir: "/srv/a", entries: [fileA])
        let moveMsg = await coord.paste(into: hostA, targetDir: "/srv/a/archive", allHosts: [hostA, hostB], client: store.client)
        XCTAssertEqual(moveMsg?.contains("移动"), true)
        XCTAssertEqual(router.lastParams(for: "transfer.same_host")?["operation"] as? String, "move")
        XCTAssertNil(coord.clipboard)

        router.registerError("transfer.same_host", message: "target read-only")
        coord.setClipboard(operation: .copy, host: hostA, dir: "/srv/a", entries: [fileA])
        let sameErrMsg = await coord.paste(into: hostA, targetDir: "/srv/a/ro", allHosts: [hostA, hostB], client: store.client)
        XCTAssertEqual(sameErrMsg?.contains("同机操作失败"), true)

        let crossWire = makeWireTransfer(
            id: "tx-cross-1", fileName: fileA.name, sourceLabel: hostA.name, targetLabel: hostB.name,
            sourceHostId: hostA.id, sourcePath: fileA.path, targetHostId: hostB.id,
            targetPath: "/srv/b/\(fileA.name)", direction: "cross_host", mode: "direct_server_to_server", state: "paused"
        )
        router.registerEncodable("transfer.cross_host", value: crossWire)
        coord.directTransferPreferred = true
        coord.conflictPolicy = .rename
        let crossMsg = await coord.paste(into: hostB, targetDir: "/srv/b", allHosts: [hostA, hostB], client: store.client)
        XCTAssertEqual(crossMsg?.contains("跨机传输"), true)
        XCTAssertEqual(router.lastParams(for: "transfer.cross_host")?["conflict_policy"] as? String, "rename")
        XCTAssertTrue(coord.queueExpanded)

        let dragPayload = RemoteFileDragPayload(sourceHostId: hostA.id, sourceHostName: hostA.name, sourceDir: "/srv/a", entries: [fileA])
        let dropMsg = await coord.handleCrossWindowDrop(payload: dragPayload, into: hostB, targetDir: "/srv/b", allHosts: [hostA, hostB], client: store.client)
        XCTAssertTrue(dropMsg.contains("跨机传输"))

        router.registerEncodable("transfer.upload", value: makeWireTransfer(id: "tx-up-1", fileName: "local.bin", targetHostId: hostA.id, targetPath: "/srv/a/local.bin", direction: "upload", state: "paused"))
        let upMsg = await coord.enqueueLocalUploads(urls: [URL(fileURLWithPath: "/tmp/local.bin")], into: hostA, targetDir: "/srv/a", client: store.client)
        XCTAssertTrue(upMsg.contains("已开始上传"))
        router.registerError("transfer.upload", message: "quota exceeded")
        let upErr = await coord.enqueueLocalUploads(urls: [URL(fileURLWithPath: "/tmp/local.bin")], into: hostA, targetDir: "/srv/a", client: store.client)
        XCTAssertTrue(upErr.contains("上传失败"))

        router.registerEncodable("transfer.download", value: makeWireTransfer(id: "tx-dl-1", fileName: fileA.name, sourceHostId: hostA.id, sourcePath: fileA.path, targetHostId: nil, targetPath: "/tmp/\(fileA.name)", direction: "download", state: "paused"))
        let dlMsg = await coord.enqueueDownloads(from: hostA, entries: [fileA], client: store.client)
        XCTAssertTrue(dlMsg.contains("已开始下载"))
        router.registerError("transfer.download", message: "file disappeared")
        let dlErr = await coord.enqueueDownloads(from: hostA, entries: [fileA], client: store.client)
        XCTAssertTrue(dlErr.contains("下载失败"))

        router.resetCalls()
        let txRunning = makeWireTransfer(id: "tx-sync-run", fileName: "run.bin", speedBytesPerSec: 12_500_000, state: "running")
        let txPaused = makeWireTransfer(id: "tx-sync-pause", fileName: "pause.bin", speedBytesPerSec: 0, state: "paused")
        let txDone = makeWireTransfer(id: "tx-sync-done-\(UUID().uuidString)", fileName: "done.bin", targetHostId: hostB.id, targetPath: "/srv/b/done.bin", speedBytesPerSec: 0, state: "completed")
        let txFailed = makeWireTransfer(id: "tx-sync-fail", fileName: "fail.bin", speedBytesPerSec: 0, state: "failed", message: "broken pipe")
        let txCancelled = makeWireTransfer(id: "tx-sync-cancel", fileName: "cancel.bin", speedBytesPerSec: 0, state: "cancelled")

        router.registerEncodable("transfer.list", value: [txRunning, txPaused, txDone, txFailed, txCancelled])
        await coord.syncTransfers(client: store.client, hostsHint: [hostA, hostB])
        XCTAssertEqual(coord.transfers.count, 5)
        XCTAssertEqual(coord.runningTransferCount, 1)
        XCTAssertEqual(coord.pausedTransferCount, 1)
        XCTAssertEqual(coord.totalSpeedBytesPerSec, 12_500_000, accuracy: 0.1)
        XCTAssertEqual(router.callCount(for: "sftp.list"), 1)

        router.registerEncodable("transfer.list", value: [txPaused, txDone, txFailed, txCancelled])
        await coord.syncTransfers(client: store.client, hostsHint: [hostA, hostB])
        XCTAssertEqual(router.callCount(for: "sftp.list"), 1)

        router.registerEncodable("transfer.pause", value: makeWireTransfer(id: "tx-sync-pause", state: "paused"))
        await coord.pauseTransfer("tx-sync-pause", client: store.client)
        router.registerEncodable("transfer.resume", value: makeWireTransfer(id: "tx-sync-pause", state: "paused"))
        await coord.resumeTransfer("tx-sync-pause", client: store.client, hostsHint: [hostA])
        router.registerEncodable("transfer.cancel", value: makeWireTransfer(id: "tx-sync-cancel", state: "cancelled"))
        await coord.cancelTransfer("tx-sync-cancel", client: store.client)
        router.registerEncodable("transfer.clear_finished", value: SimpleOkResult(ok: true))
        await coord.clearFinishedTransfers(client: store.client)
        XCTAssertEqual(coord.transfers.map(\.id), ["tx-sync-pause"])
    }

    // MARK: - 5. SFTP Helper Injection & Local Edit Conflict Guard

    func testCoordinatorSftpHelperLifecycleAndLocalEditConflictResolution() async throws {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "openwrt-box", username: "root", workDir: "/etc")
        let store = makeIsolatedStore(router: router)
        let coord = RemoteFilesCoordinator.shared

        let helpers = [WireBundledHelperInfo(os: "linux", arch: "aarch64", size_bytes: 462_000)]
        router.registerEncodable("sftp.bundled_helpers", value: helpers)
        await coord.refreshBundledHelpers(client: store.client)
        XCTAssertEqual(coord.bundledHelpers, helpers)
        XCTAssertEqual(helpers[0].id, "linux-aarch64")

        router.registerEncodable("sftp.helper_status", value: WireSftpHelperStatus(
            host_id: host.id, transport_mode: "shell_fallback", remote_os: "linux", remote_arch: "aarch64",
            helper_installed: false, bundled_available: true, bundled_size_bytes: 462_000,
            remote_path: "~/.portico/bin/portico-sftp-server"
        ))
        await coord.requestInjectPrompt(for: host, client: store.client, userTriggered: true)
        XCTAssertEqual(coord.pendingInjectPrompt?.host.id, host.id)
        coord.dismissInjectPrompt(for: host.id)
        XCTAssertNil(coord.pendingInjectPrompt)
        XCTAssertTrue(coord.dismissedInjectPromptHostIds.contains(host.id))

        router.registerEncodable("sftp.helper_status", value: WireSftpHelperStatus(
            host_id: host.id, transport_mode: "shell_fallback", remote_os: "linux", remote_arch: "riscv64",
            helper_installed: false, bundled_available: false, bundled_size_bytes: nil,
            remote_path: "~/.portico/bin/portico-sftp-server"
        ))
        await coord.requestInjectPrompt(for: host, client: store.client, userTriggered: true)
        XCTAssertEqual(coord.lastAutoSyncToast?.contains("riscv64"), true)

        router.registerError("sftp.helper_status", message: "uname failed")
        await coord.requestInjectPrompt(for: host, client: store.client, userTriggered: true)
        XCTAssertEqual(coord.lastAutoSyncToast?.contains("探测主机架构失败"), true)

        router.resetCalls()
        coord.sftpMissingPolicy = .fallbackOnly
        coord.handleMissingSftpIfNeeded(host: host, foreground: true, client: store.client)
        XCTAssertEqual(router.callCount(for: "sftp.helper_status"), 0)

        router.registerEncodable("sftp.list", value: WireSftpListResult(
            host_id: host.id, path: "/etc", canonical_path: "/etc",
            entries: [], fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"
        ))
        router.registerEncodable("sftp.inject_helper", value: WireSftpInjectResult(
            host_id: host.id, remote_path: "~/.portico/bin/portico-sftp-server",
            arch: "aarch64", size_bytes: 462_000, transport_mode: "sftp"
        ))
        let injectMsg = await coord.injectSftpHelper(for: host, refreshPath: "/etc", client: store.client)
        XCTAssertTrue(injectMsg.contains("已切换原生 SFTP"))
        XCTAssertEqual(coord.hostTransportModes[host.id], "sftp")
        router.registerError("sftp.inject_helper", message: "no space left")
        let injectErr = await coord.injectSftpHelper(for: host, client: store.client)
        XCTAssertTrue(injectErr.contains("注入 SFTP 组件失败"))

        router.registerEncodable("sftp.remove_helper", value: SimpleOkResult(ok: true))
        let removeMsg = await coord.removeSftpHelper(for: host, client: store.client)
        XCTAssertTrue(removeMsg.contains("已从"))
        XCTAssertEqual(coord.hostTransportModes[host.id], "shell_fallback")
        router.registerError("sftp.remove_helper", message: "rm denied")
        let removeErr = await coord.removeSftpHelper(for: host, client: store.client)
        XCTAssertTrue(removeErr.contains("卸载 SFTP 组件失败"))

        let tempDir = FileManager.default.temporaryDirectory.appendingPathComponent("portico-edit-test-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }
        let localFile = tempDir.appendingPathComponent("nginx.conf")
        try "worker_processes auto;\n".write(to: localFile, atomically: true, encoding: .utf8)

        let session = ActiveLocalEditSession(
            id: UUID(), hostId: host.id, hostName: host.name, remotePath: "/etc/nginx.conf",
            fileName: "nginx.conf", localFileURL: localFile, lastSyncedHash: "old-hash",
            baselineModifiedAt: Date(timeIntervalSince1970: 1_700_000_000), baselineSizeBytes: 128
        )
        coord.activeEdits = [session]
        let conflict = RemoteEditConflict(session: session, remoteLatestModifiedAt: Date(timeIntervalSince1970: 1_700_001_000), remoteLatestSizeBytes: 256)

        let doneJob = makeWireTransfer(id: "tx-conflict-1", fileName: "nginx.conf", state: "completed")
        router.registerEncodable("transfer.upload", value: doneJob)
        router.registerEncodable("transfer.get", value: doneJob)
        router.registerEncodable("sftp.stat", value: WireSftpStatResult(host_id: host.id, entry: makeWireEntry(name: "nginx.conf", dir: "/etc", sizeBytes: 512)))

        let overwriteMsg = await coord.resolveConflict(conflict, decision: .overwrite, host: host, client: store.client)
        XCTAssertTrue(overwriteMsg.contains("已覆盖远端"))
        XCTAssertEqual(coord.activeEdits.first?.baselineSizeBytes, 512)
        let copyMsg = await coord.resolveConflict(conflict, decision: .saveAsCopy, host: host, client: store.client)
        XCTAssertTrue(copyMsg.contains("nginx.local.conf"))
        let discardMsg = await coord.resolveConflict(conflict, decision: .discard, host: host, client: store.client)
        XCTAssertTrue(discardMsg.contains("已放弃本次回传"))
        XCTAssertEqual(coord.activeEdits.first?.baselineSizeBytes, 256)

        coord.stopLocalEdit(session)
        XCTAssertTrue(coord.activeEdits.isEmpty)
    }

    // MARK: - 6. RemoteFilesView Sorting, Hidden Toggle, Search, Multi-Selection & Highlight

    func testRemoteFilesSortingHiddenFilterSearchAndParentHighlight() async throws {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "sort-host", workDir: "/home/dev")
        let store = makeIsolatedStore(router: router)
        let coord = RemoteFilesCoordinator.shared
        store.snapshots[host.id] = TestFixtures.onlineSnapshot(hostId: host.id)

        let entries: [WireRemoteFileEntry] = [
            makeWireEntry(name: "zeta-dir", dir: "/home/dev", isDir: true, permissions: "drwxr-xr-x", modifiedAt: "2026-12-20T01:00:00Z", owner: "zebra", group: "staff"),
            makeWireEntry(name: "alpha-dir", dir: "/home/dev", isDir: true, permissions: "drwxr-x---", modifiedAt: "2026-12-23T01:00:00Z", owner: "alice", group: "staff"),
            makeWireEntry(name: ".secret", dir: "/home/dev", permissions: "-rw-------", sizeBytes: 99, modifiedAt: "2026-12-23T09:00:00Z"),
            makeWireEntry(name: "notes.log", dir: "/home/dev", permissions: "-rw-r--r--", sizeBytes: 500, modifiedAt: "2026-12-21T01:00:00Z", owner: "bob"),
            makeWireEntry(name: "app.py", dir: "/home/dev", permissions: "-rwxr-xr-x", sizeBytes: 50, modifiedAt: "2026-12-22T01:00:00Z", owner: "alice")
        ]
        router.registerEncodable("sftp.list", value: WireSftpListResult(
            host_id: host.id, path: "/home/dev", canonical_path: "/home/dev",
            entries: entries, fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"
        ))
        _ = await coord.loadDirectory(host: host, path: "/home/dev", client: store.client, force: true)
        coord.dirSizes[coord.cacheKey(hostId: host.id, path: "/home/dev/zeta-dir")] = ComputedDirSize(totalBytes: 50_000, fileCount: 10)
        coord.dirSizes[coord.cacheKey(hostId: host.id, path: "/home/dev/alpha-dir")] = ComputedDirSize(totalBytes: 1_000, fileCount: 2)

        func makeFilesView(
            sortField: RemoteFileSortField = .name, sortAscending: Bool = true, showHidden: Bool = false,
            filterQuery: String = "", useRegexSearch: Bool = false, recursiveSearch: Bool = false,
            recursiveResults: [RemoteFileEntry]? = nil, selectedPaths: Set<String> = [],
            primarySelectedPath: String? = nil, backStack: [String] = [], forwardStack: [String] = [],
            showQuickInspector: Bool = false, editingPathMode: Bool = false
        ) -> RemoteFilesView {
            RemoteFilesView(
                store: store, coordinator: coord, host: host, initialPath: "/home/dev", currentDir: "/home/dev",
                backStack: backStack, forwardStack: forwardStack, viewMode: .list, sortField: sortField,
                sortAscending: sortAscending, showHidden: showHidden, filterQuery: filterQuery,
                useRegexSearch: useRegexSearch, recursiveSearch: recursiveSearch, recursiveResults: recursiveResults,
                selectedPaths: selectedPaths, primarySelectedPath: primarySelectedPath,
                showQuickInspector: showQuickInspector, editingPathMode: editingPathMode
            )
        }

        let defaultView = makeFilesView()
        XCTAssertEqual(defaultView.displayedEntries.map(\.name), ["alpha-dir", "zeta-dir", "app.py", "notes.log"])
        XCTAssertNotNil(defaultView.hostFreeDiskSummary)
        XCTAssertTrue(defaultView.regexIsValid)
        XCTAssertFalse(defaultView.isRecursiveResultsActive)

        XCTAssertEqual(makeFilesView(showHidden: true).displayedEntries.map(\.name), ["alpha-dir", "zeta-dir", ".secret", "app.py", "notes.log"])
        XCTAssertEqual(makeFilesView(sortField: .name, sortAscending: false).displayedEntries.map(\.name), ["zeta-dir", "alpha-dir", "notes.log", "app.py"])
        XCTAssertEqual(makeFilesView(sortField: .size, sortAscending: true).displayedEntries.map(\.name), ["alpha-dir", "zeta-dir", "app.py", "notes.log"])
        XCTAssertEqual(makeFilesView(sortField: .size, sortAscending: false).displayedEntries.map(\.name), ["zeta-dir", "alpha-dir", "notes.log", "app.py"])
        XCTAssertEqual(makeFilesView(sortField: .modified, sortAscending: true).displayedEntries.map(\.name), ["zeta-dir", "alpha-dir", "notes.log", "app.py"])
        XCTAssertEqual(makeFilesView(sortField: .modified, sortAscending: false).displayedEntries.map(\.name), ["alpha-dir", "zeta-dir", "app.py", "notes.log"])
        XCTAssertEqual(makeFilesView(sortField: .owner, sortAscending: true).displayedEntries.map(\.name), ["alpha-dir", "zeta-dir", "app.py", "notes.log"])
        XCTAssertEqual(makeFilesView(sortField: .permissions, sortAscending: true).displayedEntries.map(\.name), ["alpha-dir", "zeta-dir", "notes.log", "app.py"])

        let kindAsc = makeFilesView(sortField: .kind, sortAscending: true).displayedEntries
        let kindDesc = makeFilesView(sortField: .kind, sortAscending: false).displayedEntries
        XCTAssertTrue(kindAsc.prefix(2).allSatisfy(\.isDirectory))
        XCTAssertEqual(kindAsc.suffix(2).map(\.name), Array(kindDesc.suffix(2).map(\.name).reversed()))

        let regexView = makeFilesView(filterQuery: "\\.py$", useRegexSearch: true)
        XCTAssertTrue(regexView.regexIsValid)
        XCTAssertEqual(regexView.displayedEntries.map(\.name), ["app.py"])

        let invalidRegexView = makeFilesView(filterQuery: "[invalid", useRegexSearch: true)
        XCTAssertFalse(invalidRegexView.regexIsValid)
        XCTAssertEqual(invalidRegexView.displayedEntries.count, 4)

        let remoteHit = TestFixtures.remoteFileEntry(hostId: host.id, name: "deep.py", path: "/home/dev/sub/deep.py")
        let recursiveView = makeFilesView(filterQuery: "deep", recursiveSearch: true, recursiveResults: [remoteHit])
        XCTAssertTrue(recursiveView.isRecursiveResultsActive)
        XCTAssertEqual(recursiveView.displayedEntries.map(\.path), [remoteHit.path])

        let multiSelView = makeFilesView(
            selectedPaths: ["/home/dev/app.py", "/home/dev/notes.log"], primarySelectedPath: "/home/dev/app.py",
            backStack: ["/"], forwardStack: ["/home/dev/alpha-dir"], showQuickInspector: true, editingPathMode: true
        )
        XCTAssertEqual(Set(multiSelView.selectedEntries.map(\.name)), ["app.py", "notes.log"])
        XCTAssertEqual(multiSelView.primarySelectedEntry?.name, "app.py")

        try OffscreenViewRenderer.renderBothSchemes(multiSelView, size: NSSize(width: 1120, height: 640))
        try OffscreenViewRenderer.renderBothSchemes(invalidRegexView, size: NSSize(width: 1020, height: 600))

        XCTAssertEqual(childPathToHighlightWhenReturning(from: "/home/dev/src/portico", to: "/home/dev"), "/home/dev/src")
        XCTAssertNil(childPathToHighlightWhenReturning(from: "/var/log", to: "/home/dev"))
        _ = highlightedFilenameText("docker-compose.yaml", query: "compose", useRegex: false, baseColor: .primary)
        _ = highlightedFilenameText("docker-compose.yaml", query: "comp.*\\.ya", useRegex: true, baseColor: .primary)
        _ = highlightedFilenameText("docker-compose.yaml", query: "[broken", useRegex: true, baseColor: .primary)
    }

    // MARK: - 7. Offscreen Rendering: RemoteFilesView Across Modes & States

    func testRemoteFilesViewOffscreenRenderingAcrossModesAndStates() async throws {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "render-files", workDir: "/home/dev")
        let store = makeIsolatedStore(router: router)
        store.hosts = [host]
        store.snapshots[host.id] = TestFixtures.onlineSnapshot(hostId: host.id)
        let coord = RemoteFilesCoordinator.shared

        let rootWire = makeDiverseWireEntries(in: "/home/dev")
        let subWire = [makeWireEntry(name: "Package.swift", dir: "/home/dev/src", sizeBytes: 2_048), makeWireEntry(name: "Sources", dir: "/home/dev/src", isDir: true)]
        router.registerEncodable("sftp.list") { params -> WireSftpListResult in
            let p = params["path"] as? String ?? "/home/dev"
            let entries = p == "/home/dev/src" ? subWire : (p == "/home/dev/empty" ? [] : rootWire)
            return WireSftpListResult(host_id: host.id, path: p, canonical_path: p, entries: entries, fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp")
        }
        for p in ["/home/dev", "/home/dev/src", "/home/dev/empty"] {
            _ = await coord.loadDirectory(host: host, path: p, client: store.client, force: true)
        }

        for (mode, path) in [(RemoteFilesViewMode.list, "/home/dev"), (.grid, "/home/dev"), (.columns, "/home/dev/src")] {
            coord.preferredViewMode = mode
            try OffscreenViewRenderer.renderBothSchemes(RemoteFilesView(store: store, coordinator: coord, host: host, initialPath: path), size: NSSize(width: 1080, height: 680))
        }

        // Empty directory state
        coord.preferredViewMode = .list
        try OffscreenViewRenderer.renderBothSchemes(RemoteFilesView(store: store, coordinator: coord, host: host, initialPath: "/home/dev/empty"), size: NSSize(width: 960, height: 580))

        // Loading state (uncached path marked loading)
        let loadingHost = makeUniqueHost(name: "loading-host", workDir: "/srv/loading")
        router.registerError("sftp.list", message: "slow")
        coord.loadingKeys.insert(coord.cacheKey(hostId: loadingHost.id, path: "/srv/loading"))
        try OffscreenViewRenderer.renderBothSchemes(RemoteFilesView(store: store, coordinator: coord, host: loadingHost, initialPath: "/srv/loading"), size: NSSize(width: 960, height: 580))
        coord.loadingKeys.remove(coord.cacheKey(hostId: loadingHost.id, path: "/srv/loading"))

        // Uncached error state + cached inline warning banner
        let errHost = makeUniqueHost(name: "err-host", workDir: "/srv/err")
        coord.directoryErrors[coord.cacheKey(hostId: errHost.id, path: "/srv/err")] = "SSH channel open failed: timeout"
        try OffscreenViewRenderer.renderBothSchemes(RemoteFilesView(store: store, coordinator: coord, host: errHost, initialPath: "/srv/err"), size: NSSize(width: 960, height: 580))

        coord.directoryErrors[coord.cacheKey(hostId: host.id, path: "/home/dev")] = "temporary refresh timeout"
        try OffscreenViewRenderer.renderBothSchemes(RemoteFilesView(store: store, coordinator: coord, host: host, initialPath: "/home/dev"), size: NSSize(width: 960, height: 580))
    }

    // MARK: - 8. Offscreen Rendering: List/Grid/Columns Subviews, Inspector & Icons

    func testRemoteFilesModesInspectorAndFileTypeIconsRenderBothSchemes() async throws {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "modes-host", workDir: "/home/dev")
        let store = makeIsolatedStore(router: router)
        let coord = RemoteFilesCoordinator.shared

        let wireEntries = makeDiverseWireEntries(in: "/home/dev")
        let entries = wireEntries.map { $0.toLocal(hostId: host.id) }
        router.registerEncodable("sftp.list", value: WireSftpListResult(
            host_id: host.id, path: "/home/dev", canonical_path: "/home/dev",
            entries: wireEntries, fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"
        ))
        _ = await coord.loadDirectory(host: host, path: "/home/dev", client: store.client, force: true)
        UserDefaults.standard.set(RemoteFilesListColumn.encodeVisible(Set(RemoteFilesListColumn.allCases)), forKey: "portico.files.visibleListColumns")

        let callbacks = makeNoopCallbacks(
            selectedPaths: [entries[0].path, entries[4].path], cutPaths: [entries[5].path],
            copiedPaths: [entries[6].path], editingPaths: [entries[4].path],
            computedSizes: [entries[0].path: ComputedDirSize(totalBytes: 12_582_912, fileCount: 128)],
            computingPaths: [entries[1].path]
        )

        try OffscreenViewRenderer.renderBothSchemes(RemoteFilesListModeView(entries: entries, currentDir: "/home", primarySelectedPath: entries[4].path, showRelativePathHint: true, highlightQuery: "config", highlightUseRegex: false, sortField: .constant(.size), sortAscending: .constant(false), callbacks: callbacks), size: NSSize(width: 1020, height: 480))
        try OffscreenViewRenderer.renderBothSchemes(RemoteFilesGridModeView(entries: entries, currentDir: "/home/dev", primarySelectedPath: entries[4].path, highlightQuery: ".*\\.rs$", highlightUseRegex: true, callbacks: callbacks, onGridColumnCountChange: { _ in }), size: NSSize(width: 960, height: 480))
        try OffscreenViewRenderer.renderBothSchemes(RemoteFilesColumnsModeView(host: host, currentDir: "/home/dev", showHidden: true, filterQuery: "", useRegex: false, sortField: .name, sortAscending: true, selectedEntry: entries[7], coordinator: coord, client: store.client, callbacks: callbacks, onNavigateToDir: { _ in }, onCopyAbsolutePath: { _ in }, onOpenTerminalAt: { _ in }), size: NSSize(width: 1020, height: 500))

        func makeInspector(_ file: RemoteFileEntry, size: ComputedDirSize? = nil, computing: Bool = false, openWith: ((URL?) -> Void)? = nil) -> RemoteFileMetadataInspectorView {
            RemoteFileMetadataInspectorView(file: file, computedDirSize: size, isComputingDirSize: computing, fillRemainingCentered: false, onClose: {}, onEdit: {}, onOpenWithApp: openWith, onCopy: {}, onCut: {}, onDownload: {}, onChmod: {}, onComputeDirSize: {}, onFollowSymlink: {}, onExtractArchive: {}, onCopyPath: {}, onOpenTerminal: {})
        }
        try OffscreenViewRenderer.renderBothSchemes(
            HStack(spacing: 12) {
                makeInspector(entries[0], size: ComputedDirSize(totalBytes: 12_582_912, fileCount: 128))
                makeInspector(entries[1], computing: true)
                makeInspector(entries[7], openWith: { _ in })
            },
            size: NSSize(width: 880, height: 560)
        )

        let iconGrid = VStack(spacing: 10) {
            HStack(spacing: 8) { ForEach(entries) { FileTypeIconView(entry: $0, size: 16, showLargeBadge: false) } }
            HStack(spacing: 10) { ForEach(entries) { FileTypeIconView(entry: $0, size: 48, showLargeBadge: true) } }
        }.padding(16)
        try OffscreenViewRenderer.renderBothSchemes(iconGrid, size: NSSize(width: 720, height: 160))
    }

    // MARK: - 9. Offscreen Rendering: RemoteFilesSheetsView & TransferStatusStripView

    func testRemoteFilesSheetsAndTransferStatusStripRenderBothSchemes() throws {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "sheet-host", workDir: "/home/dev")
        let store = makeIsolatedStore(router: router)
        store.hosts = [host]
        store.snapshots[host.id] = TestFixtures.onlineSnapshot(hostId: host.id)
        let coord = RemoteFilesCoordinator.shared

        let fileEntry = TestFixtures.remoteFileEntry(hostId: host.id, name: "deploy.sh", path: "/home/dev/deploy.sh", permissions: "-rwxr-xr-x", sizeBytes: 4096)
        let dirEntry = TestFixtures.remoteFileEntry(hostId: host.id, name: "configs", path: "/home/dev/configs", isDirectory: true, permissions: "drwxr-xr-x")

        try OffscreenViewRenderer.renderBothSchemes(RemoteSingleInputSheet(title: "新建文件夹", subtitle: "sheet-host : /home/dev", placeholder: "输入文件夹名称", confirmLabel: "创建", text: .constant("releases"), onCancel: {}, onConfirm: {}), size: NSSize(width: 420, height: 220))
        try OffscreenViewRenderer.renderBothSchemes(RemoteSingleInputSheet(title: "重命名", subtitle: fileEntry.path, placeholder: "输入新名称", confirmLabel: "保存", text: .constant("deploy-v2.sh"), onCancel: {}, onConfirm: {}), size: NSSize(width: 420, height: 220))
        try OffscreenViewRenderer.renderBothSchemes(RemoteSymlinkSheet(hostName: host.name, currentDir: "/home/dev", targetPath: .constant("/opt/runtime/v2"), linkName: .constant("current"), onCancel: {}, onConfirm: {}), size: NSSize(width: 460, height: 290))
        try OffscreenViewRenderer.renderBothSchemes(RemoteArchiveSheet(hostName: host.name, entries: [fileEntry, dirEntry], format: .constant("tar_gz"), archiveName: .constant("backup.tar.gz"), onCancel: {}, onConfirm: {}), size: NSSize(width: 450, height: 290))
        try OffscreenViewRenderer.renderBothSchemes(RemoteChmodSheet(entry: fileEntry) { _ in }, size: NSSize(width: 460, height: 320))
        try OffscreenViewRenderer.renderBothSchemes(RemoteChmodSheet(entry: dirEntry) { _ in }, size: NSSize(width: 460, height: 320))

        let helperPrompt = PendingSftpInjectPrompt(host: host, status: WireSftpHelperStatus(host_id: host.id, transport_mode: "shell_fallback", remote_os: "linux", remote_arch: "aarch64", helper_installed: false, bundled_available: true, bundled_size_bytes: 462_000, remote_path: "~/.portico/bin/portico-sftp-server"))
        try OffscreenViewRenderer.renderBothSchemes(SftpHelperInjectSheet(prompt: helperPrompt, isInjecting: false, onInject: { _ in }, onSkip: {}), size: NSSize(width: 510, height: 360))
        try OffscreenViewRenderer.renderBothSchemes(SftpHelperInjectSheet(prompt: helperPrompt, isInjecting: true, onInject: { _ in }, onSkip: {}), size: NSSize(width: 510, height: 360))

        let editSession = ActiveLocalEditSession(id: UUID(), hostId: host.id, hostName: host.name, remotePath: "/etc/nginx/nginx.conf", fileName: "nginx.conf", localFileURL: URL(fileURLWithPath: "/tmp/nginx.conf"), lastSyncedHash: "abc123", baselineModifiedAt: Date(timeIntervalSince1970: 1_766_470_000), baselineSizeBytes: 2048)
        let conflict = RemoteEditConflict(session: editSession, remoteLatestModifiedAt: Date(timeIntervalSince1970: 1_766_476_800), remoteLatestSizeBytes: 3072)
        try OffscreenViewRenderer.renderBothSchemes(RemoteEditConflictSheet(conflict: conflict) { _ in }, size: NSSize(width: 520, height: 320))

        // TransferStatusStripView: collapsed shell_fallback + disk bar
        coord.hostTransportModes[host.id] = "shell_fallback"
        coord.queueExpanded = false
        coord.transfers = []
        try OffscreenViewRenderer.renderBothSchemes(TransferStatusStripView(store: store, coordinator: coord, host: host, currentDir: "/home/dev", totalItemCount: 12, selectedEntries: [], onPasteHere: {}, onBatchCopy: {}, onBatchCut: {}, onBatchDelete: {}), size: NSSize(width: 1040, height: 60))

        // TransferStatusStripView: expanded across all transfer states + multi-selection + clipboard
        coord.hostTransportModes[host.id] = "sftp"
        coord.clipboard = FileClipboardPayload(operation: .copy, sourceHostId: host.id, sourceHostName: host.name, sourceDir: "/home/dev", entries: [fileEntry])
        coord.queueExpanded = true
        coord.transfers = [
            makeWireTransfer(id: "t1", fileName: "checkpoint.pt", targetLabel: "sheet-host", direction: "upload", totalBytes: 100_000_000, completedBytes: 42_000_000, speedBytesPerSec: 34_200_000, state: "running").toLocal(),
            makeWireTransfer(id: "t2", fileName: "dataset.tar", sourceLabel: "node-a", targetLabel: "sheet-host", direction: "cross_host", operation: "move", mode: "direct_server_to_server", totalBytes: 500_000_000, completedBytes: 250_000_000, speedBytesPerSec: 88_500_000, resumedFromBytes: 100_000_000, state: "running").toLocal(),
            makeWireTransfer(id: "t3", fileName: "video.mp4", sourceLabel: "node-a", targetLabel: "sheet-host", direction: "cross_host", mode: "local_stream_relay", totalBytes: 200_000_000, completedBytes: 60_000_000, speedBytesPerSec: 0, state: "paused").toLocal(),
            makeWireTransfer(id: "t4", fileName: "report.pdf", sourceLabel: "sheet-host", targetLabel: "本机", direction: "download", totalBytes: 2_400_000, completedBytes: 2_400_000, speedBytesPerSec: 0, state: "completed").toLocal(),
            makeWireTransfer(id: "t5", fileName: "config.yaml", targetLabel: "sheet-host", direction: "upload", totalBytes: 4_096, completedBytes: 4_096, speedBytesPerSec: 0, state: "completed").toLocal(),
            makeWireTransfer(id: "t6", fileName: "broken.bin", targetLabel: "sheet-host", direction: "upload", totalBytes: 8_000_000, completedBytes: 1_000_000, speedBytesPerSec: 0, state: "failed", message: "connection reset by peer").toLocal(),
            makeWireTransfer(id: "t7", fileName: "aborted.zip", targetLabel: "sheet-host", direction: "upload", totalBytes: 9_000_000, completedBytes: 500_000, speedBytesPerSec: 0, state: "cancelled").toLocal()
        ]
        try OffscreenViewRenderer.renderBothSchemes(
            TransferStatusStripView(store: store, coordinator: coord, host: host, currentDir: "/home/dev", totalItemCount: 12, selectedEntries: [fileEntry, dirEntry], onPasteHere: {}, onBatchCopy: {}, onBatchCut: {}, onBatchDelete: {}),
            size: NSSize(width: 1120, height: 280)
        )
    }

    // MARK: - 10. TerminalAppearance, Chrome Palette & Search/Layout Policies

    func testTerminalAppearanceThemesPalettesDefaultsClampingAndChromeResolution() {
        XCTAssertEqual(TerminalColorTheme.allCases.count, 6)
        for theme in TerminalColorTheme.allCases {
            XCTAssertFalse(theme.title.isEmpty)
            let p = theme.staticPalette
            XCTAssertEqual(p.ansi16.count, 16)
            XCTAssertEqual(p.previewAccents.count, 3)

            let lightChrome = TerminalChromePalette.resolve(theme: theme, appearance: .light)
            let darkChrome = TerminalChromePalette.resolve(theme: theme, appearance: .dark)
            if theme == .auto {
                XCTAssertFalse(lightChrome.isDark)
                XCTAssertTrue(darkChrome.isDark)
            } else {
                XCTAssertEqual(lightChrome.isDark, !theme.isLightPreview)
                XCTAssertEqual(darkChrome.isDark, !theme.isLightPreview)
            }
        }

        XCTAssertEqual(TerminalColorTheme.auto.resolvedPalette(appearance: .dark).background, TerminalColorTheme.obsidian.staticPalette.background)
        XCTAssertEqual(TerminalColorTheme.auto.resolvedPalette(appearance: .light).background, TerminalColorTheme.paperLight.staticPalette.background)
        XCTAssertEqual(TerminalColorTheme.nord.resolvedPalette(appearance: .light).background, TerminalColorTheme.nord.staticPalette.background)
        XCTAssertEqual(TerminalColorTheme.solarizedLight.resolvedPalette(appearance: .dark).background, TerminalColorTheme.solarizedLight.staticPalette.background)

        UserDefaultsSnapshot.withIsolatedDefaults {
            XCTAssertEqual(TerminalColorTheme.currentFromDefaults(), .obsidian)
            XCTAssertEqual(TerminalColorTheme.currentFontSizeFromDefaults(), 12)
            XCTAssertEqual(TerminalColorTheme.currentScrollbackFromDefaults(), 5000)

            UserDefaults.standard.set("nord", forKey: "portico.terminalColorTheme")
            XCTAssertEqual(TerminalColorTheme.currentFromDefaults(), .nord)
            UserDefaults.standard.set("unknown_theme", forKey: "portico.terminalColorTheme")
            XCTAssertEqual(TerminalColorTheme.currentFromDefaults(), .obsidian)

            UserDefaults.standard.set(4, forKey: "portico.terminalFontSize")
            XCTAssertEqual(TerminalColorTheme.currentFontSizeFromDefaults(), 10)
            UserDefaults.standard.set(40, forKey: "portico.terminalFontSize")
            XCTAssertEqual(TerminalColorTheme.currentFontSizeFromDefaults(), 18)
            UserDefaults.standard.set(14, forKey: "portico.terminalFontSize")
            XCTAssertEqual(TerminalColorTheme.currentFontSizeFromDefaults(), 14)

            UserDefaults.standard.set(100, forKey: "portico.terminalScrollbackLines")
            XCTAssertEqual(TerminalColorTheme.currentScrollbackFromDefaults(), 500)
            UserDefaults.standard.set(999_999, forKey: "portico.terminalScrollbackLines")
            XCTAssertEqual(TerminalColorTheme.currentScrollbackFromDefaults(), 100_000)
            UserDefaults.standard.set(20_000, forKey: "portico.terminalScrollbackLines")
            XCTAssertEqual(TerminalColorTheme.currentScrollbackFromDefaults(), 20_000)
        }

        let log = "INFO 启动完成\nERROR Connection reset\nerror lowercase\n"
        XCTAssertEqual(TerminalBufferSearchEngine.findMatches(in: log, query: "error", caseSensitive: false).count, 2)
        let sensitive = TerminalBufferSearchEngine.findMatches(in: log, query: "ERROR", caseSensitive: true)
        XCTAssertEqual(sensitive.count, 1)
        XCTAssertEqual(sensitive[0].row, 1)
        XCTAssertEqual(TerminalBufferSearchEngine.findMatches(in: log, query: "启动").first?.row, 0)
    }

    // MARK: - 11. TerminalSession State Transitions & AppStore Terminal Lifecycle

    func testTerminalSessionAppearanceStateTransitionsAndStoreLifecycle() async throws {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "term-box", workDir: "/home/dev/src")
        router.hosts = [host]
        router.registerEncodable("host.connect_plan", value: makeNonNetworkConnectPlan(for: host, rttMs: 7))

        let store = makeIsolatedStore(router: router)
        store.hosts = [host]

        var observedExitCode: Int32?
        let exitExpectation = expectation(description: "Non-network ssh -V process exits cleanly")
        let session = makeIsolatedTerminalSession(host: host, store: store, title: "term-box", rttMs: 7) { _, code in
            observedExitCode = code
            exitExpectation.fulfill()
        }

        XCTAssertEqual(session.endpointLabel, "LAN")
        XCTAssertEqual(session.endpointAddress, "10.0.0.50")
        XCTAssertEqual(session.endpointPort, 22)
        XCTAssertEqual(session.rttMs, 7)
        XCTAssertEqual(session.tmuxSession, "portico-main")
        XCTAssertEqual(session.workingDir, "/home/dev/src")

        session.applyAppearance(theme: .nord, appearance: .dark, fontSize: 12, scrollback: 10_000)
        XCTAssertEqual(session.canvasBackgroundColor, TerminalColorTheme.nord.staticPalette.background)
        XCTAssertEqual(session.terminalView.nativeForegroundColor, TerminalColorTheme.nord.staticPalette.foreground)
        XCTAssertEqual(session.terminalView.font.pointSize, 12.5, accuracy: 0.01)
        XCTAssertTrue(session.terminalView.optionAsMetaKey)

        session.applyAppearance(theme: .paperLight, appearance: .light, fontSize: 8, scrollback: 200)
        XCTAssertEqual(session.canvasBackgroundColor, TerminalColorTheme.paperLight.staticPalette.background)
        XCTAssertEqual(session.terminalView.font.pointSize, 10.0, accuracy: 0.01)

        session.applyAppearance(theme: .solarizedLight, appearance: .dark, fontSize: 30, scrollback: 200_000)
        XCTAssertEqual(session.terminalView.font.pointSize, 18.0, accuracy: 0.01)

        _ = session.captureScrollbackText()
        session.scrollToBufferRow(0)
        session.dynamicTitle = "dev@term-box:~/src"
        XCTAssertEqual(session.dynamicTitle, "dev@term-box:~/src")

        await fulfillment(of: [exitExpectation], timeout: 3.0)
        XCTAssertEqual(observedExitCode, 0)
        XCTAssertEqual(session.state, .exited(0))

        session.state = .failed("ssh handshake refused")
        XCTAssertEqual(session.state, .failed("ssh handshake refused"))
        session.terminate()

        await store.launchTerminal(for: host, workingDir: "/home/dev/src", docked: false, forceNew: true)
        XCTAssertEqual(router.callCount(for: "host.connect_plan"), 1)
        let launched = try XCTUnwrap(store.terminalSessions.first)
        trackedSessions.append(launched)
        XCTAssertEqual(store.fullScreenTerminalSessionId, launched.id)

        store.dockTerminalToDetail(launched)
        XCTAssertNil(store.fullScreenTerminalSessionId)
        XCTAssertEqual(store.dockedTerminalByHost[host.id], launched.id)

        store.hideDockedTerminal(for: host.id)
        XCTAssertNil(store.dockedTerminalByHost[host.id])

        store.expandTerminalToFullWorkspace(launched)
        XCTAssertEqual(store.fullScreenTerminalSessionId, launched.id)

        store.hideFullScreenTerminal()
        XCTAssertNil(store.fullScreenTerminalSessionId)

        store.selectFullScreenTerminalSession(launched.id)
        XCTAssertEqual(store.fullScreenTerminalSessionId, launched.id)

        store.closeTerminalSession(launched.id)
        XCTAssertTrue(store.terminalSessions.isEmpty)
        XCTAssertNil(store.fullScreenTerminalSessionId)

        router.registerError("host.connect_plan", message: "all endpoints unreachable")
        await store.launchTerminal(for: host, docked: true, forceNew: true)
        XCTAssertEqual(store.errorMessage?.contains("all endpoints unreachable"), true)
    }

    // MARK: - 12. Offscreen Rendering: TerminalHostInfoSidebar & TerminalSlideOverSftpDrawer

    func testTerminalHostInfoSidebarAndSlideOverSftpDrawerRenderBothSchemes() async throws {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "gpu-sidebar", workDir: "/home/dev/src")
        let offlineHost = makeUniqueHost(name: "offline-box", workDir: "/root")
        let store = makeIsolatedStore(router: router)
        let nav = WindowNavigationState()
        store.hosts = [host, offlineHost]
        store.snapshots[host.id] = TestFixtures.onlineSnapshot(
            hostId: host.id, cpuPercent: 92.0,
            memoryUsedBytes: 124_000_000_000, memoryTotalBytes: 137_438_953_472
        )
        store.snapshots[offlineHost.id] = TestFixtures.offlineSnapshot(hostId: offlineHost.id)

        let activeFwd = ManagedPortForward(
            sourceHost: host, targetHost: nil, mode: .localOnly, serviceLabel: "vLLM",
            remoteTargetHost: "127.0.0.1", remotePort: 8000, exposedPort: 18000,
            bindAllInterfaces: false, accessHost: "127.0.0.1"
        )
        activeFwd.state = .running
        store.portForwards = [activeFwd]

        let darkChrome = TerminalChromePalette.resolve(theme: .obsidian, isSystemDark: true)
        let lightChrome = TerminalChromePalette.resolve(theme: .paperLight, isSystemDark: false)

        try OffscreenViewRenderer.renderBothSchemes(TerminalHostInfoSidebar(store: store, nav: nav, host: host, chrome: darkChrome, isStackedHorizontal: false, onOpenFullDetail: {}, onCollapse: {}), size: NSSize(width: 312, height: 680))
        try OffscreenViewRenderer.renderBothSchemes(TerminalHostInfoSidebar(store: store, nav: nav, host: host, chrome: lightChrome, isStackedHorizontal: false, onOpenFullDetail: {}, onCollapse: {}), size: NSSize(width: 312, height: 680))
        try OffscreenViewRenderer.renderBothSchemes(TerminalHostInfoSidebar(store: store, nav: nav, host: host, chrome: darkChrome, isStackedHorizontal: true, onOpenFullDetail: {}, onCollapse: {}), size: NSSize(width: 760, height: 220))
        try OffscreenViewRenderer.renderBothSchemes(TerminalHostInfoSidebar(store: store, nav: nav, host: offlineHost, chrome: lightChrome, isStackedHorizontal: false, onOpenFullDetail: {}, onCollapse: {}), size: NSSize(width: 312, height: 480))
        try OffscreenViewRenderer.renderBothSchemes(TerminalHostInfoSidebar(store: store, nav: nav, host: offlineHost, chrome: darkChrome, isStackedHorizontal: true, onOpenFullDetail: {}, onCollapse: {}), size: NSSize(width: 720, height: 200))

        let coord = RemoteFilesCoordinator.shared
        router.registerEncodable("sftp.list", value: WireSftpListResult(
            host_id: host.id, path: "/home/dev/src", canonical_path: "/home/dev/src",
            entries: makeDiverseWireEntries(in: "/home/dev/src"), fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"
        ))
        _ = await coord.loadDirectory(host: host, path: "/home/dev/src", client: store.client, force: true)

        let session = makeIsolatedTerminalSession(host: host, store: store, workingDir: "/home/dev/src")
        try OffscreenViewRenderer.renderBothSchemes(TerminalSlideOverSftpDrawer(store: store, coordinator: coord, session: session, chrome: darkChrome, onClose: {}, onOpenFullFiles: {}), size: NSSize(width: 260, height: 520))
        try OffscreenViewRenderer.renderBothSchemes(TerminalSlideOverSftpDrawer(store: store, coordinator: coord, session: session, chrome: lightChrome, onClose: {}, onOpenFullFiles: {}), size: NSSize(width: 260, height: 520))

        let emptySession = makeIsolatedTerminalSession(host: offlineHost, store: store, workingDir: "/empty")
        router.registerEncodable("sftp.list", value: WireSftpListResult(host_id: offlineHost.id, path: "/empty", canonical_path: "/empty", entries: [], fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"))
        _ = await coord.loadDirectory(host: offlineHost, path: "/empty", client: store.client, force: true)
        try OffscreenViewRenderer.renderBothSchemes(TerminalSlideOverSftpDrawer(store: store, coordinator: coord, session: emptySession, chrome: darkChrome, onClose: {}, onOpenFullFiles: {}), size: NSSize(width: 260, height: 420))

        coord.directoryErrors[coord.cacheKey(hostId: offlineHost.id, path: "/denied")] = "SFTP subsystem closed"
        router.registerError("sftp.list", message: "SFTP subsystem closed")
        let errSession = makeIsolatedTerminalSession(host: offlineHost, store: store, workingDir: "/denied")
        try OffscreenViewRenderer.renderBothSchemes(TerminalSlideOverSftpDrawer(store: store, coordinator: coord, session: errSession, chrome: darkChrome, onClose: {}, onOpenFullFiles: {}), size: NSSize(width: 260, height: 420))
    }

    // MARK: - 13. Offscreen Rendering: Terminal Chrome, Search, Status Bar, Tabs & Workspace

    func testTerminalWorkspaceChromeSearchStatusBarTabsAndCompositeViewsRenderBothSchemes() throws {
        let router = MockDaemonRouter()
        let host = makeUniqueHost(name: "prod-term", workDir: "/srv/app")
        let store = makeIsolatedStore(router: router)
        let nav = WindowNavigationState()
        store.hosts = [host]
        store.snapshots[host.id] = TestFixtures.onlineSnapshot(
            hostId: host.id, rttMs: 22, cpuPercent: 48.0,
            memoryUsedBytes: 64_000_000_000, memoryTotalBytes: 128_000_000_000
        )

        let runningSession = makeIsolatedTerminalSession(host: host, store: store, title: "prod-term", rttMs: 22)
        runningSession.state = .running
        let exitedSession = makeIsolatedTerminalSession(host: host, store: store, title: "prod-term #2", rttMs: 210)
        exitedSession.state = .exited(255)
        let connectingSession = makeIsolatedTerminalSession(host: host, store: store, title: "connecting-tab")
        connectingSession.state = .connecting

        let darkChrome = TerminalChromePalette.resolve(theme: .obsidian, isSystemDark: true)
        let lightChrome = TerminalChromePalette.resolve(theme: .paperLight, isSystemDark: false)

        try OffscreenViewRenderer.renderBothSchemes(TerminalSearchOverlayView(session: runningSession, chrome: darkChrome, onClose: {}), size: NSSize(width: 340, height: 90))
        try OffscreenViewRenderer.renderBothSchemes(TerminalSearchOverlayView(session: runningSession, chrome: lightChrome, onClose: {}), size: NSSize(width: 340, height: 90))

        try OffscreenViewRenderer.renderBothSchemes(
            VStack(spacing: 8) {
                TerminalStatusBarView(store: store, session: runningSession, chrome: darkChrome, isSplitOpen: true, isSftpOpen: true, onToggleSplit: {}, onToggleSftp: {})
                TerminalStatusBarView(store: store, session: exitedSession, chrome: lightChrome, isSplitOpen: false, isSftpOpen: false, onToggleSplit: {}, onToggleSftp: {})
            },
            size: NSSize(width: 900, height: 80)
        )

        let tabShowcase = HStack(spacing: 6) {
            TerminalSessionTab(session: runningSession, isActive: true, compact: false, chrome: darkChrome, onSelect: {}, onClose: {})
            TerminalSessionTab(session: exitedSession, isActive: false, compact: false, chrome: darkChrome, onSelect: {}, onClose: {})
            TerminalSessionTab(session: connectingSession, isActive: false, compact: true, chrome: nil, onSelect: {}, onClose: {})
            TerminalBorderlessIconButton(systemName: "magnifyingglass", helpText: "Search", chrome: darkChrome, isActive: true) {}
            TerminalBorderlessIconButton(systemName: "folder", helpText: "SFTP", chrome: lightChrome, isActive: false) {}
        }.padding(12)
        try OffscreenViewRenderer.renderBothSchemes(tabShowcase, size: NSSize(width: 780, height: 80))

        store.terminalSessions = [runningSession, exitedSession]
        try OffscreenViewRenderer.renderBothSchemes(
            DockedHostTerminalView(store: store, host: host, sessions: [runningSession, exitedSession], activeSession: exitedSession, height: .constant(320)),
            size: NSSize(width: 960, height: 340)
        )
        try OffscreenViewRenderer.renderBothSchemes(
            RightDockedHostTerminalView(store: store, host: host, sessions: [runningSession, exitedSession], activeSession: runningSession),
            size: NSSize(width: 560, height: 640)
        )

        store.fullScreenTerminalSessionId = runningSession.id
        UserDefaults.standard.set(true, forKey: "portico.terminalHostInfoOpen")
        store.terminalColorTheme = .obsidian
        try OffscreenViewRenderer.renderBothSchemes(TerminalWorkspaceView(store: store, nav: nav, leadingTopInset: 68), size: NSSize(width: 1180, height: 700))

        store.terminalColorTheme = .paperLight
        try OffscreenViewRenderer.renderBothSchemes(TerminalWorkspaceView(store: store, nav: nav), size: NSSize(width: 760, height: 600))

        store.fullScreenTerminalSessionId = exitedSession.id
        try OffscreenViewRenderer.renderBothSchemes(TerminalWorkspaceView(store: store, nav: nav), size: NSSize(width: 520, height: 480))
    }
}
