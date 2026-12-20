import Foundation
import Security

/// Manages a local 0600 machine-bound 256-bit device key so Portico's local
/// Argon2id + XChaCha20-Poly1305 vault initializes and unlocks silently out of the box
/// without forcing users through a manual passphrase setup wall on first launch.
///
/// Users who prefer an explicit custom master password (e.g., initialized via CLI) are
/// preserved untouched: if `vault.enc` already exists without a managed device key, we
/// fall back cleanly to the passphrase prompt.
enum LocalDeviceKeyStore {
    private static let keyFileName = ".device_key"

    static func keyFilePath(dataDir: String) -> String {
        "\(dataDir)/\(keyFileName)"
    }

    static func loadExistingKey(dataDir: String) -> String? {
        let path = keyFilePath(dataDir: dataDir)
        guard FileManager.default.fileExists(atPath: path),
              let raw = try? String(contentsOfFile: path, encoding: .utf8)
        else { return nil }
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty ? nil : trimmed
    }

    static func loadOrCreateKey(dataDir: String) -> String? {
        if let existing = loadExistingKey(dataDir: dataDir) {
            return existing
        }

        var bytes = [UInt8](repeating: 0, count: 32)
        let status = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        guard status == errSecSuccess else { return nil }
        let keyString = Data(bytes).base64EncodedString()

        let fm = FileManager.default
        let dirURL = URL(fileURLWithPath: dataDir, isDirectory: true)
        try? fm.createDirectory(at: dirURL, withIntermediateDirectories: true)

        let path = keyFilePath(dataDir: dataDir)
        guard let data = (keyString + "\n").data(using: .utf8) else { return nil }
        do {
            try data.write(to: URL(fileURLWithPath: path), options: [.atomic])
            try fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: path)
            return keyString
        } catch {
            return nil
        }
    }
}
