import AppKit
import Foundation

/// Internal dogfooding UI telemetry, verbose log control, and 1-click diagnostic bundle export.
extension AppStore {
    /// Non-blocking fire-and-forget UI telemetry event sent to local `porticod`.
    func trackUiEvent(
        kind: String,
        name: String? = nil,
        detail: String? = nil,
        durationMs: UInt64? = nil
    ) {
        var params: [String: Any] = [
            "kind": kind,
            "source": "macos-app"
        ]
        if let name, !name.isEmpty {
            params["name"] = name
        }
        if let detail, !detail.isEmpty {
            params["detail"] = String(detail.prefix(320))
        }
        if let durationMs {
            params["duration_ms"] = durationMs
        }
        Task.detached(priority: .utility) { [client] in
            let _: [String: Bool]? = try? await client.call("telemetry.event", params: params)
        }
    }

    func loadTelemetryConfig() async {
        if let cfg: TelemetryConfigModel = try? await client.call("telemetry.config.get") {
            verboseLoggingEnabled = cfg.verbose_logging
        }
    }

    func setVerboseLogging(_ enabled: Bool) async {
        verboseLoggingEnabled = enabled
        do {
            let saved: TelemetryConfigModel = try await client.call(
                "telemetry.config.set",
                params: ["verbose_logging": enabled]
            )
            verboseLoggingEnabled = saved.verbose_logging
            trackUiEvent(kind: "ui_action", name: "settings.verbose_logging", detail: "enabled=\(saved.verbose_logging)")
            showToast(saved.verbose_logging ? "已开启内部详细诊断日志" : "已关闭详细日志（仍记录错误与慢调用）")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func loadRecentDiagnosticLogs(level: String? = nil, limit: Int = 40) async {
        var params: [String: Any] = ["limit": limit]
        if let level, !level.isEmpty {
            params["level"] = level
        }
        if let entries: [TelemetryLogEntryModel] = try? await client.call("telemetry.logs", params: params) {
            recentDiagnosticLogs = entries.reversed()
        }
    }

    @discardableResult
    func exportDiagnosticBundle(userNote: String? = nil, revealInFinder: Bool = true) async -> DiagExportResultModel? {
        guard !isExportingDiagnostics else { return nil }
        isExportingDiagnostics = true
        defer { isExportingDiagnostics = false }

        var params: [String: Any] = ["days": 7]
        if let note = userNote?.trimmingCharacters(in: .whitespacesAndNewlines), !note.isEmpty {
            params["user_note"] = note
        }

        do {
            let result: DiagExportResultModel = try await client.call("telemetry.export_diag", params: params)
            lastDiagExportPath = result.output_path
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(result.output_path, forType: .string)
            trackUiEvent(
                kind: "ui_action",
                name: "diag.export",
                detail: "logs=\(result.log_entries_included) errors=\(result.recent_errors_included ?? 0)"
            )
            if revealInFinder {
                NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: result.output_path)])
            }
            let fileName = URL(fileURLWithPath: result.output_path).lastPathComponent
            let errCount = result.recent_errors_included ?? 0
            showToast("已导出诊断包 \(fileName)（含 \(errCount) 条报错 / \(result.log_entries_included) 条日志，路径已复制）")
            return result
        } catch {
            errorMessage = "导出诊断日志失败：\(error.localizedDescription)"
            return nil
        }
    }

    func trustHostFingerprint(host: Host, fingerprint: String) async {
        do {
            let updated: Host = try await client.call(
                "host.trust_fingerprint",
                params: [
                    "host": host.id,
                    "fingerprint": fingerprint
                ]
            )
            await reloadAll()
            trackUiEvent(kind: "ui_action", name: "host.trust_fingerprint", detail: updated.name)
            showToast("已更新「\(updated.name)」的信任指纹，正在重新连接…")
            await probeHost(updated)
        } catch {
            errorMessage = "更新主机指纹失败：\(error.localizedDescription)"
        }
    }

    func cloneHostForFingerprint(sourceHost: Host, newName: String, fingerprint: String) async -> Host? {
        do {
            let cloned: Host = try await client.call(
                "host.clone_for_fingerprint",
                params: [
                    "source_host": sourceHost.id,
                    "new_name": newName,
                    "fingerprint": fingerprint
                ]
            )
            await reloadAll()
            trackUiEvent(kind: "ui_action", name: "host.clone_for_fingerprint", detail: cloned.name)
            showToast("已将同 IP 设备另存为「\(cloned.name)」并绑定新指纹")
            Task { await probeHost(cloned) }
            return cloned
        } catch {
            errorMessage = "另存新设备失败：\(error.localizedDescription)"
            return nil
        }
    }
}
