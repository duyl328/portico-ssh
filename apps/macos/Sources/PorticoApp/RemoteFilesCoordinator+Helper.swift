import Foundation
import SwiftUI

private struct HelperOkResponse: Decodable {
    let ok: Bool?
}

extension RemoteFilesCoordinator {
    /// Refreshes the list of bundled static `portico-sftp-helper-<os>-<arch>` binaries from `porticod`.
    func refreshBundledHelpers(client: DaemonClient) async {
        if let list: [WireBundledHelperInfo] = try? await client.call("sftp.bundled_helpers") {
            self.bundledHelpers = list
        }
    }

    /// Invoked whenever `sftp.list` reports `transport_mode == "shell_fallback"`.
    /// Respects user's `sftpMissingPolicy`: `.ask` (modal confirmation), `.autoInject`, or `.fallbackOnly`.
    func handleMissingSftpIfNeeded(host: Host, foreground: Bool, client: DaemonClient) {
        guard !injectingHostIds.contains(host.id) else { return }

        switch sftpMissingPolicy {
        case .fallbackOnly:
            return
        case .autoInject:
            Task { [weak self] in
                guard let self else { return }
                let msg = await self.injectSftpHelper(for: host, client: client)
                self.lastAutoSyncToast = msg
            }
        case .ask:
            guard foreground,
                  !dismissedInjectPromptHostIds.contains(host.id),
                  pendingInjectPrompt == nil
            else { return }
            Task { [weak self] in
                await self?.requestInjectPrompt(for: host, client: client, userTriggered: false)
            }
        }
    }

    /// Probes remote OS/arch and opens the SFTP helper injection confirmation modal if a bundled binary exists.
    func requestInjectPrompt(for host: Host, client: DaemonClient, userTriggered: Bool) async {
        guard !injectingHostIds.contains(host.id) else { return }
        do {
            let status: WireSftpHelperStatus = try await client.call("sftp.helper_status", params: [
                "host": host.id
            ])
            if status.bundled_available {
                self.pendingInjectPrompt = PendingSftpInjectPrompt(host: host, status: status)
            } else if userTriggered {
                self.lastAutoSyncToast = "暂无 \(status.remote_os)-\(status.remote_arch) 内置组件，将继续使用 Shell 兼容模式"
            }
        } catch {
            if userTriggered {
                self.lastAutoSyncToast = "探测主机架构失败：\(error.localizedDescription)"
            }
        }
    }

    func dismissInjectPrompt(for hostId: String) {
        dismissedInjectPromptHostIds.insert(hostId)
        if pendingInjectPrompt?.host.id == hostId {
            pendingInjectPrompt = nil
        }
    }

    /// Uploads the bundled static SFTP v3 helper to `~/.portico/bin/portico-sftp-server` and switches to native SFTP.
    func injectSftpHelper(for host: Host, refreshPath: String? = nil, client: DaemonClient) async -> String {
        guard !injectingHostIds.contains(host.id) else {
            return "正在为「\(host.name)」注入 SFTP 组件…"
        }
        injectingHostIds.insert(host.id)
        defer { injectingHostIds.remove(host.id) }

        do {
            let res: WireSftpInjectResult = try await client.call("sftp.inject_helper", params: [
                "host": host.id
            ])
            hostTransportModes[host.id] = res.transport_mode
            dismissedInjectPromptHostIds.remove(host.id)
            if pendingInjectPrompt?.host.id == host.id {
                pendingInjectPrompt = nil
            }
            let targetPath = refreshPath ?? defaultPath(for: host)
            _ = await loadDirectory(host: host, path: targetPath, client: client, force: true, silent: true)
            return "已为「\(host.name)」注入轻量 SFTP 组件（\(res.arch) · \(formatFileSize(res.size_bytes))），已切换原生 SFTP"
        } catch {
            return "注入 SFTP 组件失败：\(error.localizedDescription)"
        }
    }

    /// Cleanly removes `~/.portico/bin/portico-sftp-server` from the remote host.
    func removeSftpHelper(for host: Host, client: DaemonClient) async -> String {
        do {
            let _: HelperOkResponse = try await client.call("sftp.remove_helper", params: [
                "host": host.id
            ])
            hostTransportModes[host.id] = "shell_fallback"
            dismissedInjectPromptHostIds.insert(host.id)
            return "已从「\(host.name)」卸载 Portico SFTP 组件并切回兼容模式"
        } catch {
            return "卸载 SFTP 组件失败：\(error.localizedDescription)"
        }
    }
}
