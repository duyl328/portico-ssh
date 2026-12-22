import SwiftUI

/// Effortless ("省心版") AI permission & approval card for `HostDetailPaneView`.
/// Surfaces 3 intuitive trust presets (宽松 / 平衡 / 严格) + 1 read-only lock, a 3-slot live
/// permission readout, instant auto-save, and a single collapsed drawer for learned rules & advanced knobs.
struct HostSecurityPolicySection: View {
    private enum PresetChoice: String, CaseIterable, Identifiable {
        case relaxed = "宽松"
        case balanced = "平衡"
        case strict = "严格"
        case readOnly = "只读"

        var id: String { rawValue }

        var subtitle: String {
            switch self {
            case .relaxed: return "改动免批"
            case .balanced: return "倒计时自动"
            case .strict: return "改动需确认"
            case .readOnly: return "禁止写入"
            }
        }

        var accentColor: Color {
            switch self {
            case .relaxed: return PorticoTheme.healthy
            case .balanced: return PorticoTheme.gpuRingFill
            case .strict: return PorticoTheme.warn
            case .readOnly: return PorticoTheme.textSecondary
            }
        }

        var softBg: Color {
            switch self {
            case .relaxed: return PorticoTheme.healthy.opacity(0.11)
            case .balanced: return PorticoTheme.gpuRingFill.opacity(0.11)
            case .strict: return PorticoTheme.warnSoft
            case .readOnly: return PorticoTheme.subBg
            }
        }

        static func from(tier: HostTier) -> PresetChoice {
            switch tier {
            case .dev: return .relaxed
            case .staging: return .balanced
            case .prod, .hardware: return .strict
            case .readOnly: return .readOnly
            }
        }
    }

    private enum AdvancedTab: String, CaseIterable, Identifiable {
        case rules = "已记住规则"
        case directories = "目录范围"
        case sudo = "指纹 sudo"
        case bastion = "堡垒机"

        var id: String { rawValue }
    }

    @ObservedObject var store: AppStore
    let host: Host
    var compact: Bool = false

    @State private var showAdvanced = false
    @State private var activeTab: AdvancedTab = .rules
    @State private var draft: HostSecurityPolicyDraft
    @State private var loadedHostId: String
    @State private var newAllowedPath = ""
    @State private var newDenyPath = ""
    @State private var newRulePattern = ""
    @State private var newRuleRisk = "controlled"
    @State private var newRuleEffect: PolicyEffect = .allow
    @State private var sudoPasswordInput = ""
    @State private var isSavingPolicy = false
    @State private var isSavingRule = false
    @State private var isSavingSudoPassword = false
    @State private var validationError: String?

    init(store: AppStore, host: Host, compact: Bool = false) {
        self.store = store
        self.host = host
        self.compact = compact
        let meta = store.hostSecurityMetadata(for: host.id)
        _draft = State(initialValue: HostSecurityPolicyDraft(from: meta))
        _loadedHostId = State(initialValue: host.id)
    }

    private var currentMetadata: HostSecurityMetadata {
        store.hostSecurityMetadata(for: host.id)
    }

    private var sudoStatus: SudoCredentialStatusModel? {
        store.securityPolicyState.sudoCredentialStatuses[host.id]
    }

    private var hostRules: [ExtendedPolicyRuleModel] {
        HostSecurityPolicyValidator.hostScopedRules(
            from: store.securityPolicyState.extendedPolicyRules,
            for: host
        )
    }

    private var currentPreset: PresetChoice { PresetChoice.from(tier: draft.tier) }

    private var advancedBadgeCount: Int {
        hostRules.count
            + draft.allowedWritePaths.count
            + draft.denyPaths.count
            + (draft.touchIdSudoEnabled && draft.tier != .readOnly ? 1 : 0)
            + (draft.isBastionMode ? 1 : 0)
    }

    private var effectiveCountdownSecs: UInt64 {
        if case .success(let val) = HostSecurityPolicyValidator.parseCountdownSecs(draft.countdownSecsText), let val {
            return val
        }
        return 5
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 11) {
            headerBar
            if let err = validationError, !err.isEmpty { errorBanner(err) }
            presetSelectorStrip
            permissionSummaryStrip
            if showAdvanced {
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                advancedDrawer
            }
        }
        .padding(14)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
        .task(id: host.id) {
            loadedHostId = host.id
            validationError = nil
            sudoPasswordInput = ""
            await store.refreshHostSecurityMetadata()
            await store.refreshExtendedPolicyRules()
            _ = await store.refreshSudoCredentialStatus(for: host.id)
            draft = HostSecurityPolicyDraft(from: store.hostSecurityMetadata(for: host.id))
        }
        .onChange(of: store.securityPolicyState.hostSecurityById[host.id]) { _, updated in
            guard let updated else { return }
            if loadedHostId != host.id || !draft.hasTransportChanges(comparedTo: updated) {
                draft = HostSecurityPolicyDraft(from: updated)
                loadedHostId = host.id
            }
        }
    }

    // MARK: - Header

    private var headerBar: some View {
        HStack(spacing: 8) {
            Image(systemName: draft.tier == .readOnly ? "lock.shield.fill" : "shield.lefthalf.filled")
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(currentPreset.accentColor)

            Text("AI 权限")
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)

            if draft.tier == .hardware {
                pillBadge("物理真机", tint: PorticoTheme.danger, bg: PorticoTheme.dangerSoft)
            }
            if draft.touchIdSudoEnabled && draft.tier != .readOnly {
                pillBadge("指纹 sudo", tint: PorticoTheme.warn, bg: PorticoTheme.warnSoft)
            }
            if draft.isBastionMode {
                pillBadge("堡垒机", tint: PorticoTheme.gpuRingFill, bg: PorticoTheme.subBg)
            }
            if isSavingPolicy { ProgressView().controlSize(.mini) }

            Spacer(minLength: 6)

            Button {
                withAnimation(.easeOut(duration: 0.16)) { showAdvanced.toggle() }
            } label: {
                HStack(spacing: 4) {
                    Text(advancedBadgeCount > 0 ? "更多设置 (\(advancedBadgeCount))" : "更多设置")
                        .font(.system(size: 11.5, weight: .medium))
                    Image(systemName: showAdvanced ? "chevron.up" : "chevron.down")
                        .font(.system(size: 9.5, weight: .semibold))
                }
                .foregroundStyle(showAdvanced ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                .padding(.horizontal, 9)
                .padding(.vertical, 4.5)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
            }
            .buttonStyle(.plain)
        }
    }

    // MARK: - 1. 3 Presets + 1 Read-Only Lock

    private var presetSelectorStrip: some View {
        let columns = compact
            ? Array(repeating: GridItem(.flexible(), spacing: 6), count: 2)
            : Array(repeating: GridItem(.flexible(), spacing: 7), count: 4)

        return LazyVGrid(columns: columns, spacing: 6) {
            ForEach(PresetChoice.allCases) { preset in
                let selected = currentPreset == preset
                Button { selectPreset(preset) } label: {
                    VStack(alignment: .leading, spacing: 2.5) {
                        HStack(spacing: 5) {
                            Circle()
                                .fill(selected ? preset.accentColor : PorticoTheme.textTertiary.opacity(0.35))
                                .frame(width: 6, height: 6)
                            Text(preset.rawValue)
                                .font(.system(size: 12.5, weight: selected ? .semibold : .medium))
                                .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                .lineLimit(1)
                            if preset == .readOnly {
                                Image(systemName: "lock.fill")
                                    .font(.system(size: 9.5))
                                    .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textTertiary)
                            }
                        }
                        Text(presetSubtitle(preset))
                            .font(.system(size: 10.5))
                            .foregroundStyle(selected ? preset.accentColor : PorticoTheme.textTertiary)
                            .lineLimit(1)
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.horizontal, 11)
                    .padding(.vertical, 8.5)
                    .background(
                        selected ? preset.softBg : PorticoTheme.subBg.opacity(0.75),
                        in: RoundedRectangle(cornerRadius: 8, style: .continuous)
                    )
                    .overlay(
                        RoundedRectangle(cornerRadius: 8, style: .continuous)
                            .strokeBorder(
                                selected ? preset.accentColor.opacity(0.6) : PorticoTheme.cardBorder,
                                lineWidth: selected ? 1.25 : 1
                            )
                    )
                }
                .buttonStyle(.plain)
                .disabled(isSavingPolicy)
            }
        }
    }

    private func presetSubtitle(_ preset: PresetChoice) -> String {
        if preset == .balanced { return "\(effectiveCountdownSecs)秒后自动" }
        if preset == .strict && draft.tier == .hardware { return "真机防误触" }
        return preset.subtitle
    }

    private func selectPreset(_ preset: PresetChoice) {
        let targetTier: HostTier = switch preset {
        case .relaxed: .dev
        case .balanced: .staging
        case .strict: (draft.tier == .hardware) ? .hardware : .prod
        case .readOnly: .readOnly
        }
        guard draft.tier != targetTier else { return }
        draft.tier = targetTier
        if targetTier == .readOnly { draft.touchIdSudoEnabled = false }
        validationError = nil
        Task { await savePolicyImmediately(toast: "已切换为「\(preset.rawValue)」模式") }
    }

    // MARK: - 2. 3-Slot Glanceable Permission Strip

    private var permissionSummaryStrip: some View {
        let readSpec = (label: "查看与日志", status: "自动放行", color: PorticoTheme.healthy)
        let writeSpec: (label: String, status: String, color: Color) = switch draft.tier {
        case .dev: ("改文件与重启", "自动放行", PorticoTheme.healthy)
        case .staging: ("改文件与重启", "\(effectiveCountdownSecs) 秒后自动", PorticoTheme.gpuRingFill)
        case .prod, .hardware: ("改文件与重启", "弹窗确认", PorticoTheme.warn)
        case .readOnly: ("改文件与重启", "禁止写入", PorticoTheme.danger)
        }
        let dangerSpec: (label: String, status: String, color: Color) = switch draft.tier {
        case .readOnly: ("高危与 sudo", "禁止执行", PorticoTheme.danger)
        case .hardware: ("高危与 sudo", "仅人工接管", PorticoTheme.danger)
        case .dev, .staging, .prod:
            ("高危与 sudo", draft.touchIdSudoEnabled ? "指纹 / 确认" : "必须确认", PorticoTheme.danger)
        }

        return VStack(alignment: .leading, spacing: 6) {
            if compact {
                VStack(spacing: 5) {
                    permissionCell(label: readSpec.label, status: readSpec.status, color: readSpec.color)
                    permissionCell(label: writeSpec.label, status: writeSpec.status, color: writeSpec.color)
                    permissionCell(label: dangerSpec.label, status: dangerSpec.status, color: dangerSpec.color)
                }
            } else {
                HStack(spacing: 7) {
                    permissionCell(label: readSpec.label, status: readSpec.status, color: readSpec.color)
                    permissionCell(label: writeSpec.label, status: writeSpec.status, color: writeSpec.color)
                    permissionCell(label: dangerSpec.label, status: dangerSpec.status, color: dangerSpec.color)
                }
            }
            if draft.tier == .staging { countdownQuickPickerBar }
            else if draft.tier == .prod || draft.tier == .hardware { hardwareGuardInlineToggle }
        }
    }

    private func permissionCell(label: String, status: String, color: Color) -> some View {
        HStack(spacing: 6) {
            Text(label)
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textSecondary)
                .lineLimit(1)
            Spacer(minLength: 4)
            HStack(spacing: 4) {
                Circle().fill(color).frame(width: 5.5, height: 5.5)
                Text(status)
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(color)
                    .lineLimit(1)
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6.5)
        .frame(maxWidth: .infinity)
        .background(PorticoTheme.subBg.opacity(0.65), in: RoundedRectangle(cornerRadius: 7, style: .continuous))
    }

    private var countdownQuickPickerBar: some View {
        HStack(spacing: 6) {
            Text("倒计时")
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textSecondary)
            ForEach([UInt64(3), 5, 10, 15], id: \.self) { secs in
                let active = effectiveCountdownSecs == secs
                Button {
                    draft.countdownSecsText = secs == 5 ? "" : String(secs)
                    Task { await savePolicyImmediately(toast: "倒计时已设为 \(secs) 秒") }
                } label: {
                    Text("\(secs)s")
                        .font(.system(size: 10.5, weight: active ? .semibold : .regular, design: .monospaced))
                        .foregroundStyle(active ? PorticoTheme.gpuRingFill : PorticoTheme.textSecondary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(active ? PorticoTheme.gpuRingFill.opacity(0.14) : PorticoTheme.subBg, in: Capsule())
                }
                .buttonStyle(.plain)
            }
            Spacer(minLength: 4)
            Text("期间可 1 秒取消 · 高危不自动")
                .font(.system(size: 10.5))
                .foregroundStyle(PorticoTheme.textTertiary)
                .lineLimit(1)
        }
        .padding(.top, 2)
    }

    private var hardwareGuardInlineToggle: some View {
        HStack(spacing: 8) {
            Image(systemName: "cpu")
                .font(.system(size: 11))
                .foregroundStyle(draft.tier == .hardware ? PorticoTheme.danger : PorticoTheme.textTertiary)
            Text("物理真机保护（高危指令禁止 AI 代跑，仅允许人工终端接管）")
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textSecondary)
                .lineLimit(1)
            Spacer(minLength: 4)
            Toggle("", isOn: Binding(
                get: { draft.tier == .hardware },
                set: { isHw in
                    let next: HostTier = isHw ? .hardware : .prod
                    guard draft.tier != next else { return }
                    draft.tier = next
                    Task { await savePolicyImmediately(toast: isHw ? "已开启物理真机高危防误触" : "已切回常规严格模式") }
                }
            ))
            .labelsHidden()
            .toggleStyle(.switch)
            .controlSize(.mini)
            .disabled(isSavingPolicy)
        }
        .padding(.top, 2)
    }

    // MARK: - 3. Progressive-Disclosure Drawer

    private var advancedDrawer: some View {
        VStack(alignment: .leading, spacing: 11) {
            HStack(spacing: 4) {
                ForEach(AdvancedTab.allCases) { tab in
                    let selected = activeTab == tab
                    Button {
                        activeTab = tab
                        validationError = nil
                    } label: {
                        Text(tabTitleWithCount(tab))
                            .font(.system(size: 11, weight: selected ? .semibold : .medium))
                            .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                            .padding(.horizontal, 10)
                            .padding(.vertical, 5)
                            .background(
                                selected ? PorticoTheme.cardBg : Color.clear,
                                in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                            )
                    }
                    .buttonStyle(.plain)
                }
                Spacer(minLength: 0)
            }
            .padding(3)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))

            switch activeTab {
            case .rules:
                HostPolicyRulesTabView(
                    hostRules: hostRules,
                    newRuleRisk: $newRuleRisk,
                    newRuleEffect: $newRuleEffect,
                    newRulePattern: $newRulePattern,
                    isSavingRule: isSavingRule,
                    onSubmit: { Task { await submitNewHostRule() } },
                    onDelete: { rule in Task { await deleteHostRule(rule) } }
                )
            case .directories:
                HostPolicyPathsTabView(
                    allowedPaths: $draft.allowedWritePaths,
                    denyPaths: $draft.denyPaths,
                    newAllowedPath: $newAllowedPath,
                    newDenyPath: $newDenyPath,
                    isSaving: isSavingPolicy,
                    onAddAllowed: { addPathAndSave($newAllowedPath, to: $draft.allowedWritePaths) },
                    onAddDeny: { addPathAndSave($newDenyPath, to: $draft.denyPaths) },
                    onRemoveAllowed: { path in
                        draft.allowedWritePaths.removeAll { $0 == path }
                        Task { await savePolicyImmediately(toast: "已更新目录规则") }
                    },
                    onRemoveDeny: { path in
                        draft.denyPaths.removeAll { $0 == path }
                        Task { await savePolicyImmediately(toast: "已更新目录规则") }
                    }
                )
            case .sudo:
                HostTouchIdSudoEditor(
                    tier: draft.tier,
                    touchIdSudoEnabled: Binding(
                        get: { draft.touchIdSudoEnabled },
                        set: { nextVal in
                            guard draft.touchIdSudoEnabled != nextVal else { return }
                            draft.touchIdSudoEnabled = nextVal
                            Task { await savePolicyImmediately(toast: nextVal ? "已开启指纹确认 sudo" : "已关闭指纹确认 sudo") }
                        }
                    ),
                    sudoStatus: sudoStatus,
                    sudoPasswordInput: $sudoPasswordInput,
                    isSavingSudoPassword: isSavingSudoPassword,
                    onSavePassword: { Task { await saveSudoPassword() } },
                    onDeletePassword: { Task { await deleteSudoPassword() } }
                )
            case .bastion:
                VStack(alignment: .leading, spacing: 10) {
                    HostBastionStepsEditor(draft: $draft, validationError: $validationError)
                    if draft.hasTransportChanges(comparedTo: currentMetadata) {
                        HStack(spacing: 8) {
                            Button("还原") {
                                draft = HostSecurityPolicyDraft(from: currentMetadata)
                                validationError = nil
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            Spacer()
                            Button(isSavingPolicy ? "保存中…" : "保存连接方式") {
                                Task { await saveTransportChanges() }
                            }
                            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                            .disabled(isSavingPolicy)
                        }
                    }
                }
            }
        }
    }

    private func tabTitleWithCount(_ tab: AdvancedTab) -> String {
        switch tab {
        case .rules: return hostRules.isEmpty ? tab.rawValue : "\(tab.rawValue) (\(hostRules.count))"
        case .directories:
            let n = draft.allowedWritePaths.count + draft.denyPaths.count
            return n > 0 ? "\(tab.rawValue) (\(n))" : tab.rawValue
        case .sudo: return draft.touchIdSudoEnabled && draft.tier != .readOnly ? "\(tab.rawValue) · 开" : tab.rawValue
        case .bastion: return draft.isBastionMode ? "\(tab.rawValue) · 开" : tab.rawValue
        }
    }

    private func pillBadge(_ text: String, tint: Color, bg: Color) -> some View {
        Text(text)
            .font(.system(size: 10, weight: .medium))
            .foregroundStyle(tint)
            .padding(.horizontal, 6.5)
            .padding(.vertical, 2)
            .background(bg, in: Capsule())
            .fixedSize()
    }

    private func errorBanner(_ message: String) -> some View {
        HStack(alignment: .top, spacing: 6) {
            Image(systemName: "xmark.octagon.fill")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.danger)
                .padding(.top, 1)
            Text(message)
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.danger)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 4)
        }
        .padding(9)
        .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    // MARK: - Actions

    private func addPathAndSave(_ input: Binding<String>, to list: Binding<[String]>) {
        switch HostSecurityPolicyValidator.validatePath(input.wrappedValue) {
        case .success(let cleaned):
            if !list.wrappedValue.contains(cleaned) { list.wrappedValue.append(cleaned) }
            input.wrappedValue = ""
            validationError = nil
            Task { await savePolicyImmediately(toast: "已添加目录：\(cleaned)") }
        case .failure(let err):
            validationError = err.localizedDescription
        }
    }

    private func savePolicyImmediately(toast: String) async {
        validationError = nil
        let parsedCountdown: UInt64?
        switch HostSecurityPolicyValidator.parseCountdownSecs(draft.countdownSecsText) {
        case .success(let val): parsedCountdown = draft.tier == .staging ? val : nil
        case .failure(let err):
            validationError = err.localizedDescription
            return
        }
        isSavingPolicy = true
        defer { isSavingPolicy = false }
        do {
            let effectiveTouchId = draft.tier == .readOnly ? false : draft.touchIdSudoEnabled
            let countdownPatch: UInt64?? =
                parsedCountdown == currentMetadata.security_policy.countdown_secs ? nil : .some(parsedCountdown)
            _ = try await store.updateHostSecurityPolicy(
                host: host.id,
                tier: draft.tier,
                allowedWritePaths: draft.allowedWritePaths,
                denyPaths: draft.denyPaths,
                touchIdSudoEnabled: effectiveTouchId,
                countdownSecs: countdownPatch
            )
            draft = HostSecurityPolicyDraft(from: store.hostSecurityMetadata(for: host.id))
            _ = await store.refreshSudoCredentialStatus(for: host.id)
            store.showToast(toast)
        } catch {
            validationError = error.localizedDescription
            draft = HostSecurityPolicyDraft(from: currentMetadata)
        }
    }

    private func saveTransportChanges() async {
        validationError = nil
        let transportMode = draft.toTransportMode()
        if case .bastionShell(let steps, _) = transportMode,
           case .failure(let err) = HostSecurityPolicyValidator.validateBastionSteps(steps) {
            validationError = err.localizedDescription
            return
        }
        isSavingPolicy = true
        defer { isSavingPolicy = false }
        do {
            _ = try await store.updateHostTransportMode(host: host.id, transportMode: transportMode)
            draft = HostSecurityPolicyDraft(from: store.hostSecurityMetadata(for: host.id))
            store.showToast(draft.isBastionMode ? "已启用堡垒机菜单连接" : "已切回标准直连")
        } catch {
            validationError = error.localizedDescription
        }
    }

    private func submitNewHostRule() async {
        validationError = nil
        switch HostSecurityPolicyValidator.validateRule(pattern: newRulePattern, riskLevel: newRuleRisk, effect: newRuleEffect) {
        case .failure(let err):
            validationError = err.localizedDescription
        case .success(let cleaned):
            isSavingRule = true
            defer { isSavingRule = false }
            do {
                _ = try await store.addScopedPolicyRule(
                    pattern: cleaned, riskLevel: newRuleRisk, reason: nil,
                    scope: .host(host.name), effect: newRuleEffect
                )
                newRulePattern = ""
                store.showToast("已记住规则：\(cleaned)")
            } catch {
                validationError = error.localizedDescription
            }
        }
    }

    private func deleteHostRule(_ rule: ExtendedPolicyRuleModel) async {
        validationError = nil
        do {
            try await store.removeScopedPolicyRule(id: rule.id)
            store.showToast("已移除规则：\(rule.pattern)")
        } catch {
            validationError = error.localizedDescription
        }
    }

    private func saveSudoPassword() async {
        guard !sudoPasswordInput.isEmpty else { return }
        validationError = nil
        isSavingSudoPassword = true
        defer { isSavingSudoPassword = false }
        let secret = sudoPasswordInput
        sudoPasswordInput = ""
        do {
            _ = try await store.setSudoCredential(for: host.id, password: secret)
            store.showToast("已将 sudo 密码加密存入本地 Vault")
        } catch {
            validationError = error.localizedDescription
        }
    }

    private func deleteSudoPassword() async {
        validationError = nil
        isSavingSudoPassword = true
        defer { isSavingSudoPassword = false }
        do {
            try await store.deleteSudoCredential(for: host.id)
            store.showToast("已清除本地 Vault 中的 sudo 密码")
        } catch {
            validationError = error.localizedDescription
        }
    }
}
