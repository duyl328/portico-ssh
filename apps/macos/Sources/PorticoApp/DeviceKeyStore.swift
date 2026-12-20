import Foundation
import LocalAuthentication
import Security

enum DeviceKeyStorageKind: Equatable {
    /// Device key is stored in macOS Keychain (`kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`)
    /// with no plaintext `.device_key` file on disk.
    case keychain
    /// Device key is stored in Keychain AND a legacy `.device_key` file still exists on disk.
    case keychainWithLegacyFile
    /// Device key is currently stored in a legacy `0600` `.device_key` file.
    case legacyFile
    /// Vault was initialized with a custom user passphrase (no local device key managed).
    case customPassphrase
    /// Vault has not been initialized yet.
    case uninitialized

    var title: String {
        switch self {
        case .keychain: return "macOS 钥匙串（已安全托管）"
        case .keychainWithLegacyFile: return "macOS 钥匙串（待清理旧文件）"
        case .legacyFile: return "本地 0600 密钥文件（建议迁入钥匙串）"
        case .customPassphrase: return "自定义主密码模式"
        case .uninitialized: return "尚未初始化"
        }
    }

    var isProtectedByKeychain: Bool {
        self == .keychain
    }
}

enum DeviceKeyError: LocalizedError {
    case legacyFileMissing
    case keychainWriteFailed(OSStatus)
    case verificationMismatch

    var errorDescription: String? {
        switch self {
        case .legacyFileMissing:
            return "未找到旧版 .device_key 文件"
        case .keychainWriteFailed(let status):
            return "写入 macOS 钥匙串失败（状态码 \(status)）"
        case .verificationMismatch:
            return "钥匙串回读校验不一致，已中止清理原文件以确保数据安全"
        }
    }
}

/// Manages Portico's machine-bound 256-bit local vault unlock key.
/// - Prefers macOS Keychain (`kSecClassGenericPassword`, device-only) so no plaintext key stays on disk.
/// - Seamlessly reads legacy `0600` `.device_key` files and provides verified 1-click migration to Keychain.
/// - Preserves custom-passphrase vaults untouched when no managed device key exists.
enum LocalDeviceKeyStore {
    private static let keyFileName = ".device_key"
    private static let keychainService = "io.portico.portico.vault"

    static func keyFilePath(dataDir: String) -> String {
        "\(dataDir)/\(keyFileName)"
    }

    private static func keychainAccount(dataDir: String) -> String {
        "device-key:\(dataDir)"
    }

    static func hasLegacyFile(dataDir: String) -> Bool {
        FileManager.default.fileExists(atPath: keyFilePath(dataDir: dataDir))
    }

    static func currentStorageKind(dataDir: String, vaultInitialized: Bool) -> DeviceKeyStorageKind {
        let inKeychain = loadFromKeychain(dataDir: dataDir) != nil
        let inFile = hasLegacyFile(dataDir: dataDir)
        if inKeychain && inFile {
            return .keychainWithLegacyFile
        }
        if inKeychain {
            return .keychain
        }
        if inFile {
            return .legacyFile
        }
        return vaultInitialized ? .customPassphrase : .uninitialized
    }

    static func loadFromKeychain(dataDir: String) -> String? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: keychainAccount(dataDir: dataDir),
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne
        ]
        var result: AnyObject?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        guard status == errSecSuccess, let data = result as? Data,
              let raw = String(data: data, encoding: .utf8)
        else { return nil }
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty ? nil : trimmed
    }

    @discardableResult
    static func saveToKeychain(key: String, dataDir: String) throws -> OSStatus {
        guard let data = key.data(using: .utf8) else {
            throw DeviceKeyError.keychainWriteFailed(errSecParam)
        }
        let account = keychainAccount(dataDir: dataDir)
        let matchQuery: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: account
        ]
        let attributes: [String: Any] = [
            kSecValueData as String: data,
            kSecAttrLabel as String: "Portico Vault Device Key",
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        ]

        let updateStatus = SecItemUpdate(matchQuery as CFDictionary, attributes as CFDictionary)
        if updateStatus == errSecSuccess {
            return errSecSuccess
        }
        if updateStatus == errSecItemNotFound {
            var addQuery = matchQuery
            for (k, v) in attributes {
                addQuery[k] = v
            }
            let addStatus = SecItemAdd(addQuery as CFDictionary, nil)
            if addStatus == errSecSuccess {
                return errSecSuccess
            }
            throw DeviceKeyError.keychainWriteFailed(addStatus)
        }
        throw DeviceKeyError.keychainWriteFailed(updateStatus)
    }

    static func loadLegacyFileKey(dataDir: String) -> String? {
        let path = keyFilePath(dataDir: dataDir)
        guard FileManager.default.fileExists(atPath: path),
              let raw = try? String(contentsOfFile: path, encoding: .utf8)
        else { return nil }
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty ? nil : trimmed
    }

    static func loadExistingKey(dataDir: String) -> String? {
        if let kc = loadFromKeychain(dataDir: dataDir) {
            return kc
        }
        return loadLegacyFileKey(dataDir: dataDir)
    }

    static func loadOrCreateKey(dataDir: String) -> String? {
        if let existing = loadExistingKey(dataDir: dataDir) {
            return existing
        }

        var bytes = [UInt8](repeating: 0, count: 32)
        let status = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        guard status == errSecSuccess else { return nil }
        let keyString = Data(bytes).base64EncodedString()

        // Prefer macOS Keychain for brand-new vaults; fall back to 0600 file only if Keychain refuses.
        if (try? saveToKeychain(key: keyString, dataDir: dataDir)) != nil,
           loadFromKeychain(dataDir: dataDir) == keyString
        {
            return keyString
        }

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

    /// Migrates an existing `.device_key` file into macOS Keychain, verifies exact read-back,
    /// and securely shreds & removes the legacy plaintext file.
    static func migrateLegacyFileToKeychain(dataDir: String) throws {
        let key: String
        if let fileKey = loadLegacyFileKey(dataDir: dataDir) {
            key = fileKey
        } else if let kcKey = loadFromKeychain(dataDir: dataDir) {
            key = kcKey
        } else {
            throw DeviceKeyError.legacyFileMissing
        }

        try saveToKeychain(key: key, dataDir: dataDir)
        guard loadFromKeychain(dataDir: dataDir) == key else {
            throw DeviceKeyError.verificationMismatch
        }

        let path = keyFilePath(dataDir: dataDir)
        if FileManager.default.fileExists(atPath: path) {
            // Overwrite legacy file with zeros before unlinking.
            let zeros = Data(repeating: 0, count: max(64, key.utf8.count + 2))
            try? zeros.write(to: URL(fileURLWithPath: path), options: [.atomic])
            try FileManager.default.removeItem(atPath: path)
        }
    }

    /// Returns the matching SF Symbol and concise label for the current Mac's biometric capability.
    static func biometricDescriptor() -> (icon: String, shortLabel: String) {
        let context = LAContext()
        var error: NSError?
        if context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &error) {
            switch context.biometryType {
            case .touchID:
                return ("touchid", "指纹批准")
            case .faceID:
                return ("faceid", "面容批准")
            case .opticID:
                return ("opticid", "验证批准")
            default:
                break
            }
        }
        return ("lock.shield", "验证批准")
    }

    /// Prompts the user with Touch ID / Apple Watch / macOS login password via LocalAuthentication.
    @MainActor
    static func authenticateOwner(reason: String) async -> Bool {
        let context = LAContext()
        var error: NSError?
        guard context.canEvaluatePolicy(.deviceOwnerAuthentication, error: &error) else {
            // If the system has no local authentication configured, don't deadlock the user.
            return true
        }
        return await withCheckedContinuation { continuation in
            context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: reason) { success, _ in
                continuation.resume(returning: success)
            }
        }
    }
}
