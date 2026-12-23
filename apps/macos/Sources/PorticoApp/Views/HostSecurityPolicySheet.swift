import SwiftUI

/// Grouped macOS Sheet for infrequent per-host AI permission settings (Plan A):
/// - Safety & Elevation (Physical hardware guard + Touch ID sudo)
/// - Directory Scope (Allowed & denied remote paths with on-demand add bar)
/// - Learned Command Rules (List-first, manual add hidden until requested)
/// No nested tabs; all mutations persist immediately.
struct HostSecurityPolicySheet: View {
    @ObservedObject var store: AppStore
    let host: Host
    @Binding var draft: HostSecurityPolicyDraft
    @Binding var validationError: String?
    @Binding var isSavingPolicy: Bool
    let onSavePolicy: (String) -> Void

    @Environment(\.dismiss) private var dismiss

    @State private var newRuleRisk = "controlled"
    @State private var newRuleEffect: PolicyEffect = .allow
    @State private var newRulePattern = ""
    @State private var sudoPasswordInput = ""
    @State private var isSavingRule = false
    @State private var isSavingSudoPassword = false

    private var sudoStatus: SudoCredentialStatusModel? {
        store.securityPolicyState.sudoCredentialStatuses[host.id]
    }

    private var hostRules: [ExtendedPolicyRuleModel] {
        HostSecurityPolicyValidator.hostScopedRules(
            from: store.securityPolicyState.extendedPolicyRules,
            for: host
        )
    }

    private var currentPresetLabel: String {
        switch draft.tier {
        case .dev: return "宽松"
        case .staging: return "平衡"
        case .prod: return "严格"
        case .hardware: return "严格 · 物理真机"
        case .readOnly: return "只读"
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            headerBar
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    if let err = validationError, !err.isEmpty {
                        errorBanner(err)
                    }

                    safetyAndElevationGroup

                    HostPolicyPathsSection(
                        allowedPaths: draft.allowedWritePaths,
                        denyPaths: draft.denyPaths,
                        isSaving: isSavingPolicy,
                        onAddAllowed: { raw in addPath(raw, to: &draft.allowedWritePaths) },
                        onAddDeny: { raw in addPath(raw, to: &draft.denyPaths) },
                        onRemoveAllowed: { path in
                            draft.allowedWritePaths.removeAll { $0 == path }
                            onSavePolicy("已更新目录边界")
                        },
                        onRemoveDeny: { path in
                            draft.denyPaths.removeAll { $0 == path }
                            onSavePolicy("已更新目录边界")
                        }
                    )

                    HostPolicyRulesSection(
                        hostRules: hostRules,
                        newRuleRisk: $newRuleRisk,
                        newRuleEffect: $newRuleEffect,
                        newRulePattern: $newRulePattern,
                        isSavingRule: isSavingRule,
                        onSubmit: { Task { await submitNewHostRule() } },
                        onDelete: { rule in Task { await deleteHostRule(rule) } }
                    )
                }
                .padding(.horizontal, 20)
                .padding(.vertical, 16)
            }
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 520, height: 540)
        .task(id: host.id) {
            await store.refreshExtendedPolicyRules()
            _ = await store.refreshSudoCredentialStatus(for: host.id)
        }
    }

    // MARK: - Header

    private var headerBar: some View {
        HStack(alignment: .center, spacing: 10) {
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text("AI 权限高级设置 · \(host.name)")
                        .font(.system(size: 14.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .lineLimit(1)
                    if isSavingPolicy {
                        ProgressView().controlSize(.mini)
                    }
                }
                Text("当前模式：\(currentPresetLabel) · 所有修改即时生效")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }

            Spacer(minLength: 8)

            Button("完成") { dismiss() }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .keyboardShortcut(.cancelAction)
        }
        .padding(.horizontal, 20)
        .padding(.vertical, 13)
    }

    // MARK: - Group 1: Safety & Elevation

    private var safetyAndElevationGroup: some View {
        VStack(alignment: .leading, spacing: 7) {
            Text("安全保护与提权")
                .font(.system(size: 11.5, weight: .semibold))
                .foregroundStyle(PorticoTheme.textSecondary)

            VStack(alignment: .leading, spacing: 0) {
                HStack(spacing: 10) {
                    Image(systemName: "cpu")
                        .font(.system(size: 13.5))
                        .foregroundStyle(draft.tier == .hardware ? PorticoTheme.danger : PorticoTheme.textTertiary)
                        .frame(width: 18)

                    VStack(alignment: .leading, spacing: 2) {
                        Text("物理真机保护")
                            .font(.system(size: 12, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Text("开启后自动切入严格模式，高危指令禁止 AI 代跑、仅允许人工终端接管")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .fixedSize(horizontal: false, vertical: true)
                    }

                    Spacer(minLength: 6)

                    Toggle("", isOn: Binding(
                        get: { draft.tier == .hardware },
                        set: { isHw in
                            let next: HostTier = isHw ? .hardware : .prod
                            guard draft.tier != next else { return }
                            draft.tier = next
                            onSavePolicy(isHw ? "已开启物理真机保护" : "已关闭物理真机保护")
                        }
                    ))
                    .labelsHidden()
                    .toggleStyle(.switch)
                    .controlSize(.small)
                    .disabled(isSavingPolicy)
                }
                .padding(12)

                Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                HostTouchIdSudoEditor(
                    tier: draft.tier,
                    touchIdSudoEnabled: Binding(
                        get: { draft.touchIdSudoEnabled },
                        set: { nextVal in
                            guard draft.touchIdSudoEnabled != nextVal else { return }
                            draft.touchIdSudoEnabled = nextVal
                            onSavePolicy(nextVal ? "已开启指纹确认 sudo" : "已关闭指纹确认 sudo")
                        }
                    ),
                    sudoStatus: sudoStatus,
                    sudoPasswordInput: $sudoPasswordInput,
                    isSavingSudoPassword: isSavingSudoPassword,
                    onSavePassword: { Task { await saveSudoPassword() } },
                    onDeletePassword: { Task { await deleteSudoPassword() } }
                )
                .padding(12)
            }
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
            )
        }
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

    private func addPath(_ raw: String, to list: inout [String]) -> Bool {
        switch HostSecurityPolicyValidator.validatePath(raw) {
        case .success(let cleaned):
            if !list.contains(cleaned) { list.append(cleaned) }
            validationError = nil
            onSavePolicy("已添加目录：\(cleaned)")
            return true
        case .failure(let err):
            validationError = err.localizedDescription
            return false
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
        case .success(let cleaned):
            isSavingRule = true
            defer { isSavingRule = false }
            do {
                _ = try await store.addScopedPolicyRule(
                    pattern: cleaned,
                    riskLevel: newRuleRisk,
                    reason: nil,
                    scope: .host(host.name),
                    effect: newRuleEffect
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
