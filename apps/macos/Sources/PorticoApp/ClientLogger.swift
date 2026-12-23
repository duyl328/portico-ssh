import Darwin
import Foundation

/// Local thread-safe structured JSONL logger for the macOS Portico client.
///
/// Writes directly to `<dataDir>/logs/macos-gui-YYYY-MM-DD.jsonl` on a serial utility queue
/// so diagnostics, lifecycle events, IPC errors, and UI failures are always captured even when
/// `porticod` is offline. All detail strings pass through `ClientLogger.sanitize(_:maxLength:)`
/// before touching disk.
final class ClientLogger {
    static let shared = ClientLogger()

    static let maxDailyBytes: UInt64 = 30 * 1024 * 1024 // 30 MiB/day cap
    static let retentionDays: Int = 14
    static let defaultMaxDetailLength: Int = 4096
    static let filePrefix = "macos-gui-"
    static let fileSuffix = ".jsonl"
    static let crashLogFileName = "macos-gui-crashes.log"

    let queue = DispatchQueue(label: "io.portico.client-logger", qos: .utility)
    private let stateLock = NSLock()
    private var _dataDir: String
    private var _hasRecordedEnvSnapshot = false
    private var _cachedDisplays: [[String: Any]] = []

    // Accessed only on `queue`.
    private var lastPrunedDateKey: String?

    var dataDir: String {
        stateLock.withLock { _dataDir }
    }

    var logsDirPath: String {
        URL(fileURLWithPath: dataDir, isDirectory: true)
            .appendingPathComponent("logs", isDirectory: true)
            .path
    }

    var crashLogPath: String {
        URL(fileURLWithPath: logsDirPath, isDirectory: true)
            .appendingPathComponent(Self.crashLogFileName)
            .path
    }

    var cachedDisplays: [[String: Any]] {
        get { stateLock.withLock { _cachedDisplays } }
        set { stateLock.withLock { _cachedDisplays = newValue } }
    }

    init(dataDir: String? = nil) {
        self._dataDir = dataDir ?? Self.defaultDataDir()
    }

    static func defaultDataDir() -> String {
        let env = ProcessInfo.processInfo.environment
        if let custom = env["PORTICO_DATA_DIR"], !custom.isEmpty {
            return custom
        }
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        return "\(home)/Library/Application Support/io.portico.portico"
    }

    func configure(dataDir: String) {
        let trimmed = dataDir.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        stateLock.withLock {
            self._dataDir = trimmed
        }
        queue.async { [weak self] in
            guard let self else { return }
            self.ensureLogsDirectoryLocked()
            self.pruneOldLogsLocked(now: Date())
        }
    }

    func markEnvSnapshotRecordedIfNeeded() -> Bool {
        stateLock.withLock {
            if _hasRecordedEnvSnapshot { return false }
            _hasRecordedEnvSnapshot = true
            return true
        }
    }

    // MARK: - Logging API

    func log(
        level: String,
        category: String,
        event: String,
        detail: String? = nil,
        host: String? = nil,
        durationMs: UInt64? = nil,
        errorCode: String? = nil,
        timestamp: Date = Date()
    ) {
        let normalizedLevel = Self.normalizeLevel(level)
        let sanitizedDetail = detail.flatMap { raw -> String? in
            let cleaned = Self.sanitize(raw, maxLength: Self.defaultMaxDetailLength)
            return cleaned.isEmpty ? nil : cleaned
        }
        let sanitizedHost = host.flatMap { raw -> String? in
            let cleaned = Self.sanitize(raw, maxLength: 256)
            return cleaned.isEmpty ? nil : cleaned
        }
        let sanitizedErrCode = errorCode.flatMap { raw -> String? in
            let cleaned = Self.sanitize(raw, maxLength: 128)
            return cleaned.isEmpty ? nil : cleaned
        }

        queue.async { [weak self] in
            guard let self else { return }
            let ts = Self.formatIso8601Utc(timestamp)
            let entry = TelemetryLogEntryModel(
                ts: ts,
                level: normalizedLevel,
                category: category,
                event: event,
                duration_ms: durationMs,
                host: sanitizedHost,
                source: "macos-app",
                error_code: sanitizedErrCode,
                detail: sanitizedDetail
            )
            self.writeEntryLocked(entry, date: timestamp)
        }
    }

    func debug(_ category: String, _ event: String, detail: String? = nil, host: String? = nil, durationMs: UInt64? = nil) {
        log(level: "debug", category: category, event: event, detail: detail, host: host, durationMs: durationMs)
    }

    func info(_ category: String, _ event: String, detail: String? = nil, host: String? = nil, durationMs: UInt64? = nil) {
        log(level: "info", category: category, event: event, detail: detail, host: host, durationMs: durationMs)
    }

    func warn(_ category: String, _ event: String, detail: String? = nil, host: String? = nil, durationMs: UInt64? = nil, errorCode: String? = nil) {
        log(level: "warn", category: category, event: event, detail: detail, host: host, durationMs: durationMs, errorCode: errorCode)
    }

    func error(_ category: String, _ event: String, detail: String? = nil, host: String? = nil, durationMs: UInt64? = nil, errorCode: String? = nil) {
        log(level: "error", category: category, event: event, detail: detail, host: host, durationMs: durationMs, errorCode: errorCode)
    }

    /// Blocks until all queued log writes have been persisted to disk.
    func flush() {
        queue.sync {}
    }

    // MARK: - Reading Recent Local Logs

    /// Reads today + yesterday `macos-gui-YYYY-MM-DD.jsonl` entries, sorted newest-first.
    func readRecentLocalLogs(limit: Int = 200, now: Date = Date()) -> [TelemetryLogEntryModel] {
        guard limit > 0 else { return [] }
        flush()

        let todayKey = Self.utcDateKey(now)
        let yesterdayDate = now.addingTimeInterval(-86_400)
        let yesterdayKey = Self.utcDateKey(yesterdayDate)
        let candidateFiles = [
            logFileURL(forDateKey: yesterdayKey),
            logFileURL(forDateKey: todayKey)
        ]

        let decoder = JSONDecoder()
        var entries: [TelemetryLogEntryModel] = []
        for fileURL in candidateFiles {
            guard let data = try? Data(contentsOf: fileURL),
                  let text = String(data: data, encoding: .utf8)
            else { continue }
            for line in text.split(whereSeparator: \.isNewline) {
                guard !line.isEmpty,
                      let lineData = line.data(using: .utf8),
                      let entry = try? decoder.decode(TelemetryLogEntryModel.self, from: lineData)
                else { continue }
                entries.append(entry)
            }
        }

        entries.sort { $0.ts > $1.ts }
        if entries.count > limit {
            return Array(entries.prefix(limit))
        }
        return entries
    }

    // MARK: - Centralized Secret Scrubber

    private static let compiledRedactionRules: [(regex: NSRegularExpression, template: String)] = {
        let specs: [(String, String)] = [
            // Full PEM private key blocks (and truncated/unclosed PEM blocks)
            (
                #"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----"#,
                "[REDACTED_PRIVATE_KEY]"
            ),
            (
                #"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*$"#,
                "[REDACTED_PRIVATE_KEY]"
            ),
            // Bearer authorization tokens
            (
                #"(?i)\bBearer\s+[A-Za-z0-9\-._~+/]+=*"#,
                "Bearer [REDACTED]"
            ),
            // OpenSSH key material (ed25519 / rsa / ecdsa / dss / sk)
            (
                #"(?:ssh-(?:ed25519|rsa|dss)|ecdsa-sha2-nistp(?:256|384|521)|sk-ssh-ed25519@openssh\.com)\s+[A-Za-z0-9+/=]{16,}(?:\s+\S+)?"#,
                "[REDACTED_SSH_KEY]"
            ),
            // JSON quoted sensitive fields: "password": "value"
            (
                #"(?i)("(?:sudo_password|askpass_token|private_key_pem|private_key|passphrase|password|passwd|api_key|apikey|access_token|refresh_token|auth_token|device_key|master_key|secret|token|totp|otp)"\s*:\s*)"(?:\\.|[^"\\])*""#,
                #"$1"[REDACTED]""#
            ),
            // JSON unquoted/numeric sensitive fields: "otp": 123456
            (
                #"(?i)("(?:sudo_password|askpass_token|private_key_pem|private_key|passphrase|password|passwd|api_key|apikey|access_token|refresh_token|auth_token|device_key|master_key|secret|token|totp|otp)"\s*:\s*)(?![\[\{"])([^,\s\}\]]+)"#,
                #"$1"[REDACTED]""#
            ),
            // Quoted key=value or key: value pairs
            (
                #"(?i)\b(sudo_password|askpass_token|private_key_pem|private_key|passphrase|password|passwd|api_key|apikey|access_token|refresh_token|auth_token|device_key|master_key|secret|token|totp|otp)(\s*[:=]\s*)(?:"[^"]*"|'[^']*')"#,
                "$1$2[REDACTED]"
            ),
            // Unquoted key=value or key: value pairs (skip already-redacted placeholders and JSON quotes)
            (
                #"(?i)\b(sudo_password|askpass_token|private_key_pem|private_key|passphrase|password|passwd|api_key|apikey|access_token|refresh_token|auth_token|device_key|master_key|secret|token|totp|otp)(\s*[:=]\s*)(?!\[REDACTED\])([^\s,;&\}\]"']+)"#,
                "$1$2[REDACTED]"
            )
        ]
        return specs.compactMap { pattern, template in
            guard let regex = try? NSRegularExpression(pattern: pattern, options: []) else { return nil }
            return (regex, template)
        }
    }()

    /// Scrubs private keys, passwords, passphrases, OTP/TOTP codes, tokens, and SSH key material,
    /// then safely truncates on Unicode Character boundaries to `maxLength`.
    static func sanitize(_ raw: String, maxLength: Int = defaultMaxDetailLength) -> String {
        guard !raw.isEmpty else { return "" }
        var text = raw.replacingOccurrences(of: "\r\n", with: "\n")
            .replacingOccurrences(of: "\r", with: "\n")

        for rule in compiledRedactionRules {
            let range = NSRange(text.startIndex..., in: text)
            text = rule.regex.stringByReplacingMatches(
                in: text,
                options: [],
                range: range,
                withTemplate: rule.template
            )
        }

        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard maxLength > 0, trimmed.count > maxLength else {
            return trimmed
        }
        if maxLength <= 1 {
            return String(trimmed.prefix(maxLength))
        }
        return String(trimmed.prefix(maxLength - 1)) + "…"
    }

    // MARK: - File I/O Helpers (Serial Queue)

    func logFileURL(forDateKey dateKey: String) -> URL {
        URL(fileURLWithPath: logsDirPath, isDirectory: true)
            .appendingPathComponent("\(Self.filePrefix)\(dateKey)\(Self.fileSuffix)")
    }

    private func ensureLogsDirectoryLocked() {
        let dir = logsDirPath
        let fm = FileManager.default
        if !fm.fileExists(atPath: dir) {
            try? fm.createDirectory(atPath: dir, withIntermediateDirectories: true)
        }
        chmod(dir, 0o700)
    }

    private func writeEntryLocked(_ entry: TelemetryLogEntryModel, date: Date) {
        ensureLogsDirectoryLocked()
        let dateKey = Self.utcDateKey(date)
        if lastPrunedDateKey != dateKey {
            pruneOldLogsLocked(now: date)
            lastPrunedDateKey = dateKey
        }

        let fileURL = logFileURL(forDateKey: dateKey)
        let path = fileURL.path
        let fm = FileManager.default

        if let attrs = try? fm.attributesOfItem(atPath: path),
           let size = attrs[.size] as? NSNumber,
           size.uint64Value >= Self.maxDailyBytes
        {
            return
        }

        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        guard var lineData = try? encoder.encode(entry) else { return }
        lineData.append(0x0A)

        let fd = open(path, O_WRONLY | O_CREAT | O_APPEND, 0o600)
        guard fd >= 0 else { return }
        defer { close(fd) }
        _ = fchmod(fd, 0o600)

        lineData.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress else { return }
            var writtenTotal = 0
            while writtenTotal < lineData.count {
                let n = write(fd, base.advanced(by: writtenTotal), lineData.count - writtenTotal)
                if n <= 0 { break }
                writtenTotal += n
            }
        }
    }

    func pruneOldLogsLocked(now: Date) {
        let fm = FileManager.default
        guard let names = try? fm.contentsOfDirectory(atPath: logsDirPath) else { return }
        let cutoff = now.addingTimeInterval(-Double(Self.retentionDays) * 86_400)
        let cutoffKey = Self.utcDateKey(cutoff)

        for name in names {
            guard name.hasPrefix(Self.filePrefix), name.hasSuffix(Self.fileSuffix) else { continue }
            let startIdx = name.index(name.startIndex, offsetBy: Self.filePrefix.count)
            let endIdx = name.index(name.endIndex, offsetBy: -Self.fileSuffix.count)
            guard startIdx < endIdx else { continue }
            let dateKey = String(name[startIdx..<endIdx])
            guard dateKey.count == 10, dateKey < cutoffKey else { continue }
            let fullPath = URL(fileURLWithPath: logsDirPath, isDirectory: true)
                .appendingPathComponent(name)
                .path
            try? fm.removeItem(atPath: fullPath)
        }
    }

    // MARK: - Formatting Helpers

    private static func normalizeLevel(_ raw: String) -> String {
        switch raw.lowercased() {
        case "debug", "info", "warn", "error":
            return raw.lowercased()
        case "warning":
            return "warn"
        default:
            return "info"
        }
    }

    static func utcDateKey(_ date: Date) -> String {
        let fmt = DateFormatter()
        fmt.calendar = Calendar(identifier: .gregorian)
        fmt.locale = Locale(identifier: "en_US_POSIX")
        fmt.timeZone = TimeZone(secondsFromGMT: 0)
        fmt.dateFormat = "yyyy-MM-dd"
        return fmt.string(from: date)
    }

    static func formatIso8601Utc(_ date: Date) -> String {
        let fmt = ISO8601DateFormatter()
        fmt.timeZone = TimeZone(secondsFromGMT: 0)
        fmt.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return fmt.string(from: date)
    }
}
