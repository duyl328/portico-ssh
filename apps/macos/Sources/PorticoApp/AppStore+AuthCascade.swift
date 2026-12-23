import Foundation
import SwiftUI

/// Describes why an already-connected host is not yet using a Portico-dedicated per-host key,
/// powering the gentle one-click upgrade guidance banner in Host Detail.
enum NonDedicatedAuthReason: Equatable {
    case externalKeyFile(path: String)
    case externalAgent
    case vaultPassword(secretName: String)
    case importedOrSharedKey(secretName: String)

    var title: String {
        switch self {
        case .externalKeyFile:
            return "当前使用外部私钥，可升级为专属密钥"
        case .externalAgent:
            return "当前经外部 SSH Agent 连接，可接管免密"
        case .vaultPassword:
            return "当前使用密码登录，可一键升级免密密钥"
        case .importedOrSharedKey(let name):
            return "当前共用导入密钥「\(name)」，可升级独立密钥"
        }
    }

    var detail: String {
        switch self {
        case .externalKeyFile(let path):
            return "正引用 \(path)，升级后加密托管至 Portico"
        case .externalAgent:
            return "部署专属密钥后，监控与文件管理免反复授权弹窗"
        case .vaultPassword:
            return "自动生成并部署 Ed25519 公钥，不关闭原密码"
        case .importedOrSharedKey:
            return "为本机生成独立 Ed25519 密钥，保留原密钥不变"
        }
    }
}

/// Smart 4-tier SSH authentication cascade actions, non-dedicated key upgrade guidance,
/// and dynamic remembered group/label/tag presets.
@MainActor
extension AppStore {
    static let defaultGroupPresets = ["实验室", "个人 VPS", "公司内网", "家里"]
    static let defaultEndpointLabels = ["LAN", "EasyTier", "Tailscale", "VPN", "公网", "Wi-Fi"]

    // MARK: - Remembered Groups, Endpoint Labels & Host Tags

    func syncRememberedLabelsFromHosts() {
        for h in hosts {
            if let g = h.displayGroup {
                rememberGroup(g)
            }
            rememberHostTags(h.tags)
            rememberEndpointLabels(h.endpoints.map(\.label))
        }
    }

    func rememberGroup(_ raw: String) {
        let cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleaned.isEmpty, cleaned.lowercased() != "imported" else { return }
        if !rememberedGroupPresets.contains(where: { $0.caseInsensitiveCompare(cleaned) == .orderedSame }) {
            rememberedGroupPresets.append(cleaned)
            UserDefaults.standard.set(rememberedGroupPresets, forKey: "portico.groupPresets")
        }
    }

    func removeCustomGroup(_ label: String) {
        guard !Self.defaultGroupPresets.contains(where: { $0.caseInsensitiveCompare(label) == .orderedSame }) else { return }
        rememberedGroupPresets.removeAll { $0.caseInsensitiveCompare(label) == .orderedSame }
        UserDefaults.standard.set(rememberedGroupPresets, forKey: "portico.groupPresets")
    }

    func removeCustomEndpointLabel(_ label: String) {
        guard !Self.defaultEndpointLabels.contains(where: { $0.caseInsensitiveCompare(label) == .orderedSame }) else { return }
        rememberedEndpointLabels.removeAll { $0.caseInsensitiveCompare(label) == .orderedSame }
        UserDefaults.standard.set(rememberedEndpointLabels, forKey: "portico.endpointLabels")
    }

    func rememberHostTags(_ tags: [String]) {
        var changed = false
        for raw in tags {
            let cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !cleaned.isEmpty, cleaned.lowercased() != "ssh-config" else { continue }
            if !rememberedHostTags.contains(where: { $0.caseInsensitiveCompare(cleaned) == .orderedSame }) {
                rememberedHostTags.append(cleaned)
                changed = true
            }
        }
        if changed {
            UserDefaults.standard.set(rememberedHostTags, forKey: "portico.hostTags")
        }
    }

    func removeCustomHostTag(_ tag: String) {
        rememberedHostTags.removeAll { $0.caseInsensitiveCompare(tag) == .orderedSame }
        UserDefaults.standard.set(rememberedHostTags, forKey: "portico.hostTags")
    }

    // MARK: - Non-Dedicated Key Detection & One-Click Upgrade

    func nonDedicatedAuthReason(for host: Host) -> NonDedicatedAuthReason? {
        switch host.auth.type {
        case "external_key_file":
            return .externalKeyFile(path: host.auth.path ?? "~/.ssh")
        case "agent_or_default":
            return .externalAgent
        case "vault_secret":
            guard let secretId = host.auth.secret_id else { return nil }
            guard let secret = vaultSecrets.first(where: { $0.id == secretId }) else {
                // Vault locked or metadata not loaded yet — don't show false upgrade prompt.
                return nil
            }
            if secret.kind == "password" {
                return .vaultPassword(secretName: secret.name)
            }
            let isPorticoManagedKey =
                (secret.public_key?.contains(" portico:") ?? false)
                || secret.name.lowercased().hasPrefix("portico-")
            return isPorticoManagedKey ? nil : .importedOrSharedKey(secretName: secret.name)
        default:
            return nil
        }
    }

    private func upgradeDismissKey(for host: Host) -> String {
        let authSig = "\(host.auth.type):\(host.auth.secret_id ?? host.auth.path ?? "auto")"
        return "\(host.id)|\(authSig)"
    }

    func isUpgradeBannerDismissed(for host: Host) -> Bool {
        dismissedUpgradeKeys.contains(upgradeDismissKey(for: host))
    }

    func dismissUpgradeBanner(for host: Host) {
        dismissedUpgradeKeys.insert(upgradeDismissKey(for: host))
        UserDefaults.standard.set(Array(dismissedUpgradeKeys), forKey: "portico.dismissedUpgradeKeys")
    }

    /// Reuses the host's currently working authentication (external key, imported Vault key,
    /// saved password, or SSH Agent) to deploy and bind a fresh Portico-dedicated Ed25519 key.
    func upgradeHostToDedicatedKey(_ host: Host) async -> (ok: Bool, error: String?) {
        await ensureVaultAutoReady()
        guard vaultStatus?.unlocked == true else {
            return (false, "请先解锁 Portico 密钥库")
        }

        do {
            let res: EnrollKeyResult = try await client.call(
                "host.upgrade_to_dedicated_key",
                params: [
                    "host": host.id,
                    "allow_interactive_agent": true,
                    "trust_new_fingerprint": true
                ]
            )
            await reloadAll()
            let updatedHost = hosts.first(where: { $0.id == host.id }) ?? host
            await probeHost(updatedHost)
            ClientLogger.shared.info(
                "auth",
                "upgrade_dedicated_key.ok",
                detail: "secret=\(res.secret_name)",
                host: host.name
            )
            showToast("已为「\(host.name)」生成并绑定 Portico 专属密钥「\(res.secret_name)」")
            return (true, nil)
        } catch {
            ClientLogger.shared.error(
                "auth",
                "upgrade_dedicated_key.failed",
                detail: error.localizedDescription,
                host: host.name
            )
            return (false, error.localizedDescription)
        }
    }

    // MARK: - Smart Auth Cascade Actions
    /// Post-probe hook: refreshes host bindings when the daemon silently auto-matched a key,
    /// and optionally opens the guided auth sheet when a newly added host requires interactive auth.
    func handlePostProbeAuthEffects(
        host: Host,
        snapshot: HostSnapshot,
        promptIfNeeded: Bool
    ) async {
        if let label = snapshot.auto_bound_label, !label.isEmpty {
            await reloadAll()
            showToast("已自动为「\(host.name)」匹配并绑定密钥「\(label)」")
            return
        }

        if promptIfNeeded, let guidance = snapshot.auth_guidance {
            let latestHost = hosts.first(where: { $0.id == host.id }) ?? host
            authGuideContext = AuthGuideContext(host: latestHost, guidance: guidance)
        }
    }

    /// Triggers interactive external SSH Agent authentication (e.g. 1Password Touch ID),
    /// optionally generating and deploying a dedicated per-host Ed25519 key into remote
    /// `~/.ssh/authorized_keys` so subsequent sessions never repeat prompts.
    func authorizeHostWithAgent(
        host: Host,
        enrollDedicatedKey: Bool
    ) async -> (ok: Bool, error: String?) {
        if enrollDedicatedKey {
            await ensureVaultAutoReady()
        }

        do {
            let res: AutoAuthResult = try await client.call(
                "host.auto_auth",
                params: [
                    "host": host.id,
                    "allow_interactive_agent": true,
                    "auto_bind": true,
                    "enroll_dedicated_key": enrollDedicatedKey,
                    "trust_new_fingerprint": true
                ]
            )

            if res.authenticated {
                authGuideContext = nil
                await reloadAll()
                let updatedHost = hosts.first(where: { $0.id == host.id }) ?? host
                await probeHost(updatedHost)
                ClientLogger.shared.info(
                    "auth",
                    "agent_auth.ok",
                    detail: "source=\(res.matched_source ?? "agent") enrolled=\(res.enrolled_secret_name != nil)",
                    host: host.name
                )

                if let enrolledName = res.enrolled_secret_name, !enrolledName.isEmpty {
                    showToast("已通过 1Password 授权并注入专属免密密钥「\(enrolledName)」")
                } else if let label = res.matched_label, !label.isEmpty {
                    showToast("已通过「\(label)」完成「\(host.name)」授权连接")
                } else {
                    showToast("「\(host.name)」授权连接成功")
                }
                return (true, nil)
            }

            ClientLogger.shared.warn(
                "auth",
                "agent_auth.unmatched",
                detail: res.guidance?.summary ?? res.error ?? "agent_unmatched",
                host: host.name
            )
            if let guidance = res.guidance {
                if let current = authGuideContext, current.host.id == host.id {
                    authGuideContext = AuthGuideContext(host: current.host, guidance: guidance)
                }
                return (false, guidance.summary)
            }
            return (false, res.error ?? "未能在外部 SSH Agent 中完成授权，请确认已在 1Password 同意请求。")
        } catch {
            ClientLogger.shared.error(
                "auth",
                "agent_auth.failed",
                detail: error.localizedDescription,
                host: host.name
            )
            return (false, error.localizedDescription)
        }
    }

    /// Verifies a password against the live host, then either enrolls a dedicated Ed25519 key
    /// (`enrollKey == true`) or saves the encrypted password in Portico Vault (`enrollKey == false`).
    func connectHostWithPassword(
        host: Host,
        password: String,
        enrollKey: Bool
    ) async -> (ok: Bool, error: String?) {
        guard !password.isEmpty else {
            return (false, "请输入 SSH 登录密码")
        }

        await ensureVaultAutoReady()
        guard vaultStatus?.unlocked == true else {
            return (false, "密钥库尚未解锁，请先解锁密钥库")
        }

        do {
            let res: ConnectWithPasswordResult = try await client.call(
                "host.connect_with_password",
                params: [
                    "host": host.id,
                    "password": password,
                    "save_mode": enrollKey ? "enroll_key" : "save_password",
                    "trust_new_fingerprint": true
                ]
            )

            authGuideContext = nil
            await reloadAll()
            let updatedHost = hosts.first(where: { $0.id == host.id }) ?? host
            await probeHost(updatedHost)
            ClientLogger.shared.info(
                "auth",
                "password_auth.ok",
                detail: "save_mode=\(res.save_mode) verified=\(res.verified)",
                host: host.name
            )

            if res.save_mode == "enroll_key" {
                showToast("已验证并自动生成免密密钥「\(res.secret_name)」")
            } else {
                showToast("密码验证成功，已加密托管并连接「\(host.name)」")
            }
            return (true, nil)
        } catch {
            ClientLogger.shared.error(
                "auth",
                "password_auth.failed",
                detail: error.localizedDescription,
                host: host.name
            )
            return (false, error.localizedDescription)
        }
    }

    /// Unlocks the Portico vault and immediately re-probes the host so Vault keys can auto-match.
    func unlockVaultAndRetryHost(_ host: Host) async {
        await unlockVaultAutomatically()
        if vaultStatus?.unlocked == true {
            await probeHost(host)
            if let snap = snapshots[host.id], snap.error == nil {
                authGuideContext = nil
            } else if let guidance = snapshots[host.id]?.auth_guidance,
                      authGuideContext?.host.id == host.id {
                let latest = hosts.first(where: { $0.id == host.id }) ?? host
                authGuideContext = AuthGuideContext(host: latest, guidance: guidance)
            }
        }
    }
}
