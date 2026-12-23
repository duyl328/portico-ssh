import AppKit
import Foundation

/// Internal dogfooding UI telemetry, verbose log control, merged GUI+daemon log inspection,
/// and 1-click Zip diagnostic bundle export with offline fallback.
extension AppStore {
    /// Writes locally to `ClientLogger.shared` first (full sanitized 4096-char cap, works even
    /// when `porticod` is offline) and forwards asynchronously to `telemetry.event`.
    func trackUiEvent(
        kind: String,
        name: String? = nil,
        detail: String? = nil,
        durationMs: UInt64? = nil,
        level: String? = nil,
        host: String? = nil
    ) {
        let resolvedLevel = level ?? Self.defaultLogLevel(forKind: kind)
        let resolvedCategory = Self.defaultLogCategory(forKind: kind)
        let resolvedEvent = (name?.isEmpty == false ? name! : kind)
        let sanitizedDetail = detail.flatMap { raw -> String? in
            let cleaned = ClientLogger.sanitize(raw, maxLength: ClientLogger.defaultMaxDetailLength)
            return cleaned.isEmpty ? nil : cleaned
        }

        ClientLogger.shared.log(
            level: resolvedLevel,
            category: resolvedCategory,
            event: resolvedEvent,
            detail: sanitizedDetail,
            host: host,
            durationMs: durationMs,
            errorCode: resolvedLevel == "error" ? kind : nil
        )

        var params: [String: Any] = [
            "kind": kind,
            "level": resolvedLevel,
            "source": "macos-app"
        ]
        if let name, !name.isEmpty {
            params["name"] = name
        }
        if let host, !host.isEmpty {
            params["host"] = host
        }
        if let sanitizedDetail {
            params["detail"] = sanitizedDetail
        }
        if let durationMs {
            params["duration_ms"] = durationMs
        }
        Task.detached(priority: .utility) { [client] in
            let _: [String: Bool]? = try? await client.call("telemetry.event", params: params)
        }
    }

    private static func defaultLogLevel(forKind kind: String) -> String {
        switch kind.lowercased() {
        case "ui_error", "ipc_error", "crash":
            return "error"
        case "ui_warn":
            return "warn"
        case "ui_nav":
            return "debug"
        default:
            return "info"
        }
    }

    private static func defaultLogCategory(forKind kind: String) -> String {
        switch kind.lowercased() {
        case "cold_start":
            return "lifecycle"
        case "ipc_error":
            return "ipc"
        case "crash":
            return "crash"
        case "ui_error", "ui_action", "ui_nav", "ui_warn":
            return "ui"
        default:
            return kind.lowercased()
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

    func loadRecentDiagnosticLogs(level: String? = nil, limit: Int = 200) async {
        var params: [String: Any] = ["limit": limit]
        if let level, !level.isEmpty {
            params["level"] = level
        }
        let daemonEntries: [TelemetryLogEntryModel] = (try? await client.call("telemetry.logs", params: params)) ?? []
        let localEntries = ClientLogger.shared.readRecentLocalLogs(limit: limit)
        recentDiagnosticLogs = Self.mergeDiagnosticLogs(
            daemonLogs: daemonEntries,
            localLogs: localEntries,
            level: level,
            limit: limit
        )
    }

    /// Merges daemon logs (`porticod-*.jsonl`) and local GUI logs (`macos-gui-*.jsonl`),
    /// deduplicating exact duplicates and daemon-echoed `macos-app` client events while sorting newest-first.
    static func mergeDiagnosticLogs(
        daemonLogs: [TelemetryLogEntryModel],
        localLogs: [TelemetryLogEntryModel],
        level: String? = nil,
        limit: Int = 200
    ) -> [TelemetryLogEntryModel] {
        let localClientSignatures = localLogs.map { entry in
            (
                event: entry.event,
                detailPrefix: String((entry.detail ?? "").prefix(120)),
                date: parseLogTimestamp(entry.ts)
            )
        }

        var seenKeys = Set<String>()
        var merged: [TelemetryLogEntryModel] = []

        func appendIfUnique(_ entry: TelemetryLogEntryModel) {
            if let level, !level.isEmpty, entry.level.lowercased() != level.lowercased() {
                return
            }
            let key = "\(entry.ts)|\(entry.source ?? "")|\(entry.category)|\(entry.event)|\(entry.detail ?? "")"
            guard seenKeys.insert(key).inserted else { return }
            merged.append(entry)
        }

        for entry in localLogs {
            appendIfUnique(entry)
        }

        for entry in daemonLogs {
            // Suppress daemon echo of an already-recorded local `macos-app` event within 2 seconds.
            if entry.category == "client" && entry.isClientSource {
                let entryDate = parseLogTimestamp(entry.ts)
                let entryDetailPrefix = String((entry.detail ?? "").prefix(120))
                let isDuplicateEcho = localClientSignatures.contains { sig in
                    guard sig.event == entry.event, sig.detailPrefix == entryDetailPrefix else {
                        return false
                    }
                    if let d1 = sig.date, let d2 = entryDate {
                        return abs(d1.timeIntervalSince(d2)) <= 2.5
                    }
                    return true
                }
                if isDuplicateEcho {
                    continue
                }
            }
            appendIfUnique(entry)
        }

        merged.sort { $0.ts > $1.ts }
        if merged.count > limit {
            return Array(merged.prefix(limit))
        }
        return merged
    }

    private static func parseLogTimestamp(_ raw: String) -> Date? {
        let frac = ISO8601DateFormatter()
        frac.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let d = frac.date(from: raw) { return d }
        let plain = ISO8601DateFormatter()
        plain.formatOptions = [.withInternetDateTime]
        return plain.date(from: raw)
    }

    @discardableResult
    func exportDiagnosticBundle(userNote: String? = nil, revealInFinder: Bool = true) async -> DiagExportResultModel? {
        guard !isExportingDiagnostics else { return nil }
        isExportingDiagnostics = true
        defer { isExportingDiagnostics = false }

        ClientLogger.shared.flush()
        let cleanedNote = userNote?.trimmingCharacters(in: .whitespacesAndNewlines)
        var params: [String: Any] = [
            "days": 7,
            "format": "zip",
            "client_env": ClientLogger.shared.collectClientEnvironment()
        ]
        if let note = cleanedNote, !note.isEmpty {
            params["user_note"] = note
        }

        var result: DiagExportResultModel?
        var usedOfflineFallback = false

        do {
            result = try await client.call("telemetry.export_diag", params: params)
        } catch {
            ClientLogger.shared.warn(
                "ipc",
                "diag.export_daemon_failed_fallback",
                detail: "daemon_error=\(error.localizedDescription)"
            )
            do {
                result = try ClientLogger.shared.exportOfflineZipFallback(userNote: cleanedNote, days: 7)
                usedOfflineFallback = true
            } catch let fallbackError {
                ClientLogger.shared.error(
                    "ui",
                    "diag.export_failed",
                    detail: "daemon=\(error.localizedDescription) offline=\(fallbackError.localizedDescription)"
                )
                errorMessage = "导出诊断日志失败：\(fallbackError.localizedDescription)"
                return nil
            }
        }

        guard let exported = result else { return nil }
        lastDiagExportPath = exported.output_path
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(exported.output_path, forType: .string)
        trackUiEvent(
            kind: "ui_action",
            name: "diag.export",
            detail: "format=\(exported.format ?? "zip") offline=\(usedOfflineFallback) files=\(exported.files_included ?? 0) logs=\(exported.log_entries_included) errors=\(exported.recent_errors_included ?? 0)"
        )
        if revealInFinder {
            NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: exported.output_path)])
        }
        let fileName = URL(fileURLWithPath: exported.output_path).lastPathComponent
        let errCount = exported.recent_errors_included ?? 0
        let filesPart = exported.files_included.map { "\($0) 个文件 · " } ?? ""
        let modeSuffix = usedOfflineFallback ? " · 离线兜底" : ""
        showToast("已导出诊断包 \(fileName)（\(filesPart)\(errCount) 条报错 / \(exported.log_entries_included) 条日志\(modeSuffix)，路径已复制）")
        return exported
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
            trackUiEvent(kind: "ui_action", name: "host.trust_fingerprint", detail: updated.name, host: updated.name)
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
            trackUiEvent(kind: "ui_action", name: "host.clone_for_fingerprint", detail: cloned.name, host: cloned.name)
            showToast("已将同 IP 设备另存为「\(cloned.name)」并绑定新指纹")
            Task { await probeHost(cloned) }
            return cloned
        } catch {
            errorMessage = "另存新设备失败：\(error.localizedDescription)"
            return nil
        }
    }
}
