import Foundation
import UniformTypeIdentifiers

enum HostDetailTab: String, CaseIterable, Identifiable, Codable, Hashable {
    case overview
    case files

    var id: String { rawValue }

    var title: String {
        switch self {
        case .overview: return "概览"
        case .files: return "文件"
        }
    }

    var symbol: String {
        switch self {
        case .overview: return "chart.bar.xaxis"
        case .files: return "folder"
        }
    }
}

enum HostServicesSubTab: String, CaseIterable, Identifiable, Hashable {
    case hostServices
    case containers

    var id: String { rawValue }

    var title: String {
        switch self {
        case .hostServices: return "主机服务"
        case .containers: return "Docker 容器"
        }
    }
}

/// Right-hand workspace switcher when both docked terminal and services inspector are open in wide HostDetail view.
enum HostDetailRightPaneTab: String, CaseIterable, Identifiable, Hashable {
    case terminal
    case services

    var id: String { rawValue }

    var title: String {
        switch self {
        case .terminal: return "终端"
        case .services: return "服务"
        }
    }

    var symbol: String {
        switch self {
        case .terminal: return "apple.terminal"
        case .services: return "server.rack"
        }
    }
}

/// macOS Finder-aligned 3 display modes:
/// - `grid`: Icon grid (⌘1) — supports 2D arrow-key navigation (↑↓←→)
/// - `list`: Detailed columned list with horizontal guide lines & sortable headers (⌘2)
/// - `columns`: Horizontal Miller Columns with centered remaining-space metadata inspector (⌘3)
enum RemoteFilesViewMode: String, CaseIterable, Identifiable, Codable {
    case grid
    case list
    case columns

    var id: String { rawValue }

    var title: String {
        switch self {
        case .grid: return "图标"
        case .list: return "列表"
        case .columns: return "分栏"
        }
    }

    var symbol: String {
        switch self {
        case .grid: return "square.grid.2x2"
        case .list: return "list.bullet"
        case .columns: return "rectangle.split.3x1"
        }
    }

    var shortcutHint: String {
        switch self {
        case .grid: return "⌘1"
        case .list: return "⌘2"
        case .columns: return "⌘3"
        }
    }
}

enum RemoteFileSortField: String, CaseIterable, Identifiable {
    case name
    case permissions
    case owner
    case size
    case modified
    case kind

    var id: String { rawValue }

    var title: String {
        switch self {
        case .name: return "名称"
        case .permissions: return "权限"
        case .owner: return "所有者"
        case .size: return "大小"
        case .modified: return "修改时间"
        case .kind: return "类型"
        }
    }
}

/// Optional customizable columns in List View (`名称` is always visible).
enum RemoteFilesListColumn: String, CaseIterable, Identifiable, Hashable {
    case permissions
    case owner
    case size
    case modified
    case kind

    var id: String { rawValue }

    var title: String {
        switch self {
        case .permissions: return "权限"
        case .owner: return "所有者"
        case .size: return "大小"
        case .modified: return "修改时间"
        case .kind: return "类型"
        }
    }

    var sortField: RemoteFileSortField {
        switch self {
        case .permissions: return .permissions
        case .owner: return .owner
        case .size: return .size
        case .modified: return .modified
        case .kind: return .kind
        }
    }

    var defaultVisible: Bool {
        switch self {
        case .owner: return false
        default: return true
        }
    }

    var defaultWidth: Double {
        switch self {
        case .permissions: return 98
        case .owner: return 110
        case .size: return 88
        case .modified: return 108
        case .kind: return 92
        }
    }

    var minWidth: CGFloat {
        switch self {
        case .permissions: return 76
        case .owner: return 74
        case .size: return 66
        case .modified: return 82
        case .kind: return 68
        }
    }

    var maxWidth: CGFloat {
        switch self {
        case .permissions: return 170
        case .owner: return 220
        case .size: return 160
        case .modified: return 190
        case .kind: return 180
        }
    }

    static let defaultStorageValue: String = allCases
        .filter(\.defaultVisible)
        .map(\.rawValue)
        .joined(separator: ",")

    static func decodeVisible(_ raw: String) -> Set<RemoteFilesListColumn> {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed == "__none__" { return [] }
        let parsed = Set(trimmed.split(separator: ",").compactMap { RemoteFilesListColumn(rawValue: String($0)) })
        return parsed.isEmpty ? Set(allCases.filter(\.defaultVisible)) : parsed
    }

    static func encodeVisible(_ cols: Set<RemoteFilesListColumn>) -> String {
        if cols.isEmpty { return "__none__" }
        return allCases.filter { cols.contains($0) }.map(\.rawValue).joined(separator: ",")
    }
}

enum TransferConflictPolicy: String, CaseIterable, Identifiable, Codable {
    case overwrite
    case skip
    case rename

    var id: String { rawValue }

    var title: String {
        switch self {
        case .overwrite: return "覆盖同名"
        case .skip: return "跳过同名"
        case .rename: return "自动重命名"
        }
    }
}

// MARK: - Daemon Wire Models (1:1 match with `crates/portico-protocol/src/{sftp,transfer}.rs`)
struct WireRemoteFileEntry: Codable, Equatable {
    let name: String
    let path: String
    let is_dir: Bool
    let is_symlink: Bool
    let symlink_target: String?
    let permissions: String
    let mode: UInt32
    let size_bytes: UInt64
    let modified_at: String?
    let owner: String
    let group: String

    func toLocal(hostId: String) -> RemoteFileEntry {
        RemoteFileEntry(
            id: "\(hostId):\(path)",
            name: name,
            path: path,
            isDirectory: is_dir,
            isSymlink: is_symlink,
            permissions: permissions,
            sizeBytes: size_bytes,
            modifiedAt: modified_at.flatMap(parseIso8601Date) ?? Date(timeIntervalSince1970: 0),
            owner: owner,
            group: group,
            symlinkTarget: symlink_target
        )
    }
}

enum SftpMissingPolicy: String, CaseIterable, Identifiable, Codable {
    case ask
    case autoInject
    case fallbackOnly

    var id: String { rawValue }

    var title: String {
        switch self {
        case .ask: return "弹窗询问"
        case .autoInject: return "自动注入"
        case .fallbackOnly: return "仅兼容模式"
        }
    }

    var descriptionText: String {
        switch self {
        case .ask: return "首次检测到缺少 SFTP 时弹窗询问是否注入轻量组件"
        case .autoInject: return "缺少 SFTP 时后台自动注入 ~/.portico/bin/portico-sftp-server"
        case .fallbackOnly: return "不写入远端任何文件，始终使用 Shell 无感降级模式"
        }
    }
}

struct WireSftpListResult: Codable {
    let host_id: String
    let path: String
    let canonical_path: String
    let entries: [WireRemoteFileEntry]
    let fetched_at: String
    let transport_mode: String?
}

struct WireBundledHelperInfo: Codable, Equatable, Identifiable {
    let os: String
    let arch: String
    let size_bytes: UInt64

    var id: String { "\(os)-\(arch)" }
}

struct WireSftpHelperStatus: Codable, Equatable {
    let host_id: String
    let transport_mode: String
    let remote_os: String
    let remote_arch: String
    let helper_installed: Bool
    let bundled_available: Bool
    let bundled_size_bytes: UInt64?
    let remote_path: String
}

struct WireSftpInjectResult: Codable, Equatable {
    let host_id: String
    let remote_path: String
    let arch: String
    let size_bytes: UInt64
    let transport_mode: String
}

struct PendingSftpInjectPrompt: Identifiable, Equatable {
    let id = UUID()
    let host: Host
    let status: WireSftpHelperStatus
}

struct WireSftpStatResult: Codable {
    let host_id: String
    let entry: WireRemoteFileEntry
}

struct WireSftpSearchResult: Codable {
    let host_id: String
    let root: String
    let query: String
    let entries: [WireRemoteFileEntry]
    let truncated: Bool
}

struct WireSftpDirSizeResult: Codable {
    let host_id: String
    let path: String
    let total_bytes: UInt64
    let file_count: UInt64?
}

struct WireSftpArchiveResult: Codable {
    let host_id: String
    let archive_path: String
    let target_dir: String
}

struct WireSftpReadlinkResult: Codable {
    let target: String
    let resolved: String
}

struct WireTransferStatus: Codable, Equatable {
    let state: String
    let message: String?
}

struct WireTransferJob: Codable, Equatable {
    let id: String
    let file_name: String
    let source_label: String
    let target_label: String
    let source_host_id: String?
    let source_path: String
    let target_host_id: String?
    let target_path: String
    let direction: String
    let operation: String
    let mode: String
    let conflict_policy: String
    let total_bytes: UInt64
    let completed_bytes: UInt64
    let speed_bytes_per_sec: Double
    let resumed_from_bytes: UInt64
    let status: WireTransferStatus

    func toLocal() -> FileTransferJob {
        let parsedMode: FileTransferMode = {
            switch mode {
            case "direct_server_to_server": return .directServerToServer
            case "local_stream_relay": return .localStreamRelay
            default: return .sftp
            }
        }()
        let parsedStatus: FileTransferStatus = {
            switch status.state {
            case "queued", "running": return .running
            case "paused": return .paused
            case "completed": return .completed
            case "cancelled": return .cancelled
            default: return .failed(status.message ?? "传输失败")
            }
        }()
        return FileTransferJob(
            id: id,
            fileName: file_name,
            sourceLabel: source_label,
            targetLabel: target_label,
            direction: direction,
            sourceHostId: source_host_id,
            targetHostId: target_host_id,
            targetPath: target_path,
            operation: operation == "move" ? .cut : .copy,
            mode: parsedMode,
            totalBytes: total_bytes,
            completedBytes: completed_bytes,
            speedBytesPerSec: speed_bytes_per_sec,
            resumedFromBytes: resumed_from_bytes,
            status: parsedStatus
        )
    }
}

// MARK: - UI Models
struct RemoteFileEntry: Identifiable, Codable, Equatable, Hashable {
    let id: String
    var name: String
    var path: String
    var isDirectory: Bool
    var isSymlink: Bool = false
    var permissions: String
    var sizeBytes: UInt64
    var modifiedAt: Date
    var owner: String
    var group: String = "-"
    var symlinkTarget: String?

    var isHidden: Bool {
        name.hasPrefix(".")
    }

    var fileExtension: String {
        guard !isDirectory else { return "" }
        return URL(fileURLWithPath: name).pathExtension.lowercased()
    }

    var isExtractableArchive: Bool {
        guard !isDirectory else { return false }
        let lower = name.lowercased()
        return lower.hasSuffix(".tar.gz")
            || lower.hasSuffix(".tgz")
            || lower.hasSuffix(".tar.xz")
            || lower.hasSuffix(".tar.bz2")
            || lower.hasSuffix(".tar")
            || lower.hasSuffix(".zip")
            || lower.hasSuffix(".gz")
    }

    var kindLabel: String {
        if isSymlink || symlinkTarget != nil { return "符号链接" }
        if isDirectory { return "文件夹" }
        switch fileExtension {
        case "yml", "yaml": return "YAML 配置"
        case "json": return "JSON"
        case "toml", "conf", "cfg", "ini", "env": return "配置文件"
        case "sh", "bash", "zsh": return "Shell 脚本"
        case "py": return "Python"
        case "rs": return "Rust 源码"
        case "swift": return "Swift 源码"
        case "log", "err": return "日志"
        case "onnx", "trt", "engine", "pt", "pth", "bin": return "模型 / 二进制"
        case "gz", "tgz", "zip", "tar", "zst": return "归档包"
        case "mcap", "bag", "pgm": return "传感器数据"
        default: return fileExtension.isEmpty ? "文件" : fileExtension.uppercased()
        }
    }

    var symbolName: String {
        if isDirectory { return isSymlink ? "folder.badge.gearshape" : "folder.fill" }
        if isSymlink { return "link" }
        switch fileExtension {
        case "yml", "yaml", "json", "toml", "conf", "cfg", "ini", "env":
            return "doc.text"
        case "sh", "bash", "zsh", "py", "rs", "swift":
            return "chevron.left.forwardslash.chevron.right"
        case "log", "err":
            return "text.alignleft"
        case "gz", "tgz", "zip", "tar", "zst":
            return "archivebox"
        case "onnx", "trt", "engine", "pt", "pth", "bin":
            return "cpu"
        default:
            return "doc"
        }
    }
}

struct ComputedDirSize: Codable, Equatable {
    let totalBytes: UInt64
    let fileCount: UInt64?
}

struct CachedDirectoryListing: Codable {
    let canonicalPath: String
    let entries: [RemoteFileEntry]
    let cachedAt: Date
}

struct PinnedRemotePath: Identifiable, Codable, Equatable, Hashable {
    let id: UUID
    var label: String
    var path: String

    init(id: UUID = UUID(), label: String, path: String) {
        self.id = id
        self.label = label
        self.path = normalizeRemotePath(path)
    }
}

enum FileClipboardOperation: String, Codable, Equatable {
    case copy
    case cut

    var verbLabel: String {
        switch self {
        case .copy: return "复制"
        case .cut: return "剪切"
        }
    }
}

struct FileClipboardPayload: Codable, Equatable {
    let operation: FileClipboardOperation
    let sourceHostId: String
    let sourceHostName: String
    let sourceDir: String
    let entries: [RemoteFileEntry]

    var summaryName: String {
        if entries.count == 1, let first = entries.first {
            return first.name
        }
        return "\(entries.count) 个项目"
    }
}

struct RemoteFileDragPayload: Codable, Equatable {
    static let utType = UTType(exportedAs: "io.portico.remote-file-drag", conformingTo: .json)

    let sourceHostId: String
    let sourceHostName: String
    let sourceDir: String
    let entries: [RemoteFileEntry]
}

enum FileTransferMode: String, Codable, Equatable {
    case sftp
    case directServerToServer
    case localStreamRelay

    var badgeTitle: String {
        switch self {
        case .sftp: return "SFTP"
        case .directServerToServer: return "服务端直连"
        case .localStreamRelay: return "本机流式转发"
        }
    }
}

enum FileTransferStatus: Equatable {
    case running
    case paused
    case completed
    case cancelled
    case failed(String)
}

struct FileTransferJob: Identifiable, Equatable {
    let id: String
    let fileName: String
    let sourceLabel: String
    let targetLabel: String
    let direction: String
    let sourceHostId: String?
    let targetHostId: String?
    let targetPath: String
    let operation: FileClipboardOperation
    let mode: FileTransferMode
    let totalBytes: UInt64
    var completedBytes: UInt64
    var speedBytesPerSec: Double
    var resumedFromBytes: UInt64
    var status: FileTransferStatus

    var progress: Double {
        guard totalBytes > 0 else { return status == .completed ? 1.0 : 0.0 }
        return min(max(Double(completedBytes) / Double(totalBytes), 0), 1)
    }

    var isDownload: Bool { direction == "download" }
}

struct ActiveLocalEditSession: Identifiable, Equatable {
    let id: UUID
    let hostId: String
    let hostName: String
    let remotePath: String
    let fileName: String
    let localFileURL: URL
    var lastSyncedHash: String
    var baselineModifiedAt: Date
    var baselineSizeBytes: UInt64
}

struct RemoteEditConflict: Identifiable, Equatable {
    let id = UUID()
    let session: ActiveLocalEditSession
    let remoteLatestModifiedAt: Date
    let remoteLatestSizeBytes: UInt64
}

enum PosixPermissionCodec {
    static func toOctal(_ symbolic: String) -> String {
        let chars = Array(symbolic)
        guard chars.count >= 10 else { return "644" }
        func digit(r: Character, w: Character, x: Character) -> Int {
            (r == "r" ? 4 : 0) + (w == "w" ? 2 : 0) + (x == "x" || x == "s" || x == "t" ? 1 : 0)
        }
        let u = digit(r: chars[1], w: chars[2], x: chars[3])
        let g = digit(r: chars[4], w: chars[5], x: chars[6])
        let o = digit(r: chars[7], w: chars[8], x: chars[9])
        return "\(u)\(g)\(o)"
    }

    static func toSymbolic(octal: String, isDirectory: Bool) -> String? {
        let digits = octal.trimmingCharacters(in: .whitespacesAndNewlines)
        guard digits.count == 3,
              let u = Int(String(digits.prefix(1))),
              let g = Int(String(digits.dropFirst(1).prefix(1))),
              let o = Int(String(digits.suffix(1))),
              (0...7).contains(u), (0...7).contains(g), (0...7).contains(o)
        else { return nil }
        func triad(_ n: Int) -> String {
            "\((n & 4) != 0 ? "r" : "-")\((n & 2) != 0 ? "w" : "-")\((n & 1) != 0 ? "x" : "-")"
        }
        return "\(isDirectory ? "d" : "-")\(triad(u))\(triad(g))\(triad(o))"
    }
}

func parseIso8601Date(_ raw: String) -> Date? {
    let withFrac = ISO8601DateFormatter()
    withFrac.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
    if let d = withFrac.date(from: raw) { return d }
    let plain = ISO8601DateFormatter()
    plain.formatOptions = [.withInternetDateTime]
    return plain.date(from: raw)
}

func formatFileSize(_ bytes: UInt64, isDirectory: Bool = false) -> String {
    if isDirectory { return "—" }
    let gb = Double(1024 * 1024 * 1024)
    let mb = Double(1024 * 1024)
    let kb = Double(1024)
    let v = Double(bytes)
    if v >= gb {
        return String(format: "%.2f GB", v / gb)
    } else if v >= mb {
        return String(format: "%.1f MB", v / mb)
    } else if v >= kb {
        return String(format: "%.1f KB", v / kb)
    } else {
        return "\(bytes) B"
    }
}

func formatRelativeFileDate(_ date: Date) -> String {
    guard date.timeIntervalSince1970 > 1 else { return "—" }
    let cal = Calendar.current
    let fmt = DateFormatter()
    if cal.isDateInToday(date) {
        fmt.dateFormat = "'今天' HH:mm"
    } else if cal.isDateInYesterday(date) {
        fmt.dateFormat = "'昨天' HH:mm"
    } else {
        fmt.dateFormat = "MM-dd HH:mm"
    }
    return fmt.string(from: date)
}

func normalizeRemotePath(_ raw: String) -> String {
    let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
    guard !trimmed.isEmpty else { return "/" }
    // Normalize Windows drive paths (`C:\Users\alice` or `/C:\Users\alice`) to SFTP form `/C:/Users/alice`.
    let slashNormalized: String = {
        let chars = Array(trimmed)
        let isWinDrive = (chars.count >= 2 && chars[0].isASCII && chars[0].isLetter && chars[1] == ":")
            || (chars.count >= 3 && (chars[0] == "/" || chars[0] == "\\") && chars[1].isASCII && chars[1].isLetter && chars[2] == ":")
        return isWinDrive ? trimmed.replacingOccurrences(of: "\\", with: "/") : trimmed
    }()
    var components: [String] = []
    for part in slashNormalized.split(separator: "/") {
        if part == "." { continue }
        if part == ".." {
            if !components.isEmpty { components.removeLast() }
        } else {
            components.append(String(part))
        }
    }
    return "/" + components.joined(separator: "/")
}

func joinRemotePath(_ dir: String, _ name: String) -> String {
    let base = normalizeRemotePath(dir)
    let clean = name.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
    if base == "/" { return "/\(clean)" }
    return "\(base)/\(clean)"
}

func parentRemotePath(_ path: String) -> String {
    let norm = normalizeRemotePath(path)
    guard norm != "/" else { return "/" }
    let parts = norm.split(separator: "/").dropLast()
    return parts.isEmpty ? "/" : "/" + parts.joined(separator: "/")
}

/// When navigating from a deeper directory (`previousDir`) back up to an ancestor (`targetDir`),
/// returns the immediate child path of `targetDir` along the path to `previousDir` so Finder-style
/// navigation automatically highlights and reveals the folder the user just exited.
func childPathToHighlightWhenReturning(from previousDir: String, to targetDir: String) -> String? {
    let prev = normalizeRemotePath(previousDir)
    let target = normalizeRemotePath(targetDir)
    guard prev != target else { return nil }
    if target == "/" {
        guard let first = prev.split(separator: "/").first else { return nil }
        return "/\(first)"
    }
    let prefix = target + "/"
    guard prev.hasPrefix(prefix) else { return nil }
    let remainder = prev.dropFirst(prefix.count)
    guard let nextSeg = remainder.split(separator: "/").first else { return nil }
    return "\(target)/\(nextSeg)"
}
