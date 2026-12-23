import AppKit
import Foundation
import SwiftUI
import XCTest
@testable import PorticoApp

@MainActor
final class VaultAndSettingsCoverageTests: XCTestCase {
    private var defaultsSnapshot: UserDefaultsSnapshot!
    private var originalLoggerDataDir: String!
    private var tempLoggerDir: URL!
    private var originalSftpPolicy: SftpMissingPolicy!
    private var originalBundledHelpers: [WireBundledHelperInfo]!

    override func setUpWithError() throws {
        try super.setUpWithError()
        defaultsSnapshot = UserDefaultsSnapshot(clearDuringTest: true)
        originalLoggerDataDir = ClientLogger.shared.dataDir
        tempLoggerDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("portico-vault-settings-logger-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tempLoggerDir, withIntermediateDirectories: true)
        ClientLogger.shared.configure(dataDir: tempLoggerDir.path)
        ClientLogger.shared.flush()
        originalSftpPolicy = RemoteFilesCoordinator.shared.sftpMissingPolicy
        originalBundledHelpers = RemoteFilesCoordinator.shared.bundledHelpers
    }

    override func tearDownWithError() throws {
        GlobalHotkeyManager.shared.unregister()
        NSApp?.appearance = nil
        RemoteFilesCoordinator.shared.sftpMissingPolicy = originalSftpPolicy
        RemoteFilesCoordinator.shared.bundledHelpers = originalBundledHelpers
        ClientLogger.shared.flush()
        if let originalLoggerDataDir {
            ClientLogger.shared.configure(dataDir: originalLoggerDataDir)
            ClientLogger.shared.flush()
        }
        if let tempLoggerDir {
            try? FileManager.default.removeItem(at: tempLoggerDir)
        }
        defaultsSnapshot?.restore()
        try super.tearDownWithError()
    }

    private func assertRendersBothSchemes<V: View>(
        _ view: V,
        width: CGFloat,
        height: CGFloat,
        minBytes: Int = 500,
        settleDuration: TimeInterval = 0.05,
        file: StaticString = #filePath,
        line: UInt = #line
    ) throws {
        let rendered = try OffscreenViewRenderer.renderBothSchemes(
            view,
            size: NSSize(width: width, height: height),
            settleDuration: settleDuration,
            file: file,
            line: line
        )
        XCTAssertGreaterThan(rendered.light.pngData.count, minBytes, file: file, line: line)
        XCTAssertGreaterThan(rendered.dark.pngData.count, minBytes, file: file, line: line)
        XCTAssertGreaterThan(rendered.light.fittingSize.width, 0, file: file, line: line)
        XCTAssertGreaterThan(rendered.dark.fittingSize.height, 0, file: file, line: line)
    }

    // MARK: - 1. Vault Store Actions & RPC Wiring

    func testVaultInitUnlockLockLifecycleAndWrongPassphraseErrors() async throws {
        let router = MockDaemonRouter()
        let sshSecret = TestFixtures.sshKeySecret(id: "sec-1", name: "id_ed25519_work")
        let pwdSecret = TestFixtures.passwordSecret(id: "sec-2", name: "router-admin")
        router.vaultStatus = TestFixtures.vaultUninitialized()
        router.vaultSecrets = []

        var storedPassphrase: String?
        router.registerEncodable("vault.init") { params -> VaultStatus in
            storedPassphrase = try XCTUnwrap(params["passphrase"] as? String)
            router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 0)
            return router.vaultStatus
        }
        router.registerEncodable("vault.unlock") { params -> VaultStatus in
            guard try XCTUnwrap(params["passphrase"] as? String) == storedPassphrase else {
                throw DaemonError.rpcError(code: "invalid_passphrase", message: "主密码错误，无法解密密钥库")
            }
            router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: router.vaultSecrets.count)
            return router.vaultStatus
        }
        router.registerEncodable("vault.lock") { _ -> VaultStatus in
            router.vaultStatus = TestFixtures.vaultLocked(secretCount: router.vaultSecrets.count)
            return router.vaultStatus
        }

        let store = makeIsolatedStore(router: router)
        store.vaultStatus = TestFixtures.vaultUninitialized()

        // 1. Initialize vault when uninitialized
        let initOk = await store.initOrUnlockVault(passphrase: "correct-horse-battery")
        XCTAssertTrue(initOk)
        XCTAssertEqual(router.callCount(for: "vault.init"), 1)
        XCTAssertEqual(router.lastParams(for: "vault.init")?["passphrase"] as? String, "correct-horse-battery")
        XCTAssertEqual(store.vaultStatus?.initialized, true)
        XCTAssertEqual(store.vaultStatus?.unlocked, true)
        XCTAssertEqual(store.toastMessage, "加密密钥库已创建并解锁")

        // 2. Lock vault clears in-memory secret list
        router.vaultSecrets = [sshSecret, pwdSecret]
        store.vaultSecrets = router.vaultSecrets
        await store.lockVault()
        XCTAssertEqual(router.callCount(for: "vault.lock"), 1)
        XCTAssertEqual(store.vaultStatus?.unlocked, false)
        XCTAssertTrue(store.vaultSecrets.isEmpty)
        XCTAssertEqual(store.toastMessage, "密钥库已锁定，内存私钥已清零")

        // 3. Auto-unlock on custom-passphrase vault without local device key prompts VaultSheet
        XCTAssertFalse(store.showVaultSheet)
        await store.unlockVaultAutomatically()
        XCTAssertTrue(store.showVaultSheet)
        XCTAssertEqual(store.vaultStatus?.unlocked, false)

        // 4. Wrong passphrase surfaces RPC error and leaves vault locked
        let wrongOk = await store.initOrUnlockVault(passphrase: "wrong-passphrase")
        XCTAssertFalse(wrongOk)
        XCTAssertEqual(router.callCount(for: "vault.unlock"), 1)
        XCTAssertEqual(store.vaultStatus?.unlocked, false)
        XCTAssertTrue(store.vaultSecrets.isEmpty)
        XCTAssertTrue(store.errorMessage?.contains("主密码错误") == true)

        // 5. Correct passphrase unlocks and reloads secret metadata
        store.errorMessage = nil
        let unlockOk = await store.initOrUnlockVault(passphrase: "correct-horse-battery")
        XCTAssertTrue(unlockOk)
        XCTAssertEqual(router.callCount(for: "vault.unlock"), 2)
        XCTAssertEqual(store.vaultStatus?.unlocked, true)
        XCTAssertEqual(store.vaultSecrets.map(\.id), ["sec-1", "sec-2"])
        XCTAssertEqual(store.toastMessage, "密钥库已解锁")

        // 6. Lock RPC failure reports errorMessage
        router.registerError("vault.lock", code: "daemon_busy", message: "vault lock refused")
        await store.lockVault()
        XCTAssertTrue(store.errorMessage?.contains("vault lock refused") == true)
    }

    func testVaultSecretImportRevealDeleteAndErrorFeedback() async throws {
        let router = MockDaemonRouter()
        let initialSecret = TestFixtures.sshKeySecret(id: "sec-existing", name: "existing-key")
        let passwordSecret = TestFixtures.passwordSecret(id: "sec-pwd", name: "lab-root-pw")
        router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 2)
        router.vaultSecrets = [initialSecret, passwordSecret]

        let samplePem = "-----BEGIN OPENSSH PRIVATE KEY-----\nTESTKEYMATERIAL\n-----END OPENSSH PRIVATE KEY-----\n"
        let samplePub = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIImportedTestKey dev@portico"

        router.registerEncodable("vault.put_secret") { params -> VaultSecretMeta in
            let name = try XCTUnwrap(params["name"] as? String)
            let payload = try XCTUnwrap(params["payload"] as? [String: Any])
            let created = TestFixtures.vaultSecret(
                id: "sec-\(router.vaultSecrets.count + 1)",
                name: name,
                kind: try XCTUnwrap(payload["kind"] as? String),
                publicKey: payload["public_key"] as? String
            )
            router.vaultSecrets.append(created)
            router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: router.vaultSecrets.count)
            return created
        }
        router.registerEncodable("vault.reveal_secret") { params -> RevealedVaultSecret in
            let query = try XCTUnwrap(params["query"] as? String)
            guard let meta = router.vaultSecrets.first(where: { $0.id == query }) else {
                throw DaemonError.rpcError(code: "not_found", message: "secret not found: \(query)")
            }
            let payload = meta.kind == "ssh_private_key"
                ? VaultSecretPayload(kind: "ssh_private_key", password: nil, private_key_pem: samplePem, passphrase: nil, public_key: meta.public_key)
                : VaultSecretPayload(kind: "password", password: "super-secret-lab-pass", private_key_pem: nil, passphrase: nil, public_key: nil)
            return RevealedVaultSecret(meta: meta, payload: payload)
        }
        router.registerEncodable("vault.delete_secret") { params -> VaultSecretMeta in
            let query = try XCTUnwrap(params["query"] as? String)
            guard let idx = router.vaultSecrets.firstIndex(where: { $0.id == query }) else {
                throw DaemonError.rpcError(code: "not_found", message: "missing secret")
            }
            let removed = router.vaultSecrets.remove(at: idx)
            router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: router.vaultSecrets.count)
            return removed
        }

        let store = makeIsolatedStore(router: router)
        await store.reloadAll()
        XCTAssertEqual(store.vaultSecrets.count, 2)

        // 1. Import SSH key with whitespace-padded public key & without public key
        let importWithPub = await store.importPrivateKeyToVault(name: "1p-prod-key", privateKeyPem: samplePem, publicKey: "  \(samplePub)  \n")
        XCTAssertTrue(importWithPub)
        let putParams = try XCTUnwrap(router.lastParams(for: "vault.put_secret"))
        let putPayload = try XCTUnwrap(putParams["payload"] as? [String: Any])
        XCTAssertEqual(putParams["name"] as? String, "1p-prod-key")
        XCTAssertEqual(putPayload["kind"] as? String, "ssh_private_key")
        XCTAssertEqual(putPayload["private_key_pem"] as? String, samplePem)
        XCTAssertEqual(putPayload["public_key"] as? String, samplePub)
        XCTAssertEqual(store.vaultSecrets.count, 3)

        let importNoPub = await store.importPrivateKeyToVault(name: "pasted-key-no-pub", privateKeyPem: samplePem, publicKey: "   ")
        XCTAssertTrue(importNoPub)
        XCTAssertNil((router.lastParams(for: "vault.put_secret")?["payload"] as? [String: Any])?["public_key"])
        XCTAssertEqual(store.vaultSecrets.count, 4)

        // 2. Reveal denied by owner authenticator skips RPC; approved returns SSH & password payloads
        let deniedReveal = await store.revealVaultSecret(initialSecret, ownerAuthenticator: { _ in false })
        XCTAssertNil(deniedReveal)
        XCTAssertEqual(router.callCount(for: "vault.reveal_secret"), 0)
        XCTAssertEqual(store.toastMessage, "未通过系统身份验证，已取消查看")

        let revealedKey = await store.revealVaultSecret(initialSecret, ownerAuthenticator: { $0.contains(initialSecret.name) })
        XCTAssertEqual(revealedKey?.payload.private_key_pem, samplePem)
        XCTAssertEqual(router.lastParams(for: "vault.reveal_secret")?["query"] as? String, initialSecret.id)

        let revealedPwd = await store.revealVaultSecret(passwordSecret, ownerAuthenticator: { _ in true })
        XCTAssertEqual(revealedPwd?.payload.password, "super-secret-lab-pass")

        // 3. Delete secret removes it and refreshes list
        let deletedOk = await store.deleteVaultSecret(initialSecret)
        XCTAssertTrue(deletedOk)
        XCTAssertEqual(router.lastParams(for: "vault.delete_secret")?["query"] as? String, initialSecret.id)
        XCTAssertFalse(store.vaultSecrets.contains(where: { $0.id == initialSecret.id }))
        XCTAssertEqual(store.toastMessage, "已删除凭证「\(initialSecret.name)」")

        // 4. Error paths for import, reveal, delete
        router.registerError("vault.put_secret", code: "invalid_pem", message: "unsupported private key format")
        let badImport = await store.importPrivateKeyToVault(name: "bad", privateKeyPem: "junk", publicKey: nil)
        XCTAssertFalse(badImport)
        XCTAssertTrue(store.errorMessage?.contains("unsupported private key format") == true)

        router.registerError("vault.reveal_secret", code: "vault_locked", message: "vault is locked")
        let badReveal = await store.revealVaultSecret(passwordSecret, ownerAuthenticator: { _ in true })
        XCTAssertNil(badReveal)
        XCTAssertTrue(store.errorMessage?.contains("vault is locked") == true)

        router.registerError("vault.delete_secret", code: "in_use", message: "delete failed")
        let badDelete = await store.deleteVaultSecret(passwordSecret)
        XCTAssertFalse(badDelete)
        XCTAssertTrue(store.errorMessage?.contains("delete failed") == true)
    }

    func testEditProfileAndEnrollKeyStoreActionsAndRpcParams() async throws {
        let router = MockDaemonRouter()
        let host = TestFixtures.host(id: "host-enroll", name: "jetson-orin")
        router.hosts = [host]
        router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 1)
        router.vaultSecrets = [TestFixtures.sshKeySecret()]
        router.snapshots = [TestFixtures.onlineSnapshot(hostId: host.id)]
        router.registerEncodable("host.probe_endpoints", value: EndpointSelection(host_id: host.id, host_name: host.name, selected: nil, candidates: []))
        router.registerEncodable("host.update_profile", value: host)
        router.registerEncodable("host.enroll_key") { params -> EnrollKeyResult in
            EnrollKeyResult(
                host_id: host.id, host_name: host.name, secret_id: "sec-enrolled-1",
                secret_name: (params["key_name"] as? String) ?? "portico-jetson-orin",
                public_key: "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIEnrolledKey",
                host_fingerprint: "SHA256:enrolledFp01", verified: true
            )
        }

        let store = makeIsolatedStore(router: router)
        await store.reloadAll()

        // 1. Update profile splits CSV services & newline cautions cleanly
        let profileOk = await store.updateProfile(
            host: host, purpose: "Robot navigation controller", hardware: "Jetson Orin NX 16GB",
            workDir: "/opt/dog_ws", servicesRaw: "nav2, lidar_driver, , caddy ", notes: "Static LAN IP",
            cautionsRaw: "Do not reboot during calibration\n\nCheck E-stop first  "
        )
        XCTAssertTrue(profileOk)
        let profileParams = try XCTUnwrap(router.lastParams(for: "host.update_profile"))
        XCTAssertEqual(profileParams["host"] as? String, host.id)
        XCTAssertEqual(profileParams["purpose"] as? String, "Robot navigation controller")
        XCTAssertEqual(profileParams["hardware"] as? String, "Jetson Orin NX 16GB")
        XCTAssertEqual(profileParams["work_dir"] as? String, "/opt/dog_ws")
        XCTAssertEqual(profileParams["key_services"] as? [String], ["nav2", "lidar_driver", "caddy"])
        XCTAssertEqual(profileParams["cautions"] as? [String], ["Do not reboot during calibration", "Check E-stop first"])
        XCTAssertEqual(store.toastMessage, "已更新「\(host.name)」设备画像")

        // 2. Enroll dedicated key with explicit & blank key names
        let enrollNamedOk = await store.enrollKey(host: host, password: "init-password", keyName: "portico-orin-custom")
        XCTAssertTrue(enrollNamedOk)
        let namedParams = try XCTUnwrap(router.lastParams(for: "host.enroll_key"))
        XCTAssertEqual(namedParams["host"] as? String, host.id)
        XCTAssertEqual(namedParams["password"] as? String, "init-password")
        XCTAssertEqual(namedParams["trust_new_fingerprint"] as? Bool, true)
        XCTAssertEqual(namedParams["key_name"] as? String, "portico-orin-custom")
        XCTAssertTrue(store.toastMessage?.contains("portico-orin-custom") == true)

        let enrollDefaultOk = await store.enrollKey(host: host, password: "init-password", keyName: "   ")
        XCTAssertTrue(enrollDefaultOk)
        XCTAssertNil(router.lastParams(for: "host.enroll_key")?["key_name"])

        // 3. Error handling for profile update & key enrollment
        router.registerError("host.update_profile", code: "write_failed", message: "profile save error")
        let profileFail = await store.updateProfile(host: host, purpose: "", hardware: "", workDir: "", servicesRaw: "", notes: "", cautionsRaw: "")
        XCTAssertFalse(profileFail)
        XCTAssertTrue(store.errorMessage?.contains("profile save error") == true)

        router.registerError("host.enroll_key", code: "auth_failed", message: "wrong SSH login password")
        let enrollFail = await store.enrollKey(host: host, password: "bad", keyName: "")
        XCTAssertFalse(enrollFail)
        XCTAssertTrue(store.errorMessage?.contains("wrong SSH login password") == true)
    }

    // MARK: - 2. VaultView, VaultSheet, KeyDetailSheet, EditProfileSheet & EnrollKeySheet Rendering

    func testVaultViewAndVaultSheetRenderAllFourStatesInLightAndDark() throws {
        let router = MockDaemonRouter()
        let labHost = TestFixtures.host(id: "host-lab", name: "lab-gpu")
        let bastionHost = TestFixtures.host(
            id: "host-bastion", name: "prod-bastion",
            auth: AuthRef(type: "vault_secret", secret_id: "sec-portico-1", path: nil)
        )
        router.hosts = [labHost, bastionHost]
        router.hostSecurityById[labHost.id] = TestFixtures.hostSecurityMetadata(id: labHost.id, tier: .dev)
        router.hostSecurityById[bastionHost.id] = TestFixtures.hostSecurityMetadata(
            id: bastionHost.id, tier: .prod,
            transportMode: .bastionShell(steps: [BastionStep(expect: "Opt>", send: "1")], readyPrompt: "$ "),
            touchIdSudoEnabled: true
        )

        let store = makeIsolatedStore(router: router)
        store.hosts = router.hosts
        store.securityPolicyState.hostSecurityById = router.hostSecurityById

        // State 1: Uninitialized
        store.vaultStatus = TestFixtures.vaultUninitialized()
        store.vaultSecrets = []
        store.vaultAutoManaged = false
        store.deviceKeyStorageKind = .uninitialized
        try assertRendersBothSchemes(VaultView(store: store), width: 960, height: 680)
        try assertRendersBothSchemes(VaultSheet(store: store), width: 450, height: 320)

        // State 2: Locked (auto-managed & custom-passphrase variants)
        store.vaultStatus = TestFixtures.vaultLocked(secretCount: 3)
        store.vaultSecrets = []
        store.vaultAutoManaged = true
        store.deviceKeyStorageKind = .keychain
        try assertRendersBothSchemes(VaultView(store: store), width: 960, height: 680)
        store.vaultAutoManaged = false
        store.deviceKeyStorageKind = .customPassphrase
        try assertRendersBothSchemes(VaultView(store: store), width: 960, height: 680)
        try assertRendersBothSchemes(VaultSheet(store: store), width: 450, height: 320)

        // State 3: Unlocked empty
        store.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 0)
        store.vaultSecrets = []
        try assertRendersBothSchemes(VaultView(store: store), width: 960, height: 680)
        try assertRendersBothSchemes(VaultSheet(store: store), width: 450, height: 320)

        // State 4: Unlocked populated with SSH key + dedicated Portico key + password + 1Password banner
        store.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 3)
        store.vaultSecrets = [
            TestFixtures.sshKeySecret(id: "sec-ssh-1", name: "id_ed25519_work"),
            TestFixtures.dedicatedPorticoKeySecret(id: "sec-portico-1", hostName: "lab-gpu"),
            TestFixtures.passwordSecret(id: "sec-pwd-1", name: "lab-router-password")
        ]
        store.discovery = LocalDiscoveryReport(
            sshConfigPath: "/tmp/.ssh/config", sshConfigExists: true, sshConfigHostCount: 4,
            onePasswordAppInstalled: true, onePasswordCliPath: "/opt/homebrew/bin/op",
            homebrewPath: "/opt/homebrew/bin/brew"
        )
        try assertRendersBothSchemes(VaultView(store: store), width: 960, height: 760, minBytes: 1000)
        try assertRendersBothSchemes(VaultSheet(store: store), width: 450, height: 320)
    }

    func testKeyDetailEditProfileAndEnrollKeySheetsRenderInLightAndDark() throws {
        let router = MockDaemonRouter()
        let sshSecret = TestFixtures.sshKeySecret(id: "sec-ssh-1", name: "id_ed25519_work")
        let sshNoPubSecret = TestFixtures.vaultSecret(id: "sec-ssh-nopub", name: "imported-pem-only", kind: "ssh_private_key", publicKey: nil)
        let pwdSecret = TestFixtures.passwordSecret(id: "sec-pwd-1", name: "lab-router-password")

        let populatedHost = TestFixtures.host(
            id: "host-rich", name: "lab-gpu-5090",
            profile: TestFixtures.hostProfile(
                purpose: "Model training & multi-agent build server",
                hardware: "RTX 5090 · 128 GB DDR5",
                workDir: "/home/dev/src/portico",
                keyServices: ["docker", "vllm", "caddy"],
                notes: "Use LAN route inside office",
                cautions: ["Shared GPU node", "Confirm active jobs before reboot"],
                workspaces: [
                    TestFixtures.workspaceProfile(name: "portico", root: "/home/dev/src/portico"),
                    TestFixtures.workspaceProfile(name: "inference", root: "/srv/inference")
                ]
            ),
            auth: AuthRef(type: "vault_secret", secret_id: sshSecret.id, path: nil)
        )

        let store = makeIsolatedStore(router: router)
        store.hosts = [populatedHost]
        store.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 3)
        store.vaultSecrets = [sshSecret, sshNoPubSecret, pwdSecret]

        try assertRendersBothSchemes(KeyDetailSheet(store: store, secret: sshSecret), width: 560, height: 500, minBytes: 1000)
        try assertRendersBothSchemes(KeyDetailSheet(store: store, secret: sshNoPubSecret), width: 560, height: 500)
        try assertRendersBothSchemes(KeyDetailSheet(store: store, secret: pwdSecret), width: 560, height: 500)
        try assertRendersBothSchemes(EditProfileSheet(store: store, host: populatedHost), width: 520, height: 500, minBytes: 1000)
        try assertRendersBothSchemes(EnrollKeySheet(store: store, host: populatedHost), width: 480, height: 380, minBytes: 1000)
    }

    // MARK: - 3. Import Sheets & Vault Migration Backup RPCs + Rendering

    func testVaultEncryptedBackupExportImportAndDiscoveryHelpers() async throws {
        let router = MockDaemonRouter()
        router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 2)
        router.vaultSecrets = [TestFixtures.sshKeySecret(), TestFixtures.passwordSecret()]
        router.hosts = [TestFixtures.host()]

        let sampleEnvelope = #"{"version":1,"kdf":"argon2id","cipher":"xchacha20poly1305","ciphertext":"YWJj"}"#
        router.registerEncodable("vault.export_backup") { params -> VaultBackupExportResult in
            let includeHosts = params["include_hosts"] as? Bool ?? false
            return VaultBackupExportResult(
                envelope_json: sampleEnvelope,
                secret_count: router.vaultSecrets.count,
                host_count: includeHosts ? router.hosts.count : 0
            )
        }
        router.registerEncodable("vault.import_backup") { params -> VaultBackupImportResult in
            guard (params["passphrase"] as? String) == "migration-secret-123" else {
                throw DaemonError.rpcError(code: "decrypt_failed", message: "备份解密口令错误")
            }
            let merge = params["merge"] as? Bool ?? true
            return VaultBackupImportResult(
                imported_secrets: merge ? 1 : 2, skipped_secrets: merge ? 1 : 0,
                imported_hosts: 0, skipped_hosts: merge ? 1 : 0
            )
        }

        let store = makeIsolatedStore(router: router)
        await store.reloadAll()

        // 1. Export backup with hosts included & excluded
        let exportWithHosts = try await store.exportEncryptedBackup(passphrase: "migration-secret-123", includeHosts: true)
        XCTAssertEqual(exportWithHosts.envelope_json, sampleEnvelope)
        XCTAssertEqual(exportWithHosts.secret_count, 2)
        XCTAssertEqual(exportWithHosts.host_count, 1)
        XCTAssertEqual(router.lastParams(for: "vault.export_backup")?["passphrase"] as? String, "migration-secret-123")
        XCTAssertEqual(router.lastParams(for: "vault.export_backup")?["include_hosts"] as? Bool, true)

        let exportSecretsOnly = try await store.exportEncryptedBackup(passphrase: "migration-secret-123", includeHosts: false)
        XCTAssertEqual(exportSecretsOnly.host_count, 0)
        XCTAssertEqual(router.lastParams(for: "vault.export_backup")?["include_hosts"] as? Bool, false)

        // 2. Import backup in merge and replace modes + reloadAll sync
        let reloadCallsBefore = router.callCount(for: "vault.list")
        let mergeRes = try await store.importEncryptedBackup(envelopeJson: sampleEnvelope, passphrase: "migration-secret-123", merge: true)
        XCTAssertEqual(mergeRes.imported_secrets, 1)
        XCTAssertEqual(mergeRes.skipped_secrets, 1)
        XCTAssertEqual(router.lastParams(for: "vault.import_backup")?["merge"] as? Bool, true)
        XCTAssertGreaterThan(router.callCount(for: "vault.list"), reloadCallsBefore)

        let replaceRes = try await store.importEncryptedBackup(envelopeJson: sampleEnvelope, passphrase: "migration-secret-123", merge: false)
        XCTAssertEqual(replaceRes.imported_secrets, 2)
        XCTAssertEqual(replaceRes.skipped_secrets, 0)
        XCTAssertEqual(router.lastParams(for: "vault.import_backup")?["merge"] as? Bool, false)

        // 3. Wrong backup passphrase throws DaemonError.rpcError
        do {
            _ = try await store.importEncryptedBackup(envelopeJson: sampleEnvelope, passphrase: "wrong-backup-pass", merge: true)
            XCTFail("Expected wrong backup passphrase to throw")
        } catch let err as DaemonError {
            guard case .rpcError(let code, _) = err else { return XCTFail("Expected rpcError, got \(err)") }
            XCTAssertEqual(code, "decrypt_failed")
        }

        // 4. Discovery & DeviceKeyStorageKind helpers (pure file/model checks, zero Keychain writes)
        let opJson = #"[{"id":"item-op-1","title":"Lab SSH Key","vault":{"id":"v-1","name":"Personal"},"updated_at":"2026-12-23T08:00:00Z"}]"#.data(using: .utf8)!
        let decodedItems = try JSONDecoder().decode([OnePasswordSshItem].self, from: opJson)
        XCTAssertEqual(decodedItems.first?.title, "Lab SSH Key")
        XCTAssertEqual(decodedItems.first?.vault?.name, "Personal")
        XCTAssertNil(LocalDiscoveryReport.empty.onePasswordCliPath)
        XCTAssertTrue(DiscoveryError.opNotInstalled.localizedDescription.contains("1Password CLI"))
        XCTAssertEqual(DiscoveryError.opCommandFailed("locked").localizedDescription, "locked")
        XCTAssertTrue(DiscoveryError.emptyPrivateKey.localizedDescription.contains("私钥"))

        XCTAssertTrue(DeviceKeyStorageKind.keychain.isProtectedByKeychain)
        XCTAssertFalse(DeviceKeyStorageKind.legacyFile.isProtectedByKeychain)
        XCTAssertEqual(LocalDeviceKeyStore.currentStorageKind(dataDir: store.client.dataDir, vaultInitialized: false), .uninitialized)
        XCTAssertEqual(LocalDeviceKeyStore.currentStorageKind(dataDir: store.client.dataDir, vaultInitialized: true), .customPassphrase)

        let isolatedDirURL = URL(fileURLWithPath: store.client.dataDir, isDirectory: true)
        try FileManager.default.createDirectory(at: isolatedDirURL, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: isolatedDirURL) }
        try "ephemeral-test-key\n".write(
            to: URL(fileURLWithPath: LocalDeviceKeyStore.keyFilePath(dataDir: store.client.dataDir)),
            atomically: true, encoding: .utf8
        )
        XCTAssertEqual(LocalDeviceKeyStore.currentStorageKind(dataDir: store.client.dataDir, vaultInitialized: true), .legacyFile)
    }

    func testImportAndVaultMigrationSheetsRenderInLightAndDark() throws {
        let router = MockDaemonRouter()
        let store = makeIsolatedStore(router: router)
        store.hosts = [TestFixtures.host()]
        store.vaultSecrets = [TestFixtures.sshKeySecret(), TestFixtures.passwordSecret()]
        store.discovery = .empty

        // OnePasswordImportSheet: locked & unlocked (`autoScanOnAppear: false` prevents spawning host `op` CLI)
        store.vaultStatus = TestFixtures.vaultLocked(secretCount: 2)
        try assertRendersBothSchemes(OnePasswordImportSheet(store: store, autoScanOnAppear: false), width: 560, height: 500, minBytes: 1000, settleDuration: 0)
        store.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 2)
        try assertRendersBothSchemes(OnePasswordImportSheet(store: store, autoScanOnAppear: false), width: 560, height: 500, minBytes: 1000, settleDuration: 0)

        // ImportPrivateKeySheet: locked & unlocked
        store.vaultStatus = TestFixtures.vaultLocked(secretCount: 2)
        try assertRendersBothSchemes(ImportPrivateKeySheet(store: store), width: 520, height: 470)
        store.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 2)
        try assertRendersBothSchemes(ImportPrivateKeySheet(store: store), width: 520, height: 470, minBytes: 1000)

        // VaultExportBackupSheet & VaultImportBackupSheet
        try assertRendersBothSchemes(VaultExportBackupSheet(store: store), width: 470, height: 420, minBytes: 1000)
        try assertRendersBothSchemes(VaultImportBackupSheet(store: store), width: 480, height: 430, minBytes: 1000)
    }

    func testOnePasswordCliCallsAreBlockedUnderXCTestWithoutPromptingUser() async {
        XCTAssertTrue(EnvironmentDiscovery.isRunningUnderXCTest)
        do {
            _ = try await EnvironmentDiscovery.listOnePasswordSshKeys(cliPath: "/opt/homebrew/bin/op")
            XCTFail("Expected 1Password CLI call to be blocked under XCTest")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("disabled during XCTest"))
        }
    }

    // MARK: - 4. Settings Preferences, Network/Approval/Telemetry RPCs & Rendering

    func testSettingsPreferencesPersistAndRehydrateWithIsolatedUserDefaults() async {
        await UserDefaultsSnapshot.withIsolatedDefaults(clearDuringTest: true) {
            let router = MockDaemonRouter()
            router.networkPolicy = NetworkPolicyModel(
                probe_timeout_ms: 2500, connect_timeout_secs: 15, keepalive_interval_secs: 30,
                keepalive_count_max: 3, persistent_terminal_tmux: true, tmux_idle_ttl_mins: 1440
            )
            router.registerEncodable("config.network.set") { params -> NetworkPolicyModel in
                let saved = NetworkPolicyModel(
                    probe_timeout_ms: params["probe_timeout_ms"] as? UInt64 ?? 1200,
                    connect_timeout_secs: params["connect_timeout_secs"] as? UInt64 ?? 10,
                    keepalive_interval_secs: params["keepalive_interval_secs"] as? UInt64 ?? 20,
                    keepalive_count_max: params["keepalive_count_max"] as? UInt32 ?? 3,
                    persistent_terminal_tmux: params["persistent_terminal_tmux"] as? Bool ?? false,
                    tmux_idle_ttl_mins: params["tmux_idle_ttl_mins"] as? UInt64 ?? 480
                )
                router.networkPolicy = saved
                return saved
            }
            router.registerEncodable("config.ai_approval.set") { params -> AiApprovalPolicyConfigModel in
                let mode = try XCTUnwrap(AiApprovalModeModel(rawValue: try XCTUnwrap(params["mode"] as? String)))
                router.aiApprovalMode = mode
                return AiApprovalPolicyConfigModel(mode: mode)
            }

            let store = makeIsolatedStore(router: router)

            // Mutate all UserDefaults-backed Settings preferences
            store.appearanceMode = .dark
            store.terminalColorTheme = .nord
            store.terminalFontSize = 14
            store.terminalScrollbackLines = 10_000
            store.autoRefreshEnabled = false
            store.detailRefreshSeconds = 10
            store.overviewRefreshSeconds = 30
            store.containerRefreshSeconds = 20
            store.offlineBackoffSeconds = 120
            store.diskWarnThresholdPercent = 85
            store.loadWarnThresholdPercent = 80
            store.hostsDisplayMode = .list
            store.hideWindowOnClose = false
            store.confirmCloseRunningTerminal = false
            store.autoReconnectPortForwardsOnWake = false
            store.autoEnrollOnPassword = true
            store.requireBiometricForSensitiveActions = false
            store.aiApprovalPopupEnabled = false
            store.aiApprovalBiometricPolicy = .highRiskOnly
            store.globalHotkeyEnabled = false
            store.globalHotkeySpec = .controlOptionP

            // Verify UserDefaults keys written
            XCTAssertEqual(UserDefaults.standard.string(forKey: "portico.appearanceMode"), "dark")
            XCTAssertEqual(UserDefaults.standard.string(forKey: "portico.terminalColorTheme"), "nord")
            XCTAssertEqual(UserDefaults.standard.integer(forKey: "portico.terminalFontSize"), 14)
            XCTAssertEqual(UserDefaults.standard.integer(forKey: "portico.terminalScrollbackLines"), 10_000)
            XCTAssertEqual(UserDefaults.standard.object(forKey: "portico.autoRefreshEnabled") as? Bool, false)
            XCTAssertEqual(UserDefaults.standard.object(forKey: "portico.hideWindowOnClose") as? Bool, false)
            XCTAssertEqual(UserDefaults.standard.object(forKey: "portico.requireBiometricForSensitiveActions") as? Bool, false)
            XCTAssertEqual(UserDefaults.standard.object(forKey: "portico.globalHotkeyEnabled") as? Bool, false)
            XCTAssertTrue(store.globalHotkeyRegistered)

            // Re-hydrate in a fresh isolated store to confirm persistence round-trip
            let rehydrated = makeIsolatedStore(router: router)
            XCTAssertEqual(rehydrated.appearanceMode, .dark)
            XCTAssertEqual(rehydrated.terminalColorTheme, .nord)
            XCTAssertEqual(rehydrated.terminalFontSize, 14)
            XCTAssertEqual(rehydrated.terminalScrollbackLines, 10_000)
            XCTAssertFalse(rehydrated.autoRefreshEnabled)
            XCTAssertEqual(rehydrated.detailRefreshSeconds, 10)
            XCTAssertEqual(rehydrated.overviewRefreshSeconds, 30)
            XCTAssertEqual(rehydrated.containerRefreshSeconds, 20)
            XCTAssertEqual(rehydrated.offlineBackoffSeconds, 120)
            XCTAssertEqual(rehydrated.diskWarnThresholdPercent, 85)
            XCTAssertEqual(rehydrated.loadWarnThresholdPercent, 80)
            XCTAssertEqual(rehydrated.hostsDisplayMode, .list)
            XCTAssertFalse(rehydrated.hideWindowOnClose)
            XCTAssertFalse(rehydrated.confirmCloseRunningTerminal)
            XCTAssertFalse(rehydrated.autoReconnectPortForwardsOnWake)
            XCTAssertTrue(rehydrated.autoEnrollOnPassword)
            XCTAssertFalse(rehydrated.requireBiometricForSensitiveActions)
            XCTAssertFalse(rehydrated.aiApprovalPopupEnabled)
            XCTAssertEqual(rehydrated.aiApprovalBiometricPolicy, .highRiskOnly)
            XCTAssertFalse(rehydrated.globalHotkeyEnabled)
            XCTAssertEqual(rehydrated.globalHotkeySpec, .controlOptionP)

            // Toggle globalHotkeyEnabled on & cleanly unregister
            store.globalHotkeyEnabled = true
            XCTAssertEqual(UserDefaults.standard.object(forKey: "portico.globalHotkeyEnabled") as? Bool, true)
            store.globalHotkeyEnabled = false
            GlobalHotkeyManager.shared.unregister()

            // Verify appearance / terminal palette / hotkey / biometric helper semantics
            XCTAssertEqual(AppAppearanceMode.light.colorScheme, .light)
            XCTAssertEqual(AppAppearanceMode.dark.colorScheme, .dark)
            XCTAssertNil(AppAppearanceMode.system.colorScheme)
            XCTAssertEqual(TerminalColorTheme.currentFromDefaults(), .nord)
            XCTAssertEqual(TerminalColorTheme.currentFontSizeFromDefaults(), 14)
            XCTAssertEqual(TerminalColorTheme.currentScrollbackFromDefaults(), 10_000)
            XCTAssertEqual(TerminalColorTheme.auto.resolvedPalette(appearance: .light).background, TerminalColorTheme.paperLight.staticPalette.background)
            XCTAssertEqual(TerminalColorTheme.auto.resolvedPalette(appearance: .dark).background, TerminalColorTheme.obsidian.staticPalette.background)
            XCTAssertEqual(GlobalHotkeySpec.controlOptionP.displayLabel, "⌃⌥ P")
            XCTAssertTrue(AiApprovalBiometricPolicy.highRiskOnly.requiresBiometric(forRisk: "high_risk"))
            XCTAssertFalse(AiApprovalBiometricPolicy.highRiskOnly.requiresBiometric(forRisk: "controlled"))
            XCTAssertTrue(AiApprovalBiometricPolicy.all.requiresBiometric(forRisk: "controlled"))
            XCTAssertFalse(AiApprovalBiometricPolicy.off.requiresBiometric(forRisk: "high_risk"))

            // Daemon-backed network policy, AI approval mode, and SSH pool reset RPCs
            await store.loadNetworkPolicy()
            XCTAssertEqual(store.networkPolicy.probe_timeout_ms, 2500)
            XCTAssertTrue(store.networkPolicy.persistent_terminal_tmux)

            var updatedNet = store.networkPolicy
            updatedNet.probe_timeout_ms = 5000
            updatedNet.keepalive_interval_secs = 60
            await store.updateNetworkPolicy(updatedNet)
            XCTAssertEqual(router.callCount(for: "config.network.set"), 1)
            XCTAssertEqual(store.networkPolicy.probe_timeout_ms, 5000)
            XCTAssertEqual(store.toastMessage, "连接与网络策略已保存并生效")

            await store.loadAiApprovalMode()
            XCTAssertEqual(store.aiApprovalMode, .guardHighRisk)
            await store.updateAiApprovalMode(.strict)
            XCTAssertEqual(router.lastParams(for: "config.ai_approval.set")?["mode"] as? String, "strict")
            XCTAssertEqual(store.aiApprovalMode, .strict)

            await store.resetDaemonSshPool()
            XCTAssertEqual(router.callCount(for: "daemon.reset_pool"), 1)
            XCTAssertEqual(store.toastMessage, "已清空后台 SSH 连接池，下次探测将重建连接")

            // Error propagation on daemon-backed settings mutations
            router.registerError("config.network.set", code: "io_error", message: "failed to write config")
            await store.updateNetworkPolicy(updatedNet)
            XCTAssertTrue(store.errorMessage?.contains("failed to write config") == true)

            router.registerError("daemon.reset_pool", code: "offline", message: "pool reset failed")
            await store.resetDaemonSshPool()
            XCTAssertTrue(store.errorMessage?.contains("pool reset failed") == true)
        }
    }

    func testTelemetryVerboseToggleDiagnosticLogsAndExportBundleWithFallback() async throws {
        let router = MockDaemonRouter()
        router.telemetryConfig = TelemetryConfigModel(verbose_logging: true)

        let daemonInfo = TestFixtures.telemetryLogEntry(
            ts: "2026-12-23T08:00:01.000Z", level: "info", category: "ipc",
            event: "daemon.ready", durationMs: 14, source: "porticod", detail: "listening"
        )
        let daemonWarn = TestFixtures.telemetryLogEntry(
            ts: "2026-12-23T08:00:03.000Z", level: "warn", category: "probe",
            event: "host.snapshot.slow", durationMs: 1680, host: "lab-gpu", source: "porticod", detail: "slow probe"
        )
        let daemonError = TestFixtures.telemetryLogEntry(
            ts: "2026-12-23T08:00:05.000Z", level: "error", category: "ssh",
            event: "auth.failed", durationMs: 420, host: "prod-01", source: "porticod",
            errorCode: "auth_failed", detail: "publickey rejected"
        )
        router.telemetryLogs = [daemonInfo, daemonWarn, daemonError]
        router.registerEncodable("telemetry.config.set") { params -> TelemetryConfigModel in
            router.telemetryConfig = TelemetryConfigModel(verbose_logging: try XCTUnwrap(params["verbose_logging"] as? Bool))
            return router.telemetryConfig
        }
        let daemonZipPath = tempLoggerDir.appendingPathComponent("daemon-diag.zip").path
        router.registerEncodable("telemetry.export_diag", value: DiagExportResultModel(
            output_path: daemonZipPath, days_included: 7, log_entries_included: 42,
            recent_errors_included: 2, bytes_written: 8192, files_included: 4, format: "zip"
        ))

        let store = makeIsolatedStore(router: router)

        // 1. Load & toggle verbose logging via RPC
        store.verboseLoggingEnabled = false
        await store.loadTelemetryConfig()
        XCTAssertTrue(store.verboseLoggingEnabled)
        XCTAssertEqual(router.callCount(for: "telemetry.config.get"), 1)

        await store.setVerboseLogging(false)
        XCTAssertFalse(store.verboseLoggingEnabled)
        XCTAssertEqual(router.lastParams(for: "telemetry.config.set")?["verbose_logging"] as? Bool, false)
        XCTAssertTrue(store.toastMessage?.contains("关闭详细日志") == true)

        await store.setVerboseLogging(true)
        XCTAssertTrue(store.verboseLoggingEnabled)
        XCTAssertEqual(router.lastParams(for: "telemetry.config.set")?["verbose_logging"] as? Bool, true)
        XCTAssertTrue(store.toastMessage?.contains("开启内部详细诊断日志") == true)

        // 2. Refresh & merge diagnostic logs + DiagnosticLogFilter checks
        ClientLogger.shared.info("ui", "settings.opened", detail: "tab=diagnostics")
        ClientLogger.shared.flush()
        await store.loadRecentDiagnosticLogs(limit: 50)
        XCTAssertEqual(router.lastParams(for: "telemetry.logs")?["limit"] as? Int, 50)
        XCTAssertGreaterThanOrEqual(store.recentDiagnosticLogs.count, 4)
        XCTAssertTrue(store.recentDiagnosticLogs.contains(where: { $0.event == "auth.failed" }))
        XCTAssertTrue(store.recentDiagnosticLogs.contains(where: { $0.event == "settings.opened" }))

        let clientEntry = try XCTUnwrap(store.recentDiagnosticLogs.first(where: { $0.isClientSource }))
        XCTAssertTrue(DiagnosticLogFilter.all.matches(clientEntry))
        XCTAssertTrue(DiagnosticLogFilter.clientGui.matches(clientEntry))
        XCTAssertFalse(DiagnosticLogFilter.daemon.matches(clientEntry))
        XCTAssertTrue(DiagnosticLogFilter.daemon.matches(daemonWarn))
        XCTAssertTrue(DiagnosticLogFilter.errorsAndWarnings.matches(daemonWarn))
        XCTAssertTrue(DiagnosticLogFilter.errorsAndWarnings.matches(daemonError))
        XCTAssertFalse(DiagnosticLogFilter.errorsAndWarnings.matches(daemonInfo))

        await store.loadRecentDiagnosticLogs(level: "error", limit: 20)
        XCTAssertEqual(router.lastParams(for: "telemetry.logs")?["level"] as? String, "error")
        XCTAssertTrue(store.recentDiagnosticLogs.allSatisfy { $0.level.lowercased() == "error" })

        // 3. Export diagnostic bundle via daemon RPC (no Finder popup)
        let exported = await store.exportDiagnosticBundle(userNote: "SFTP slow on lab-gpu", revealInFinder: false)
        XCTAssertEqual(exported?.output_path, daemonZipPath)
        XCTAssertEqual(exported?.format, "zip")
        XCTAssertEqual(store.lastDiagExportPath, daemonZipPath)
        XCTAssertFalse(store.isExportingDiagnostics)
        let exportParams = try XCTUnwrap(router.lastParams(for: "telemetry.export_diag"))
        XCTAssertEqual(exportParams["days"] as? Int, 7)
        XCTAssertEqual(exportParams["format"] as? String, "zip")
        XCTAssertEqual(exportParams["user_note"] as? String, "SFTP slow on lab-gpu")
        XCTAssertNotNil(exportParams["client_env"] as? [String: Any])

        // 4. Daemon export failure transparently triggers offline Zip fallback into isolated temp dir
        router.registerError("telemetry.export_diag", code: "daemon_offline", message: "porticod unreachable")
        let offlineExport = await store.exportDiagnosticBundle(userNote: "offline test note", revealInFinder: false)
        XCTAssertEqual(offlineExport?.format, "zip")
        XCTAssertTrue(offlineExport?.output_path.hasPrefix(tempLoggerDir.path) == true)
        XCTAssertTrue(FileManager.default.fileExists(atPath: offlineExport?.output_path ?? ""))
        XCTAssertEqual(store.lastDiagExportPath, offlineExport?.output_path)
        XCTAssertFalse(store.isExportingDiagnostics)

        // 5. Verbose config RPC failure reports errorMessage
        router.registerError("telemetry.config.set", code: "perm_denied", message: "telemetry write error")
        await store.setVerboseLogging(false)
        XCTAssertTrue(store.errorMessage?.contains("telemetry write error") == true)
    }

    func testSettingsViewAndDiagnosticsCardRenderAllStatesInLightAndDark() throws {
        let sampleLogs: [TelemetryLogEntryModel] = [
            TestFixtures.telemetryLogEntry(
                ts: "2026-12-23T08:05:10.120Z", level: "error", category: "ssh",
                event: "host.connect_failed", durationMs: 2150, host: "prod-01",
                source: "porticod", errorCode: "timeout", detail: "connection timed out after 2000ms"
            ),
            TestFixtures.telemetryLogEntry(
                ts: "2026-12-23T08:04:55.000Z", level: "warn", category: "probe",
                event: "host.snapshot.slow", durationMs: 1420, host: "lab-gpu",
                source: "porticod", detail: "docker stats exceeded 1s"
            ),
            TestFixtures.telemetryLogEntry(
                ts: "2026-12-23T08:04:30.000Z", level: "info", category: "ui",
                event: "settings.theme_changed", durationMs: 3, host: nil,
                source: "macos-app", detail: "theme=nord"
            )
        ]

        // 1. SettingsView: Modern daemon healthy
        let healthyRouter = MockDaemonRouter()
        healthyRouter.daemonStatus = TestFixtures.modernDaemonStatus(hostCount: 4)
        healthyRouter.telemetryConfig = TelemetryConfigModel(verbose_logging: true)
        healthyRouter.telemetryLogs = sampleLogs
        healthyRouter.registerEncodable("sftp.bundled_helpers", value: [
            WireBundledHelperInfo(os: "linux", arch: "x86_64", size_bytes: 1_842_000),
            WireBundledHelperInfo(os: "linux", arch: "aarch64", size_bytes: 1_795_000)
        ])
        let healthyStore = makeIsolatedStore(router: healthyRouter)
        healthyStore.daemonStatus = healthyRouter.daemonStatus
        healthyStore.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 3)
        healthyStore.deviceKeyStorageKind = .keychain
        healthyStore.networkPolicy.persistent_terminal_tmux = true
        healthyStore.globalHotkeyEnabled = true
        healthyStore.globalHotkeyRegistered = true
        healthyStore.verboseLoggingEnabled = true
        healthyStore.recentDiagnosticLogs = sampleLogs
        healthyStore.lastDiagExportPath = "/tmp/portico-diag-20261223.zip"
        RemoteFilesCoordinator.shared.bundledHelpers = [WireBundledHelperInfo(os: "linux", arch: "x86_64", size_bytes: 1_842_000)]
        try assertRendersBothSchemes(SettingsView(store: healthyStore), width: 960, height: 900, minBytes: 1000)

        // 2. SettingsView: Legacy daemon warning + legacy .device_key file + hotkey conflict banner
        let legacyRouter = MockDaemonRouter()
        legacyRouter.daemonStatus = TestFixtures.legacyDaemonStatus(hostCount: 1)
        legacyRouter.telemetryConfig = TelemetryConfigModel(verbose_logging: false)
        let legacyStore = makeIsolatedStore(router: legacyRouter)
        let legacyDir = URL(fileURLWithPath: legacyStore.client.dataDir, isDirectory: true)
        try FileManager.default.createDirectory(at: legacyDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: legacyDir) }
        try "legacy-test-key\n".write(
            to: URL(fileURLWithPath: LocalDeviceKeyStore.keyFilePath(dataDir: legacyStore.client.dataDir)),
            atomically: true, encoding: .utf8
        )
        legacyStore.daemonStatus = legacyRouter.daemonStatus
        legacyStore.vaultStatus = TestFixtures.vaultLocked(secretCount: 1)
        legacyStore.deviceKeyStorageKind = .legacyFile
        legacyStore.globalHotkeyEnabled = true
        legacyStore.globalHotkeyRegistered = false
        legacyStore.autoRefreshEnabled = false
        legacyStore.verboseLoggingEnabled = false
        RemoteFilesCoordinator.shared.bundledHelpers = []
        try assertRendersBothSchemes(SettingsView(store: legacyStore), width: 960, height: 900, minBytes: 1000)

        // 3. SettingsView: Disconnected daemon
        let disconnectedStore = makeIsolatedStore(router: MockDaemonRouter())
        disconnectedStore.daemonStatus = nil
        disconnectedStore.vaultStatus = nil
        disconnectedStore.deviceKeyStorageKind = .uninitialized
        try assertRendersBothSchemes(SettingsView(store: disconnectedStore), width: 960, height: 900, minBytes: 1000)

        // 4. DiagnosticsSettingsCard: Empty logs (verbose ON), populated logs (verbose ON & OFF)
        let diagRouter = MockDaemonRouter()
        diagRouter.telemetryConfig = TelemetryConfigModel(verbose_logging: true)
        diagRouter.telemetryLogs = []
        let diagStore = makeIsolatedStore(router: diagRouter)
        diagStore.verboseLoggingEnabled = true
        diagStore.recentDiagnosticLogs = []
        try assertRendersBothSchemes(DiagnosticsSettingsCard(store: diagStore).padding(16), width: 880, height: 420)

        diagRouter.telemetryLogs = sampleLogs
        diagStore.recentDiagnosticLogs = sampleLogs
        diagStore.lastDiagExportPath = "/tmp/portico-diag-20261223.zip"
        try assertRendersBothSchemes(DiagnosticsSettingsCard(store: diagStore).padding(16), width: 880, height: 560, minBytes: 1000)

        diagRouter.telemetryConfig = TelemetryConfigModel(verbose_logging: false)
        diagStore.verboseLoggingEnabled = false
        try assertRendersBothSchemes(DiagnosticsSettingsCard(store: diagStore).padding(16), width: 880, height: 560, minBytes: 1000)
    }
}
