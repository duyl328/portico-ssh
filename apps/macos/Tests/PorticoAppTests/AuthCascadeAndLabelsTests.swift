import XCTest
@testable import PorticoApp

@MainActor
final class AuthCascadeAndLabelsTests: XCTestCase {
    private var savedGroupPresets: Any?
    private var savedHostTags: Any?
    private var savedEndpointLabels: Any?
    private var savedDismissedUpgrades: Any?
    private var savedRequireBiometric: Any?

    override func setUp() async throws {
        let ud = UserDefaults.standard
        savedGroupPresets = ud.object(forKey: "portico.groupPresets")
        savedHostTags = ud.object(forKey: "portico.hostTags")
        savedEndpointLabels = ud.object(forKey: "portico.endpointLabels")
        savedDismissedUpgrades = ud.object(forKey: "portico.dismissedUpgradeKeys")
        savedRequireBiometric = ud.object(forKey: "portico.requireBiometricForSensitiveActions")

        ud.removeObject(forKey: "portico.groupPresets")
        ud.removeObject(forKey: "portico.hostTags")
        ud.removeObject(forKey: "portico.endpointLabels")
        ud.removeObject(forKey: "portico.dismissedUpgradeKeys")
        ud.removeObject(forKey: "portico.requireBiometricForSensitiveActions")
    }

    override func tearDown() async throws {
        let ud = UserDefaults.standard
        restore(ud, key: "portico.groupPresets", value: savedGroupPresets)
        restore(ud, key: "portico.hostTags", value: savedHostTags)
        restore(ud, key: "portico.endpointLabels", value: savedEndpointLabels)
        restore(ud, key: "portico.dismissedUpgradeKeys", value: savedDismissedUpgrades)
        restore(ud, key: "portico.requireBiometricForSensitiveActions", value: savedRequireBiometric)
    }

    private func restore(_ ud: UserDefaults, key: String, value: Any?) {
        if let v = value {
            ud.set(v, forKey: key)
        } else {
            ud.removeObject(forKey: key)
        }
    }

    private func makeHost(
        id: String = "host-1",
        name: String = "gomami-jp",
        group: String? = "服务器",
        tags: [String] = [],
        auth: AuthRef = AuthRef(type: "agent_or_default", secret_id: nil, path: nil)
    ) -> PorticoHost {
        PorticoHost(
            id: id,
            name: name,
            alias: nil,
            group: group,
            tags: tags,
            profile: HostProfile(),
            endpoints: [
                Endpoint(
                    id: "ep-1",
                    label: "东京专线",
                    address: "203.0.113.10",
                    port: 22,
                    priority: 0,
                    locked: false
                )
            ],
            username: "root",
            auth: auth,
            proxy_jump: nil,
            fingerprint: nil,
            probe_policy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: true, collect_gpu: true),
            created_at: "2026-12-20T00:00:00Z",
            updated_at: "2026-12-20T00:00:00Z"
        )
    }

    private func makeSecret(
        id: String,
        name: String,
        kind: String = "ssh_private_key",
        publicKey: String? = nil
    ) -> VaultSecretMeta {
        VaultSecretMeta(
            id: id,
            name: name,
            kind: kind,
            public_key: publicKey,
            created_at: "2026-12-20T00:00:00Z",
            updated_at: "2026-12-20T00:00:00Z",
            expires_at: nil
        )
    }

    func testNonDedicatedAuthReasonDetectsAllCredentialTypesAccurately() {
        let store = AppStore()
        store.vaultSecrets = [
            makeSecret(
                id: "sec-imported",
                name: "GoMami-JP",
                kind: "ssh_private_key",
                publicKey: "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIM4EdCU5"
            ),
            makeSecret(
                id: "sec-password",
                name: "pw-vps",
                kind: "password",
                publicKey: nil
            ),
            makeSecret(
                id: "sec-dedicated",
                name: "portico-gomami-jp",
                kind: "ssh_private_key",
                publicKey: "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIxxx portico:portico-gomami-jp"
            ),
            makeSecret(
                id: "sec-custom-dedicated",
                name: "my-custom-name",
                kind: "ssh_private_key",
                publicKey: "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIyyy portico:my-custom-name"
            )
        ]

        let externalHost = makeHost(auth: AuthRef(type: "external_key_file", secret_id: nil, path: "/Users/test/.ssh/id_ed25519"))
        XCTAssertEqual(
            store.nonDedicatedAuthReason(for: externalHost),
            .externalKeyFile(path: "/Users/test/.ssh/id_ed25519")
        )

        let agentHost = makeHost(auth: AuthRef(type: "agent_or_default", secret_id: nil, path: nil))
        XCTAssertEqual(store.nonDedicatedAuthReason(for: agentHost), .externalAgent)

        let importedKeyHost = makeHost(auth: AuthRef(type: "vault_secret", secret_id: "sec-imported", path: nil))
        XCTAssertEqual(
            store.nonDedicatedAuthReason(for: importedKeyHost),
            .importedOrSharedKey(secretName: "GoMami-JP")
        )

        let pwHost = makeHost(auth: AuthRef(type: "vault_secret", secret_id: "sec-password", path: nil))
        XCTAssertEqual(
            store.nonDedicatedAuthReason(for: pwHost),
            .vaultPassword(secretName: "pw-vps")
        )

        let dedicatedHost = makeHost(auth: AuthRef(type: "vault_secret", secret_id: "sec-dedicated", path: nil))
        XCTAssertNil(store.nonDedicatedAuthReason(for: dedicatedHost))

        let customDedicatedHost = makeHost(auth: AuthRef(type: "vault_secret", secret_id: "sec-custom-dedicated", path: nil))
        XCTAssertNil(store.nonDedicatedAuthReason(for: customDedicatedHost))
    }

    func testUpgradeBannerDismissalIsScopedPerAuthBinding() {
        let store = AppStore()
        let hostImported = makeHost(auth: AuthRef(type: "vault_secret", secret_id: "sec-imported", path: nil))
        let hostExternal = makeHost(auth: AuthRef(type: "external_key_file", secret_id: nil, path: "/tmp/k"))

        XCTAssertFalse(store.isUpgradeBannerDismissed(for: hostImported))
        store.dismissUpgradeBanner(for: hostImported)
        XCTAssertTrue(store.isUpgradeBannerDismissed(for: hostImported))

        // Switching auth resets dismissal so user gets fresh guidance
        XCTAssertFalse(store.isUpgradeBannerDismissed(for: hostExternal))
    }

    func testRememberedGroupsTagsAndEndpointLabelsPersistAndDeduplicate() {
        let store = AppStore()

        store.rememberGroup("服务器")
        store.rememberGroup("  服务器 ")
        store.rememberGroup("imported") // placeholder must be ignored
        XCTAssertTrue(store.rememberedGroupPresets.contains("服务器"))
        XCTAssertEqual(store.rememberedGroupPresets.filter { $0 == "服务器" }.count, 1)
        XCTAssertFalse(store.rememberedGroupPresets.contains("imported"))

        // Built-in default group cannot be removed, custom group can
        store.removeCustomGroup("实验室")
        XCTAssertTrue(store.rememberedGroupPresets.contains("实验室"))
        store.removeCustomGroup("服务器")
        XCTAssertFalse(store.rememberedGroupPresets.contains("服务器"))

        // Host tags
        store.rememberHostTags(["日本", "日本", "ssh-config", "GPU"])
        XCTAssertEqual(store.rememberedHostTags, ["日本", "GPU"])
        store.removeCustomHostTag("日本")
        XCTAssertEqual(store.rememberedHostTags, ["GPU"])

        // Syncing from loaded hosts auto-remembers custom group, tags, and endpoint labels
        store.hosts = [makeHost(group: "东京节点", tags: ["生产", "ssh-config"])]
        store.syncRememberedLabelsFromHosts()
        XCTAssertTrue(store.rememberedGroupPresets.contains("东京节点"))
        XCTAssertTrue(store.rememberedHostTags.contains("生产"))
        XCTAssertTrue(store.rememberedEndpointLabels.contains("东京专线"))
    }

    func testHostSnapshotAndAutoAuthJsonDecodingMatchesRustProtocol() throws {
        let snapshotJson = """
        {
          "host_id": "3b369885-d84b-42f0-aba8-e0c28cb0d417",
          "reachable": true,
          "disks": [],
          "gpus": [],
          "containers": [],
          "error": "检测到 1Password 中有可登录该主机的 SSH 密钥",
          "auth_guidance": {
            "tried_sources": ["Portico 密钥库（8 把）", "本机 ~/.ssh 密钥（7 把）"],
            "vault_locked": false,
            "vault_key_count": 8,
            "local_key_count": 7,
            "system_agent_available": false,
            "one_password_agent_available": true,
            "one_password_key_matched": true,
            "remote_allows_password": false,
            "recommended_action": "authorize_one_password",
            "summary": "检测到 1Password 中有可登录该主机的 SSH 密钥"
          },
          "auto_bound_label": "GoMami-JP",
          "sampled_at": "2026-12-20T14:00:00Z"
        }
        """
        let snap = try JSONDecoder().decode(HostSnapshot.self, from: Data(snapshotJson.utf8))
        XCTAssertEqual(snap.auto_bound_label, "GoMami-JP")
        XCTAssertEqual(snap.auth_guidance?.recommended_action, "authorize_one_password")
        XCTAssertEqual(snap.auth_guidance?.one_password_key_matched, true)
        XCTAssertEqual(snap.auth_guidance?.tried_sources.count, 2)
    }

    func testRevealVaultSecretRequiresOwnerAuthenticationAndDefaultsBiometricOn() async {
        let store = AppStore()
        XCTAssertTrue(store.requireBiometricForSensitiveActions)

        let secret = makeSecret(id: "sec-1", name: "portico-gomami-jp", kind: "ssh_private_key")
        var capturedReason: String?
        let denied = await store.revealVaultSecret(secret) { reason in
            capturedReason = reason
            return false
        }
        XCTAssertNil(denied)
        XCTAssertNotNil(capturedReason)
        XCTAssertTrue(capturedReason?.contains("portico-gomami-jp") == true)
        XCTAssertTrue(capturedReason?.contains("私钥") == true)
    }

    func testSshCommandIsolatesKnownHostsForSameIpDevices() {
        let store = AppStore()
        let router1 = PorticoHost(
            id: "router-1-id",
            name: "mt6000",
            alias: nil,
            group: nil,
            tags: [],
            profile: HostProfile(),
            endpoints: [Endpoint(id: "ep-r1", label: "LAN", address: "192.168.8.1", port: 22, priority: 0, locked: false)],
            username: "root",
            auth: AuthRef(type: "agent_or_default", secret_id: nil, path: nil),
            proxy_jump: nil,
            fingerprint: "SHA256:fp1",
            probe_policy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: false, collect_gpu: false),
            created_at: "2026-12-21T00:00:00Z",
            updated_at: "2026-12-21T00:00:00Z"
        )
        let router2 = PorticoHost(
            id: "router-2-id",
            name: "mt6000-2",
            alias: nil,
            group: nil,
            tags: [],
            profile: HostProfile(),
            endpoints: [Endpoint(id: "ep-r2", label: "LAN", address: "192.168.8.1", port: 22, priority: 0, locked: false)],
            username: "root",
            auth: AuthRef(type: "agent_or_default", secret_id: nil, path: nil),
            proxy_jump: nil,
            fingerprint: "SHA256:fp2",
            probe_policy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: false, collect_gpu: false),
            created_at: "2026-12-21T00:00:00Z",
            updated_at: "2026-12-21T00:00:00Z"
        )
        let uniqueHost = makeHost(id: "unique-id", name: "vps")

        store.hosts = [router1, router2, uniqueHost]

        XCTAssertEqual(
            store.sshCommand(for: router2),
            "ssh -o HostKeyAlias=portico-router-2-id -o CheckHostIP=no root@192.168.8.1"
        )
        XCTAssertEqual(
            store.sshCommand(for: uniqueHost),
            "ssh root@203.0.113.10"
        )
    }
}
