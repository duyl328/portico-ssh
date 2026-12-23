import SwiftUI

/// Sub-editor for `TransportMode` (`Exec` vs `BastionShell` expect/send interactive menu steps).
/// Lives in `HostFormSheet` alongside SSH connection settings rather than AI permissions.
struct HostBastionStepsEditor: View {
    @Binding var draft: HostSecurityPolicyDraft
    @Binding var validationError: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text("SSH 连接方式")
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                HStack(spacing: 2) {
                    transportModeButton(title: "标准直连", selected: !draft.isBastionMode) {
                        draft.isBastionMode = false
                        validationError = nil
                    }
                    transportModeButton(title: "堡垒机菜单", selected: draft.isBastionMode) {
                        draft.isBastionMode = true
                        if draft.bastionSteps.isEmpty {
                            draft.bastionSteps.append(BastionStepDraft(expect: "Select target:", send: "1"))
                        }
                        validationError = nil
                    }
                }
                .padding(2)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
            }

            if draft.isBastionMode {
                HStack(spacing: 6) {
                    Image(systemName: "exclamationmark.shield.fill")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.warn)
                    Text("安全红线：严禁在菜单步骤中填写密码、私钥口令或 OTP/2FA 验证码；认证请使用 Vault 与实时 2FA 弹窗。")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.warn)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .padding(.horizontal, 9)
                .padding(.vertical, 6)
                .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 7, style: .continuous))

                HStack(spacing: 8) {
                    Text("就绪提示符 (可选)")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 104, alignment: .leading)
                    TextField("例如 $ 或 # （留空按最后一步完成判定）", text: $draft.bastionReadyPrompt)
                        .porticoInputField(height: 26)
                        .font(PorticoTheme.monoSmall)
                }

                VStack(spacing: 6) {
                    ForEach(Array(draft.bastionSteps.enumerated()), id: \.element.id) { index, _ in
                        bastionStepRow(index: index)
                    }
                }

                HStack {
                    Button {
                        guard draft.bastionSteps.count < HostSecurityPolicyValidator.maxBastionSteps else { return }
                        draft.bastionSteps.append(BastionStepDraft())
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "plus").font(.system(size: 10.5))
                            Text("添加 expect/send 步骤")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .disabled(draft.bastionSteps.count >= HostSecurityPolicyValidator.maxBastionSteps)

                    Spacer()

                    Text("\(draft.bastionSteps.count) / \(HostSecurityPolicyValidator.maxBastionSteps) 步")
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
            } else {
                Text("当前使用标准 SSH Exec 通道；如目标主机需经由堡垒机交互菜单跳转，请切换为「堡垒机菜单」。")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
        }
    }

    private func bastionStepRow(index: Int) -> some View {
        HStack(spacing: 6) {
            Text("#\(index + 1)")
                .font(.system(size: 10.5, weight: .semibold, design: .monospaced))
                .foregroundStyle(PorticoTheme.textTertiary)
                .frame(width: 24, alignment: .leading)

            TextField("expect（等待匹配提示，如 Opt>）", text: $draft.bastionSteps[index].expect)
                .porticoInputField(height: 26)
                .font(PorticoTheme.monoSmall)

            TextField("send（发送编号/主机名）", text: $draft.bastionSteps[index].send)
                .porticoInputField(height: 26)
                .font(PorticoTheme.monoSmall)
                .frame(maxWidth: 140)

            Toggle("回车", isOn: $draft.bastionSteps[index].sendNewline)
                .toggleStyle(.checkbox)
                .font(.system(size: 11))
                .fixedSize()

            TextField("ms", text: $draft.bastionSteps[index].timeoutMsText)
                .porticoInputField(height: 26)
                .font(PorticoTheme.monoSmall)
                .frame(width: 58)
                .help("单步等待超时（毫秒，50–300000）")

            Button {
                draft.bastionSteps.remove(at: index)
            } label: {
                Image(systemName: "minus.circle")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
            .buttonStyle(.plain)
            .help("删除此步骤")
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 6)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
    }

    private func transportModeButton(title: String, selected: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title)
                .font(.system(size: 11, weight: selected ? .semibold : .regular))
                .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                .padding(.horizontal, 8)
                .frame(height: 22)
                .background(selected ? PorticoTheme.cardBg : Color.clear, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
        }
        .buttonStyle(.plain)
    }
}

/// Sub-editor for explicit per-host Touch ID sudo opt-in and Vault-encrypted sudo password enrollment.
struct HostTouchIdSudoEditor: View {
    let tier: HostTier
    @Binding var touchIdSudoEnabled: Bool
    let sudoStatus: SudoCredentialStatusModel?
    @Binding var sudoPasswordInput: String
    let isSavingSudoPassword: Bool
    let onSavePassword: () -> Void
    let onDeletePassword: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 9) {
            HStack(spacing: 10) {
                Image(systemName: "touchid")
                    .font(.system(size: 14))
                    .foregroundStyle(tier == .readOnly ? PorticoTheme.textTertiary : PorticoTheme.warn)
                    .frame(width: 18)

                VStack(alignment: .leading, spacing: 2) {
                    Text("用 Touch ID 确认 sudo")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(
                        tier == .readOnly
                            ? "只读模式下不可启用 sudo（请先切换其他权限档位）"
                            : "开启后审批弹窗可按指纹放行 sudo，密码仅加密存本机 Vault"
                    )
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .fixedSize(horizontal: false, vertical: true)
                }

                Spacer(minLength: 6)

                Toggle("", isOn: $touchIdSudoEnabled)
                    .labelsHidden()
                    .toggleStyle(.switch)
                    .controlSize(.small)
                    .disabled(tier == .readOnly)
            }

            if tier != .readOnly && touchIdSudoEnabled {
                let hasStored = sudoStatus?.has_stored_password == true
                VStack(alignment: .leading, spacing: 7) {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                    HStack(spacing: 7) {
                        Circle()
                            .fill(hasStored ? PorticoTheme.healthy : PorticoTheme.textTertiary.opacity(0.45))
                            .frame(width: 6, height: 6)
                        Text(hasStored ? "本机 Vault 已保存加密 sudo 密码" : "请录入一次 sudo 密码以便指纹验证后自动注入")
                            .font(.system(size: 11))
                            .foregroundStyle(hasStored ? PorticoTheme.healthy : PorticoTheme.textSecondary)
                        Spacer()
                        if hasStored {
                            Button("移除密码", action: onDeletePassword)
                                .buttonStyle(.plain)
                                .font(.system(size: 11, weight: .medium))
                                .foregroundStyle(PorticoTheme.danger)
                                .disabled(isSavingSudoPassword)
                        }
                    }

                    HStack(spacing: 6) {
                        SecureField(
                            hasStored ? "输入新密码以更新…" : "输入 sudo 密码（仅存本机 Vault）…",
                            text: $sudoPasswordInput
                        )
                        .porticoInputField(height: 28)
                        .onSubmit(onSavePassword)

                        Button(isSavingSudoPassword ? "保存中…" : "保存", action: onSavePassword)
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .disabled(isSavingSudoPassword || sudoPasswordInput.isEmpty)
                    }
                }
            }
        }
    }
}

/// Grouped directory boundary section with on-demand add bar (hides empty dual inputs until requested).
struct HostPolicyPathsSection: View {
    enum PathKind: String, CaseIterable, Identifiable {
        case allow = "仅允许修改"
        case deny = "额外禁止"
        var id: String { rawValue }
    }

    let allowedPaths: [String]
    let denyPaths: [String]
    let isSaving: Bool
    let onAddAllowed: (String) -> Bool
    let onAddDeny: (String) -> Bool
    let onRemoveAllowed: (String) -> Void
    let onRemoveDeny: (String) -> Void

    @State private var showAddForm = false
    @State private var selectedKind: PathKind = .allow
    @State private var draftPath = ""

    private var hasAnyPaths: Bool { !allowedPaths.isEmpty || !denyPaths.isEmpty }

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack {
                Text("目录边界")
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textSecondary)
                Spacer()
                Button(showAddForm ? "收起" : "+ 添加目录限制") {
                    withAnimation(.easeOut(duration: 0.14)) { showAddForm.toggle() }
                }
                .buttonStyle(.plain)
                .font(.system(size: 11.5, weight: .medium))
                .foregroundStyle(PorticoTheme.gpuRingFill)
            }

            VStack(alignment: .leading, spacing: 9) {
                if !hasAnyPaths {
                    Text("默认不限工作目录（/etc、~/.ssh、/boot 等系统敏感目录始终受保护）。")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .fixedSize(horizontal: false, vertical: true)
                } else {
                    VStack(alignment: .leading, spacing: 5) {
                        ForEach(allowedPaths, id: \.self) { path in
                            pathRow(
                                prefix: "仅允许",
                                path: path,
                                tint: PorticoTheme.healthy,
                                bg: PorticoTheme.healthy.opacity(0.11),
                                onRemove: { onRemoveAllowed(path) }
                            )
                        }
                        ForEach(denyPaths, id: \.self) { path in
                            pathRow(
                                prefix: "禁止",
                                path: path,
                                tint: PorticoTheme.danger,
                                bg: PorticoTheme.dangerSoft,
                                onRemove: { onRemoveDeny(path) }
                            )
                        }
                    }
                }

                if showAddForm {
                    HStack(spacing: 6) {
                        Picker("规则类型", selection: $selectedKind) {
                            ForEach(PathKind.allCases) { kind in
                                Text(kind.rawValue).tag(kind)
                            }
                        }
                        .labelsHidden()
                        .frame(width: 96)

                        TextField(
                            selectedKind == .allow ? "目录路径，如 /srv/app" : "禁止路径，如 /srv/app/.env",
                            text: $draftPath
                        )
                        .porticoInputField(height: 28)
                        .font(PorticoTheme.monoSmall)
                        .onSubmit(commitAdd)

                        Button("添加", action: commitAdd)
                            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                            .disabled(isSaving || draftPath.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                    .padding(8)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 8, style: .continuous)
                            .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                    )
                }
            }
            .padding(12)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
            )
        }
    }

    private func commitAdd() {
        let accepted = selectedKind == .allow ? onAddAllowed(draftPath) : onAddDeny(draftPath)
        if accepted {
            draftPath = ""
            withAnimation(.easeOut(duration: 0.14)) { showAddForm = false }
        }
    }

    private func pathRow(
        prefix: String,
        path: String,
        tint: Color,
        bg: Color,
        onRemove: @escaping () -> Void
    ) -> some View {
        HStack(spacing: 7) {
            Text(prefix)
                .font(.system(size: 10, weight: .semibold))
                .foregroundStyle(tint)
                .padding(.horizontal, 6)
                .padding(.vertical, 2)
                .background(bg, in: Capsule())
                .fixedSize()

            Text(path)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textPrimary)
                .lineLimit(1)
                .truncationMode(.middle)

            Spacer(minLength: 4)

            Button(action: onRemove) {
                Image(systemName: "xmark")
                    .font(.system(size: 9.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
            .buttonStyle(.plain)
            .help("移除 \(path)")
        }
        .padding(.horizontal, 9)
        .padding(.vertical, 6)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 7, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }
}

/// Grouped learned & manual per-host rules section; manual creation form stays hidden until clicked.
struct HostPolicyRulesSection: View {
    let hostRules: [ExtendedPolicyRuleModel]
    @Binding var newRuleRisk: String
    @Binding var newRuleEffect: PolicyEffect
    @Binding var newRulePattern: String
    let isSavingRule: Bool
    let onSubmit: () -> Void
    let onDelete: (ExtendedPolicyRuleModel) -> Void

    @State private var showAddForm = false

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack {
                Text(hostRules.isEmpty ? "已记住的规则" : "已记住的规则 (\(hostRules.count))")
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textSecondary)
                Spacer()
                Button(showAddForm ? "收起" : "+ 手动添加") {
                    withAnimation(.easeOut(duration: 0.14)) { showAddForm.toggle() }
                }
                .buttonStyle(.plain)
                .font(.system(size: 11.5, weight: .medium))
                .foregroundStyle(PorticoTheme.gpuRingFill)
            }

            VStack(alignment: .leading, spacing: 9) {
                if hostRules.isEmpty {
                    Text("暂无已记住规则——审批弹窗点「以后自动放行」时会自动记在这里，随时可删除。")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .fixedSize(horizontal: false, vertical: true)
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
                                    onDelete(rule)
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
                            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 7, style: .continuous)
                                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                            )
                        }
                    }
                }

                if showAddForm {
                    VStack(alignment: .leading, spacing: 7) {
                        HStack(spacing: 6) {
                            Picker("类型", selection: $newRuleRisk) {
                                Text("只读命令").tag("read_only")
                                Text("一般变更").tag("controlled")
                                Text("高危操作").tag("high_risk")
                            }
                            .labelsHidden()
                            .frame(width: 90)
                            .onChange(of: newRuleRisk) { _, nextRisk in
                                let valid = HostSecurityPolicyValidator.allowedEffects(forRisk: nextRisk)
                                if !valid.contains(newRuleEffect), let fallback = valid.first {
                                    newRuleEffect = fallback
                                }
                            }

                            Picker("处理", selection: $newRuleEffect) {
                                ForEach(HostSecurityPolicyValidator.allowedEffects(forRisk: newRuleRisk)) { eff in
                                    Text(eff.displayLabel).tag(eff)
                                }
                            }
                            .labelsHidden()
                            .frame(width: 106)

                            Spacer(minLength: 0)
                        }

                        HStack(spacing: 6) {
                            TextField("命令前缀，如 docker compose restart", text: $newRulePattern)
                                .porticoInputField(height: 28)
                                .font(PorticoTheme.monoSmall)
                                .onSubmit(onSubmit)

                            Button(isSavingRule ? "保存中…" : "保存规则", action: onSubmit)
                                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                                .disabled(isSavingRule || newRulePattern.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                        }
                    }
                    .padding(9)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 8, style: .continuous)
                            .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                    )
                }
            }
            .padding(12)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
            )
        }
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
}
