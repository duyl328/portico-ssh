import SwiftUI

/// Reusable interactive authentication guidance card rendered inside Host Detail (and wrapped
/// by `SmartAuthGuideSheet` right after adding a new host when silent cascade needs user input).
struct AuthGuidanceCard: View {
    @ObservedObject var store: AppStore
    let host: Host
    let guidance: AuthFailureGuidance
    var isEmbeddedInSheet: Bool = false
    var onResolved: (() -> Void)? = nil

    @State private var enrollAfterAgent = true
    @State private var password = ""
    @State private var showPassword = false
    @State private var enrollAfterPassword = true
    @State private var showPasswordSection: Bool = false
    @State private var workingAgent = false
    @State private var workingPassword = false
    @State private var workingUnlock = false
    @State private var inlineError: String?

    private var prefersOnePassword: Bool {
        guidance.one_password_key_matched
            || guidance.recommended_action == "authorize_one_password"
    }

    private var titleText: String {
        if guidance.vault_locked {
            return "密钥库已锁定，解锁后可自动匹配密钥"
        }
        if guidance.one_password_key_matched {
            return "检测到 1Password 中有匹配此主机的 SSH 密钥"
        }
        if guidance.one_password_agent_available {
            return "本地未自动匹配，可通过 1Password 或密码继续"
        }
        return "未自动匹配到可用密钥，请完成登录认证"
    }

    private var headerIcon: String {
        if guidance.vault_locked { return "lock.shield.fill" }
        if guidance.one_password_key_matched { return "key.viewfinder" }
        return "person.badge.key.fill"
    }

    private var accentColor: Color {
        if guidance.one_password_key_matched { return PorticoTheme.healthy }
        return PorticoTheme.warn
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            // Header + summary
            HStack(alignment: .top, spacing: 10) {
                Image(systemName: headerIcon)
                    .font(.system(size: 16, weight: .semibold))
                    .foregroundStyle(accentColor)
                    .frame(width: 32, height: 32)
                    .background(accentColor.opacity(0.14), in: RoundedRectangle(cornerRadius: 8, style: .continuous))

                VStack(alignment: .leading, spacing: 4) {
                    Text(titleText)
                        .font(.system(size: 13.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(guidance.summary)
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .fixedSize(horizontal: false, vertical: true)
                }

                Spacer(minLength: 8)

                if !isEmbeddedInSheet {
                    Button {
                        Task { await store.probeHost(host) }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "arrow.clockwise").font(.system(size: 10.5))
                            Text("重新匹配")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .disabled(workingAgent || workingPassword || workingUnlock)
                }
            }

            // Already tried cascade pills
            if !guidance.tried_sources.isEmpty {
                HStack(spacing: 6) {
                    Text("已自动尝试：")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    ForEach(guidance.tried_sources, id: \.self) { src in
                        Text(src)
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .padding(.horizontal, 7)
                            .padding(.vertical, 2.5)
                            .background(PorticoTheme.subBg, in: Capsule())
                    }
                }
                .lineLimit(1)
            }

            // Tier 1 Recovery: Unlock Vault
            if guidance.vault_locked {
                HStack(spacing: 10) {
                    Button {
                        workingUnlock = true
                        inlineError = nil
                        Task {
                            await store.unlockVaultAndRetryHost(host)
                            workingUnlock = false
                            if store.snapshots[host.id]?.error == nil {
                                onResolved?()
                            }
                        }
                    } label: {
                        HStack(spacing: 6) {
                            if workingUnlock {
                                ProgressView().controlSize(.small)
                            } else {
                                Image(systemName: "lock.open.fill").font(.system(size: 11.5))
                            }
                            Text(workingUnlock ? "正在解锁并匹配…" : "解锁密钥库并自动连接")
                        }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle())
                    .disabled(workingUnlock)
                }
            }

            // Tier 3 Action: 1Password SSH Agent authorization + optional dedicated key enrollment
            if guidance.one_password_agent_available {
                VStack(alignment: .leading, spacing: 10) {
                    HStack(spacing: 10) {
                        Button {
                            triggerOnePasswordAuth()
                        } label: {
                            HStack(spacing: 6) {
                                if workingAgent {
                                    ProgressView().controlSize(.small)
                                } else {
                                    Image(systemName: "touchid").font(.system(size: 12.5))
                                }
                                Text(
                                    workingAgent
                                        ? "等待 1Password 授权…"
                                        : (enrollAfterAgent ? "使用 1Password 授权并接管免密" : "使用 1Password 授权连接")
                                )
                            }
                        }
                        .buttonStyle(TahoePrimaryButtonStyle())
                        .disabled(workingAgent || workingPassword)

                        if guidance.one_password_key_matched {
                            Text("已预检命中")
                                .font(.system(size: 11, weight: .medium))
                                .foregroundStyle(PorticoTheme.healthy)
                                .padding(.horizontal, 8)
                                .padding(.vertical, 3)
                                .background(PorticoTheme.healthy.opacity(0.14), in: Capsule())
                        }
                    }

                    Toggle(isOn: $enrollAfterAgent) {
                        VStack(alignment: .leading, spacing: 2) {
                            Text("授权连通后自动生成并注入 Portico 专属 Ed25519 免密密钥（推荐）")
                                .font(.system(size: 12, weight: .medium))
                                .foregroundStyle(PorticoTheme.textPrimary)
                            Text("仅拉起 1Password 授权这一次，随即向远端 ~/.ssh/authorized_keys 写入独立公钥并加密入库，后续监控、文件管理与 AI 协同彻底免弹窗。")
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                    .toggleStyle(.checkbox)
                }
                .padding(12)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 10, style: .continuous)
                        .strokeBorder(
                            guidance.one_password_key_matched ? PorticoTheme.healthy.opacity(0.4) : PorticoTheme.divider,
                            lineWidth: 1
                        )
                )
            }

            // Tier 4 Action: Password login (+ optional auto-enroll)
            if !prefersOnePassword || showPasswordSection || !guidance.one_password_agent_available {
                passwordEntrySection
            } else {
                Button {
                    withAnimation(.easeOut(duration: 0.16)) {
                        showPasswordSection = true
                    }
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "rectangle.and.pencil.and.ellipsis").font(.system(size: 11))
                        Text("改用密码登录")
                    }
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
                }
                .buttonStyle(.plain)
            }

            if let err = inlineError, !err.isEmpty {
                HStack(alignment: .top, spacing: 6) {
                    Image(systemName: "xmark.circle.fill")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.danger)
                        .padding(.top, 1)
                    Text(err)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.danger)
                        .fixedSize(horizontal: false, vertical: true)
                        .textSelection(.enabled)
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            // Secondary manual fallback links
            HStack(spacing: 14) {
                Button("手动选择 / 绑定密钥") {
                    onResolved?()
                    store.editingHost = host
                }
                .buttonStyle(.plain)
                .font(.system(size: 11.5, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)

                Button("从 1Password 批量导入密钥") {
                    onResolved?()
                    store.showOnePasswordSheet = true
                }
                .buttonStyle(.plain)
                .font(.system(size: 11.5, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)

                Spacer()
            }
        }
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(accentColor.opacity(0.35), lineWidth: 1)
        )
    }

    private var passwordEntrySection: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("使用登录密码连接（\(host.username)@\(host.endpoints.first?.address ?? host.name)）")
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(PorticoTheme.textPrimary)

            HStack(spacing: 8) {
                Group {
                    if showPassword {
                        TextField("输入 SSH 登录密码", text: $password)
                    } else {
                        SecureField("输入 SSH 登录密码", text: $password)
                    }
                }
                .porticoInputField()
                .onSubmit {
                    submitPassword()
                }

                Button {
                    showPassword.toggle()
                } label: {
                    Image(systemName: showPassword ? "eye.slash" : "eye")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 34, height: 34)
                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                        )
                }
                .buttonStyle(.plain)

                Button {
                    submitPassword()
                } label: {
                    HStack(spacing: 5) {
                        if workingPassword {
                            ProgressView().controlSize(.small)
                        }
                        Text(workingPassword ? "验证中…" : "验证并连接")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                .disabled(password.isEmpty || workingPassword || workingAgent)
            }

            Toggle(isOn: $enrollAfterPassword) {
                Text("验证成功后自动生成专属 Ed25519 免密密钥（写入远端 authorized_keys，不关闭原密码）")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
            }
            .toggleStyle(.checkbox)
        }
        .padding(12)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .strokeBorder(PorticoTheme.divider, lineWidth: 1)
        )
    }

    private func triggerOnePasswordAuth() {
        workingAgent = true
        inlineError = nil
        Task {
            let (ok, err) = await store.authorizeHostWithAgent(
                host: host,
                enrollDedicatedKey: enrollAfterAgent
            )
            workingAgent = false
            if ok {
                onResolved?()
            } else {
                inlineError = err
            }
        }
    }

    private func submitPassword() {
        guard !password.isEmpty, !workingPassword else { return }
        workingPassword = true
        inlineError = nil
        let pw = password
        Task {
            let (ok, err) = await store.connectHostWithPassword(
                host: host,
                password: pw,
                enrollKey: enrollAfterPassword
            )
            workingPassword = false
            if ok {
                password = ""
                onResolved?()
            } else {
                inlineError = err
            }
        }
    }
}

/// Modal onboarding sheet automatically shown after adding a host when silent automatic
/// matching (Portico Vault + local keys) did not succeed, guiding the user through 1Password
/// authorization or password entry in one place.
struct SmartAuthGuideSheet: View {
    @ObservedObject var store: AppStore
    let context: AuthGuideContext
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("引导完成「\(context.host.name)」连接认证")
                        .font(.system(size: 15.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("自动匹配暂未找到现成可用密钥，请按下方推荐方式一步接管")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                Spacer()
                Button {
                    store.authGuideContext = nil
                    dismiss()
                } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 28, height: 28)
                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                        )
                }
                .buttonStyle(.plain)
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 14)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ScrollView {
                AuthGuidanceCard(
                    store: store,
                    host: context.host,
                    guidance: context.guidance,
                    isEmbeddedInSheet: true
                ) {
                    store.authGuideContext = nil
                    dismiss()
                }
                .padding(18)
            }
        }
        .frame(width: 560)
        .frame(minHeight: 340, maxHeight: 540)
        .background(PorticoTheme.modalBg)
    }
}

/// Calm, actionable guidance banner displayed inside Host Detail when an online host is still
/// authenticating via a non-Portico-dedicated credential (external `~/.ssh` key file, shared/imported
/// key, saved password, or external SSH Agent). Lets the user upgrade to a per-host Portico Ed25519
/// key in one click without re-entering a password.
struct DedicatedKeyUpgradeBanner: View {
    @ObservedObject var store: AppStore
    let host: Host
    let reason: NonDedicatedAuthReason

    @State private var upgrading = false
    @State private var inlineError: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .top, spacing: 10) {
                Image(systemName: "key.radiowaves.forward.fill")
                    .font(.system(size: 14, weight: .semibold))
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                    .frame(width: 30, height: 30)
                    .background(PorticoTheme.gpuRingFill.opacity(0.14), in: RoundedRectangle(cornerRadius: 8, style: .continuous))

                VStack(alignment: .leading, spacing: 3) {
                    Text(reason.title)
                        .font(.system(size: 12.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(reason.detail)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .fixedSize(horizontal: false, vertical: true)
                }

                Spacer(minLength: 8)

                HStack(spacing: 6) {
                    Button {
                        upgrading = true
                        inlineError = nil
                        Task {
                            let (ok, err) = await store.upgradeHostToDedicatedKey(host)
                            upgrading = false
                            if !ok {
                                inlineError = err
                            }
                        }
                    } label: {
                        HStack(spacing: 5) {
                            if upgrading {
                                ProgressView().controlSize(.small)
                            } else {
                                Image(systemName: "sparkles").font(.system(size: 10.5))
                            }
                            Text(upgrading ? "正在生成并部署…" : "一键生成专属密钥")
                        }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                    .disabled(upgrading)

                    Button("暂不") {
                        withAnimation(.easeOut(duration: 0.16)) {
                            store.dismissUpgradeBanner(for: host)
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .disabled(upgrading)
                }
            }

            if let err = inlineError, !err.isEmpty {
                HStack(alignment: .top, spacing: 6) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.danger)
                        .padding(.top, 1)
                    Text(err)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.danger)
                        .fixedSize(horizontal: false, vertical: true)
                        .textSelection(.enabled)
                }
            }
        }
        .padding(14)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.gpuRingFill.opacity(0.32), lineWidth: 1)
        )
    }
}
