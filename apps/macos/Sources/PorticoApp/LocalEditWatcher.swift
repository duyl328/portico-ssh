import AppKit
import CryptoKit
import Darwin
import Foundation
import UniformTypeIdentifiers

struct LocalAppOption: Identifiable, Equatable {
    let url: URL
    let name: String
    var id: String { url.path }
}

/// Discovers installed macOS apps capable of opening a remote file locally and persists
/// optional per-extension preferred apps (e.g. `.sh` -> VS Code / Cursor / Zed).
final class LocalOpenWithRegistry {
    static let shared = LocalOpenWithRegistry()
    private let defaultsKey = "portico.files.openWithDefaults"
    private let defaults: UserDefaults

    init(defaults: UserDefaults = .standard) {
        self.defaults = defaults
    }

    static func extensionKey(forFileName name: String) -> String {
        let ext = (name as NSString).pathExtension.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return ext.isEmpty ? "__noext__" : ext
    }

    func preferredAppURL(forFileName name: String) -> URL? {
        let map = defaults.dictionary(forKey: defaultsKey) as? [String: String] ?? [:]
        guard let path = map[Self.extensionKey(forFileName: name)],
              FileManager.default.fileExists(atPath: path)
        else {
            return nil
        }
        return URL(fileURLWithPath: path)
    }

    func preferredAppName(forFileName name: String) -> String? {
        preferredAppURL(forFileName: name).map(Self.displayName(for:))
    }

    func setPreferredApp(_ appURL: URL?, forFileName name: String) {
        var map = defaults.dictionary(forKey: defaultsKey) as? [String: String] ?? [:]
        let key = Self.extensionKey(forFileName: name)
        if let appURL {
            map[key] = appURL.path
        } else {
            map.removeValue(forKey: key)
        }
        defaults.set(map, forKey: defaultsKey)
    }

    static func displayName(for appURL: URL) -> String {
        if let bundle = Bundle(url: appURL),
           let display = (bundle.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String)
            ?? (bundle.object(forInfoDictionaryKey: "CFBundleName") as? String),
           !display.isEmpty
        {
            return display
        }
        return appURL.deletingPathExtension().lastPathComponent
    }

    /// Returns installed macOS applications suitable for opening this file, with any user-pinned
    /// app first, followed by system handlers and installed developer editors.
    func candidateApps(forFileName name: String, limit: Int = 8) -> [LocalAppOption] {
        var seen = Set<String>()
        var result: [LocalAppOption] = []

        func appendIfValid(_ url: URL) {
            let std = url.standardizedFileURL
            guard std.pathExtension.lowercased() == "app",
                  FileManager.default.fileExists(atPath: std.path),
                  !seen.contains(std.path)
            else { return }
            seen.insert(std.path)
            result.append(LocalAppOption(url: std, name: Self.displayName(for: std)))
        }

        if let preferred = preferredAppURL(forFileName: name) {
            appendIfValid(preferred)
        }

        let ext = (name as NSString).pathExtension.lowercased()
        let contentType = UTType(filenameExtension: ext) ?? .plainText
        for appURL in NSWorkspace.shared.urlsForApplications(toOpen: contentType) {
            appendIfValid(appURL)
        }

        let commonEditorPaths = [
            "/Applications/Visual Studio Code.app",
            "/Applications/Cursor.app",
            "/Applications/Zed.app",
            "/Applications/Sublime Text.app",
            "/Applications/CotEditor.app",
            "/Applications/Nova.app",
            "/Applications/WebStorm.app",
            "/Applications/IntelliJ IDEA.app",
            "/System/Applications/TextEdit.app",
            "/Applications/Xcode.app"
        ]
        for path in commonEditorPaths {
            appendIfValid(URL(fileURLWithPath: path))
        }

        return Array(result.prefix(limit))
    }

    @MainActor
    static func pickApplicationPanel() -> URL? {
        let panel = NSOpenPanel()
        panel.title = "选择用于打开远程文件的本机应用"
        panel.prompt = "选择应用"
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        panel.allowedContentTypes = [.applicationBundle]
        panel.directoryURL = URL(fileURLWithPath: "/Applications", isDirectory: true)
        return panel.runModal() == .OK ? panel.url : nil
    }
}

/// Watches the parent folder of a locally opened remote file so both in-place writes and
/// atomic rename-replace saves (VS Code, Vim, TextEdit, Zed) reliably trigger debounced syncs.
final class LocalFileEditWatcher {
    private var source: DispatchSourceFileSystemObject?
    private var fd: Int32 = -1
    private var debounceWork: DispatchWorkItem?
    private let queue = DispatchQueue(label: "io.portico.local-edit-watcher", qos: .utility)

    init(directoryURL: URL, onChange: @escaping @Sendable () -> Void) {
        let dirFd = open(directoryURL.path, O_EVTONLY)
        guard dirFd >= 0 else {
            let errNum = errno
            ClientLogger.shared.error(
                "watcher",
                "fs_watcher.open_failed",
                detail: "dir=\(directoryURL.lastPathComponent) errno=\(errNum)",
                errorCode: "errno_\(errNum)"
            )
            return
        }
        self.fd = dirFd

        let src = DispatchSource.makeFileSystemObjectSource(
            fileDescriptor: dirFd,
            eventMask: [.write, .rename, .extend, .attrib],
            queue: queue
        )
        src.setEventHandler { [weak self] in
            guard let self else { return }
            self.debounceWork?.cancel()
            let work = DispatchWorkItem {
                onChange()
            }
            self.debounceWork = work
            self.queue.asyncAfter(deadline: .now() + 0.45, execute: work)
        }
        src.setCancelHandler {
            close(dirFd)
        }
        self.source = src
        src.resume()
    }

    func stop() {
        debounceWork?.cancel()
        debounceWork = nil
        if let src = source {
            source = nil
            src.cancel()
        } else if fd >= 0 {
            close(fd)
            fd = -1
        }
    }

    deinit {
        stop()
    }

    static func sha256Hex(of url: URL) -> String? {
        guard let data = try? Data(contentsOf: url) else { return nil }
        let digest = SHA256.hash(data: data)
        return digest.map { String(format: "%02x", $0) }.joined()
    }
}
