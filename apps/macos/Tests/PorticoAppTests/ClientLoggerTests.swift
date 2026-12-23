import Foundation
import XCTest
@testable import PorticoApp

final class ClientLoggerTests: XCTestCase {
    private var tempDir: URL!

    override func setUpWithError() throws {
        try super.setUpWithError()
        tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("portico-client-logger-tests-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        if let tempDir {
            try? FileManager.default.removeItem(at: tempDir)
        }
        try super.tearDownWithError()
    }

    // MARK: - 1. Secret Sanitization & UTF-8 Truncation Safety

    func testSanitizeRedactsPrivateKeysPasswordsTokensOtpAndSshMaterial() {
        let pem = """
        failed loading key:
        -----BEGIN OPENSSH PRIVATE KEY-----
        b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAAAMwAAAAtzc2gtZW
        QyNTUxOQAAACBSECRETKEYMATERIAL1234567890
        -----END OPENSSH PRIVATE KEY-----
        afterwards
        """
        let scrubbedPem = ClientLogger.sanitize(pem)
        XCTAssertTrue(scrubbedPem.contains("[REDACTED_PRIVATE_KEY]"))
        XCTAssertFalse(scrubbedPem.contains("SECRETKEYMATERIAL"))
        XCTAssertFalse(scrubbedPem.contains("BEGIN OPENSSH PRIVATE KEY"))

        let unclosedPem = "leak -----BEGIN RSA PRIVATE KEY-----\nMIIEpAIBAAKCAQEAsupersecretdata"
        let scrubbedUnclosed = ClientLogger.sanitize(unclosedPem)
        XCTAssertTrue(scrubbedUnclosed.contains("[REDACTED_PRIVATE_KEY]"))
        XCTAssertFalse(scrubbedUnclosed.contains("supersecretdata"))

        let kv = #"password=hunter2 passwd: "s3cr3t pass" passphrase='vault phrase' sudo_password=rootpw123 otp=482910 totp: 994422 api_key=ak_live_98765 secret=topsecret token=tok_xyz"#
        let scrubbedKv = ClientLogger.sanitize(kv)
        for forbidden in ["hunter2", "s3cr3t pass", "vault phrase", "rootpw123", "482910", "994422", "ak_live_98765", "topsecret", "tok_xyz"] {
            XCTAssertFalse(scrubbedKv.contains(forbidden), "Expected '\(forbidden)' to be redacted in: \(scrubbedKv)")
        }

        let jsonLine = #"{"password":"my-pw","sudo_password":"sudo-pw","otp":482910,"host":"prod-01"}"#
        let scrubbedJson = ClientLogger.sanitize(jsonLine)
        XCTAssertFalse(scrubbedJson.contains("my-pw"))
        XCTAssertFalse(scrubbedJson.contains("sudo-pw"))
        XCTAssertFalse(scrubbedJson.contains("482910"))
        XCTAssertTrue(scrubbedJson.contains(#""host":"prod-01""#))

        let bearer = "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig failed"
        let scrubbedBearer = ClientLogger.sanitize(bearer)
        XCTAssertTrue(scrubbedBearer.contains("Bearer [REDACTED]"))
        XCTAssertFalse(scrubbedBearer.contains("eyJhbGci"))

        let sshKey = "identity ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExampleKeyMaterial1234567890 user@host and ssh-rsa AAAAB3NzaC1yc2EAAAADAQABAAABAQExampleRsaMaterial1234567890"
        let scrubbedSsh = ClientLogger.sanitize(sshKey)
        XCTAssertFalse(scrubbedSsh.contains("AAAAC3Nza"))
        XCTAssertFalse(scrubbedSsh.contains("AAAAB3Nza"))
        XCTAssertTrue(scrubbedSsh.contains("[REDACTED_SSH_KEY]"))

        // Idempotency check: re-sanitizing does not corrupt `[REDACTED]` markers.
        XCTAssertEqual(ClientLogger.sanitize(scrubbedKv), scrubbedKv)
    }

    func testSanitizeChineseUtf8TruncationSafety() {
        let chinese = String(repeating: "中文日志诊断消息测试🚀", count: 40) // 400+ multi-byte chars
        let truncated = ClientLogger.sanitize(chinese, maxLength: 32)
        XCTAssertEqual(truncated.count, 32)
        XCTAssertTrue(truncated.hasSuffix("…"))
        XCTAssertNotNil(truncated.data(using: .utf8))
        XCTAssertEqual(String(data: truncated.data(using: .utf8)!, encoding: .utf8), truncated)
    }

    // MARK: - 2. JSONL Write, File Perms, Readback & 14-Day Prune

    func testJsonlWriteReadbackScrubbingPermsAndRetentionPrune() throws {
        let logger = ClientLogger(dataDir: tempDir.path)
        let now = Date()
        let yesterday = now.addingTimeInterval(-86_400)
        let staleDate = now.addingTimeInterval(-20 * 86_400)

        // Seed an expired 20-day-old file that should be auto-pruned on write.
        let logsDir = URL(fileURLWithPath: logger.logsDirPath, isDirectory: true)
        try FileManager.default.createDirectory(at: logsDir, withIntermediateDirectories: true)
        let staleURL = logger.logFileURL(forDateKey: ClientLogger.utcDateKey(staleDate))
        try #"{"ts":"2020-01-01T00:00:00Z","level":"info","category":"old","event":"stale"}"#
            .appending("\n")
            .write(to: staleURL, atomically: true, encoding: .utf8)

        logger.log(
            level: "info",
            category: "lifecycle",
            event: "app.launch",
            detail: "mode=normal",
            timestamp: yesterday
        )
        logger.log(
            level: "error",
            category: "auth",
            event: "password_auth.failed",
            detail: "password=super-secret-pw otp=778899 host=prod-01",
            host: "prod-01",
            durationMs: 1250,
            errorCode: "auth_failed",
            timestamp: now
        )
        logger.flush()

        // Verify stale log pruned
        XCTAssertFalse(FileManager.default.fileExists(atPath: staleURL.path))

        // Verify 0600 permissions on today's JSONL file
        let todayURL = logger.logFileURL(forDateKey: ClientLogger.utcDateKey(now))
        let attrs = try FileManager.default.attributesOfItem(atPath: todayURL.path)
        let perms = (attrs[.posixPermissions] as? NSNumber)?.intValue
        XCTAssertEqual(perms, 0o600)

        // Verify raw file on disk contains zero secrets
        let diskContent = try String(contentsOf: todayURL, encoding: .utf8)
        XCTAssertFalse(diskContent.contains("super-secret-pw"))
        XCTAssertFalse(diskContent.contains("778899"))

        // Verify readRecentLocalLogs reads today + yesterday sorted newest-first
        let readBack = logger.readRecentLocalLogs(limit: 20, now: now)
        XCTAssertEqual(readBack.count, 2)
        XCTAssertEqual(readBack[0].event, "password_auth.failed")
        XCTAssertEqual(readBack[0].host, "prod-01")
        XCTAssertEqual(readBack[0].duration_ms, 1250)
        XCTAssertEqual(readBack[0].source, "macos-app")
        XCTAssertEqual(readBack[0].error_code, "auth_failed")
        XCTAssertEqual(readBack[1].event, "app.launch")
    }

    // MARK: - 3. Offline Zip Fallback Export

    func testOfflineZipFallbackBundlesScrubbedLogsEnvAndUserNote() throws {
        let logger = ClientLogger(dataDir: tempDir.path)
        logger.info("lifecycle", "app.launch", detail: "mode=normal")
        logger.error("ipc", "rpc.error", detail: "method=host.list token=leak_me_123", errorCode: "connect_failed")
        logger.flush()

        let result = try logger.exportOfflineZipFallback(
            userNote: "连接 5090 超时 password=my_note_secret",
            days: 7
        )

        XCTAssertEqual(result.format, "zip")
        XCTAssertTrue(result.output_path.hasSuffix(".zip"))
        XCTAssertTrue(FileManager.default.fileExists(atPath: result.output_path))
        XCTAssertGreaterThan(result.bytes_written, 0)
        XCTAssertGreaterThanOrEqual(result.files_included ?? 0, 3)
        XCTAssertGreaterThanOrEqual(result.log_entries_included, 2)
        XCTAssertGreaterThanOrEqual(result.recent_errors_included ?? 0, 1)

        // Extract zip into temp folder to verify contents & scrubbing
        let extractDir = tempDir.appendingPathComponent("extracted", isDirectory: true)
        try FileManager.default.createDirectory(at: extractDir, withIntermediateDirectories: true)
        let unzip = Process()
        unzip.executableURL = URL(fileURLWithPath: "/usr/bin/unzip")
        unzip.arguments = ["-q", result.output_path, "-d", extractDir.path]
        try unzip.run()
        unzip.waitUntilExit()
        XCTAssertEqual(unzip.terminationStatus, 0)

        let envJsonURL = extractDir.appendingPathComponent("client_env.json")
        XCTAssertTrue(FileManager.default.fileExists(atPath: envJsonURL.path))
        let envData = try Data(contentsOf: envJsonURL)
        let envObj = try XCTUnwrap(JSONSerialization.jsonObject(with: envData) as? [String: Any])
        XCTAssertEqual(envObj["platform"] as? String, "macos")

        let noteURL = extractDir.appendingPathComponent("user_note.txt")
        let noteText = try String(contentsOf: noteURL, encoding: .utf8)
        XCTAssertTrue(noteText.contains("连接 5090 超时"))
        XCTAssertFalse(noteText.contains("my_note_secret"))

        let todayKey = ClientLogger.utcDateKey(Date())
        let bundledLogURL = extractDir
            .appendingPathComponent("logs", isDirectory: true)
            .appendingPathComponent("macos-gui-\(todayKey).jsonl")
        XCTAssertTrue(FileManager.default.fileExists(atPath: bundledLogURL.path))
        let bundledLogText = try String(contentsOf: bundledLogURL, encoding: .utf8)
        XCTAssertFalse(bundledLogText.contains("leak_me_123"))
    }

    // MARK: - 4. Merged Log Deduplication & Backward-Compatible Model Decoding

    @MainActor
    func testMergeDiagnosticLogsDeduplicatesDaemonClientEchoAndSortsNewestFirst() {
        let localGui = TelemetryLogEntryModel(
            ts: "2026-12-23T06:50:10.100Z",
            level: "error",
            category: "ui",
            event: "app.error_alert",
            duration_ms: nil,
            host: nil,
            source: "macos-app",
            error_code: "ui_error",
            detail: "connection timeout"
        )
        let daemonEcho = TelemetryLogEntryModel(
            ts: "2026-12-23T06:50:10.250Z",
            level: "error",
            category: "client",
            event: "app.error_alert",
            duration_ms: nil,
            host: nil,
            source: "macos-app",
            error_code: "client_error",
            detail: "connection timeout"
        )
        let daemonRpc = TelemetryLogEntryModel(
            ts: "2026-12-23T06:50:11.000Z",
            level: "warn",
            category: "rpc",
            event: "host.snapshot",
            duration_ms: 1450,
            host: "5090",
            source: "porticod",
            error_code: nil,
            detail: "slow probe"
        )

        let merged = AppStore.mergeDiagnosticLogs(
            daemonLogs: [daemonEcho, daemonRpc],
            localLogs: [localGui],
            level: nil,
            limit: 200
        )

        XCTAssertEqual(merged.count, 2)
        XCTAssertEqual(merged[0].event, "host.snapshot")
        XCTAssertEqual(merged[1].event, "app.error_alert")
        XCTAssertEqual(merged[1].category, "ui")
    }

    func testDiagExportResultModelDecodesZipMetadata() throws {
        let data = """
        {
          "output_path": "/tmp/portico-diag-20261223.zip",
          "days_included": 7,
          "log_entries_included": 120,
          "recent_errors_included": 4,
          "bytes_written": 54321,
          "files_included": 6,
          "format": "zip"
        }
        """.data(using: .utf8)!
        let decoded = try JSONDecoder().decode(DiagExportResultModel.self, from: data)
        XCTAssertEqual(decoded.files_included, 6)
        XCTAssertEqual(decoded.format, "zip")
    }
}
