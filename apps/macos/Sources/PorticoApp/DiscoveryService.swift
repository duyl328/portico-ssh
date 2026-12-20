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

    static let empty = LocalDiscoveryReport(
        sshConfigPath: "",
        sshConfigExists: false,
        sshConfigHostCount: 0,
        onePasswordAppInstalled: false,
        onePasswordCliPath: nil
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

        return LocalDiscoveryReport(
            sshConfigPath: sshPath,
            sshConfigExists: sshExists,
            sshConfigHostCount: hostCount,
            onePasswordAppInstalled: appInstalled,
            onePasswordCliPath: cliPath
        )
    }

    static func locateOnePasswordCli() -> String? {
        let fm = FileManager.default
        let candidates = [
            "/opt/homebrew/bin/op",
            "/usr/local/bin/op",
            "/usr/bin/op"
        ]
        for p in candidates where fm.isExecutableFile(atPath: p) {
            return p
        }
        if let pathEnv = ProcessInfo.processInfo.environment["PATH"] {
            for dir in pathEnv.split(separator: ":") {
                let candidate = "\(dir)/op"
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

    /// Queries 1Password CLI for all SSH Key items (triggers native Touch ID if desktop integration is enabled).
    static func listOnePasswordSshKeys(cliPath: String) async throws -> [OnePasswordSshItem] {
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
