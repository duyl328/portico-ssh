import SwiftUI

/// Sub-editor for `TransportMode` (`Exec` vs `BastionShell` expect/send interactive menu steps).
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
                .frame(maxWidth: 160)

            Toggle("回车", isOn: $draft.bastionSteps[index].sendNewline)
                .toggleStyle(.checkbox)
                .font(.system(size: 11))
                .fixedSize()

            TextField("ms", text: $draft.bastionSteps[index].timeoutMsText)
                .porticoInputField(height: 26)
                .font(PorticoTheme.monoSmall)
                .frame(width: 62)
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
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Image(systemName: "touchid")
                    .font(.system(size: 13))
                    .foregroundStyle(tier == .readOnly ? PorticoTheme.textTertiary : PorticoTheme.warn)

                VStack(alignment: .leading, spacing: 2) {
                    Text("用 Touch ID 确认 sudo")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(
                        tier == .readOnly
                            ? "仅只读模式下不可启用 sudo。"
                            : "开启后，审批弹窗可按指纹快速放行 sudo（密码加密存本机 Vault，绝不发给 AI）。"
                    )
                    .font(.system(size: 10.5))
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
                HStack(spacing: 8) {
                    Circle()
                        .fill(hasStored ? PorticoTheme.healthy : PorticoTheme.textTertiary.opacity(0.45))
                        .frame(width: 6, height: 6)
                    Text(hasStored ? "本机 Vault 已保存加密 sudo 密码" : "请录入一次 sudo 密码以便指纹验证后自动注入")
                        .font(.system(size: 11))
                        .foregroundStyle(hasStored ? PorticoTheme.healthy : PorticoTheme.textSecondary)
                    Spacer()
                    if hasStored {
                        Button("移除密码", action: onDeletePassword)
                            .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                            .disabled(isSavingSudoPassword)
                    }
                }

                HStack(spacing: 6) {
                    SecureField(
                        hasStored ? "输入新密码以更新…" : "输入 sudo 密码（仅加密存本地）…",
                        text: $sudoPasswordInput
                    )
                    .porticoInputField(height: 28)

                    Button(isSavingSudoPassword ? "保存中…" : "保存密码", action: onSavePassword)
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        .disabled(isSavingSudoPassword || sudoPasswordInput.isEmpty)
                }
            }
        }
    }
}

/// Sub-editor for learned & manual per-host command rules.
struct HostPolicyRulesTabView: View {
    let hostRules: [ExtendedPolicyRuleModel]
    @Binding var newRuleRisk: String
    @Binding var newRuleEffect: PolicyEffect
    @Binding var newRulePattern: String
    let isSavingRule: Bool
    let onSubmit: () -> Void
    let onDelete: (ExtendedPolicyRuleModel) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            if hostRules.isEmpty {
                Text("无需提前填写——审批弹窗点「以后自动放行」后会自动记在这里，随时可删除。")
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
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                    }
                }
            }

            HStack(spacing: 6) {
                Picker("类型", selection: $newRuleRisk) {
                    Text("只读命令").tag("read_only")
                    Text("一般变更").tag("controlled")
                    Text("高危操作").tag("high_risk")
                }
                .labelsHidden()
                .frame(width: 86)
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
                .frame(width: 102)

                TextField("手动补充命令前缀（如 docker compose restart）", text: $newRulePattern)
                    .porticoInputField(height: 28)
                    .font(PorticoTheme.monoSmall)
                    .onSubmit(onSubmit)

                Button(isSavingRule ? "添加中…" : "添加", action: onSubmit)
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .disabled(isSavingRule || newRulePattern.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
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

/// Sub-editor for allowed/denied remote directories with instant persistence callbacks.
struct HostPolicyPathsTabView: View {
    @Binding var allowedPaths: [String]
    @Binding var denyPaths: [String]
    @Binding var newAllowedPath: String
    @Binding var newDenyPath: String
    let isSaving: Bool
    let onAddAllowed: () -> Void
    let onAddDeny: () -> Void
    let onRemoveAllowed: (String) -> Void
    let onRemoveDeny: (String) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            pathListEditor(
                title: "只允许 AI 修改这些目录",
                placeholder: "输入目录路径，如 /srv/app 或 /opt/workspace",
                emptyHint: "默认不限工作目录（/etc、~/.ssh、/boot 等系统目录始终受保护）",
                paths: allowedPaths,
                input: $newAllowedPath,
                tint: PorticoTheme.healthy,
                onAdd: onAddAllowed,
                onRemove: onRemoveAllowed
            )
            pathListEditor(
                title: "额外禁止修改的目录或文件",
                placeholder: "输入路径，如 /srv/app/.env",
                emptyHint: "未设置额外禁止路径",
                paths: denyPaths,
                input: $newDenyPath,
                tint: PorticoTheme.danger,
                onAdd: onAddDeny,
                onRemove: onRemoveDeny
            )
        }
    }

    private func pathListEditor(
        title: String,
        placeholder: String,
        emptyHint: String,
        paths: [String],
        input: Binding<String>,
        tint: Color,
        onAdd: @escaping () -> Void,
        onRemove: @escaping (String) -> Void
    ) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title)
                .font(.system(size: 11, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)

            HStack(spacing: 6) {
                TextField(placeholder, text: input)
                    .porticoInputField(height: 28)
                    .font(PorticoTheme.monoSmall)
                    .onSubmit(onAdd)

                Button("添加", action: onAdd)
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .disabled(input.wrappedValue.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || isSaving)
            }

            if paths.isEmpty {
                Text(emptyHint)
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            } else {
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(paths, id: \.self) { path in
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
                                onRemove(path)
                            } label: {
                                Image(systemName: "xmark")
                                    .font(.system(size: 9.5, weight: .semibold))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                            .buttonStyle(.plain)
                            .help("移除 \(path)")
                        }
                        .padding(.horizontal, 8)
                        .padding(.vertical, 5)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                    }
                }
            }
        }
    }
}
