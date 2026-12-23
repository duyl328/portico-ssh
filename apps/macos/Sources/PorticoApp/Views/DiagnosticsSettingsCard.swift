import AppKit
import SwiftUI

enum DiagnosticLogFilter: String, CaseIterable, Identifiable {
    case all
    case clientGui
    case daemon
    case errorsAndWarnings

    var id: String { rawValue }

    var title: String {
        switch self {
        case .all: return "全部"
        case .clientGui: return "客户端 GUI"
        case .daemon: return "守护进程"
        case .errorsAndWarnings: return "仅报错警告"
        }
    }

    func matches(_ entry: TelemetryLogEntryModel) -> Bool {
        switch self {
        case .all:
            return true
        case .clientGui:
            return entry.isClientSource
        case .daemon:
            return !entry.isClientSource
        case .errorsAndWarnings:
            return entry.isError || entry.isWarn
        }
    }
}

/// Dedicated internal-dogfooding diagnostics, verbose log toggle, merged GUI+Daemon log viewer,
/// and 1-click sanitized Zip bundle export card embedded inside `SettingsView`.
struct DiagnosticsSettingsCard: View {
    @ObservedObject var store: AppStore
    @State private var feedbackNote: String = ""
    @State private var selectedFilter: DiagnosticLogFilter = .all
    @State private var expandedLogId: String?

    private var displayedLogs: [TelemetryLogEntryModel] {
        let filtered = store.recentDiagnosticLogs.filter { selectedFilter.matches($0) }
        return Array(filtered.prefix(200))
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
                    Text("客户端与守护进程双通道落盘并自动脱敏（绝不含私钥、密码或 Token），守护进程离线时仍支持离线打包。")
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
                            Text("导出完整诊断包 (Zip)")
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
                HStack(spacing: 8) {
                    Text("近期结构化日志（最多 200 条）")
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)

                    Text("\(displayedLogs.count) 条")
                        .font(.system(size: 11, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)

                    Spacer()

                    Button("刷新") {
                        Task { await store.loadRecentDiagnosticLogs(limit: 200) }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                    Button("打开日志目录") {
                        let base = store.daemonStatus?.data_dir ?? store.client.dataDir
                        let logsDir = URL(fileURLWithPath: base).appendingPathComponent("logs").path
                        NSWorkspace.shared.selectFile(nil, inFileViewerRootedAtPath: logsDir)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }

                Picker("日志来源筛选", selection: $selectedFilter) {
                    ForEach(DiagnosticLogFilter.allCases) { filter in
                        Text(filter.title).tag(filter)
                    }
                }
                .labelsHidden()
                .pickerStyle(.segmented)

                if displayedLogs.isEmpty {
                    Text(emptyStateText)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .padding(.vertical, 8)
                } else {
                    ScrollView {
                        LazyVStack(alignment: .leading, spacing: 3) {
                            ForEach(displayedLogs) { entry in
                                logEntryRow(entry)
                            }
                        }
                        .padding(10)
                    }
                    .frame(maxHeight: 300)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                }
            }
        }
        .porticoCard(cornerRadius: 16, padding: 20)
        .onAppear {
            Task {
                await store.loadTelemetryConfig()
                await store.loadRecentDiagnosticLogs(limit: 200)
            }
        }
    }

    private var emptyStateText: String {
        switch selectedFilter {
        case .all:
            return "暂无日志记录，执行操作后点击「刷新」查看。"
        case .clientGui:
            return "暂无客户端 GUI 日志记录。"
        case .daemon:
            return "暂无守护进程日志记录（若 porticod 未运行，仅显示本地 GUI 日志）。"
        case .errorsAndWarnings:
            return "近期暂无报错或警告日志。"
        }
    }

    @ViewBuilder
    private func logEntryRow(_ entry: TelemetryLogEntryModel) -> some View {
        let isExpanded = expandedLogId == entry.id
        let hasDetail = !(entry.detail?.isEmpty ?? true)

        VStack(alignment: .leading, spacing: 3) {
            HStack(alignment: .firstTextBaseline, spacing: 6) {
                Text(Self.shortTimeString(from: entry.ts))
                    .font(.system(size: 10, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 54, alignment: .leading)

                Text(entry.level.uppercased())
                    .font(.system(size: 9.5, weight: .bold, design: .monospaced))
                    .foregroundStyle(levelColor(for: entry))
                    .frame(width: 38, alignment: .leading)

                Text(entry.isClientSource ? "GUI" : "Daemon")
                    .font(.system(size: 9, weight: .semibold, design: .monospaced))
                    .foregroundStyle(entry.isClientSource ? Color.accentColor : PorticoTheme.textSecondary)
                    .padding(.horizontal, 5)
                    .padding(.vertical, 1)
                    .background(
                        (entry.isClientSource ? Color.accentColor.opacity(0.12) : PorticoTheme.divider.opacity(0.55)),
                        in: RoundedRectangle(cornerRadius: 4, style: .continuous)
                    )

                Text("\(entry.category).\(entry.event)")
                    .font(.system(size: 11, weight: .medium, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(1)

                if let host = entry.host, !host.isEmpty {
                    Text("@\(host)")
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }

                if let detail = entry.detail, !detail.isEmpty, !isExpanded {
                    Text(detail)
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .lineLimit(1)
                        .truncationMode(.tail)
                        .help(detail)
                }

                Spacer(minLength: 4)

                if let ms = entry.duration_ms {
                    Text("\(ms)ms")
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(ms > 1000 ? PorticoTheme.warn : PorticoTheme.textTertiary)
                }
            }

            if isExpanded, let detail = entry.detail, !detail.isEmpty {
                Text(detail)
                    .font(.system(size: 11, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .textSelection(.enabled)
                    .padding(.leading, 60)
                    .padding(.bottom, 2)
            }
        }
        .padding(.vertical, 2.5)
        .padding(.horizontal, 4)
        .background(
            isExpanded ? PorticoTheme.divider.opacity(0.28) : Color.clear,
            in: RoundedRectangle(cornerRadius: 6, style: .continuous)
        )
        .contentShape(Rectangle())
        .onTapGesture {
            guard hasDetail else { return }
            expandedLogId = isExpanded ? nil : entry.id
        }
    }

    private func levelColor(for entry: TelemetryLogEntryModel) -> Color {
        if entry.isError { return PorticoTheme.danger }
        if entry.isWarn { return PorticoTheme.warn }
        if entry.level.lowercased() == "debug" { return PorticoTheme.textTertiary }
        return PorticoTheme.textSecondary
    }

    private static let isoFractionalParser: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()

    private static let isoPlainParser: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime]
        return f
    }()

    private static let localTimeFormatter: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss"
        return f
    }()

    private static func shortTimeString(from ts: String) -> String {
        if let date = isoFractionalParser.date(from: ts) ?? isoPlainParser.date(from: ts) {
            return localTimeFormatter.string(from: date)
        }
        if let tIdx = ts.firstIndex(of: "T") {
            let afterT = ts[ts.index(after: tIdx)...]
            return String(afterT.prefix(8))
        }
        return String(ts.prefix(8))
    }
}
