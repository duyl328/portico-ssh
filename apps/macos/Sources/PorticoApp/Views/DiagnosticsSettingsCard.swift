import AppKit
import SwiftUI

/// Dedicated internal-dogfooding diagnostics, verbose log toggle, recent error preview,
/// and 1-click sanitized bundle export card embedded inside `SettingsView`.
struct DiagnosticsSettingsCard: View {
    @ObservedObject var store: AppStore
    @State private var feedbackNote: String = ""
    @State private var onlyErrors: Bool = false

    private var displayedLogs: [TelemetryLogEntryModel] {
        let base = onlyErrors
            ? store.recentDiagnosticLogs.filter { $0.isError || $0.isWarn }
            : store.recentDiagnosticLogs
        return Array(base.prefix(16))
    }

    private var errorCount: Int {
        store.recentDiagnosticLogs.filter { $0.isError || $0.isWarn }.count
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .center) {
                VStack(alignment: .leading, spacing: 3) {
                    Text("内部日志、埋点与报错导出（团队试用）")
                        .font(.system(size: 14, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("仅存本机并自动脱敏（绝不含私钥、密码或 Token），方便团队试用期间一键反馈问题。")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
                Spacer(minLength: 10)
                if errorCount > 0 {
                    Text("\(errorCount) 条近期异常")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(PorticoTheme.warn)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(PorticoTheme.warnSoft, in: Capsule())
                }
            }

            HStack(alignment: .center, spacing: 14) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("开启内部详细日志（Verbose）")
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("记录页面切换、关键操作、审批流与非轮询 RPC 耗时（默认开启，便于内部排障）")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                Spacer(minLength: 10)
                Toggle("", isOn: Binding(
                    get: { store.verboseLoggingEnabled },
                    set: { val in Task { await store.setVerboseLogging(val) } }
                ))
                .labelsHidden()
                .toggleStyle(.switch)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(alignment: .leading, spacing: 8) {
                Text("一键导出脱敏诊断反馈包")
                    .font(.system(size: 12.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textPrimary)

                HStack(spacing: 8) {
                    TextField("补充现象描述（可选，例如：连接 5090 超时或 SFTP 报错）", text: $feedbackNote)
                        .textFieldStyle(.plain)
                        .font(.system(size: 12))
                        .padding(.horizontal, 10)
                        .padding(.vertical, 7)
                        .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
                        )

                    Button {
                        let note = feedbackNote
                        Task {
                            if await store.exportDiagnosticBundle(userNote: note, revealInFinder: true) != nil {
                                feedbackNote = ""
                            }
                        }
                    } label: {
                        HStack(spacing: 5) {
                            if store.isExportingDiagnostics {
                                ProgressView().controlSize(.small)
                            } else {
                                Image(systemName: "square.and.arrow.up.on.square")
                                    .font(.system(size: 11.5))
                            }
                            Text("导出诊断包")
                        }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                    .disabled(store.isExportingDiagnostics)
                }

                if let last = store.lastDiagExportPath {
                    Text("最近导出：\(last)")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .textSelection(.enabled)
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Text("近期结构化日志（今日）")
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)

                    Spacer()

                    Toggle("仅看报错/警告", isOn: $onlyErrors)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textSecondary)

                    Button("刷新") {
                        Task { await store.loadRecentDiagnosticLogs(limit: 50) }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                    Button("打开日志目录") {
                        let base = store.daemonStatus?.data_dir ?? store.client.dataDir
                        let logsDir = URL(fileURLWithPath: base).appendingPathComponent("logs").path
                        NSWorkspace.shared.selectFile(nil, inFileViewerRootedAtPath: logsDir)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }

                if displayedLogs.isEmpty {
                    Text(onlyErrors ? "今日暂无报错或警告日志。" : "暂无日志记录，执行操作后点击「刷新」查看。")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .padding(.vertical, 6)
                } else {
                    VStack(alignment: .leading, spacing: 4) {
                        ForEach(displayedLogs) { entry in
                            HStack(alignment: .firstTextBaseline, spacing: 8) {
                                Text(entry.level.uppercased())
                                    .font(.system(size: 9.5, weight: .bold, design: .monospaced))
                                    .foregroundStyle(
                                        entry.isError
                                            ? PorticoTheme.danger
                                            : (entry.isWarn ? PorticoTheme.warn : PorticoTheme.textSecondary)
                                    )
                                    .frame(width: 40, alignment: .leading)

                                Text("\(entry.category).\(entry.event)")
                                    .font(.system(size: 11, weight: .medium, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .lineLimit(1)

                                if let host = entry.host, !host.isEmpty {
                                    Text("@\(host)")
                                        .font(.system(size: 10.5, design: .monospaced))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                }

                                if let detail = entry.detail, !detail.isEmpty {
                                    Text(detail)
                                        .font(.system(size: 11))
                                        .foregroundStyle(PorticoTheme.textSecondary)
                                        .lineLimit(1)
                                        .truncationMode(.tail)
                                }

                                Spacer(minLength: 4)

                                if let ms = entry.duration_ms {
                                    Text("\(ms)ms")
                                        .font(.system(size: 10, design: .monospaced))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                }
                            }
                            .padding(.vertical, 2)
                        }
                    }
                    .padding(10)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                }
            }
        }
        .porticoCard(cornerRadius: 16, padding: 20)
        .onAppear {
            Task {
                await store.loadTelemetryConfig()
                await store.loadRecentDiagnosticLogs(limit: 50)
            }
        }
    }
}
