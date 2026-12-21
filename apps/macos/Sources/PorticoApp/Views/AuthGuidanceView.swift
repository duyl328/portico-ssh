import AppKit
import SwiftUI

/// Reusable interactive authentication guidance card rendered inside Host Detail (and wrapped
/// by `SmartAuthGuideSheet` right after adding a new host when silent cascade needs user input).
struct AuthGuidanceCard: View {
    @ObservedObject var store: AppStore
    let host: Host
    let guidance: AuthFailureGuidance
    var isEmbeddedInSheet: Bool = false
    var onResolved: (() -> Void)? = nil

    enum AuthTab: String, Identifiable {
        case password = "密码登录"
        case onePassword = "1Password 授权"
        case selectKey = "选择已有密钥"
        var id: String { rawValue }
    }

    @State private var activeTab: AuthTab
    @State private var password = ""
    @State private var showPassword = false
    @State private var enrollDedicatedKey = true
    @State private var workingAgent = false
    @State private var workingPassword = false
    @State private var workingUnlock = false
    @State private var inlineError: String?

    init(
        store: AppStore,
        host: Host,
        guidance: AuthFailureGuidance,
        isEmbeddedInSheet: Bool = false,
        onResolved: (() -> Void)? = nil
    ) {
        self.store = store
        self.host = host
        self.guidance = guidance
        self.isEmbeddedInSheet = isEmbeddedInSheet
        self.onResolved = onResolved
        // Only default to 1Password tab when a matching key was actually pre-detected in 1Password;
        // otherwise land directly on the simplest Password tab.
        let initial: AuthTab = (guidance.one_password_agent_available && guidance.one_password_key_matched)
            ? .onePassword
            : .password
        _activeTab = State(initialValue: initial)
    }

    private var availableTabs: [AuthTab] {
        var tabs: [AuthTab] = [.password]
        if guidance.one_password_agent_available {
            tabs.append(.onePassword)
        }
        tabs.append(.selectKey)
        return tabs
    }

    private var targetLabel: String {
        "\(host.username)@\(host.endpoints.first?.address ?? host.name)"
    }

    private var triedSummaryLine: String {
        if guidance.vault_locked {
            return "解锁密钥库后将自动匹配已存密钥"
        }
        if let first = guidance.tried_sources.first, first.hasPrefix("已绑定凭证") {
            return "\(first)未匹配，请选择登录方式"
        }
        return "当前未配置该主机的可用密钥，请选择登录方式"
    }

    private var accentColor: Color {
        guidance.one_password_key_matched ? PorticoTheme.healthy : PorticoTheme.warn
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            // Compact Header
            HStack(alignment: .center, spacing: 10) {
                Image(systemName: guidance.vault_locked ? "lock.shield.fill" : "person.badge.key.fill")
                    .font(.system(size: 14, weight: .semibold))
                    .foregroundStyle(accentColor)
                    .frame(width: 28, height: 28)
                    .background(accentColor.opacity(0.14), in: RoundedRectangle(cornerRadius: 8, style: .continuous))

                VStack(alignment: .leading, spacing: 2) {
                    Text(guidance.vault_locked ? "密钥库已锁定，解锁后可自动连接" : "需要验证身份 · \(targetLabel)")
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(triedSummaryLine)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(2)
                }

                Spacer(minLength: 8)

                if !isEmbeddedInSheet {
                    Button {
                        Task { await store.probeHost(host) }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "arrow.clockwise").font(.system(size: 10.5))
                            Text("重试")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .disabled(workingAgent || workingPassword || workingUnlock)
                }
            }

            // Vault Locked Quick Recovery
            if guidance.vault_locked {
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
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                .disabled(workingUnlock)
            }

            // Clean Compact Left-Aligned Segmented Method Switcher (entire pill clickable)
            HStack(spacing: 3) {
                ForEach(availableTabs) { tab in
                    let selected = activeTab == tab
                    Button {
                        withAnimation(.easeOut(duration: 0.14)) {
                            activeTab = tab
                            inlineError = nil
                        }
                    } label: {
                        HStack(spacing: 5) {
                            Text(tab.rawValue)
                                .font(.system(size: 12, weight: selected ? .semibold : .regular))
                                .fixedSize()
                            if tab == .onePassword && guidance.one_password_key_matched {
                                Circle()
                                    .fill(PorticoTheme.healthy)
                                    .frame(width: 6, height: 6)
                            }
                        }
                        .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                        .padding(.horizontal, 12)
                        .frame(height: 28)
                        .background(
                            selected ? PorticoTheme.cardBg : Color.clear,
                            in: RoundedRectangle(cornerRadius: 7, style: .continuous)
                        )
                        .contentShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .focusEffectDisabled()
                }
            }
            .padding(3)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 9, style: .continuous)
                    .strokeBorder(PorticoTheme.divider, lineWidth: 1)
            )
            .fixedSize()

            // Single Active Auth Panel
            switch activeTab {
            case .password:
                passwordTabPanel
            case .onePassword:
                onePasswordTabPanel
            case .selectKey:
                selectKeyTabPanel
            }

            // Concise single toggle (details in tooltip so UI stays uncluttered)
            if activeTab == .password || activeTab == .onePassword {
                Toggle("连通后自动配置免密密钥", isOn: $enrollDedicatedKey)
                    .toggleStyle(.checkbox)
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .help("验证成功后自动生成专属 Ed25519 密钥写入远端 authorized_keys（若远端暂不支持则自动回退为加密密码托管，不关闭原密码）")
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
        }
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(accentColor.opacity(0.32), lineWidth: 1)
        )
    }

    private var passwordHasEdgeWhitespace: Bool {
        guard let first = password.first, let last = password.last else { return false }
        return first.isWhitespace || last.isWhitespace
    }

    private var passwordTabPanel: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                PorticoPasswordInputField(
                    text: $password,
                    placeholder: "输入 \(host.username) 的 SSH 密码",
                    isRevealed: showPassword,
                    onSubmit: { submitPassword() }
                )
                .frame(maxWidth: 300, minHeight: 34, maxHeight: 34)
                .padding(.horizontal, 10)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
                )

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
                .help(showPassword ? "隐藏密码" : "显示明文密码以核对输入")

                Button {
                    submitPassword()
                } label: {
                    HStack(spacing: 5) {
                        if workingPassword {
                            ProgressView().controlSize(.small)
                        }
                        Text(workingPassword ? "验证中…" : "连接")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                .disabled(password.isEmpty || workingPassword || workingAgent)

                Spacer(minLength: 0)
            }

            if passwordHasEdgeWhitespace {
                HStack(spacing: 6) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.warn)
                    Text("检测到密码首尾包含空格或换行")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.warn)
                    Button("去除首尾空格") {
                        password = password.trimmingCharacters(in: .whitespacesAndNewlines)
                    }
                    .font(.system(size: 11, weight: .medium))
                    .buttonStyle(.link)
                }
            }
        }
    }

    private var onePasswordTabPanel: some View {
        HStack(alignment: .center, spacing: 12) {
            Button {
                triggerOnePasswordAuth()
            } label: {
                HStack(spacing: 6) {
                    if workingAgent {
                        ProgressView().controlSize(.small)
                    } else {
                        Image(systemName: "touchid").font(.system(size: 12))
                    }
                    Text(workingAgent ? "等待授权…" : "1Password 授权连接")
                }
            }
            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            .disabled(workingAgent || workingPassword)

            Text(guidance.one_password_key_matched ? "已检测到匹配密钥" : "唤起 1Password SSH Agent 授权")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textTertiary)

            Spacer(minLength: 0)
        }
    }

    private var selectKeyTabPanel: some View {
        HStack(spacing: 10) {
            Button("编辑并绑定密钥") {
                onResolved?()
                store.editingHost = host
            }
            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

            Button("从 1Password 导入") {
                onResolved?()
                store.showOnePasswordSheet = true
            }
            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

            Spacer(minLength: 0)
        }
    }

    private func triggerOnePasswordAuth() {
        workingAgent = true
        inlineError = nil
        Task {
            let (ok, err) = await store.authorizeHostWithAgent(
                host: host,
                enrollDedicatedKey: enrollDedicatedKey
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
                enrollKey: enrollDedicatedKey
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

/// Native AppKit password input backed by `NSSecureTextField` / `NSTextField` so macOS never
/// drops paste events, triggers Keychain/AutoFill hijacking, applies smart quotes/dashes, or
/// leaves SwiftUI `@Binding` stale when clicking "连接" or toggling plaintext visibility.
private struct PorticoPasswordInputField: NSViewRepresentable {
    @Binding var text: String
    let placeholder: String
    let isRevealed: Bool
    let onSubmit: () -> Void

    final class ContainerView: NSView {
        let plainField = NSTextField()
        let secureField = NSSecureTextField()

        override init(frame frameRect: NSRect) {
            super.init(frame: frameRect)
            for field in [plainField, secureField] {
                field.isBordered = false
                field.drawsBackground = false
                field.focusRingType = .none
                field.font = NSFont.systemFont(ofSize: 13)
                field.lineBreakMode = .byTruncatingHead
                field.usesSingleLineMode = true
                field.cell?.isScrollable = true
                field.cell?.wraps = false
                field.translatesAutoresizingMaskIntoConstraints = false
                addSubview(field)
                NSLayoutConstraint.activate([
                    field.leadingAnchor.constraint(equalTo: leadingAnchor),
                    field.trailingAnchor.constraint(equalTo: trailingAnchor),
                    field.centerYAnchor.constraint(equalTo: centerYAnchor),
                ])
            }
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) {
            fatalError("init(coder:) has not been implemented")
        }
    }

    func makeCoordinator() -> Coordinator {
        Coordinator(self)
    }

    func makeNSView(context: Context) -> ContainerView {
        let container = ContainerView()
        container.plainField.delegate = context.coordinator
        container.secureField.delegate = context.coordinator
        container.plainField.placeholderString = placeholder
        container.secureField.placeholderString = placeholder
        container.plainField.stringValue = text
        container.secureField.stringValue = text
        applyVisibility(container, revealed: isRevealed, preserveFocus: false)
        return container
    }

    func updateNSView(_ container: ContainerView, context: Context) {
        context.coordinator.parent = self
        container.plainField.placeholderString = placeholder
        container.secureField.placeholderString = placeholder

        let wasRevealed = !container.plainField.isHidden
        if container.plainField.stringValue != text {
            container.plainField.stringValue = text
        }
        if container.secureField.stringValue != text {
            container.secureField.stringValue = text
        }
        if wasRevealed != isRevealed {
            let hadFocus = isFieldFocused(container.plainField) || isFieldFocused(container.secureField)
            applyVisibility(container, revealed: isRevealed, preserveFocus: hadFocus)
        }
    }

    private func isFieldFocused(_ field: NSTextField) -> Bool {
        guard let window = field.window, let editor = window.firstResponder as? NSTextView else {
            return false
        }
        return editor.delegate as AnyObject === field
    }

    private func applyVisibility(_ container: ContainerView, revealed: Bool, preserveFocus: Bool) {
        container.plainField.isHidden = !revealed
        container.secureField.isHidden = revealed
        if preserveFocus, let window = container.window {
            let target = revealed ? container.plainField : container.secureField
            DispatchQueue.main.async {
                window.makeFirstResponder(target)
                if let editor = window.firstResponder as? NSTextView {
                    editor.isAutomaticQuoteSubstitutionEnabled = false
                    editor.isAutomaticDashSubstitutionEnabled = false
                    editor.isAutomaticTextReplacementEnabled = false
                    editor.isContinuousSpellCheckingEnabled = false
                    editor.setSelectedRange(NSRange(location: target.stringValue.utf16.count, length: 0))
                }
            }
        }
    }

    final class Coordinator: NSObject, NSTextFieldDelegate {
        var parent: PorticoPasswordInputField

        init(_ parent: PorticoPasswordInputField) {
            self.parent = parent
        }

        func controlTextDidBeginEditing(_ obj: Notification) {
            if let field = obj.object as? NSTextField,
               let editor = field.currentEditor() as? NSTextView
            {
                editor.isAutomaticQuoteSubstitutionEnabled = false
                editor.isAutomaticDashSubstitutionEnabled = false
                editor.isAutomaticTextReplacementEnabled = false
                editor.isContinuousSpellCheckingEnabled = false
            }
        }

        func controlTextDidChange(_ obj: Notification) {
            guard let field = obj.object as? NSTextField else { return }
            let val = field.stringValue
            if parent.text != val {
                parent.text = val
            }
        }

        func control(_ control: NSControl, textView: NSTextView, doCommandBy commandSelector: Selector) -> Bool {
            if commandSelector == #selector(NSResponder.insertNewline(_:)) {
                if let field = control as? NSTextField {
                    parent.text = field.stringValue
                }
                parent.onSubmit()
                return true
            }
            return false
        }
    }
}
