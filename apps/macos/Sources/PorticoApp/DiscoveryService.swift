import Foundation

struct OnePasswordSshItem: Identifiable, Equatable, Codable {
    struct VaultRef: Equatable, Codable {
        let id: String
        let name: String
    }

    let id: String
    let title: String
    let vault: VaultRef?
    let updated_at: String?
}

struct ExportedOnePasswordKey {
    let title: String
    let privateKeyPem: String
    let publicKey: String?
}

struct LocalDiscoveryReport: Equatable {
    var sshConfigPath: String
    var sshConfigExists: Bool
    var sshConfigHostCount: Int
    var onePasswordAppInstalled: Bool
    var onePasswordCliPath: String?
    var homebrewPath: String?

    static let empty = LocalDiscoveryReport(
        sshConfigPath: "",
        sshConfigExists: false,
        sshConfigHostCount: 0,
        onePasswordAppInstalled: false,
        onePasswordCliPath: nil,
        homebrewPath: nil
    )
}

enum DiscoveryError: LocalizedError {
    case opNotInstalled
    case opCommandFailed(String)
    case emptyPrivateKey

    var errorDescription: String? {
        switch self {
        case .opNotInstalled:
            return "未检测到 1Password CLI（op）"
        case .opCommandFailed(let msg):
            return msg
        case .emptyPrivateKey:
            return "未能从该 1Password 条目中读取到有效私钥"
        }
    }
}

enum EnvironmentDiscovery {
    static func scan() -> LocalDiscoveryReport {
        let fm = FileManager.default
        let home = fm.homeDirectoryForCurrentUser.path
        let sshPath = "\(home)/.ssh/config"
        let sshExists = fm.fileExists(atPath: sshPath)
        let hostCount = sshExists ? countStaticSshHosts(at: sshPath) : 0
        let appInstalled = fm.fileExists(atPath: "/Applications/1Password.app")
        let cliPath = locateOnePasswordCli()
        let brewPath = locateHomebrew()

        return LocalDiscoveryReport(
            sshConfigPath: sshPath,
            sshConfigExists: sshExists,
            sshConfigHostCount: hostCount,
            onePasswordAppInstalled: appInstalled,
            onePasswordCliPath: cliPath,
            homebrewPath: brewPath
        )
    }

    static func locateHomebrew() -> String? {
        locateExecutable(named: "brew", candidates: [
            "/opt/homebrew/bin/brew",
            "/usr/local/bin/brew"
        ])
    }

    static func locateOnePasswordCli() -> String? {
        locateExecutable(named: "op", candidates: [
            "/opt/homebrew/bin/op",
            "/usr/local/bin/op",
            "/usr/bin/op"
        ])
    }

    private static func locateExecutable(named name: String, candidates: [String]) -> String? {
        let fm = FileManager.default
        for p in candidates where fm.isExecutableFile(atPath: p) {
            return p
        }
        if let pathEnv = ProcessInfo.processInfo.environment["PATH"] {
            for dir in pathEnv.split(separator: ":") {
                let candidate = "\(dir)/\(name)"
                if fm.isExecutableFile(atPath: candidate) {
                    return candidate
                }
            }
        }
        return nil
    }

    /// Lightweight count of concrete (non-wildcard) Host entries in ~/.ssh/config for onboarding prompt.
    private static func countStaticSshHosts(at path: String) -> Int {
        guard let content = try? String(contentsOfFile: path, encoding: .utf8) else { return 0 }
        var names = Set<String>()
        for rawLine in content.components(separatedBy: .newlines) {
            let line = rawLine.split(separator: "#", maxSplits: 1).first.map(String.init)?
                .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            guard !line.isEmpty else { continue }
            let parts = line.split(whereSeparator: { $0.isWhitespace }).map(String.init)
            guard parts.count >= 2, parts[0].lowercased() == "host" else { continue }
            for pattern in parts.dropFirst() {
                if !pattern.contains("*") && !pattern.contains("?") && !pattern.hasPrefix("!") {
                    names.insert(pattern.lowercased())
                }
            }
        }
        return names.count
    }

    /// Guards against automated XCTest suites accidentally spawning the host's real `op` CLI
    /// and triggering interactive 1Password Touch ID / approval prompts.
    static var isRunningUnderXCTest: Bool {
        ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
            || ProcessInfo.processInfo.environment["XCTestBundlePath"] != nil
            || NSClassFromString("XCTestCase") != nil
    }

    /// Queries 1Password CLI for all SSH Key items (triggers native Touch ID if desktop integration is enabled).
    static func listOnePasswordSshKeys(cliPath: String) async throws -> [OnePasswordSshItem] {
        guard !isRunningUnderXCTest else {
            throw DiscoveryError.opCommandFailed("1Password CLI execution is disabled during XCTest runs")
        }
        let (stdout, stderr, code) = try await runProcess(
            executable: cliPath,
            arguments: ["item", "list", "--categories", "SSH Key", "--format", "json"]
        )
        guard code == 0 else {
            let cleanErr = stderr.trimmingCharacters(in: .whitespacesAndNewlines)
            throw DiscoveryError.opCommandFailed(
                cleanErr.isEmpty ? "1Password CLI 调用失败（请确认已在 1Password 桌面端开启 CLI 集成并解锁）" : cleanErr
            )
        }
        let data = Data(stdout.utf8)
        if data.isEmpty { return [] }
        return try JSONDecoder().decode([OnePasswordSshItem].self, from: data)
    }

    /// Reads an SSH Key item from 1Password directly into memory (never writes plaintext keys to disk).
    static func exportOnePasswordSshKey(cliPath: String, item: OnePasswordSshItem) async throws -> ExportedOnePasswordKey {
        guard !isRunningUnderXCTest else {
            throw DiscoveryError.opCommandFailed("1Password CLI execution is disabled during XCTest runs")
        }
        // Prefer OpenSSH format via `op read` when vault name is available; fall back to `op item get --format json`.
        var privateKey: String?
        var publicKey: String?

        if let vaultName = item.vault?.name, !vaultName.isEmpty {
            let uri = "op://\(vaultName)/\(item.id)/private key?ssh-format=openssh"
            let (out, _, code) = try await runProcess(executable: cliPath, arguments: ["read", uri])
            if code == 0 {
                let trimmed = out.trimmingCharacters(in: .whitespacesAndNewlines)
                if trimmed.contains("PRIVATE KEY") {
                    privateKey = trimmed + "\n"
                }
            }
        }

        let (jsonOut, jsonErr, jsonCode) = try await runProcess(
            executable: cliPath,
            arguments: ["item", "get", item.id, "--format", "json", "--reveal"]
        )
        if jsonCode == 0, let data = jsonOut.data(using: .utf8),
           let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let fields = root["fields"] as? [[String: Any]] {
            for field in fields {
                let fid = (field["id"] as? String ?? "").lowercased()
                let label = (field["label"] as? String ?? "").lowercased()
                let value = (field["value"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                guard !value.isEmpty else { continue }
                if privateKey == nil && (fid == "private_key" || label == "private key") {
                    privateKey = value + "\n"
                }
                if publicKey == nil && (fid == "public_key" || label == "public key") {
                    publicKey = value
                }
            }
        } else if privateKey == nil {
            let msg = jsonErr.trimmingCharacters(in: .whitespacesAndNewlines)
            throw DiscoveryError.opCommandFailed(msg.isEmpty ? "无法读取 1Password 条目内容" : msg)
        }

        guard let pem = privateKey, !pem.isEmpty else {
            throw DiscoveryError.emptyPrivateKey
        }
        return ExportedOnePasswordKey(title: item.title, privateKeyPem: pem, publicKey: publicKey)
    }

    private static func runProcess(executable: String, arguments: [String]) async throws -> (String, String, Int32) {
        try await withCheckedThrowingContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                let proc = Process()
                proc.executableURL = URL(fileURLWithPath: executable)
                proc.arguments = arguments

                // Ensure Homebrew paths are present when launched as a macOS .app bundle
                var env = ProcessInfo.processInfo.environment
                let currentPath = env["PATH"] ?? "/usr/bin:/bin"
                if !currentPath.contains("/opt/homebrew/bin") {
                    env["PATH"] = "/opt/homebrew/bin:/usr/local/bin:\(currentPath)"
                }
                proc.environment = env

                let outPipe = Pipe()
                let errPipe = Pipe()
                proc.standardOutput = outPipe
                proc.standardError = errPipe

                do {
                    try proc.run()
                    let outData = outPipe.fileHandleForReading.readDataToEndOfFile()
                    let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
                    proc.waitUntilExit()
                    continuation.resume(returning: (
                        String(data: outData, encoding: .utf8) ?? "",
                        String(data: errData, encoding: .utf8) ?? "",
                        proc.terminationStatus
                    ))
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }
}

/// Streams a user-confirmed local shell command directly inside a sheet (e.g. installing `op` CLI).
@MainActor
final class InlineShellRunner: ObservableObject {
    @Published var isRunning = false
    @Published var output = ""
    @Published var exitCode: Int32?

    private var activeProcess: Process?

    func run(command: String, onFinished: @escaping (Int32) -> Void) {
        let trimmed = command.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, !isRunning else { return }

        isRunning = true
        exitCode = nil
        output = "$ \(trimmed)\n"

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/bin/zsh")
        proc.arguments = ["-lc", trimmed]

        var env = ProcessInfo.processInfo.environment
        let basePath = env["PATH"] ?? "/usr/bin:/bin:/usr/sbin:/sbin"
        let extra = ["/opt/homebrew/bin", "/usr/local/bin"].filter { !basePath.contains($0) }
        env["PATH"] = (extra + [basePath]).joined(separator: ":")
        env["TERM"] = "dumb"
        proc.environment = env

        let pipe = Pipe()
        proc.standardOutput = pipe
        proc.standardError = pipe
        proc.standardInput = FileHandle.nullDevice

        let reader = pipe.fileHandleForReading
        reader.readabilityHandler = { [weak self] handle in
            let data = handle.availableData
            guard !data.isEmpty else { return }
            let raw = String(decoding: data, as: UTF8.self)
            let cleaned = Self.stripAnsi(raw)
            Task { @MainActor [weak self] in
                self?.appendOutput(cleaned)
            }
        }

        proc.terminationHandler = { [weak self] finished in
            reader.readabilityHandler = nil
            let remaining = reader.readDataToEndOfFile()
            let tail = remaining.isEmpty ? "" : Self.stripAnsi(String(decoding: remaining, as: UTF8.self))
            let status = finished.terminationStatus
            Task { @MainActor [weak self] in
                guard let self else { return }
                if !tail.isEmpty {
                    self.appendOutput(tail)
                }
                self.activeProcess = nil
                self.isRunning = false
                self.exitCode = status
                onFinished(status)
            }
        }

        do {
            try proc.run()
            activeProcess = proc
        } catch {
            reader.readabilityHandler = nil
            isRunning = false
            exitCode = -1
            appendOutput("\n无法启动命令：\(error.localizedDescription)\n")
            onFinished(-1)
        }
    }

    func cancel() {
        guard let proc = activeProcess, proc.isRunning else { return }
        proc.terminate()
        appendOutput("\n[已取消执行]\n")
    }

    private func appendOutput(_ chunk: String) {
        output.append(chunk)
        if output.count > 32_000 {
            output = String(output.suffix(28_000))
        }
    }

    private nonisolated static func stripAnsi(_ text: String) -> String {
        text.replacingOccurrences(
            of: #"\u{001B}\[[0-9;?]*[ -/]*[@-~]"#,
            with: "",
            options: .regularExpression
        )
    }
}
