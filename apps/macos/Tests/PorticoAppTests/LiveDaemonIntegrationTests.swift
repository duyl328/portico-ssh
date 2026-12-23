import Darwin
import Foundation
import XCTest
@testable import PorticoApp

private enum LiveDaemonTestError: Error, LocalizedError {
    case binaryMissingWhenRequired(String)
    case daemonExitedEarly(status: Int32, logTail: String)
    case daemonReadyTimeout(socketPath: String, logTail: String)

    var errorDescription: String? {
        switch self {
        case .binaryMissingWhenRequired(let detail): return detail
        case .daemonExitedEarly(let status, let logTail):
            return "porticod exited prematurely with status \(status). Log:\n\(logTail)"
        case .daemonReadyTimeout(let socketPath, let logTail):
            return "Timed out waiting for porticod at \(socketPath). Log:\n\(logTail)"
        }
    }
}

/// Real `porticod` live Unix-domain-socket IPC integration tests for the macOS Swift client.
///
/// Each test spawns an isolated `porticod` instance under `/tmp/ptc-<8char>/` (keeping `sun_path`
/// well under macOS's 104-byte Unix socket limit), snapshots & restores environment variables,
/// `ClientLogger.shared.dataDir`, and `portico.*` `UserDefaults` keys, and cleans up in `tearDown`.
@MainActor
final class LiveDaemonIntegrationTests: XCTestCase {
    private var baseTempDir: String?
    private var dataDir: String?
    private var socketPath: String?
    private var daemonLogPath: String?
    private var daemonProcess: Process?

    private var didSnapshotIsolation = false
    private var savedEnvDataDir: String?
    private var savedEnvSocket: String?
    private var savedLoggerDataDir: String?
    private var savedPorticoDefaults: [String: Any] = [:]

    override func setUp() async throws {
        try await super.setUp()
        snapshotIsolationState()

        guard let binaryPath = try resolvePorticodBinary() else { return }

        let shortId = String(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(8).lowercased())
        let base = "/tmp/ptc-\(shortId)"
        let data = "\(base)/d"
        let sock = "\(base)/d.sock"
        let logFile = "\(base)/daemon.log"

        XCTAssertLessThan(sock.utf8.count, 104, "Unix socket path must stay under macOS sun_path 104-byte limit")

        try FileManager.default.createDirectory(atPath: data, withIntermediateDirectories: true)
        FileManager.default.createFile(atPath: logFile, contents: nil)

        baseTempDir = base
        dataDir = data
        socketPath = sock
        daemonLogPath = logFile

        setenv("PORTICO_DATA_DIR", data, 1)
        setenv("PORTICO_SOCKET", sock, 1)
        ClientLogger.shared.configure(dataDir: data)

        try await spawnAndWaitForDaemon(binaryPath: binaryPath, dataDir: data, socketPath: sock, logPath: logFile)
    }

    override func tearDown() async throws {
        terminateDaemonIfRunning()

        ClientLogger.shared.flush()
        if let savedLoggerDataDir {
            ClientLogger.shared.configure(dataDir: savedLoggerDataDir)
            ClientLogger.shared.flush()
        }

        if let baseTempDir {
            try? FileManager.default.removeItem(atPath: baseTempDir)
        }
        restoreIsolationState()

        baseTempDir = nil
        dataDir = nil
        socketPath = nil
        daemonLogPath = nil
        daemonProcess = nil

        try await super.tearDown()
    }

    // MARK: - Isolation & Daemon Lifecycle Helpers

    private func snapshotIsolationState() {
        savedEnvDataDir = getenv("PORTICO_DATA_DIR").map { String(cString: $0) }
        savedEnvSocket = getenv("PORTICO_SOCKET").map { String(cString: $0) }
        savedLoggerDataDir = ClientLogger.shared.dataDir
        savedPorticoDefaults = UserDefaults.standard.dictionaryRepresentation().filter { $0.key.hasPrefix("portico.") }
        didSnapshotIsolation = true
    }

    private func restoreIsolationState() {
        guard didSnapshotIsolation else { return }
        didSnapshotIsolation = false

        if let val = savedEnvDataDir { setenv("PORTICO_DATA_DIR", val, 1) } else { unsetenv("PORTICO_DATA_DIR") }
        if let val = savedEnvSocket { setenv("PORTICO_SOCKET", val, 1) } else { unsetenv("PORTICO_SOCKET") }

        let defaults = UserDefaults.standard
        for key in defaults.dictionaryRepresentation().keys where key.hasPrefix("portico.") && savedPorticoDefaults[key] == nil {
            defaults.removeObject(forKey: key)
        }
        for (key, value) in savedPorticoDefaults {
            defaults.set(value, forKey: key)
        }
        savedPorticoDefaults.removeAll()
    }

    private func resolvePorticodBinary() throws -> String? {
        let fm = FileManager.default
        let env = ProcessInfo.processInfo.environment
        let requireLive = env["PORTICO_REQUIRE_LIVE_DAEMON"] == "1"

        if let envBin = env["PORTICOD_BIN"], !envBin.isEmpty {
            if fm.isExecutableFile(atPath: envBin) { return envBin }
            if requireLive {
                let msg = "PORTICO_REQUIRE_LIVE_DAEMON=1 and PORTICOD_BIN='\(envBin)' is not executable"
                XCTFail(msg)
                throw LiveDaemonTestError.binaryMissingWhenRequired(msg)
            }
        }

        let searchRoots = [
            URL(fileURLWithPath: #filePath).deletingLastPathComponent(),
            URL(fileURLWithPath: fm.currentDirectoryPath, isDirectory: true)
        ]
        for start in searchRoots {
            var cursor = start
            for _ in 0..<8 {
                for rel in ["target/debug/porticod", "target/release/porticod"] {
                    let candidate = cursor.appendingPathComponent(rel).path
                    if fm.isExecutableFile(atPath: candidate) { return candidate }
                }
                let parent = cursor.deletingLastPathComponent()
                if parent.path == cursor.path { break }
                cursor = parent
            }
        }

        if requireLive {
            let msg = "PORTICO_REQUIRE_LIVE_DAEMON=1 but porticod binary was not found; run cargo build -p portico-daemon"
            XCTFail(msg)
            throw LiveDaemonTestError.binaryMissingWhenRequired(msg)
        }
        throw XCTSkip("porticod binary not built; run cargo build -p portico-daemon or scripts/verify-all.sh")
    }

    private func spawnAndWaitForDaemon(
        binaryPath: String,
        dataDir: String,
        socketPath: String,
        logPath: String
    ) async throws {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: binaryPath)
        proc.arguments = ["--data-dir", dataDir, "--socket", socketPath]

        var env = ProcessInfo.processInfo.environment
        env["PORTICO_DATA_DIR"] = dataDir
        env["PORTICO_SOCKET"] = socketPath
        proc.environment = env

        let logHandle = try FileHandle(forWritingTo: URL(fileURLWithPath: logPath))
        proc.standardOutput = logHandle
        proc.standardError = logHandle

        try proc.run()
        try? logHandle.close()
        daemonProcess = proc

        let probeClient = DaemonClient()
        for _ in 0..<100 {
            if !proc.isRunning {
                throw LiveDaemonTestError.daemonExitedEarly(status: proc.terminationStatus, logTail: readDaemonLogTail())
            }
            if (try? await probeClient.call("daemon.status") as DaemonStatus) != nil { return }
            try await Task.sleep(nanoseconds: 50_000_000)
        }
        throw LiveDaemonTestError.daemonReadyTimeout(socketPath: socketPath, logTail: readDaemonLogTail())
    }

    private func terminateDaemonIfRunning() {
        guard let proc = daemonProcess else { return }
        if proc.isRunning {
            let pid = proc.processIdentifier
            kill(pid, SIGTERM)
            let deadline = Date().addingTimeInterval(3.0)
            while proc.isRunning && Date() < deadline {
                usleep(25_000)
            }
            if proc.isRunning { kill(pid, SIGKILL) }
            proc.waitUntilExit()
        }
        XCTAssertFalse(proc.isRunning, "Spawned porticod process must be fully terminated in tearDown")
    }

    private func readDaemonLogTail() -> String {
        guard let logPath = daemonLogPath,
              let content = try? String(contentsOfFile: logPath, encoding: .utf8)
        else { return "<no log>" }
        return String(content.suffix(2000))
    }

    private func canonicalPath(_ path: String) -> String {
        URL(fileURLWithPath: path).resolvingSymlinksInPath().path
    }

    private func assertRpcError<T>(
        expectedCode: String? = nil,
        file: StaticString = #filePath,
        line: UInt = #line,
        _ operation: () async throws -> T
    ) async -> (code: String, message: String)? {
        do {
            _ = try await operation()
            XCTFail("Expected DaemonError.rpcError but call succeeded", file: file, line: line)
            return nil
        } catch let DaemonError.rpcError(code, message) {
            if let expectedCode {
                XCTAssertEqual(code, expectedCode, "Unexpected RPC error code: \(message)", file: file, line: line)
            }
            return (code, message)
        } catch {
            XCTFail("Expected DaemonError.rpcError, got \(error)", file: file, line: line)
            return nil
        }
    }

    private func addTestHost(via client: DaemonClient, name: String) async throws -> PorticoHost {
        try await client.call(
            "host.add",
            params: [
                "name": name,
                "username": "ops",
                "endpoints": [["label": "LAN", "address": "10.99.0.10", "port": 22, "priority": 0, "locked": false]],
                "auth": ["type": "agent_or_default"],
                "probe_policy": ["mode": "off", "interval_secs": 5, "collect_docker": false, "collect_gpu": false]
            ]
        )
    }

    // MARK: - 1. Daemon Bootstrap & daemon.status

    func testDaemonBootstrapAndStatusCapabilities() async throws {
        let client = DaemonClient()
        XCTAssertEqual(client.dataDir, dataDir)
        XCTAssertEqual(client.socketPath, socketPath)

        try await client.ensureRunning()
        let status: DaemonStatus = try await client.call("daemon.status")

        XCTAssertEqual(status.protocol_version, "0.2")
        XCTAssertFalse(status.version.isEmpty)
        XCTAssertEqual(status.pid, UInt32(try XCTUnwrap(daemonProcess?.processIdentifier)))
        XCTAssertEqual(canonicalPath(status.data_dir), canonicalPath(try XCTUnwrap(dataDir)))
        XCTAssertEqual(canonicalPath(status.socket_path), canonicalPath(try XCTUnwrap(socketPath)))
        XCTAssertEqual(status.host_count, 0)
        XCTAssertFalse(status.vault_initialized)
        XCTAssertFalse(status.vault_unlocked)
        XCTAssertFalse(status.hasActiveBackgroundWork)

        for cap in [
            "hosts", "vault", "ai_async_exec", "sftp_pipelined", "host_services",
            "host_services_ops", "tunnels_persistent", "socks5_dynamic",
            "commands_full_crud", "telemetry", "telemetry_verbose_config"
        ] {
            XCTAssertTrue(status.supports(cap), "Expected capability '\(cap)' in \(status.capabilities ?? [])")
        }
    }

    // MARK: - 2. Host Lifecycle CRUD, BastionShell Validation & Security Policy

    func testHostLifecycleCrudBastionValidationAndSecurityPolicy() async throws {
        let store = AppStore()
        let client = store.client

        // host.add with multi-endpoint + tags + group + profile
        let added = await store.addHost(
            name: "gpu-lab-01",
            group: "实验室",
            tags: ["gpu", "cuda", "lab"],
            username: "researcher",
            endpoints: [
                EndpointDraft(label: "LAN", address: "192.168.10.50", port: "22"),
                EndpointDraft(label: "Tailscale", address: "100.64.0.50", port: "2222")
            ],
            authDict: ["type": "agent_or_default"],
            hardware: "RTX 4090 x2",
            purpose: "Model training",
            workDir: "/srv/workspace",
            caution: "Do not reboot during active runs",
            showInStatus: false,
            enrollPassword: nil,
            autoEnrollKey: false
        )
        XCTAssertTrue(added, "AppStore.addHost failed: \(store.errorMessage ?? "nil")")

        // host.list verifies all fields persisted
        let listed: [PorticoHost] = try await client.call("host.list")
        XCTAssertEqual(listed.count, 1)
        let created = try XCTUnwrap(listed.first)
        XCTAssertEqual(created.name, "gpu-lab-01")
        XCTAssertEqual(created.group, "实验室")
        XCTAssertEqual(created.username, "researcher")
        XCTAssertEqual(created.tags, ["gpu", "cuda", "lab"])
        XCTAssertEqual(created.endpoints.map(\.label), ["LAN", "Tailscale"])
        XCTAssertEqual(created.endpoints.map(\.address), ["192.168.10.50", "100.64.0.50"])
        XCTAssertEqual(created.endpoints.map(\.port), [22, 2222])
        XCTAssertEqual(created.profile.hardware, "RTX 4090 x2")
        XCTAssertEqual(created.profile.purpose, "Model training")
        XCTAssertEqual(created.profile.work_dir, "/srv/workspace")
        XCTAssertEqual(created.profile.cautions, ["Do not reboot during active runs"])

        // host.update via AppStore
        let updatedOk = await store.updateHost(
            host: created,
            name: "gpu-lab-01-renamed",
            group: "公司内网",
            tags: ["gpu", "staging"],
            username: "mlops",
            endpoints: [
                EndpointDraft(existingId: created.endpoints[0].id, label: "LAN", address: "192.168.10.55", port: "22"),
                EndpointDraft(existingId: created.endpoints[1].id, label: "VPN", address: "10.8.0.55", port: "2200")
            ],
            authDict: ["type": "agent_or_default"],
            proxyJump: "",
            workDir: "/srv/ml",
            hardware: "RTX 4090 x4",
            showInStatus: false
        )
        XCTAssertTrue(updatedOk, "AppStore.updateHost failed: \(store.errorMessage ?? "nil")")
        XCTAssertEqual(store.hosts.first?.name, "gpu-lab-01-renamed")
        XCTAssertEqual(store.hosts.first?.username, "mlops")
        XCTAssertEqual(store.hosts.first?.tags, ["gpu", "staging"])
        XCTAssertEqual(store.hosts.first?.profile.work_dir, "/srv/ml")

        // host.update with valid BastionShell steps succeeds
        let bastionUpdated: HostSecurityMetadata = try await client.call(
            "host.update",
            params: [
                "host": created.id,
                "transport_mode": [
                    "type": "bastion_shell",
                    "steps": [["expect": "Select target:", "send": "2", "send_newline": true, "timeout_ms": 8000]],
                    "ready_prompt": "$ "
                ]
            ]
        )
        XCTAssertEqual(
            bastionUpdated.transport_mode,
            .bastionShell(steps: [BastionStep(expect: "Select target:", send: "2", send_newline: true, timeout_ms: 8000)], readyPrompt: "$ ")
        )

        // host.update rejects BastionShell steps with plaintext passwords or OTP prompts without leaking secrets
        let sendSecretErr = await assertRpcError(expectedCode: "invalid_input") {
            let _: PorticoHost = try await client.call(
                "host.update",
                params: [
                    "host": created.id,
                    "transport_mode": [
                        "type": "bastion_shell",
                        "steps": [["expect": "Select host:", "send": "password=SuperSecretValue99"]]
                    ]
                ]
            )
        }
        XCTAssertNotNil(sendSecretErr)
        XCTAssertFalse(sendSecretErr?.message.contains("SuperSecretValue99") ?? true)

        let expectSecretErr = await assertRpcError(expectedCode: "invalid_input") {
            let _: PorticoHost = try await client.call(
                "host.update",
                params: [
                    "host": created.id,
                    "transport_mode": [
                        "type": "bastion_shell",
                        "steps": [["expect": "Enter Verification Code:", "send": "482910"]]
                    ]
                ]
            )
        }
        XCTAssertNotNil(expectSecretErr)
        XCTAssertFalse(expectSecretErr?.message.contains("482910") ?? true)

        // host.security_policy.set: set tier, paths, Touch ID sudo, countdown_secs
        let setPolicy = try await store.updateHostSecurityPolicy(
            host: created.id,
            tier: .staging,
            allowedWritePaths: ["/srv/ml", "/tmp/scratch"],
            denyPaths: ["/etc/shadow", "/root/.ssh"],
            touchIdSudoEnabled: true,
            countdownSecs: .some(12)
        )
        XCTAssertEqual(setPolicy.tier, .staging)
        XCTAssertEqual(setPolicy.security_policy.allowed_write_paths, ["/srv/ml", "/tmp/scratch"])
        XCTAssertEqual(setPolicy.security_policy.deny_paths, ["/etc/shadow", "/root/.ssh"])
        XCTAssertTrue(setPolicy.security_policy.touch_id_sudo_enabled)
        XCTAssertEqual(setPolicy.security_policy.countdown_secs, 12)

        await store.refreshHostSecurityMetadata()
        let persistedMeta = store.hostSecurityMetadata(for: created.id)
        XCTAssertEqual(persistedMeta.tier, .staging)
        XCTAssertEqual(persistedMeta.security_policy.countdown_secs, 12)
        XCTAssertEqual(persistedMeta.transport_mode, bastionUpdated.transport_mode)

        // host.security_policy.set: clear countdown_secs (null) and upgrade tier to prod
        let clearedPolicy = try await store.updateHostSecurityPolicy(host: created.id, tier: .prod, countdownSecs: .some(nil))
        XCTAssertEqual(clearedPolicy.tier, .prod)
        XCTAssertNil(clearedPolicy.security_policy.countdown_secs)
        XCTAssertEqual(clearedPolicy.security_policy.allowed_write_paths, ["/srv/ml", "/tmp/scratch"])

        await store.refreshHostSecurityMetadata()
        XCTAssertNil(store.hostSecurityMetadata(for: created.id).security_policy.countdown_secs)
        XCTAssertEqual(store.hostTier(for: created.id), .prod)

        // host.remove
        await store.removeHost(try XCTUnwrap(store.hosts.first))
        XCTAssertTrue(store.hosts.isEmpty)
        let afterRemove: [PorticoHost] = try await client.call("host.list")
        XCTAssertTrue(afterRemove.isEmpty)
        let finalStatus: DaemonStatus = try await client.call("daemon.status")
        XCTAssertEqual(finalStatus.host_count, 0)
    }

    // MARK: - 3. Vault Lifecycle CRUD

    func testVaultLifecycleCrud() async throws {
        let client = DaemonClient()
        let passphrase = "live-daemon-e2e-passphrase"

        let initial: VaultStatus = try await client.call("vault.status")
        XCTAssertFalse(initial.initialized)
        XCTAssertFalse(initial.unlocked)
        XCTAssertEqual(initial.secret_count, 0)
        _ = await assertRpcError { let _: [VaultSecretMeta] = try await client.call("vault.list") }

        // vault.init
        let initialized: VaultStatus = try await client.call("vault.init", params: ["passphrase": passphrase])
        XCTAssertTrue(initialized.initialized && initialized.unlocked && initialized.secret_count == 0)
        let daemonAfterInit: DaemonStatus = try await client.call("daemon.status")
        XCTAssertTrue(daemonAfterInit.vault_initialized && daemonAfterInit.vault_unlocked)

        // vault.lock + locked rejection + wrong passphrase rejection
        let locked: VaultStatus = try await client.call("vault.lock")
        XCTAssertTrue(locked.initialized && !locked.unlocked)
        _ = await assertRpcError(expectedCode: "vault_locked") {
            let _: [VaultSecretMeta] = try await client.call("vault.list")
        }
        _ = await assertRpcError(expectedCode: "invalid_passphrase") {
            let _: VaultStatus = try await client.call("vault.unlock", params: ["passphrase": "wrong-passphrase"])
        }

        // vault.unlock
        let unlocked: VaultStatus = try await client.call("vault.unlock", params: ["passphrase": passphrase])
        XCTAssertTrue(unlocked.initialized && unlocked.unlocked)

        // vault.put_secret (password & SSH private key)
        let pwMeta: VaultSecretMeta = try await client.call(
            "vault.put_secret",
            params: ["name": "lab-root-password", "payload": ["kind": "password", "password": "test-only-password-value"]]
        )
        XCTAssertEqual(pwMeta.name, "lab-root-password")
        XCTAssertEqual(pwMeta.kind, "password")
        XCTAssertNil(pwMeta.public_key)

        let fakePem = "-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAABG5vbmU=\n-----END OPENSSH PRIVATE KEY-----"
        let fakePub = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITestOnlyPublicKeyForLiveE2E portico@test"
        let keyMeta: VaultSecretMeta = try await client.call(
            "vault.put_secret",
            params: [
                "name": "deploy-ed25519",
                "payload": ["kind": "ssh_private_key", "private_key_pem": fakePem, "public_key": fakePub]
            ]
        )
        XCTAssertEqual(keyMeta.kind, "ssh_private_key")
        XCTAssertEqual(keyMeta.public_key, fakePub)

        // Reserved internal sudo namespace is rejected on generic vault.put_secret
        _ = await assertRpcError(expectedCode: "invalid_input") {
            let _: VaultSecretMeta = try await client.call(
                "vault.put_secret",
                params: ["name": "__portico_sudo_host__:forbidden", "payload": ["kind": "password", "password": "nope"]]
            )
        }

        // vault.list + vault.reveal_secret
        let list: [VaultSecretMeta] = try await client.call("vault.list")
        XCTAssertEqual(Set(list.map(\.id)), Set([pwMeta.id, keyMeta.id]))

        let revealedPw: RevealedVaultSecret = try await client.call("vault.reveal_secret", params: ["query": pwMeta.id])
        XCTAssertEqual(revealedPw.payload.password, "test-only-password-value")
        let revealedKey: RevealedVaultSecret = try await client.call("vault.reveal_secret", params: ["query": keyMeta.id])
        XCTAssertEqual(revealedKey.payload.private_key_pem, fakePem)
        XCTAssertEqual(revealedKey.payload.public_key, fakePub)

        // vault.delete_secret
        let deletedPw: VaultSecretMeta = try await client.call("vault.delete_secret", params: ["query": pwMeta.id])
        XCTAssertEqual(deletedPw.id, pwMeta.id)
        let afterFirstDelete: [VaultSecretMeta] = try await client.call("vault.list")
        XCTAssertEqual(afterFirstDelete.map(\.id), [keyMeta.id])

        let deletedKey: VaultSecretMeta = try await client.call("vault.delete_secret", params: ["query": keyMeta.id])
        XCTAssertEqual(deletedKey.id, keyMeta.id)
        let finalList: [VaultSecretMeta] = try await client.call("vault.list")
        XCTAssertTrue(finalList.isEmpty)
        let finalStatus: VaultStatus = try await client.call("vault.status")
        XCTAssertEqual(finalStatus.secret_count, 0)
    }

    // MARK: - 4. Atomic Commands, Playbooks & Scoped Policy Rules CRUD

    func testAtomicCommandsPlaybooksAndScopedPolicyRulesCrud() async throws {
        let store = AppStore()
        let client = store.client

        // Atomic commands: cmd.add / cmd.list / cmd.update
        let addDiskErr = await store.saveAtomicCommand(
            name: "check-disk",
            description: "Inspect disk usage for mount point",
            riskLevel: "read_only",
            template: "df -h {{mount}}",
            params: [AtomicParamSpecModel(name: "mount", description: "Mount path", required: false, default_value: "/")],
            tags: ["linux", "ops"]
        )
        XCTAssertNil(addDiskErr)
        let addWorkerErr = await store.saveAtomicCommand(
            name: "restart-worker",
            description: "Restart background worker service",
            riskLevel: "controlled",
            template: "systemctl restart portico-worker",
            params: [],
            tags: ["prod"]
        )
        XCTAssertNil(addWorkerErr)

        let commands: [AtomicCommandModel] = try await client.call("cmd.list")
        XCTAssertEqual(commands.count, 2)
        let diskCmd = try XCTUnwrap(commands.first(where: { $0.name == "check-disk" }))
        let workerCmd = try XCTUnwrap(commands.first(where: { $0.name == "restart-worker" }))
        XCTAssertEqual(diskCmd.params?.first?.default_value, "/")
        XCTAssertEqual(workerCmd.risk_level, "controlled")

        let updateDiskErr = await store.saveAtomicCommand(
            editingQuery: diskCmd.id,
            name: "check-disk",
            description: "Updated disk check",
            riskLevel: "read_only",
            template: "df -hT {{mount}}",
            params: diskCmd.params ?? [],
            tags: ["linux"]
        )
        XCTAssertNil(updateDiskErr)
        XCTAssertEqual(store.atomicCommands.first(where: { $0.id == diskCmd.id })?.command_template, "df -hT {{mount}}")

        // Playbook CRUD: cmd.playbook_add / cmd.playbook_list / cmd.playbook_update / cmd.playbook_remove
        let addPbErr = await store.savePlaybook(
            name: "service-health-cycle",
            description: "Check disk then restart worker",
            steps: ["check-disk", "restart-worker"],
            tags: ["prod"]
        )
        XCTAssertNil(addPbErr)
        let playbooks: [PlaybookModel] = try await client.call("cmd.playbook_list")
        let pb = try XCTUnwrap(playbooks.first)
        XCTAssertEqual(pb.name, "service-health-cycle")
        XCTAssertEqual(pb.steps.map(\.command_id), [diskCmd.id, workerCmd.id])
        XCTAssertEqual(pb.target_tags, ["prod"])

        let updatePbErr = await store.savePlaybook(
            editingQuery: pb.id,
            name: "service-health-cycle",
            description: "Disk check only",
            steps: [diskCmd.id],
            tags: ["linux"]
        )
        XCTAssertNil(updatePbErr)
        let updatedPbs: [PlaybookModel] = try await client.call("cmd.playbook_list")
        XCTAssertEqual(updatedPbs.first?.steps.map(\.command_id), [diskCmd.id])

        await store.removePlaybook(pb.id)
        let pbsAfterRemove: [PlaybookModel] = try await client.call("cmd.playbook_list")
        XCTAssertTrue(pbsAfterRemove.isEmpty)

        // Scoped Policy Rules CRUD: cmd.policy_add / cmd.policy_list / cmd.policy_remove
        let hostRule = try await store.addScopedPolicyRule(
            pattern: "rm -rf /srv",
            riskLevel: "high_risk",
            reason: "Protect production data directory",
            scope: .host("prod-api"),
            effect: .deny
        )
        let tierRule = try await store.addScopedPolicyRule(
            pattern: "systemctl restart",
            riskLevel: "controlled",
            reason: "Allow countdown rollout on staging",
            scope: .tier(.staging),
            effect: .countdownAuto
        )

        let rules: [ExtendedPolicyRuleModel] = try await client.call("cmd.policy_list")
        XCTAssertEqual(rules.count, 2)
        XCTAssertTrue(rules.contains(where: { $0.id == hostRule.id && $0.scope == .host("prod-api") && $0.effect == .deny }))
        XCTAssertTrue(rules.contains(where: { $0.id == tierRule.id && $0.scope == .tier(.staging) && $0.effect == .countdownAuto }))

        await store.removePolicyRule(hostRule.id)
        await store.removePolicyRule(tierRule.id)
        let rulesAfterRemove: [ExtendedPolicyRuleModel] = try await client.call("cmd.policy_list")
        XCTAssertTrue(rulesAfterRemove.isEmpty)

        // cmd.remove
        await store.removeAtomicCommand(diskCmd.id)
        await store.removeAtomicCommand(workerCmd.id)
        let cmdsAfterRemove: [AtomicCommandModel] = try await client.call("cmd.list")
        XCTAssertTrue(cmdsAfterRemove.isEmpty)
    }

    // MARK: - 5. Port-Forward Persistent Rules CRUD

    func testPortForwardPersistentRulesCrud() async throws {
        let store = AppStore()
        let client = store.client
        let host = try await addTestHost(via: client, name: "tunnel-target")

        // Local -L and Dynamic SOCKS5 -D persistent rules (`startNow: false` avoids dialing synthetic address)
        let localErr = await store.saveAndStartPortForwardRule(
            host: host, kind: "local", label: "Grafana Dashboard",
            bindAddress: "127.0.0.1", localPort: 13000, remoteHost: "127.0.0.1", remotePort: 3000,
            autoStart: true, startNow: false
        )
        XCTAssertNil(localErr)
        let socksErr = await store.saveAndStartPortForwardRule(
            host: host, kind: "dynamic_socks5", label: "Lab SOCKS5 Proxy",
            bindAddress: "127.0.0.1", localPort: 11080, remoteHost: "127.0.0.1", remotePort: 0,
            autoStart: false, startNow: false
        )
        XCTAssertNil(socksErr)

        await store.refreshSavedPortForwardRules()
        XCTAssertEqual(store.savedPortForwardRules.count, 2)

        let rules: [PortForwardRuleStatusModel] = try await client.call("tunnel.rule_list")
        let localRule = try XCTUnwrap(rules.first(where: { $0.rule.kind == "local" }))
        XCTAssertEqual(localRule.rule.kindFlag, "-L")
        XCTAssertEqual(localRule.rule.local_port, 13000)
        XCTAssertEqual(localRule.rule.remote_port, 3000)
        XCTAssertEqual(localRule.access_url, "http://127.0.0.1:13000")
        XCTAssertTrue(localRule.rule.auto_start && !localRule.active)

        let socksRule = try XCTUnwrap(rules.first(where: { $0.rule.kind == "dynamic_socks5" }))
        XCTAssertEqual(socksRule.rule.kindFlag, "-D")
        XCTAssertEqual(socksRule.rule.local_port, 11080)
        XCTAssertEqual(socksRule.access_url, "socks5h://127.0.0.1:11080")
        XCTAssertTrue(!socksRule.rule.auto_start && !socksRule.active)

        await store.toggleSavedRuleAutoStart(socksRule.rule.id, autoStart: true)
        let afterToggle: [PortForwardRuleStatusModel] = try await client.call("tunnel.rule_list")
        XCTAssertEqual(afterToggle.first(where: { $0.rule.id == socksRule.rule.id })?.rule.auto_start, true)

        await store.removeSavedPortForwardRule(localRule.rule.id)
        await store.removeSavedPortForwardRule(socksRule.rule.id)
        let afterRemove: [PortForwardRuleStatusModel] = try await client.call("tunnel.rule_list")
        XCTAssertTrue(afterRemove.isEmpty && store.savedPortForwardRules.isEmpty)
    }

    // MARK: - 6. Telemetry, Diagnostics, Watcher Heartbeat & Approval/KBI/JIT Lists

    func testTelemetryDiagnosticsWatcherHeartbeatAndPolicyLists() async throws {
        let store = AppStore()
        let client = store.client

        // telemetry.config.get & telemetry.config.set
        let initialCfg: TelemetryConfigModel = try await client.call("telemetry.config.get")
        XCTAssertTrue(initialCfg.verbose_logging)

        await store.setVerboseLogging(false)
        XCTAssertFalse(store.verboseLoggingEnabled)
        let disabledCfg: TelemetryConfigModel = try await client.call("telemetry.config.get")
        XCTAssertFalse(disabledCfg.verbose_logging)

        await store.setVerboseLogging(true)
        XCTAssertTrue(store.verboseLoggingEnabled)
        let reenabledCfg: TelemetryConfigModel = try await client.call("telemetry.config.get")
        XCTAssertTrue(reenabledCfg.verbose_logging)

        // telemetry.event + telemetry.logs (bounded poll for async JSONL writer)
        let eventResp: SimpleOkResult = try await client.call(
            "telemetry.event",
            params: [
                "kind": "ui_action", "level": "info", "name": "e2e.live_ipc_marker",
                "source": "macos-app", "detail": "live-daemon-integration-check"
            ]
        )
        XCTAssertTrue(eventResp.ok)

        var matchedLog: TelemetryLogEntryModel?
        for _ in 0..<50 {
            let logs: [TelemetryLogEntryModel] = try await client.call("telemetry.logs", params: ["limit": 50])
            if let hit = logs.first(where: { $0.event == "e2e.live_ipc_marker" }) {
                matchedLog = hit
                break
            }
            try await Task.sleep(nanoseconds: 30_000_000)
        }
        let logEntry = try XCTUnwrap(matchedLog, "Expected telemetry.logs to include recorded client event")
        XCTAssertEqual(logEntry.source, "macos-app")
        XCTAssertEqual(logEntry.detail, "live-daemon-integration-check")

        // approval.watcher_status -> approval.watcher_heartbeat -> approval.watcher_unregister
        let initialWatchers: WatcherStatusResponse = try await client.call("approval.watcher_status")
        XCTAssertEqual(initialWatchers.active_watchers, 0)

        let hbRaw = await store.sendWatcherHeartbeat(kind: "macos-menubar", ttlSecs: 30)
        let hb = try XCTUnwrap(hbRaw)
        XCTAssertTrue(hb.ok)
        XCTAssertEqual(hb.watcher_id, store.securityPolicyState.watcherId)
        XCTAssertEqual(hb.active_watchers, 1)

        await store.refreshWatcherStatus()
        XCTAssertEqual(store.securityPolicyState.watcherStatus?.active_watchers, 1)
        XCTAssertEqual(store.securityPolicyState.watcherStatus?.watchers.first?.kind, "macos-menubar")
        XCTAssertEqual(store.securityPolicyState.watcherStatus?.watchers.first?.watcher_id, store.securityPolicyState.watcherId)

        await store.unregisterWatcher()
        let afterUnregister: WatcherStatusResponse = try await client.call("approval.watcher_status")
        XCTAssertEqual(afterUnregister.active_watchers, 0)

        // approval.list, kbi.list, jit.list (+ jit.grant / jit.revoke roundtrip)
        let approvals: [ExtendedApprovalRecord] = try await client.call("approval.list", params: ["only_pending": true])
        XCTAssertTrue(approvals.isEmpty)

        let kbiChallenges: [KbiChallengeModel] = try await client.call("kbi.list")
        XCTAssertTrue(kbiChallenges.isEmpty)

        let initialJit: [JitGrantModel] = try await client.call("jit.list", params: ["include_inactive": false])
        XCTAssertTrue(initialJit.isEmpty)

        let grant = try await store.grantJit(
            scope: .tier(.staging),
            ttlSecs: 300,
            allowedPaths: ["/srv/app"],
            reason: "live e2e grant check"
        )
        XCTAssertEqual(grant.scope, .tier(.staging))
        XCTAssertEqual(grant.allowed_paths, ["/srv/app"])
        XCTAssertEqual(grant.max_risk, "controlled")
        XCTAssertTrue(grant.isActive() && !grant.allowsRisk("high_risk"))

        let activeJit: [JitGrantModel] = try await client.call("jit.list", params: ["include_inactive": false])
        XCTAssertEqual(activeJit.map(\.id), [grant.id])

        let revokeRes = try await store.revokeJit(id: grant.id)
        XCTAssertTrue(revokeRes.revoked)
        let finalJit: [JitGrantModel] = try await client.call("jit.list", params: ["include_inactive": false])
        XCTAssertTrue(finalJit.isEmpty)
    }
}
