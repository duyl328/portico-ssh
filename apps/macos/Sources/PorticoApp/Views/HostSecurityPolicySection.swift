import SwiftUI

/// Visual host security policy editor embedded in `HostDetailPaneView`.
/// Configures HostTier, allowed/denied write paths, per-host command allow/deny rules,
/// BastionShell expect/send menu steps, and explicit Touch ID sudo Vault credentials.
struct HostSecurityPolicySection: View {
    @ObservedObject var store: AppStore
    let host: Host
    var compact: Bool = false

    @State private var isExpanded: Bool
    @State private var draft: HostSecurityPolicyDraft
    @State private var loadedHostId: String
    @State private var newAllowedPath = ""
    @State private var newDenyPath = ""
    @State private var newRulePattern = ""
    @State private var newRuleReason = ""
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
        _isExpanded = State(initialValue: !compact)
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

    private var hasUnsavedChanges: Bool {
        draft.hasAnyChanges(comparedTo: currentMetadata)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            headerBar

            if isExpanded {
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                if let err = validationError, !err.isEmpty {
                    errorBanner(err)
                }

                tierSection
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                pathsSection
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                perHostRulesSection
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                HostBastionStepsEditor(draft: $draft, validationError: $validationError)
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                HostTouchIdSudoEditor(
                    tier: draft.tier,
                    touchIdSudoEnabled: $draft.touchIdSudoEnabled,
                    sudoStatus: sudoStatus,
                    sudoPasswordInput: $sudoPasswordInput,
                    isSavingSudoPassword: isSavingSudoPassword,
                    onSavePassword: { Task { await saveSudoPassword() } },
                    onDeletePassword: { Task { await deleteSudoPassword() } }
                )

                saveFooterBar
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
            if loadedHostId != host.id || !hasUnsavedChanges {
                draft = HostSecurityPolicyDraft(from: updated)
                loadedHostId = host.id
            }
        }
    }

    // MARK: - Header

    private var headerBar: some View {
        HStack(spacing: 8) {
            Image(systemName: "shield.lefthalf.filled")
                .font(.system(size: 12.5, weight: .semibold))
                .foregroundStyle(draft.tier.accentColor)

            Text("主机安全策略")
                .font(.system(size: 12.5, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)

            HostTierBadge(tier: draft.tier, compact: true)

            if draft.isBastionMode {
                pillBadge("BastionShell", tint: PorticoTheme.gpuRingFill, bg: PorticoTheme.subBg)
            }
            if draft.touchIdSudoEnabled && draft.tier != .readOnly {
                pillBadge("Touch ID sudo", tint: PorticoTheme.warn, bg: PorticoTheme.warnSoft)
            }
            if hasUnsavedChanges {
                pillBadge("未保存", tint: PorticoTheme.warn, bg: PorticoTheme.warnSoft)
            }

            Spacer(minLength: 6)

            Button {
                withAnimation(.easeOut(duration: 0.16)) {
                    isExpanded.toggle()
                }
            } label: {
                HStack(spacing: 4) {
                    Text(isExpanded ? "收起" : "配置")
                        .font(.system(size: 11.5, weight: .medium))
                    Image(systemName: isExpanded ? "chevron.up" : "chevron.down")
                        .font(.system(size: 10, weight: .semibold))
                }
                .foregroundStyle(PorticoTheme.textSecondary)
                .padding(.horizontal, 8)
                .padding(.vertical, 4)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
            }
            .buttonStyle(.plain)
        }
    }

    // MARK: - 1. HostTier & Countdown

    private var tierSection: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                sectionTitle("安全等级 (HostTier)")
                Spacer()
                Text(draft.tier.displayLabel)
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(draft.tier.accentColor)
            }

            HStack(spacing: 6) {
                ForEach(HostTier.allCases) { tier in
                    let selected = draft.tier == tier
                    Button {
                        draft.tier = tier
                        if tier == .readOnly {
                            draft.touchIdSudoEnabled = false
                        }
                        validationError = nil
                    } label: {
                        Text(tier.compactCode)
                            .font(.system(size: 11, weight: selected ? .bold : .medium, design: .monospaced))
                            .foregroundStyle(selected ? tier.accentColor : PorticoTheme.textSecondary)
                            .frame(maxWidth: .infinity)
                            .frame(height: 28)
                            .background(
                                selected ? tier.softBackgroundColor : PorticoTheme.subBg,
                                in: RoundedRectangle(cornerRadius: 7, style: .continuous)
                            )
                            .overlay(
                                RoundedRectangle(cornerRadius: 7, style: .continuous)
                                    .strokeBorder(
                                        selected ? tier.accentColor.opacity(0.55) : PorticoTheme.cardBorder,
                                        lineWidth: 1
                                    )
                            )
                    }
                    .buttonStyle(.plain)
                }
            }

            Text(draft.tier.shortPolicySummary)
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textTertiary)
                .fixedSize(horizontal: false, vertical: true)

            if draft.tier == .staging {
                HStack(spacing: 8) {
                    Text("L2 倒计时自动放行秒数")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextField("默认 5", text: $draft.countdownSecsText)
                        .porticoInputField(height: 26)
                        .frame(width: 84)
                    Text("秒（1–60，留空用默认；L3 与 sudo 永不倒计时放行）")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
            }
        }
    }

    // MARK: - 2. Write Path Boundaries

    private var pathsSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            sectionTitle("写路径边界（允许写白名单 / 显式禁止路径）")

            pathListEditor(
                title: "允许写路径白名单 (allowed_write_paths)",
                placeholder: "例如 /srv/app 或 /opt/workspace",
                emptyHint: "未限制特定目录（仍强制拦截 /etc、~/.ssh、/boot 等系统保护路径）",
                paths: $draft.allowedWritePaths,
                input: $newAllowedPath,
                tint: PorticoTheme.healthy
            )

            pathListEditor(
                title: "额外禁止写路径 (deny_paths)",
                placeholder: "例如 /srv/app/.env 或 /srv/app/secrets",
                emptyHint: "无额外禁止路径（系统敏感路径始终默认强制阻断）",
                paths: $draft.denyPaths,
                input: $newDenyPath,
                tint: PorticoTheme.danger
            )
        }
    }

    private func pathListEditor(
        title: String,
        placeholder: String,
        emptyHint: String,
        paths: Binding<[String]>,
        input: Binding<String>,
        tint: Color
    ) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title)
                .font(.system(size: 11, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)

            HStack(spacing: 6) {
                TextField(placeholder, text: input)
                    .porticoInputField(height: 28)
                    .font(PorticoTheme.monoSmall)
                    .onSubmit { addPath(input, to: paths) }

                Button("添加") {
                    addPath(input, to: paths)
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(input.wrappedValue.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }

            if paths.wrappedValue.isEmpty {
                Text(emptyHint)
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            } else {
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(paths.wrappedValue, id: \.self) { path in
                        HStack(spacing: 6) {
                            Image(systemName: tint == PorticoTheme.danger ? "nosign" : "checkmark.shield")
                                .font(.system(size: 10))
                                .foregroundStyle(tint)
                            Text(path)
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .lineLimit(1)
                                .truncationMode(.middle)
                            Spacer(minLength: 4)
                            Button {
                                paths.wrappedValue.removeAll { $0 == path }
                            } label: {
                                Image(systemName: "xmark")
                                    .font(.system(size: 9.5, weight: .semibold))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                            .buttonStyle(.plain)
                            .help("移除路径 \(path)")
                        }
                        .padding(.horizontal, 8)
                        .padding(.vertical, 5)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                    }
                }
            }
        }
    }

    // MARK: - 3. Per-Host Command Allow / Deny Rules

    private var perHostRulesSection: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                sectionTitle("单机指令白 / 黑名单规则（仅作用于 \(host.name)）")
                Spacer()
                Text("\(hostRules.count) 条")
                    .font(.system(size: 10.5, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }

            if hostRules.isEmpty {
                Text("暂无针对本机的专属规则；可在下方添加白名单静默放行或黑名单强制阻断规则。")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
            } else {
                VStack(spacing: 5) {
                    ForEach(hostRules) { rule in
                        HStack(spacing: 7) {
                            ruleEffectBadge(rule)
                            Text(rule.pattern)
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .lineLimit(1)
                                .truncationMode(.middle)
                            if let reason = rule.reason, !reason.isEmpty {
                                Text("· \(reason)")
                                    .font(.system(size: 10.5))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                                    .lineLimit(1)
                            }
                            Spacer(minLength: 4)
                            Button {
                                Task { await deleteHostRule(rule) }
                            } label: {
                                Image(systemName: "trash")
                                    .font(.system(size: 10.5))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                            .buttonStyle(.plain)
                            .help("删除规则")
                        }
                        .padding(.horizontal, 9)
                        .padding(.vertical, 6)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                    }
                }
            }

            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 6) {
                    Picker("级别", selection: $newRuleRisk) {
                        Text("L1 只读").tag("read_only")
                        Text("L2 变更").tag("controlled")
                        Text("L3 高危").tag("high_risk")
                    }
                    .labelsHidden()
                    .frame(width: 86)
                    .onChange(of: newRuleRisk) { _, nextRisk in
                        let valid = HostSecurityPolicyValidator.allowedEffects(forRisk: nextRisk)
                        if !valid.contains(newRuleEffect), let fallback = valid.first {
                            newRuleEffect = fallback
                        }
                    }

                    Picker("动作", selection: $newRuleEffect) {
                        ForEach(HostSecurityPolicyValidator.allowedEffects(forRisk: newRuleRisk)) { eff in
                            Text(eff.displayLabel).tag(eff)
                        }
                    }
                    .labelsHidden()
                    .frame(width: 112)

                    TextField("指令关键词或前缀（如 docker compose restart）", text: $newRulePattern)
                        .porticoInputField(height: 28)
                        .font(PorticoTheme.monoSmall)
                }

                HStack(spacing: 6) {
                    TextField("说明（可选，例如：允许本机自动重启测试容器）", text: $newRuleReason)
                        .porticoInputField(height: 26)
                        .font(.system(size: 11.5))

                    Button(isSavingRule ? "添加中…" : "添加单机规则") {
                        Task { await submitNewHostRule() }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .disabled(isSavingRule || newRulePattern.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }
            }
        }
    }

    // MARK: - Footer & Helpers

    private var saveFooterBar: some View {
        HStack(spacing: 8) {
            if hasUnsavedChanges {
                Button("还原") {
                    draft = HostSecurityPolicyDraft(from: currentMetadata)
                    validationError = nil
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(isSavingPolicy)
            }

            Spacer()

            Button(isSavingPolicy ? "保存中…" : "保存主机安全策略") {
                Task { await saveAllPolicyChanges() }
            }
            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            .disabled(isSavingPolicy || !hasUnsavedChanges)
        }
        .padding(.top, 2)
    }

    private func sectionTitle(_ title: String) -> some View {
        Text(title)
            .font(.system(size: 11.5, weight: .semibold))
            .foregroundStyle(PorticoTheme.textPrimary)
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

    private func ruleEffectBadge(_ rule: ExtendedPolicyRuleModel) -> some View {
        let effect = rule.effect ?? (rule.risk_level == "high_risk" ? .deny : (rule.risk_level == "read_only" ? .allow : .ask))
        let color: Color = {
            switch effect {
            case .allow: return PorticoTheme.healthy
            case .countdownAuto, .ask: return PorticoTheme.warn
            case .handoverOnly, .deny: return PorticoTheme.danger
            }
        }()
        let bg: Color = {
            switch effect {
            case .allow: return PorticoTheme.healthy.opacity(0.13)
            case .countdownAuto, .ask: return PorticoTheme.warnSoft
            case .handoverOnly, .deny: return PorticoTheme.dangerSoft
            }
        }()
        return Text(effect.displayLabel)
            .font(.system(size: 10, weight: .semibold))
            .foregroundStyle(color)
            .padding(.horizontal, 6)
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

    private func addPath(_ input: Binding<String>, to list: Binding<[String]>) {
        switch HostSecurityPolicyValidator.validatePath(input.wrappedValue) {
        case .success(let cleaned):
            if !list.wrappedValue.contains(cleaned) {
                list.wrappedValue.append(cleaned)
            }
            input.wrappedValue = ""
            validationError = nil
        case .failure(let err):
            validationError = err.localizedDescription
        }
    }

    private func saveAllPolicyChanges() async {
        validationError = nil

        let parsedCountdown: UInt64?
        switch HostSecurityPolicyValidator.parseCountdownSecs(draft.countdownSecsText) {
        case .success(let val):
            parsedCountdown = draft.tier == .staging ? val : nil
        case .failure(let err):
            validationError = err.localizedDescription
            return
        }

        let transportMode = draft.toTransportMode()
        if case .bastionShell(let steps, _) = transportMode {
            if case .failure(let err) = HostSecurityPolicyValidator.validateBastionSteps(steps) {
                validationError = err.localizedDescription
                return
            }
        }

        isSavingPolicy = true
        defer { isSavingPolicy = false }

        do {
            if draft.hasPolicyChanges(comparedTo: currentMetadata) {
                let effectiveTouchId = draft.tier == .readOnly ? false : draft.touchIdSudoEnabled
                let countdownPatch: UInt64?? =
                    parsedCountdown == currentMetadata.security_policy.countdown_secs
                        ? nil
                        : .some(parsedCountdown)
                _ = try await store.updateHostSecurityPolicy(
                    host: host.id,
                    tier: draft.tier,
                    allowedWritePaths: draft.allowedWritePaths,
                    denyPaths: draft.denyPaths,
                    touchIdSudoEnabled: effectiveTouchId,
                    countdownSecs: countdownPatch
                )
            }
            if draft.hasTransportChanges(comparedTo: currentMetadata) {
                _ = try await store.updateHostTransportMode(host: host.id, transportMode: transportMode)
            }
            draft = HostSecurityPolicyDraft(from: store.hostSecurityMetadata(for: host.id))
            _ = await store.refreshSudoCredentialStatus(for: host.id)
            store.showToast("已保存「\(host.name)」的安全策略（\(draft.tier.compactCode)）")
        } catch {
            validationError = error.localizedDescription
        }
    }

    private func submitNewHostRule() async {
        validationError = nil
        switch HostSecurityPolicyValidator.validateRule(
            pattern: newRulePattern,
            riskLevel: newRuleRisk,
            effect: newRuleEffect
        ) {
        case .failure(let err):
            validationError = err.localizedDescription
            return
        case .success(let cleaned):
            isSavingRule = true
            defer { isSavingRule = false }
            do {
                _ = try await store.addScopedPolicyRule(
                    pattern: cleaned,
                    riskLevel: newRuleRisk,
                    reason: newRuleReason.isEmpty ? nil : newRuleReason,
                    scope: .host(host.name),
                    effect: newRuleEffect
                )
                newRulePattern = ""
                newRuleReason = ""
                store.showToast("已为「\(host.name)」添加单机规则：\(cleaned)")
            } catch {
                validationError = error.localizedDescription
            }
        }
    }

    private func deleteHostRule(_ rule: ExtendedPolicyRuleModel) async {
        validationError = nil
        do {
            try await store.removeScopedPolicyRule(id: rule.id)
            store.showToast("已删除单机规则：\(rule.pattern)")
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
            store.showToast("已将「\(host.name)」的 sudo 密码加密存入本地 Vault")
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
            store.showToast("已清除「\(host.name)」在 Vault 中的 sudo 密码")
        } catch {
            validationError = error.localizedDescription
        }
    }
}
