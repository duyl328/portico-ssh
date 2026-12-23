import AppKit
import Foundation
import SwiftUI

/// Dedicated extension handling Settings-driven capabilities:
/// 1. Global hotkey registration & window toggling
/// 2. Live Light/Dark/System appearance + SwiftTerm palette/font/scrollback hot-reloading
/// 3. Rust daemon NetworkPolicy sync & macOS sleep/wake SSH pool + port-forward recovery
/// 4. Keychain device-key migration & encrypted portable backup export/import
extension AppStore {
    func applyAppearanceAndTerminalTheme() {
        appearanceMode.applyToApp()
        for session in terminalSessions {
            session.applyAppearance(
                theme: terminalColorTheme,
                appearance: appearanceMode,
                fontSize: terminalFontSize,
                scrollback: terminalScrollbackLines
            )
        }
    }

    func syncGlobalHotkey() {
        let ok = GlobalHotkeyManager.shared.configure(
            enabled: globalHotkeyEnabled,
            spec: globalHotkeySpec
        ) { [weak self] in
            GlobalHotkeyManager.toggleMainWindow(preferredWindow: self?.mainWindowProvider?())
        }
        globalHotkeyRegistered = !globalHotkeyEnabled || ok
        if globalHotkeyEnabled && !ok {
            ClientLogger.shared.warn(
                "hotkey",
                "hotkey.sync_failed",
                detail: "spec=\(globalHotkeySpec.displayLabel)"
            )
        }
    }

    func installSystemObserversIfNeeded() {
        guard !systemObserversInstalled else { return }
        systemObserversInstalled = true

        // 1. Track macOS sleep & recover SSH session pool + managed port forwards after wake
        NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.willSleepNotification,
            object: nil,
            queue: .main
        ) { _ in
            ClientLogger.shared.info("lifecycle", "system.will_sleep")
            ClientLogger.shared.flush()
        }

        NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                await self?.handleSystemDidWake()
            }
        }

        // 2. React to macOS system appearance flips when Terminal theme is set to Auto
        DistributedNotificationCenter.default().addObserver(
            forName: Notification.Name("AppleInterfaceThemeChangedNotification"),
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                if self.appearanceMode == .system && self.terminalColorTheme == .auto {
                    try? await Task.sleep(nanoseconds: 120_000_000)
                    self.applyAppearanceAndTerminalTheme()
                }
            }
        }
    }

    func loadNetworkPolicy() async {
        if let fetched: NetworkPolicyModel = try? await client.call("config.network.get") {
            networkPolicy = fetched
        }
    }

    func updateNetworkPolicy(_ updated: NetworkPolicyModel, showFeedback: Bool = true) async {
        networkPolicy = updated
        do {
            let saved: NetworkPolicyModel = try await client.call(
                "config.network.set",
                params: [
                    "probe_timeout_ms": updated.probe_timeout_ms,
                    "connect_timeout_secs": updated.connect_timeout_secs,
                    "keepalive_interval_secs": updated.keepalive_interval_secs,
                    "keepalive_count_max": updated.keepalive_count_max,
                    "persistent_terminal_tmux": updated.persistent_terminal_tmux,
                    "tmux_idle_ttl_mins": updated.tmux_idle_ttl_mins
                ]
            )
            networkPolicy = saved
            if showFeedback {
                showToast("连接与网络策略已保存并生效")
            }
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func resetDaemonSshPool() async {
        do {
            let _: SimpleOkResult = try await client.call("daemon.reset_pool")
            showToast("已清空后台 SSH 连接池，下次探测将重建连接")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func fetchListeningPorts(for host: Host) async throws -> [ListeningPortModel] {
        try await client.call("host.listening_ports", params: ["host": host.id])
    }

    func fetchHostServices(for host: Host, silent: Bool = false) async {
        guard !loadingServicesHostIds.contains(host.id) else { return }
        loadingServicesHostIds.insert(host.id)
        hostServicesErrors[host.id] = nil
        defer { loadingServicesHostIds.remove(host.id) }

        do {
            let report: HostServicesReportModel = try await client.call(
                "host.services",
                params: [
                    "host": host.id,
                    "mode": "all",
                    "include_system": true
                ]
            )
            hostServices[host.id] = report
        } catch {
            let msg = error.localizedDescription
            hostServicesErrors[host.id] = msg
            if !silent {
                showToast("服务检测失败：\(msg)")
            }
        }
    }

    func serviceStateKey(hostId: String, service: HostServiceEntryModel) -> String {
        "\(hostId)::\(service.id)"
    }

    func inspectHostService(host: Host, service: HostServiceEntryModel, force: Bool = false) async {
        let key = serviceStateKey(hostId: host.id, service: service)
        if !force, serviceInspects[key] != nil { return }
        guard !inspectingServiceKeys.contains(key) else { return }
        inspectingServiceKeys.insert(key)
        defer { inspectingServiceKeys.remove(key) }

        do {
            let info: ServiceInspectInfoModel = try await client.call(
                "host.service_inspect",
                params: [
                    "host": host.id,
                    "service": service.name,
                    "manager": service.manager,
                    "scope": service.scope
                ]
            )
            serviceInspects[key] = info
        } catch {
            showToast("获取服务详情失败：\(error.localizedDescription)")
        }
    }

    func runHostServiceAction(
        host: Host,
        service: HostServiceEntryModel,
        action: HostServiceActionKind
    ) async {
        let key = serviceStateKey(hostId: host.id, service: service)
        guard !busyServiceKeys.contains(key) else { return }
        busyServiceKeys.insert(key)
        servicePrivilegePrompts[key] = nil
        defer { busyServiceKeys.remove(key) }

        do {
            let res: ServiceActionResultModel = try await client.call(
                "host.service_action",
                params: [
                    "host": host.id,
                    "service": service.name,
                    "manager": service.manager,
                    "scope": service.scope,
                    "action": action.rawValue
                ]
            )
            if res.ok {
                showToast("已对 \(service.name) 执行「\(action.title)」")
                await fetchHostServices(for: host, silent: true)
                await inspectHostService(host: host, service: service, force: true)
            } else if res.requires_privilege {
                servicePrivilegePrompts[key] = res
                showToast("需要管理员权限，可在展开面板中一键转交终端执行")
            } else {
                showToast("\(action.title)失败：\(res.message)")
            }
        } catch {
            showToast("\(action.title)失败：\(error.localizedDescription)")
        }
    }

    func handleSystemDidWake() async {
        ClientLogger.shared.info(
            "lifecycle",
            "system.did_wake",
            detail: "activeForwards=\(portForwards.count) savedRules=\(savedPortForwardRules.count)"
        )
        // Evict stale pooled SSH connections immediately so probes don't hang on dead sockets
        let _: SimpleOkResult? = try? await client.call("daemon.reset_pool")

        // Give Wi-Fi / VPN a brief moment to reconnect before rebuilding active port forwards
        try? await Task.sleep(nanoseconds: 2_000_000_000)

        if autoReconnectPortForwardsOnWake {
            if !portForwards.isEmpty {
                await reconnectAllPortForwardsAfterWake()
            }
            await reconnectSavedPortForwardRules(silent: false)
        }

        if !hosts.isEmpty {
            startProgressiveProbeAll(showCompletionToast: false)
        }
    }

    private func reconnectAllPortForwardsAfterWake() async {
        let existing = portForwards
        guard !existing.isEmpty else { return }

        struct SavedTunnelSpec {
            let sourceHost: Host
            let targetHost: Host?
            let mode: PortForwardMode
            let serviceLabel: String
            let remoteTargetHost: String
            let remotePort: UInt16
            let exposedPort: UInt16
            let bindAllInterfaces: Bool
        }

        let specs = existing.map {
            SavedTunnelSpec(
                sourceHost: $0.sourceHost,
                targetHost: $0.targetHost,
                mode: $0.mode,
                serviceLabel: $0.serviceLabel,
                remoteTargetHost: $0.remoteTargetHost,
                remotePort: $0.remotePort,
                exposedPort: $0.exposedPort,
                bindAllInterfaces: $0.bindAllInterfaces
            )
        }

        terminateAllPortForwards()
        var recovered = 0
        for spec in specs {
            let err = await startPortForward(
                sourceHost: spec.sourceHost,
                targetHost: spec.targetHost,
                mode: spec.mode,
                serviceLabel: spec.serviceLabel,
                remoteTargetHost: spec.remoteTargetHost,
                remotePort: spec.remotePort,
                exposedPort: spec.exposedPort,
                bindAllInterfaces: spec.bindAllInterfaces
            )
            if err == nil {
                recovered += 1
            }
        }
        if recovered > 0 {
            showToast("休眠唤醒后已自动恢复 \(recovered) 条端口映射")
        }
    }

    // MARK: - Daemon-Persisted Port Forward Rules (`-L` / `-R` / `-D` SOCKS5)
    func refreshSavedPortForwardRules() async {
        if let list: [PortForwardRuleStatusModel] = try? await client.call("tunnel.rule_list") {
            savedPortForwardRules = list
        }
    }

    func saveAndStartPortForwardRule(
        host: Host,
        kind: String,
        label: String,
        bindAddress: String,
        localPort: UInt16,
        remoteHost: String = "127.0.0.1",
        remotePort: UInt16 = 0,
        autoStart: Bool = true,
        startNow: Bool = true
    ) async -> String? {
        do {
            let status: PortForwardRuleStatusModel = try await client.call(
                "tunnel.rule_add",
                params: [
                    "host": host.id,
                    "kind": kind,
                    "label": label,
                    "bind_address": bindAddress,
                    "local_port": Int(localPort),
                    "remote_host": remoteHost,
                    "remote_port": Int(remotePort),
                    "auto_start": autoStart,
                    "start_now": startNow
                ]
            )
            await refreshSavedPortForwardRules()
            showToast(status.active ? "已保存并启动持久规则：\(status.access_url)" : "已保存持久转发规则：\(status.rule.label)")
            return nil
        } catch {
            return error.localizedDescription
        }
    }

    func startSavedPortForwardRule(_ id: String) async {
        do {
            let status: PortForwardRuleStatusModel = try await client.call("tunnel.rule_start", params: ["id": id])
            await refreshSavedPortForwardRules()
            showToast("已启动：\(status.access_url)")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func stopSavedPortForwardRule(_ id: String) async {
        do {
            let status: PortForwardRuleStatusModel = try await client.call("tunnel.rule_stop", params: ["id": id])
            await refreshSavedPortForwardRules()
            showToast("已停止规则：\(status.rule.label)")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func removeSavedPortForwardRule(_ id: String) async {
        do {
            let _: PortForwardRuleModel = try await client.call("tunnel.rule_remove", params: ["id": id])
            await refreshSavedPortForwardRules()
            showToast("已删除持久转发规则")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func toggleSavedRuleAutoStart(_ id: String, autoStart: Bool) async {
        do {
            let _: PortForwardRuleStatusModel = try await client.call(
                "tunnel.rule_update_auto_start",
                params: ["id": id, "auto_start": autoStart]
            )
            await refreshSavedPortForwardRules()
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func reconnectSavedPortForwardRules(silent: Bool = true) async {
        struct ReconnectRes: Decodable {
            let reconnected: Int
            let failed: [String]
        }
        guard !savedPortForwardRules.isEmpty else { return }
        if let res: ReconnectRes = try? await client.call("tunnel.reconnect_all") {
            await refreshSavedPortForwardRules()
            if !silent && res.reconnected > 0 {
                showToast("已自动恢复 \(res.reconnected) 条持久转发规则")
            }
        }
    }

    // MARK: - Vault Keychain Migration & Encrypted Backup / Restore
    func refreshDeviceKeyStorageKind() {
        deviceKeyStorageKind = LocalDeviceKeyStore.currentStorageKind(
            dataDir: client.dataDir,
            vaultInitialized: vaultStatus?.initialized ?? false
        )
    }

    func migrateDeviceKeyToKeychain() {
        do {
            try LocalDeviceKeyStore.migrateLegacyFileToKeychain(dataDir: client.dataDir)
            refreshDeviceKeyStorageKind()
            showToast("本机设备密钥已安全迁入 macOS 钥匙串，旧明文文件已粉碎删除")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func exportEncryptedBackup(
        passphrase: String,
        includeHosts: Bool
    ) async throws -> VaultBackupExportResult {
        if vaultStatus?.unlocked != true {
            await ensureVaultAutoReady()
        }
        return try await client.call(
            "vault.export_backup",
            params: [
                "passphrase": passphrase,
                "include_hosts": includeHosts
            ]
        )
    }

    func importEncryptedBackup(
        envelopeJson: String,
        passphrase: String,
        merge: Bool
    ) async throws -> VaultBackupImportResult {
        if vaultStatus?.unlocked != true {
            await ensureVaultAutoReady()
        }
        let result: VaultBackupImportResult = try await client.call(
            "vault.import_backup",
            params: [
                "envelope_json": envelopeJson,
                "passphrase": passphrase,
                "merge": merge
            ]
        )
        await reloadAll()
        if result.imported_hosts > 0 {
            startProgressiveProbeAll(showCompletionToast: false)
        }
        return result
    }
}
