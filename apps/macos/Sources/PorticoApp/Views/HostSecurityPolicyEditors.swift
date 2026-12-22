import SwiftUI

/// Sub-editor for `TransportMode` (`Exec` vs `BastionShell` expect/send interactive menu steps).
struct HostBastionStepsEditor: View {
    @Binding var draft: HostSecurityPolicyDraft
    @Binding var validationError: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text("连接方式与堡垒机菜单 (BastionShell)")
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                HStack(spacing: 2) {
                    transportModeButton(title: "标准直连 (Exec)", selected: !draft.isBastionMode) {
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
                    Text("显式 Touch ID 受控 sudo 授权")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(
                        tier == .readOnly
                            ? "只读主机强制禁止所有提权与写操作，无法启用 Touch ID sudo。"
                            : "仅在开启后允许审批卡片通过本机 Touch ID 放行 sudo，密码经 stdin 管道受控注入，绝不进入日志或 AI 上下文。"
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

            if tier != .readOnly {
                let hasStored = sudoStatus?.has_stored_password == true
                HStack(spacing: 8) {
                    Circle()
                        .fill(hasStored ? PorticoTheme.healthy : PorticoTheme.textTertiary.opacity(0.45))
                        .frame(width: 6, height: 6)
                    Text(hasStored ? "Vault 已加密保存本机 sudo 密码（不向 AI 或通用 Vault 列表暴露）" : "尚未在 Vault 中录入本机 sudo 密码")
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
                        hasStored ? "输入新 sudo 密码以覆盖 Vault 凭证…" : "输入本机 sudo 密码（加密写入本地 Vault）…",
                        text: $sudoPasswordInput
                    )
                    .porticoInputField(height: 28)

                    Button(isSavingSudoPassword ? "写入中…" : "存入 Vault", action: onSavePassword)
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        .disabled(isSavingSudoPassword || sudoPasswordInput.isEmpty)
                }
            }
        }
    }
}
