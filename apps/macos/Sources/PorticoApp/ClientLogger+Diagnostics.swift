import AppKit
import Darwin
import Foundation

// Static C-accessible crash state for async-signal-safe fatal signal recording.
private var gCrashLogPathCString: UnsafeMutablePointer<CChar>?
private var gPreviousExceptionHandler: (@convention(c) (NSException) -> Void)?
private let gCrashHandlerLock = NSLock()
private var gCrashHandlersInstalled = false

private func writeAllAsyncSignalSafe(_ fd: Int32, _ ptr: UnsafeRawPointer, _ count: Int) {
    var offset = 0
    while offset < count {
        let n = Darwin.write(fd, ptr.advanced(by: offset), count - offset)
        if n <= 0 { break }
        offset += n
    }
}

private func writeLiteralAsyncSignalSafe(_ fd: Int32, _ text: StaticString) {
    text.withUTF8Buffer { buf in
        if let base = buf.baseAddress {
            writeAllAsyncSignalSafe(fd, base, buf.count)
        }
    }
}

private func writeIntAsyncSignalSafe(_ fd: Int32, _ value: Int32) {
    var digits: [UInt8] = Array(repeating: 0, count: 16)
    var idx = digits.count
    var n = Int64(value)
    let neg = n < 0
    if neg { n = -n }
    if n == 0 {
        idx -= 1
        digits[idx] = UInt8(ascii: "0")
    } else {
        while n > 0 && idx > 0 {
            idx -= 1
            digits[idx] = UInt8(ascii: "0") + UInt8(n % 10)
            n /= 10
        }
    }
    if neg && idx > 0 {
        idx -= 1
        digits[idx] = UInt8(ascii: "-")
    }
    digits.withUnsafeBytes { raw in
        if let base = raw.baseAddress {
            writeAllAsyncSignalSafe(fd, base.advanced(by: idx), digits.count - idx)
        }
    }
}

private let porticoSignalCrashHandler: @convention(c) (Int32) -> Void = { sig in
    if let pathPtr = gCrashLogPathCString {
        let fd = Darwin.open(pathPtr, O_WRONLY | O_CREAT | O_APPEND, 0o600)
        if fd >= 0 {
            writeLiteralAsyncSignalSafe(fd, "\n=== PORTICO MACOS FATAL SIGNAL ")
            writeIntAsyncSignalSafe(fd, sig)
            writeLiteralAsyncSignalSafe(fd, " ===\n")
            var frames = [UnsafeMutableRawPointer?](repeating: nil, count: 64)
            let count = frames.withUnsafeMutableBufferPointer { buf -> Int32 in
                guard let base = buf.baseAddress else { return 0 }
                return backtrace(base, Int32(buf.count))
            }
            if count > 0 {
                frames.withUnsafeMutableBufferPointer { buf in
                    if let base = buf.baseAddress {
                        backtrace_symbols_fd(base, count, fd)
                    }
                }
            }
            writeLiteralAsyncSignalSafe(fd, "=== END SIGNAL DUMP ===\n")
            Darwin.close(fd)
        }
    }
    Darwin.signal(sig, SIG_DFL)
    Darwin.raise(sig)
}

private let porticoUncaughtExceptionHandler: @convention(c) (NSException) -> Void = { exception in
    let reason = ClientLogger.sanitize(exception.reason ?? "", maxLength: 1024)
    let symbols = exception.callStackSymbols.prefix(64).joined(separator: "\n")
    let ts = ClientLogger.formatIso8601Utc(Date())
    let payload = """
    \n=== PORTICO MACOS UNCAUGHT NSEXCEPTION [\(ts)] ===
    name: \(exception.name.rawValue)
    reason: \(reason)
    backtrace:
    \(symbols)
    === END NSEXCEPTION ===\n
    """
    if let pathPtr = gCrashLogPathCString, let data = payload.data(using: .utf8) {
        let fd = Darwin.open(pathPtr, O_WRONLY | O_CREAT | O_APPEND, 0o600)
        if fd >= 0 {
            _ = fchmod(fd, 0o600)
            data.withUnsafeBytes { raw in
                if let base = raw.baseAddress {
                    writeAllAsyncSignalSafe(fd, base, data.count)
                }
            }
            Darwin.close(fd)
        }
    }
    ClientLogger.shared.error(
        "crash",
        "nsexception.uncaught",
        detail: "\(exception.name.rawValue): \(reason)",
        errorCode: "nsexception"
    )
    ClientLogger.shared.flush()
    gPreviousExceptionHandler?(exception)
}

extension ClientLogger {
    // MARK: - Crash Handlers

    /// Installs uncaught `NSException` and fatal POSIX signal handlers (`SIGABRT`, `SIGSEGV`,
    /// `SIGBUS`, `SIGILL`, `SIGTRAP`) writing scrubbed crash dumps to `macos-gui-crashes.log`.
    func installCrashHandlers() {
        let fm = FileManager.default
        if !fm.fileExists(atPath: logsDirPath) {
            try? fm.createDirectory(atPath: logsDirPath, withIntermediateDirectories: true)
        }
        chmod(logsDirPath, 0o700)

        let crashPath = self.crashLogPath
        gCrashHandlerLock.withLock {
            if let old = gCrashLogPathCString {
                free(old)
            }
            gCrashLogPathCString = strdup(crashPath)

            guard !gCrashHandlersInstalled else { return }
            gCrashHandlersInstalled = true

            gPreviousExceptionHandler = NSGetUncaughtExceptionHandler()
            NSSetUncaughtExceptionHandler(porticoUncaughtExceptionHandler)

            let fatalSignals: [Int32] = [SIGABRT, SIGSEGV, SIGBUS, SIGILL, SIGTRAP]
            for sig in fatalSignals {
                var action = sigaction()
                action.__sigaction_u.__sa_handler = porticoSignalCrashHandler
                sigemptyset(&action.sa_mask)
                action.sa_flags = SA_RESETHAND | SA_NODEFER
                sigaction(sig, &action, nil)
            }
        }
    }

    // MARK: - Environment Snapshot & Export Metadata

    /// Collects sanitized macOS client environment details for `telemetry.export_diag` `client_env`.
    func collectClientEnvironment() -> [String: Any] {
        let pi = ProcessInfo.processInfo
        let osVer = pi.operatingSystemVersion
        let appVersion = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev"
        let appBuild = Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String ?? "0"
        let bundleId = Bundle.main.bundleIdentifier ?? "io.portico.portico"
        let exePath = Bundle.main.executableURL?.path ?? CommandLine.arguments.first ?? ""
        let launchMode = PorticoLaunchMode.isAgentOnly() ? "agent-only" : "normal"

        if Thread.isMainThread {
            let liveDisplays = Self.snapshotDisplaysOnMainThread()
            if !liveDisplays.isEmpty {
                cachedDisplays = liveDisplays
            }
        }

        return [
            "platform": "macos",
            "os_version": pi.operatingSystemVersionString,
            "os_major": osVer.majorVersion,
            "os_minor": osVer.minorVersion,
            "os_patch": osVer.patchVersion,
            "arch": Self.currentArch(),
            "hw_model": Self.sysctlString("hw.model") ?? "unknown",
            "cpu_count": pi.processorCount,
            "physical_memory_mb": Int(pi.physicalMemory / (1024 * 1024)),
            "app_version": appVersion,
            "app_build": appBuild,
            "bundle_id": bundleId,
            "executable_path": exePath,
            "launch_mode": launchMode,
            "pid": Int(pi.processIdentifier),
            "data_dir": dataDir,
            "displays": cachedDisplays
        ]
    }

    /// Logs a single startup environment snapshot into `macos-gui-YYYY-MM-DD.jsonl`.
    func recordEnvironmentSnapshot() {
        guard markEnvSnapshotRecordedIfNeeded() else { return }
        if Thread.isMainThread {
            cachedDisplays = Self.snapshotDisplaysOnMainThread()
        }
        let env = collectClientEnvironment()
        let displaysDesc = cachedDisplays.map { d -> String in
            let w = d["width"] as? Int ?? 0
            let h = d["height"] as? Int ?? 0
            let scale = d["backing_scale_factor"] as? Double ?? 1.0
            return "\(w)x\(h)@\(String(format: "%.1fx", scale))"
        }.joined(separator: ",")

        let detail = [
            "os=\(env["os_version"] ?? "")",
            "arch=\(env["arch"] ?? "")",
            "model=\(env["hw_model"] ?? "")",
            "app=\(env["app_version"] ?? "dev")(\(env["app_build"] ?? "0"))",
            "mode=\(env["launch_mode"] ?? "normal")",
            "displays=[\(displaysDesc)]",
            "exe=\(env["executable_path"] ?? "")",
            "dataDir=\(dataDir)"
        ].joined(separator: " ")

        info("lifecycle", "app.env_snapshot", detail: detail)
    }

    private static func snapshotDisplaysOnMainThread() -> [[String: Any]] {
        NSScreen.screens.enumerated().map { idx, screen in
            let frame = screen.frame
            return [
                "index": idx,
                "is_main": screen == NSScreen.main,
                "width": Int(frame.width),
                "height": Int(frame.height),
                "backing_scale_factor": Double(screen.backingScaleFactor)
            ]
        }
    }

    private static func currentArch() -> String {
        #if arch(arm64)
        return "arm64"
        #elseif arch(x86_64)
        return "x86_64"
        #else
        return "unknown"
        #endif
    }

    private static func sysctlString(_ name: String) -> String? {
        var size: Int = 0
        guard sysctlbyname(name, nil, &size, nil, 0) == 0, size > 0 else { return nil }
        var buf = [CChar](repeating: 0, count: size)
        guard sysctlbyname(name, &buf, &size, nil, 0) == 0 else { return nil }
        return String(cString: buf)
    }

    // MARK: - Offline Zip Diagnostic Export Fallback

    /// Builds a scrubbed offline diagnostic Zip bundle directly from `<dataDir>/logs/` +
    /// `client_env.json` + optional `user_note.txt` when `porticod` is unreachable.
    func exportOfflineZipFallback(userNote: String? = nil, days: Int = 7) throws -> DiagExportResultModel {
        flush()

        let fm = FileManager.default
        let stagingDir = fm.temporaryDirectory
            .appendingPathComponent("portico-diag-offline-\(UUID().uuidString)", isDirectory: true)
        try fm.createDirectory(at: stagingDir, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: stagingDir) }

        var filesIncluded = 0
        var logEntriesIncluded = 0
        var recentErrorsIncluded = 0

        // 1. Copy & scrub logs from `<dataDir>/logs/` (recent `days` JSONL + crash logs).
        let logsStage = stagingDir.appendingPathComponent("logs", isDirectory: true)
        try fm.createDirectory(at: logsStage, withIntermediateDirectories: true)
        let cutoffKey = Self.utcDateKey(Date().addingTimeInterval(-Double(max(1, days)) * 86_400))

        if let logFiles = try? fm.contentsOfDirectory(atPath: logsDirPath) {
            let decoder = JSONDecoder()
            for name in logFiles.sorted() {
                guard name.hasSuffix(".jsonl") || name.hasSuffix(".log") else { continue }
                if name.hasSuffix(".jsonl"), let datePart = Self.extractDateKey(fromLogName: name), datePart < cutoffKey {
                    continue
                }
                let srcURL = URL(fileURLWithPath: logsDirPath, isDirectory: true).appendingPathComponent(name)
                let dstURL = logsStage.appendingPathComponent(name)
                guard let rawText = try? String(contentsOf: srcURL, encoding: .utf8) else { continue }

                if name.hasSuffix(".jsonl") {
                    var scrubbedLines: [String] = []
                    for line in rawText.split(whereSeparator: \.isNewline) {
                        let lineStr = String(line)
                        if let lineData = lineStr.data(using: .utf8),
                           let entry = try? decoder.decode(TelemetryLogEntryModel.self, from: lineData)
                        {
                            logEntriesIncluded += 1
                            if entry.isError || entry.isWarn {
                                recentErrorsIncluded += 1
                            }
                        }
                        scrubbedLines.append(Self.sanitize(lineStr, maxLength: 8192))
                    }
                    let joined = scrubbedLines.joined(separator: "\n") + (scrubbedLines.isEmpty ? "" : "\n")
                    try joined.write(to: dstURL, atomically: true, encoding: .utf8)
                } else {
                    let scrubbed = Self.sanitize(rawText, maxLength: 256 * 1024)
                    try scrubbed.write(to: dstURL, atomically: true, encoding: .utf8)
                }
                filesIncluded += 1
            }
        }

        // 2. Write `client_env.json`.
        let envDict = collectClientEnvironment()
        if JSONSerialization.isValidJSONObject(envDict),
           let envData = try? JSONSerialization.data(withJSONObject: envDict, options: [.prettyPrinted, .sortedKeys])
        {
            try envData.write(to: stagingDir.appendingPathComponent("client_env.json"), options: .atomic)
            filesIncluded += 1
        }

        // 3. Write optional `user_note.txt`.
        if let rawNote = userNote?.trimmingCharacters(in: .whitespacesAndNewlines), !rawNote.isEmpty {
            let safeNote = Self.sanitize(rawNote, maxLength: 4096)
            try safeNote.write(
                to: stagingDir.appendingPathComponent("user_note.txt"),
                atomically: true,
                encoding: .utf8
            )
            filesIncluded += 1
        }

        // 4. Zip into `<dataDir>/portico-diag-offline-YYYYMMDD-HHMMSS.zip`.
        if !fm.fileExists(atPath: dataDir) {
            try fm.createDirectory(atPath: dataDir, withIntermediateDirectories: true)
        }
        let stamp = Self.compactUtcStamp(Date())
        let outURL = URL(fileURLWithPath: dataDir, isDirectory: true)
            .appendingPathComponent("portico-diag-offline-\(stamp).zip")
        try? fm.removeItem(at: outURL)

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/bin/zip")
        proc.arguments = ["-r", "-q", outURL.path, "."]
        proc.currentDirectoryURL = stagingDir
        let errPipe = Pipe()
        proc.standardOutput = FileHandle.nullDevice
        proc.standardError = errPipe
        try proc.run()
        proc.waitUntilExit()

        guard proc.terminationStatus == 0, fm.fileExists(atPath: outURL.path) else {
            let errText = String(data: errPipe.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
            throw NSError(
                domain: "PorticoClientLogger",
                code: Int(proc.terminationStatus),
                userInfo: [NSLocalizedDescriptionKey: "离线诊断压缩失败: \(Self.sanitize(errText, maxLength: 256))"]
            )
        }

        chmod(outURL.path, 0o600)
        let bytesWritten = ((try? fm.attributesOfItem(atPath: outURL.path)[.size]) as? NSNumber)?.uint64Value ?? 0

        return DiagExportResultModel(
            output_path: outURL.path,
            days_included: days,
            log_entries_included: logEntriesIncluded,
            recent_errors_included: recentErrorsIncluded,
            bytes_written: bytesWritten,
            files_included: filesIncluded,
            format: "zip"
        )
    }

    private static func extractDateKey(fromLogName name: String) -> String? {
        let stem = name.hasSuffix(".jsonl") ? String(name.dropLast(6)) : name
        guard stem.count >= 10 else { return nil }
        let suffix = String(stem.suffix(10))
        let parts = suffix.split(separator: "-")
        guard parts.count == 3, parts[0].count == 4, parts[1].count == 2, parts[2].count == 2 else {
            return nil
        }
        return suffix
    }

    private static func compactUtcStamp(_ date: Date) -> String {
        let fmt = DateFormatter()
        fmt.calendar = Calendar(identifier: .gregorian)
        fmt.locale = Locale(identifier: "en_US_POSIX")
        fmt.timeZone = TimeZone(secondsFromGMT: 0)
        fmt.dateFormat = "yyyyMMdd-HHmmss"
        return fmt.string(from: date)
    }
}
