import AppKit
import SwiftUI

/// Full desktop management workspace for Portico's shared Atomic Commands, Playbooks, and
/// Custom Safety Policy Rules (`cmd.*` RPCs). Used both as the sidebar `.snippets` section
/// and inside `AiActivitySheet`.
struct AiCommandsRegistryView: View {
    @ObservedObject var store: AppStore
    var prefillTemplate: Binding<String?>? = nil

    enum SubTab: String, CaseIterable {
        case commands = "原子指令"
        case playbooks = "组合流程"
        case policies = "安全策略"
    }

    @State private var subTab: SubTab = .commands
    @State private var selectedHostId: String?
    @State private var editingCommand: AtomicCommandModel?
    @State private var showCommandEditor = false
    @State private var editorPrefillTemplate: String = ""

    @State private var editingPlaybook: PlaybookModel?
    @State private var showPlaybookEditor = false

    @State private var runningCommand: AtomicCommandModel?
    @State private var runningParamValues: [String: String] = [:]

    // Inline quick-add custom policy rule fields
    @State private var newPolicyPattern = ""
    @State private var newPolicyRisk = "high_risk"
    @State private var newPolicyReason = ""

    private var activeHost: Host? {
        if let hid = selectedHostId, let found = store.hosts.first(where: { $0.id == hid }) {
            return found
        }
        if let hid = store.selectedHostId, let found = store.hosts.first(where: { $0.id == hid }) {
            return found
        }
        return store.hosts.first
    }

    var body: some View {
        VStack(spacing: 0) {
            toolbar
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            switch subTab {
            case .commands:
                commandsList
            case .playbooks:
                playbooksList
            case .policies:
                policiesList
            }
        }
        .accessibilityIdentifier("portico-page-snippets")
        .task {
            await store.refreshCommandsAndPolicies()
            if selectedHostId == nil {
                selectedHostId = store.selectedHostId ?? store.hosts.first?.id
            }
            consumePrefillIfNeeded()
        }
        .onChange(of: prefillTemplate?.wrappedValue) { _, _ in
            consumePrefillIfNeeded()
        }
        .sheet(isPresented: $showCommandEditor) {
            AtomicCommandEditorSheet(
                store: store,
                existing: editingCommand,
                initialTemplate: editorPrefillTemplate
            )
        }
        .sheet(isPresented: $showPlaybookEditor) {
            PlaybookEditorSheet(store: store, existing: editingPlaybook)
        }
        .sheet(item: $runningCommand) { cmd in
            ParameterizedRunSheet(
                command: cmd,
                hostName: activeHost?.name ?? "主机",
                values: $runningParamValues
            ) { params in
                if let host = activeHost {
                    Task { await store.runAtomicCommand(cmd, on: host, params: params) }
                }
            }
        }
    }

    private func consumePrefillIfNeeded() {
        guard let raw = prefillTemplate?.wrappedValue, !raw.isEmpty else { return }
        prefillTemplate?.wrappedValue = nil
        subTab = .commands
        editingCommand = nil
        editorPrefillTemplate = raw
        showCommandEditor = true
    }

    // MARK: - Top Toolbar
    private var toolbar: some View {
        HStack(spacing: 12) {
            Picker("", selection: $subTab) {
                Text("原子指令 (\(store.atomicCommands.count))").tag(SubTab.commands)
                Text("组合流程 (\(store.playbooks.count))").tag(SubTab.playbooks)
                Text("安全策略 (\(store.policyRules.count))").tag(SubTab.policies)
            }
            .labelsHidden()
            .pickerStyle(.segmented)
            .frame(width: 310)

            Spacer()

            if subTab != .policies && !store.hosts.isEmpty {
                HStack(spacing: 6) {
                    Text("执行主机")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Picker("", selection: Binding(
                        get: { activeHost?.id ?? "" },
                        set: { selectedHostId = $0 }
                    )) {
                        ForEach(store.hosts) { h in
                            Text(h.name).tag(h.id)
                        }
                    }
                    .labelsHidden()
                    .frame(width: 160)
                }
            }

            if subTab == .commands {
                Button {
                    editingCommand = nil
                    editorPrefillTemplate = ""
                    showCommandEditor = true
                } label: {
                    Label("新建指令", systemImage: "plus")
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            } else if subTab == .playbooks {
                Button {
                    editingPlaybook = nil
                    showPlaybookEditor = true
                } label: {
                    Label("新建流程", systemImage: "plus")
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                .disabled(store.atomicCommands.isEmpty)
            }
        }
        .padding(.horizontal, 20)
        .padding(.vertical, 10)
    }

    private var recentAiExecEvents: [AiActivityEntryModel] {
        var seen = Set(store.atomicCommands.map { $0.command_template.trimmingCharacters(in: .whitespacesAndNewlines) })
        var out: [AiActivityEntryModel] = []
        for ev in store.aiActivity.recent_events where ev.action == "exec" {
            let trimmed = ev.command.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmed.isEmpty, !seen.contains(trimmed) else { continue }
            seen.insert(trimmed)
            out.append(ev)
            if out.count >= 12 { break }
        }
        return out
    }

    // MARK: - 1. Atomic Commands
    private var commandsList: some View {
        let recentEvents = recentAiExecEvents
        let pendingSuggestions = store.commandSuggestions.filter { $0.status == "pending" }
        return Group {
            if store.atomicCommands.isEmpty && recentEvents.isEmpty && pendingSuggestions.isEmpty {
                VStack(spacing: 14) {
                    emptyState(
                        icon: "command",
                        title: "尚未沉淀常用命令",
                        subtitle: "不用手动逐条整理：平时 AI 执行过的有效命令会自动出现在下方供一键收藏或复跑，也可一键导入常用巡检预设。"
                    )
                    Button("一键导入常用巡检预设") {
                        Task { await installStarterPresets() }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .padding(.bottom, 32)
                }
            } else {
                ScrollView {
                    VStack(alignment: .leading, spacing: 16) {
                        CommandSuggestionsBannerView(store: store)

                        if !store.atomicCommands.isEmpty {
                            LazyVStack(alignment: .leading, spacing: 8) {
                                Text("已收藏指令（人机共享）")
                                    .font(.system(size: 11.5, weight: .semibold))
                                    .foregroundStyle(PorticoTheme.textTertiary)

                                ForEach(store.atomicCommands) { cmd in
                                    savedCommandRow(cmd)
                                }
                            }
                        }

                        if !recentEvents.isEmpty {
                            LazyVStack(alignment: .leading, spacing: 8) {
                                HStack {
                                    Text("最近 AI 执行记录（免手动整理，一键收藏或复制）")
                                        .font(.system(size: 11.5, weight: .semibold))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                    Spacer()
                                    if store.atomicCommands.isEmpty {
                                        Button("导入常用巡检预设") {
                                            Task { await installStarterPresets() }
                                        }
                                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                    }
                                }

                                ForEach(recentEvents) { ev in
                                    let purpose = AiCommandPurposeFormatter.resolve(
                                        command: ev.command,
                                        explicit: ev.cleanTask
                                    )
                                    HStack(spacing: 12) {
                                        VStack(alignment: .leading, spacing: 4) {
                                            HStack(spacing: 6) {
                                                AiAgentBadgePill(
                                                    agentKind: ev.resolvedAgentKind,
                                                    displayName: ev.agentDisplayName,
                                                    sessionLabel: ev.resolvedSessionTag,
                                                    compact: true
                                                )
                                                if let h = ev.host {
                                                    Text(h)
                                                        .font(.system(size: 11.5, weight: .semibold))
                                                        .foregroundStyle(PorticoTheme.textPrimary)
                                                }
                                                riskBadge(ev.risk)
                                            }
                                            Text(purpose)
                                                .font(.system(size: 12, weight: .medium))
                                                .foregroundStyle(PorticoTheme.textPrimary.opacity(0.9))
                                                .lineLimit(1)
                                            Text(ev.command)
                                                .font(PorticoTheme.monoSmall)
                                                .foregroundStyle(PorticoTheme.textSecondary)
                                                .lineLimit(2)
                                                .textSelection(.enabled)
                                        }
                                        Spacer(minLength: 8)
                                        HStack(spacing: 6) {
                                            Button("复制") {
                                                NSPasteboard.general.clearContents()
                                                NSPasteboard.general.setString(ev.command, forType: .string)
                                                store.showToast("已复制指令")
                                            }
                                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                                            Button("一键收藏") {
                                                let autoName = AiActivitySheet.deriveSnippetName(from: ev.command)
                                                Task {
                                                    _ = await store.saveAtomicCommand(
                                                        name: autoName,
                                                        description: purpose,
                                                        riskLevel: ev.risk,
                                                        template: ev.command,
                                                        params: [],
                                                        tags: []
                                                    )
                                                }
                                            }
                                            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                                        }
                                    }
                                    .padding(11)
                                    .background(PorticoTheme.subBg.opacity(0.65), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                                    .overlay(
                                        RoundedRectangle(cornerRadius: 10, style: .continuous)
                                            .strokeBorder(PorticoTheme.divider, lineWidth: 1)
                                    )
                                }
                            }
                        }
                    }
                    .frame(maxWidth: 960, alignment: .leading)
                    .padding(18)
                    .frame(maxWidth: .infinity, alignment: .center)
                }
            }
        }
    }

    private func savedCommandRow(_ cmd: AtomicCommandModel) -> some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 7) {
                    Text(cmd.name)
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    riskBadge(cmd.risk_level)
                    if let params = cmd.params, !params.isEmpty {
                        Text("\(params.count) 参数")
                            .font(.system(size: 10, design: .monospaced))
                            .foregroundStyle(PorticoTheme.gpuRingFill)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 1.5)
                            .background(PorticoTheme.subBg, in: Capsule())
                    }
                    if let tags = cmd.target_tags, !tags.isEmpty {
                        ForEach(tags, id: \.self) { t in
                            Text("#\(t)")
                                .font(.system(size: 10))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                    }
                }
                Text(
                    AiCommandPurposeFormatter.resolve(
                        command: cmd.command_template,
                        explicit: cmd.description
                    )
                )
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(PorticoTheme.textPrimary.opacity(0.88))
                .lineLimit(2)
                Text(cmd.command_template)
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(2)
                    .textSelection(.enabled)
            }
            Spacer(minLength: 8)
            HStack(spacing: 6) {
                Button("执行") {
                    triggerRun(cmd)
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(activeHost == nil)

                Button("编辑") {
                    editingCommand = cmd
                    editorPrefillTemplate = cmd.command_template
                    showCommandEditor = true
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                Button {
                    Task { await store.removeAtomicCommand(cmd.id) }
                } label: {
                    Image(systemName: "trash").font(.system(size: 11))
                }
                .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                .help("删除原子指令")
            }
        }
        .padding(12)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }

    private func installStarterPresets() async {
        let presets: [(String, String, String, String)] = [
            ("disk-top", "查看磁盘与大目录占用", "read_only", "df -h && du -sh /* 2>/dev/null | sort -hr | head -n 10"),
            ("docker-status", "查看所有 Docker 容器与状态", "read_only", "docker ps -a --format 'table {{.Names}}\\t{{.Status}}\\t{{.Ports}}'"),
            ("port-listen", "查看本机监听端口与进程", "read_only", "ss -tlnp 2>/dev/null || netstat -tlnp 2>/dev/null || lsof -nP -iTCP -sTCP:LISTEN")
        ]
        for (name, desc, risk, tmpl) in presets {
            _ = await store.saveAtomicCommand(
                name: name,
                description: desc,
                riskLevel: risk,
                template: tmpl,
                params: [],
                tags: []
            )
        }
    }

    private func triggerRun(_ cmd: AtomicCommandModel) {
        guard let host = activeHost else { return }
        if let params = cmd.params, !params.isEmpty {
            var defaults: [String: String] = [:]
            for p in params {
                defaults[p.name] = p.default_value ?? ""
            }
            runningParamValues = defaults
            runningCommand = cmd
        } else {
            Task { await store.runAtomicCommand(cmd, on: host) }
        }
    }

    // MARK: - 2. Playbooks
    private var playbooksList: some View {
        Group {
            if store.playbooks.isEmpty {
                emptyState(
                    icon: "list.bullet.rectangle.portrait",
                    title: "尚未创建组合流程（Playbook）",
                    subtitle: store.atomicCommands.isEmpty
                        ? "请先在「原子指令」标签页添加至少 1 条指令，再将其串联为一键巡检或排障流程。"
                        : "将多条原子指令按顺序串联为一键巡检/诊断流程，供人或 AI 一次触发。"
                )
            } else {
                ScrollView {
                    VStack(spacing: 8) {
                        ForEach(store.playbooks) { pb in
                            HStack(spacing: 12) {
                                VStack(alignment: .leading, spacing: 5) {
                                    HStack(spacing: 7) {
                                        Text(pb.name)
                                            .font(.system(size: 13, weight: .semibold))
                                            .foregroundStyle(PorticoTheme.textPrimary)
                                        Text("\(pb.steps.count) 步")
                                            .font(.system(size: 10, weight: .semibold))
                                            .padding(.horizontal, 6)
                                            .padding(.vertical, 1.5)
                                            .background(PorticoTheme.subBg, in: Capsule())
                                            .foregroundStyle(PorticoTheme.textSecondary)
                                    }
                                    if !pb.description.isEmpty {
                                        Text(pb.description)
                                            .font(.system(size: 12))
                                            .foregroundStyle(PorticoTheme.textSecondary)
                                    }
                                    HStack(spacing: 5) {
                                        ForEach(Array(pb.steps.enumerated()), id: \.offset) { idx, step in
                                            let stepName = store.atomicCommands
                                                .first(where: { $0.id == step.command_id })?.name ?? "已删除指令"
                                            Text("\(idx + 1). \(stepName)")
                                                .font(PorticoTheme.monoSmall)
                                                .foregroundStyle(PorticoTheme.textSecondary)
                                                .padding(.horizontal, 7)
                                                .padding(.vertical, 2)
                                                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                                        }
                                    }
                                }
                                Spacer(minLength: 8)
                                HStack(spacing: 6) {
                                    Button("运行流程") {
                                        if let host = activeHost {
                                            Task { await store.runAtomicOrPlaybook(name: pb.name, on: host) }
                                        }
                                    }
                                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                    .disabled(activeHost == nil)

                                    Button("编辑") {
                                        editingPlaybook = pb
                                        showPlaybookEditor = true
                                    }
                                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                                    Button {
                                        Task { await store.removePlaybook(pb.id) }
                                    } label: {
                                        Image(systemName: "trash").font(.system(size: 11))
                                    }
                                    .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                                    .help("删除组合流程")
                                }
                            }
                            .padding(12)
                            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 10, style: .continuous)
                                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                            )
                        }
                    }
                    .padding(18)
                }
            }
        }
    }

    // MARK: - 3. Custom Safety Policy Rules
    private var policiesList: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                // Inline quick-add form
                VStack(alignment: .leading, spacing: 8) {
                    Text("新增自定义安全策略规则（优先生效于内置 L1/L2/L3 词法规则）")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)

                    HStack(spacing: 8) {
                        TextField("匹配关键字或命令前缀（如 reset_motor / flash_fw）", text: $newPolicyPattern)
                            .textFieldStyle(.plain)
                            .font(PorticoTheme.monoSmall)
                            .padding(.horizontal, 10)
                            .padding(.vertical, 6.5)
                            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))

                        Picker("", selection: $newPolicyRisk) {
                            Text("L3 高危拦截").tag("high_risk")
                            Text("L2 受控确认").tag("controlled")
                            Text("L1 只读放行").tag("read_only")
                        }
                        .labelsHidden()
                        .frame(width: 122)

                        TextField("原因说明（可选）", text: $newPolicyReason)
                            .textFieldStyle(.plain)
                            .font(.system(size: 12))
                            .padding(.horizontal, 10)
                            .padding(.vertical, 6.5)
                            .frame(width: 180)
                            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))

                        Button("添加") {
                            let p = newPolicyPattern.trimmingCharacters(in: .whitespacesAndNewlines)
                            let r = newPolicyReason.trimmingCharacters(in: .whitespacesAndNewlines)
                            let risk = newPolicyRisk
                            guard !p.isEmpty else { return }
                            newPolicyPattern = ""
                            newPolicyReason = ""
                            Task { await store.addAiPolicyRule(pattern: p, riskLevel: risk, reason: r) }
                        }
                        .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                        .disabled(newPolicyPattern.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                }
                .padding(14)
                .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 11, style: .continuous)
                        .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                )

                if store.policyRules.isEmpty {
                    emptyState(
                        icon: "shield.checkered",
                        title: "暂无自定义安全策略规则",
                        subtitle: "内置 L1/L2/L3 规则已激活。你可在此添加特定硬件、电机控制或生产脚本的黑名单规则。"
                    )
                    .frame(minHeight: 180)
                } else {
                    VStack(spacing: 8) {
                        ForEach(store.policyRules) { rule in
                            HStack(spacing: 12) {
                                VStack(alignment: .leading, spacing: 3) {
                                    HStack(spacing: 8) {
                                        Text(rule.pattern)
                                            .font(.system(size: 13, weight: .semibold, design: .monospaced))
                                            .foregroundStyle(PorticoTheme.textPrimary)
                                        riskBadge(rule.risk_level)
                                    }
                                    Text(rule.reason?.isEmpty == false ? rule.reason! : "自定义命令风险覆盖规则")
                                        .font(.system(size: 11.5))
                                        .foregroundStyle(PorticoTheme.textSecondary)
                                }
                                Spacer()
                                Button {
                                    Task { await store.removePolicyRule(rule.id) }
                                } label: {
                                    Image(systemName: "trash").font(.system(size: 11))
                                }
                                .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                                .help("删除安全规则")
                            }
                            .padding(12)
                            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 10, style: .continuous)
                                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                            )
                        }
                    }
                }
            }
            .padding(18)
        }
    }

    private func riskBadge(_ risk: String) -> some View {
        let (label, color): (String, Color) = {
            switch risk {
            case "high_risk": return ("L3 高危", PorticoTheme.danger)
            case "controlled": return ("L2 受控", PorticoTheme.warn)
            default: return ("L1 只读", PorticoTheme.healthy)
            }
        }()
        return Text(label)
            .font(.system(size: 10, weight: .semibold))
            .padding(.horizontal, 7)
            .padding(.vertical, 2)
            .background(color.opacity(0.14), in: Capsule())
            .foregroundStyle(color)
    }

    private func emptyState(icon: String, title: String, subtitle: String) -> some View {
        VStack(spacing: 8) {
            Image(systemName: icon)
                .font(.system(size: 26, weight: .light))
                .foregroundStyle(PorticoTheme.textTertiary)
            Text(title)
                .font(.system(size: 14, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)
            Text(subtitle)
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textTertiary)
                .multilineTextAlignment(.center)
                .frame(maxWidth: 420)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .padding(24)
    }
}

// MARK: - Atomic Command Editor Modal
private struct AtomicCommandEditorSheet: View {
    @ObservedObject var store: AppStore
    let existing: AtomicCommandModel?
    let initialTemplate: String
    @Environment(\.dismiss) private var dismiss

    @State private var name: String
    @State private var description: String
    @State private var riskLevel: String
    @State private var template: String
    @State private var tagsText: String
    @State private var params: [AtomicParamSpecModel]
    @State private var errorMsg: String?
    @State private var saving = false

    init(store: AppStore, existing: AtomicCommandModel?, initialTemplate: String) {
        self.store = store
        self.existing = existing
        self.initialTemplate = initialTemplate
        _name = State(initialValue: existing?.name ?? "")
        _description = State(initialValue: existing?.description ?? "")
        _riskLevel = State(initialValue: existing?.risk_level ?? "read_only")
        _template = State(initialValue: existing?.command_template ?? initialTemplate)
        _tagsText = State(initialValue: existing?.target_tags?.joined(separator: ", ") ?? "")
        _params = State(initialValue: existing?.params ?? [])
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text(existing == nil ? "新建原子指令" : "编辑原子指令 · \(existing!.name)")
                    .font(.system(size: 14.5, weight: .semibold))
                Spacer()
                Button("取消") { dismiss() }.buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
            .padding(16)
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    HStack(spacing: 10) {
                        field("指令名称", placeholder: "如 docker-tail", text: $name)
                        VStack(alignment: .leading, spacing: 4) {
                            Text("风险等级").font(.system(size: 11, weight: .medium)).foregroundStyle(PorticoTheme.textSecondary)
                            Picker("", selection: $riskLevel) {
                                Text("L1 只读").tag("read_only")
                                Text("L2 受控").tag("controlled")
                                Text("L3 高危").tag("high_risk")
                            }
                            .labelsHidden()
                            .frame(width: 120)
                        }
                    }
                    field("说明描述", placeholder: "简述该命令用途（会作为上下文提供给 AI）", text: $description)
                    field("Shell 模板（支持 {{参数名}} 占位符）", placeholder: "docker logs --tail {{lines}} {{container}}", text: $template, mono: true)
                        .onChange(of: template) { _, newVal in
                            syncDetectedParams(from: newVal)
                        }
                    field("适用标签（英文逗号分隔，留空表示全部主机）", placeholder: "docker, jetson", text: $tagsText)

                    if !params.isEmpty {
                        VStack(alignment: .leading, spacing: 6) {
                            Text("模板参数（自动从 {{...}} 识别）")
                                .font(.system(size: 11.5, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textSecondary)
                            ForEach(Array(params.indices), id: \.self) { idx in
                                HStack(spacing: 8) {
                                    Text("{{\(params[idx].name)}}")
                                        .font(PorticoTheme.monoSmall)
                                        .foregroundStyle(PorticoTheme.gpuRingFill)
                                        .frame(width: 110, alignment: .leading)
                                    TextField("默认值（可选）", text: Binding(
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
                Button(saving ? "保存中…" : "保存指令") {
                    Task { await save() }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(saving || name.trimmingCharacters(in: .whitespaces).isEmpty || template.trimmingCharacters(in: .whitespaces).isEmpty)
            }
            .padding(14)
        }
        .frame(width: 560, height: 470)
        .background(PorticoTheme.modalBg)
        .onAppear { syncDetectedParams(from: template) }
    }

    private func field(_ label: String, placeholder: String, text: Binding<String>, mono: Bool = false) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(label).font(.system(size: 11, weight: .medium)).foregroundStyle(PorticoTheme.textSecondary)
            TextField(placeholder, text: text)
                .textFieldStyle(.plain)
                .font(mono ? PorticoTheme.monoSmall : .system(size: 12.5))
                .padding(.horizontal, 10)
                .padding(.vertical, 7)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
        }
    }

    private func syncDetectedParams(from tpl: String) {
        let pattern = #"\{\{([a-zA-Z0-9_\-]+)\}\}"#
        guard let regex = try? NSRegularExpression(pattern: pattern) else { return }
        let range = NSRange(tpl.startIndex..<tpl.endIndex, in: tpl)
        var names: [String] = []
        for match in regex.matches(in: tpl, range: range) {
            if let r = Range(match.range(at: 1), in: tpl) {
                let n = String(tpl[r])
                if !names.contains(n) { names.append(n) }
            }
        }
        let existingMap = Dictionary(uniqueKeysWithValues: params.map { ($0.name, $0) })
        params = names.map { n in
            existingMap[n] ?? AtomicParamSpecModel(name: n, description: n, required: true, default_value: nil)
        }
    }

    private func save() async {
        saving = true
        defer { saving = false }
        let tags = tagsText.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
        if let err = await store.saveAtomicCommand(
            editingQuery: existing?.id,
            name: name,
            description: description,
            riskLevel: riskLevel,
            template: template,
            params: params,
            tags: tags
        ) {
            errorMsg = err
        } else {
            dismiss()
        }
    }
}

// MARK: - Playbook Editor Modal
private struct PlaybookEditorSheet: View {
    @ObservedObject var store: AppStore
    let existing: PlaybookModel?
    @Environment(\.dismiss) private var dismiss

    @State private var name: String
    @State private var description: String
    @State private var selectedSteps: [String]
    @State private var tagsText: String
    @State private var errorMsg: String?
    @State private var saving = false

    init(store: AppStore, existing: PlaybookModel?) {
        self.store = store
        self.existing = existing
        _name = State(initialValue: existing?.name ?? "")
        _description = State(initialValue: existing?.description ?? "")
        _selectedSteps = State(initialValue: existing?.steps.map(\.command_id) ?? [])
        _tagsText = State(initialValue: existing?.target_tags?.joined(separator: ", ") ?? "")
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text(existing == nil ? "新建组合流程（Playbook）" : "编辑组合流程 · \(existing!.name)")
                    .font(.system(size: 14.5, weight: .semibold))
                Spacer()
                Button("取消") { dismiss() }.buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
            .padding(16)
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    TextField("流程名称（如 daily-check）", text: $name)
                        .textFieldStyle(.roundedBorder)
                    TextField("描述说明", text: $description)
                        .textFieldStyle(.roundedBorder)
                    TextField("适用标签（逗号分隔，可选）", text: $tagsText)
                        .textFieldStyle(.roundedBorder)

                    Text("点击下方原子指令按顺序加入步骤（已选 \(selectedSteps.count) 步）")
                        .font(.system(size: 11.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)

                    if !selectedSteps.isEmpty {
                        VStack(spacing: 5) {
                            ForEach(Array(selectedSteps.enumerated()), id: \.offset) { idx, cid in
                                let cname = store.atomicCommands.first(where: { $0.id == cid })?.name ?? cid
                                HStack {
                                    Text("\(idx + 1). \(cname)").font(PorticoTheme.monoSmall)
                                    Spacer()
                                    if idx > 0 {
                                        Button("↑") { selectedSteps.swapAt(idx, idx - 1) }
                                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                    }
                                    Button("移除") { selectedSteps.remove(at: idx) }
                                        .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                                }
                                .padding(.horizontal, 10)
                                .padding(.vertical, 5)
                                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                            }
                        }
                    }

                    VStack(spacing: 4) {
                        ForEach(store.atomicCommands) { cmd in
                            HStack {
                                Text(cmd.name).font(.system(size: 12, weight: .medium))
                                Text(cmd.command_template).font(PorticoTheme.monoSmall).foregroundStyle(PorticoTheme.textTertiary).lineLimit(1)
                                Spacer()
                                Button("+ 加入") { selectedSteps.append(cmd.id) }
                                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            }
                            .padding(.horizontal, 8)
                            .padding(.vertical, 5)
                        }
                    }
                    .padding(6)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))

                    if let errorMsg {
                        Text(errorMsg).font(.system(size: 12)).foregroundStyle(PorticoTheme.danger)
                    }
                }
                .padding(18)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
            HStack {
                Spacer()
                Button(saving ? "保存中…" : "保存流程") {
                    Task { await save() }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(saving || name.trimmingCharacters(in: .whitespaces).isEmpty || selectedSteps.isEmpty)
            }
            .padding(14)
        }
        .frame(width: 540, height: 500)
        .background(PorticoTheme.modalBg)
    }

    private func save() async {
        saving = true
        defer { saving = false }
        let tags = tagsText.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
        if let err = await store.savePlaybook(
            editingQuery: existing?.id,
            name: name,
            description: description,
            steps: selectedSteps,
            tags: tags
        ) {
            errorMsg = err
        } else {
            dismiss()
        }
    }
}

// MARK: - Parameterized Run Sheet
private struct ParameterizedRunSheet: View {
    let command: AtomicCommandModel
    let hostName: String
    @Binding var values: [String: String]
    let onRun: ([String: String]) -> Void
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("执行「\(command.name)」@ \(hostName)")
                .font(.system(size: 14, weight: .semibold))
            Text(command.command_template)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textTertiary)
                .padding(8)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))

            ForEach(command.params ?? [], id: \.name) { spec in
                VStack(alignment: .leading, spacing: 4) {
                    Text("\(spec.name)\(spec.required ? " *" : "")")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextField(spec.default_value ?? spec.description, text: Binding(
                        get: { values[spec.name] ?? "" },
                        set: { values[spec.name] = $0 }
                    ))
                    .textFieldStyle(.roundedBorder)
                    .font(PorticoTheme.monoSmall)
                }
            }

            HStack {
                Spacer()
                Button("取消") { dismiss() }.buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                Button("立即执行") {
                    onRun(values)
                    dismiss()
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            }
        }
        .padding(18)
        .frame(width: 440)
        .background(PorticoTheme.modalBg)
    }
}
