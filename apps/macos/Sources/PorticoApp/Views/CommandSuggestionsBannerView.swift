import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// Restrained, collapsible top banner surfacing high-friction / repeated Track-B command
/// suggestions (`status == "pending"`) for explicit human confirmation, script export, or dismissal.
struct CommandSuggestionsBannerView: View {
    @ObservedObject var store: AppStore
    @State private var isExpanded = true
    @State private var expandedSampleIds: Set<String> = []
    @State private var acceptingSuggestion: CommandSuggestionModel?
    @State private var exportedScript: CommandSuggestionExportResultModel?

    var body: some View {
        let pending = store.commandSuggestions.filter { $0.status == "pending" }
        Group {
            if !pending.isEmpty {
                VStack(alignment: .leading, spacing: 0) {
                    headerBar(count: pending.count)
                    if isExpanded {
                        Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                        VStack(alignment: .leading, spacing: 8) {
                            ForEach(pending) { item in
                                suggestionRow(item)
                            }
                        }
                        .padding(12)
                    }
                }
                .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 10, style: .continuous)
                        .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                )
            }
        }
        .sheet(item: $acceptingSuggestion) { suggestion in
            SuggestionAcceptSheet(store: store, suggestion: suggestion)
        }
        .sheet(item: $exportedScript) { exported in
            SuggestionScriptExportSheet(store: store, exported: exported)
        }
    }

    private func headerBar(count: Int) -> some View {
        Button {
            withAnimation(.easeInOut(duration: 0.16)) { isExpanded.toggle() }
        } label: {
            HStack(spacing: 8) {
                Image(systemName: "sparkles")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.warn)
                Text("智能建议固化")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Text("\(count) 条待确认")
                    .font(.system(size: 10.5, weight: .semibold))
                    .padding(.horizontal, 7)
                    .padding(.vertical, 2)
                    .background(PorticoTheme.warn.opacity(0.14), in: Capsule())
                    .foregroundStyle(PorticoTheme.warn)
                Text("变更/构建类命令仅经确认后才进入原子指令库")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(1)
                Spacer()
                Image(systemName: isExpanded ? "chevron.up" : "chevron.down")
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 10)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    private func suggestionRow(_ item: CommandSuggestionModel) -> some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    Text(item.suggested_name)
                        .font(.system(size: 12.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    riskBadge(item.inferred_risk)
                    Text(summaryMetrics(for: item))
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }

                if let purpose = Self.resolvedDescription(for: item) {
                    Text(purpose)
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .lineLimit(2)
                }

                Text(item.skeleton_template)
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(2)
                    .textSelection(.enabled)

                HStack(spacing: 6) {
                    if !item.inferred_params.isEmpty {
                        ForEach(item.inferred_params, id: \.name) { p in
                            Text("{{\(p.name)}}")
                                .font(.system(size: 10, design: .monospaced))
                                .foregroundStyle(PorticoTheme.gpuRingFill)
                                .padding(.horizontal, 6)
                                .padding(.vertical, 1.5)
                                .background(PorticoTheme.subBg, in: Capsule())
                        }
                    }
                    if !item.sample_commands.isEmpty {
                        Button {
                            if expandedSampleIds.contains(item.id) {
                                expandedSampleIds.remove(item.id)
                            } else {
                                expandedSampleIds.insert(item.id)
                            }
                        } label: {
                            Text(expandedSampleIds.contains(item.id)
                                 ? "收起执行样本"
                                 : "查看样本 (\(item.sample_commands.count))")
                                .font(.system(size: 10.5))
                                .foregroundStyle(PorticoTheme.textSecondary)
                        }
                        .buttonStyle(.plain)
                    }
                }

                if expandedSampleIds.contains(item.id), !item.sample_commands.isEmpty {
                    VStack(alignment: .leading, spacing: 3) {
                        ForEach(Array(item.sample_commands.prefix(3).enumerated()), id: \.offset) { _, sample in
                            Text("• \(sample)")
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .lineLimit(1)
                                .textSelection(.enabled)
                        }
                    }
                    .padding(.top, 2)
                }
            }

            Spacer(minLength: 8)

            HStack(spacing: 6) {
                Button("确认入库为原子指令") {
                    acceptingSuggestion = item
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))

                Button("导出脚本") {
                    Task {
                        if let res = await store.exportCommandSuggestionScript(item.id) {
                            exportedScript = res
                        }
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                Button("忽略") {
                    Task { await store.dismissCommandSuggestion(item.id) }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
        }
        .padding(10)
        .background(PorticoTheme.subBg.opacity(0.65), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(PorticoTheme.divider, lineWidth: 1)
        )
    }

    private func summaryMetrics(for item: CommandSuggestionModel) -> String {
        let host = item.host_name ?? item.os_family
        if item.prevented_retries > 0 {
            return "在 \(host) 成功 \(item.success_count) 次 · 曾重试 \(item.prevented_retries) 次"
        }
        return "在 \(host) 成功 \(item.success_count) 次"
    }

    private func riskBadge(_ risk: String) -> some View {
        let isHigh = risk == "high_risk"
        let color = isHigh ? PorticoTheme.danger : PorticoTheme.warn
        return Text(isHigh ? "L3 高危" : "L2 受控")
            .font(.system(size: 10, weight: .semibold))
            .padding(.horizontal, 6)
            .padding(.vertical, 1.5)
            .background(color.opacity(0.14), in: Capsule())
            .foregroundStyle(color)
    }
}

extension CommandSuggestionExportResultModel: Identifiable {
    var id: String { "\(suggestion_id)-\(shell)" }
}

private struct SuggestionAcceptSheet: View {
    @ObservedObject var store: AppStore
    let suggestion: CommandSuggestionModel
    @Environment(\.dismiss) private var dismiss

    @State private var name: String
    @State private var description: String
    @State private var riskLevel: String
    @State private var template: String
    @State private var tagsText: String
    @State private var params: [AtomicParamSpecModel]
    @State private var errorMsg: String?
    @State private var saving = false

    init(store: AppStore, suggestion: CommandSuggestionModel) {
        self.store = store
        self.suggestion = suggestion
        _name = State(initialValue: suggestion.suggested_name)
        _description = State(initialValue: CommandSuggestionsBannerView.initialAcceptDescription(for: suggestion))
        _riskLevel = State(initialValue: suggestion.inferred_risk == "high_risk" ? "high_risk" : "controlled")
        _template = State(initialValue: suggestion.skeleton_template)
        var initialTags = [suggestion.os_family]
        if let h = suggestion.host_name, !h.isEmpty {
            initialTags.append("host:\(h)")
        }
        _tagsText = State(initialValue: initialTags.joined(separator: ", "))
        _params = State(initialValue: suggestion.inferred_params.map { $0.toAtomicParamSpec() })
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text("确认固化为原子指令")
                    .font(.system(size: 14.5, weight: .semibold))
                Spacer()
                Button("取消") { dismiss() }.buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
            .padding(16)
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    HStack(spacing: 10) {
                        field("指令名称", text: $name)
                        VStack(alignment: .leading, spacing: 4) {
                            Text("风险等级").font(.system(size: 11, weight: .medium)).foregroundStyle(PorticoTheme.textSecondary)
                            Picker("", selection: $riskLevel) {
                                Text("L2 受控").tag("controlled")
                                Text("L3 高危").tag("high_risk")
                                Text("L1 只读").tag("read_only")
                            }
                            .labelsHidden()
                            .frame(width: 118)
                        }
                    }
                    field("用途说明", text: $description)
                    field("参数化模板", text: $template, mono: true)
                        .onChange(of: template) { _, newVal in
                            params = CommandSuggestionsBannerView.syncDetectedParams(
                                from: newVal,
                                existing: params
                            )
                        }
                    field("适用标签（逗号分隔）", text: $tagsText)

                    if !params.isEmpty {
                        VStack(alignment: .leading, spacing: 6) {
                            Text("推断参数（自动与 {{...}} 模板同步）")
                                .font(.system(size: 11.5, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textSecondary)
                            ForEach(Array(params.indices), id: \.self) { idx in
                                HStack(spacing: 8) {
                                    Text("{{\(params[idx].name)}}")
                                        .font(PorticoTheme.monoSmall)
                                        .foregroundStyle(PorticoTheme.gpuRingFill)
                                        .frame(width: 96, alignment: .leading)
                                    TextField("默认值", text: Binding(
                                        get: { params[idx].default_value ?? "" },
                                        set: { params[idx].default_value = $0.isEmpty ? nil : $0 }
                                    ))
                                    .textFieldStyle(.roundedBorder)
                                    .font(PorticoTheme.monoSmall)
                                    Toggle("必填", isOn: $params[idx].required)
                                        .toggleStyle(.checkbox)
                                        .font(.system(size: 11))
                                }
                            }
                        }
                        .padding(10)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                    }

                    if let errorMsg {
                        Text(errorMsg).font(.system(size: 12)).foregroundStyle(PorticoTheme.danger)
                    }
                }
                .padding(18)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
            HStack {
                Spacer()
                Button(saving ? "入库中…" : "确认入库") {
                    Task { await confirmAccept() }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(saving || name.trimmingCharacters(in: .whitespaces).isEmpty || template.trimmingCharacters(in: .whitespaces).isEmpty)
            }
            .padding(14)
        }
        .frame(width: 560, height: 470)
        .background(PorticoTheme.modalBg)
    }

    private func field(_ label: String, text: Binding<String>, mono: Bool = false) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(label).font(.system(size: 11, weight: .medium)).foregroundStyle(PorticoTheme.textSecondary)
            TextField("", text: text)
                .textFieldStyle(.plain)
                .font(mono ? PorticoTheme.monoSmall : .system(size: 12.5))
                .padding(.horizontal, 10)
                .padding(.vertical, 7)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
        }
    }

    private func confirmAccept() async {
        saving = true
        defer { saving = false }
        let tags = tagsText
            .split(separator: ",")
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
        if let err = await store.acceptCommandSuggestion(
            id: suggestion.id,
            name: name.trimmingCharacters(in: .whitespacesAndNewlines),
            description: description.trimmingCharacters(in: .whitespacesAndNewlines),
            riskLevel: riskLevel,
            template: template.trimmingCharacters(in: .whitespacesAndNewlines),
            params: params,
            tags: tags
        ) {
            errorMsg = err
        } else {
            dismiss()
        }
    }
}

private struct SuggestionScriptExportSheet: View {
    @ObservedObject var store: AppStore
    let exported: CommandSuggestionExportResultModel
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text("导出脚本 · \(exported.filename)")
                    .font(.system(size: 14, weight: .semibold))
                Spacer()
                Button("关闭") { dismiss() }.buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
            .padding(16)
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    Text("脚本内容（.\(exported.shell)）")
                        .font(.system(size: 11.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Text(exported.script_content)
                        .font(PorticoTheme.monoSmall)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(10)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .textSelection(.enabled)

                    Text("对应原子指令封装入口")
                        .font(.system(size: 11.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Text(exported.atomic_command.command_template)
                        .font(PorticoTheme.monoSmall)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(10)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .textSelection(.enabled)
                }
                .padding(18)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
            HStack(spacing: 8) {
                Button("复制脚本") {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(exported.script_content, forType: .string)
                    store.showToast("已复制脚本内容")
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                Button("保存脚本文件…") {
                    saveScriptToFile()
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))

                Spacer()
            }
            .padding(14)
        }
        .frame(width: 560, height: 420)
        .background(PorticoTheme.modalBg)
    }

    private func saveScriptToFile() {
        let panel = NSSavePanel()
        CommandSuggestionsBannerView.configureSavePanel(panel, for: exported)
        if panel.runModal() == .OK, let url = panel.url {
            do {
                try exported.script_content.write(to: url, atomically: true, encoding: .utf8)
                store.showToast("已导出脚本至 \(url.lastPathComponent)")
            } catch {
                store.errorMessage = error.localizedDescription
            }
        }
    }
}

extension CommandSuggestionsBannerView {
    /// Returns the human-readable purpose text for a suggestion when non-empty.
    static func resolvedDescription(for suggestion: CommandSuggestionModel) -> String? {
        guard let raw = suggestion.description?.trimmingCharacters(in: .whitespacesAndNewlines),
              !raw.isEmpty
        else { return nil }
        return raw
    }

    /// Prefills the accept dialog's description field with the distilled purpose, falling back
    /// to host/count metadata only for legacy suggestions without a semantic description.
    static func initialAcceptDescription(for suggestion: CommandSuggestionModel) -> String {
        if let purpose = resolvedDescription(for: suggestion) {
            return purpose
        }
        let host = suggestion.host_name ?? suggestion.os_family
        return suggestion.prevented_retries > 0
            ? "固化自 \(host)（成功 \(suggestion.success_count) 次 · 曾重试 \(suggestion.prevented_retries) 次）"
            : "固化自 \(host)（成功 \(suggestion.success_count) 次）"
    }

    /// Synchronizes parameter specs with `{{param}}` placeholders in an edited command template,
    /// preserving existing defaults/descriptions while ignoring Go/Docker templates like `{{.Names}}`.
    static func syncDetectedParams(
        from template: String,
        existing: [AtomicParamSpecModel]
    ) -> [AtomicParamSpecModel] {
        let pattern = #"\{\{([a-zA-Z0-9_\-]+)\}\}"#
        guard let regex = try? NSRegularExpression(pattern: pattern) else { return existing }
        let range = NSRange(template.startIndex..<template.endIndex, in: template)
        var names: [String] = []
        for match in regex.matches(in: template, range: range) {
            if let r = Range(match.range(at: 1), in: template) {
                let n = String(template[r])
                if !names.contains(n) {
                    names.append(n)
                }
            }
        }
        let existingMap = Dictionary(uniqueKeysWithValues: existing.map { ($0.name, $0) })
        return names.map { n in
            existingMap[n] ?? AtomicParamSpecModel(name: n, description: n, required: true, default_value: nil)
        }
    }

    /// Configures `NSSavePanel` so macOS preserves `.sh` / `.ps1` script extensions instead of
    /// forcing `.txt` via `.plainText`.
    static func configureSavePanel(
        _ panel: NSSavePanel,
        for exported: CommandSuggestionExportResultModel
    ) {
        panel.nameFieldStringValue = URL(fileURLWithPath: exported.filename).lastPathComponent
        panel.allowsOtherFileTypes = true
        panel.isExtensionHidden = false
        if let utType = UTType(filenameExtension: exported.shell), utType != .plainText {
            panel.allowedContentTypes = [utType]
        } else {
            panel.allowedContentTypes = []
        }
    }
}
