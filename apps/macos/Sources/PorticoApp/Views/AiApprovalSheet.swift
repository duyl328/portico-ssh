import SwiftUI

/// Compact, non-intrusive floating approval card for AI remote operations.
/// Connects `AppStore` and `SecurityPolicyStoreState` to `AiApprovalCountdownCard` for
/// tier badges, L2 smooth countdown, 15m JIT grant, Touch ID controlled sudo, and terminal handover.
struct AiApprovalSheet: View {
    @ObservedObject var store: AppStore
    @ObservedObject private var policyState: SecurityPolicyStoreState
    let record: AiApprovalRecord
    private let explicitExtendedRecord: ExtendedApprovalRecord?

    @State private var inlineError: String?
    @State private var isExecutingPolicyAction = false
    @State private var sudoPassword = ""
    @State private var saveSudoForTouchId = true

    init(store: AppStore, record: AiApprovalRecord, extendedRecord: ExtendedApprovalRecord? = nil) {
        self.store = store
        self._policyState = ObservedObject(wrappedValue: store.securityPolicyState)
        self.record = record
        self.explicitExtendedRecord = extendedRecord
    }

    private var matchedHost: Host? {
        store.hostMatchingApproval(record)
    }

    private var hostSecurityMetadata: HostSecurityMetadata? {
        guard let host = matchedHost else { return nil }
        return policyState.hostSecurityById[host.id]
    }

    private var resolvedExtendedRecord: ExtendedApprovalRecord {
        if let explicitExtendedRecord {
            return explicitExtendedRecord
        }
        return ApprovalHudResolver.resolveExtendedRecord(
            from: record,
            extendedApprovals: policyState.extendedApprovals,
            hostSecurity: hostSecurityMetadata
        )
    }

    private var requiresGlobalBiometric: Bool {
        store.aiApprovalBiometricPolicy.requiresBiometric(forRisk: record.risk)
    }

    private var biometricDescriptor: TouchIdDescriptor {
        policyState.touchIdAuthenticator.descriptor()
    }

    private var actionSpec: ApprovalHudActionSpec {
        let hostTouchId = hostSecurityMetadata?.security_policy.touch_id_sudo_enabled
        return ApprovalHudActionSpec.resolve(
            record: resolvedExtendedRecord,
            hostTouchIdSudoEnabled: hostTouchId,
            hasMatchedHost: matchedHost != nil,
            globalBiometricRequired: requiresGlobalBiometric
        )
    }

    private var queuePositionText: String? {
        guard store.pendingApprovals.count > 1,
              let idx = store.pendingApprovals.firstIndex(where: { $0.id == record.id })
        else {
            return nil
        }
        return "\(idx + 1)/\(store.pendingApprovals.count)"
    }

    private var isBusy: Bool {
        store.isDecidingApproval || isExecutingPolicyAction
    }

    var body: some View {
        AiApprovalCountdownCard(
            record: resolvedExtendedRecord,
            hostAddress: matchedHost?.endpoints.first?.address,
            queuePositionText: queuePositionText,
            actionSpec: actionSpec,
            biometricDescriptor: biometricDescriptor,
            isBusy: isBusy,
            inlineError: inlineError,
            onDismiss: {
                store.dismissActiveApprovalTemporarily()
            },
            onReject: {
                inlineError = nil
                Task { await store.decideApproval(record, approve: false) }
            },
            onApprove: {
                inlineError = nil
                Task { await store.decideApproval(record, approve: true) }
            },
            onApproveWithJit15m: {
                Task { await performApproveWithJit15m() }
            },
            onApproveAndRemember: { pattern in
                Task { await performApproveAndRemember(pattern: pattern) }
            },
            onApproveSudoWithTouchId: {
                Task { await performApproveSudoWithTouchId() }
            },
            onApproveSudoWithPassword: {
                Task { await performApproveSudoWithPassword() }
            },
            onHandoverTerminal: {
                inlineError = nil
                Task { await store.takeOverApprovalInTerminal(record) }
            },
            sudoPassword: $sudoPassword,
            saveSudoForTouchId: $saveSudoForTouchId
        )
        .onChange(of: record.id) { _, _ in
            inlineError = nil
            sudoPassword = ""
            saveSudoForTouchId = true
        }
    }

    // MARK: - Policy Actions

    private func performApproveWithJit15m() async {
        guard !isBusy else { return }
        let ext = resolvedExtendedRecord
        guard ext.canGrantJit else {
            inlineError = "L3 高危、sudo 或只读主机操作禁止授予 JIT 免批"
            return
        }

        isExecutingPolicyAction = true
        inlineError = nil
        defer { isExecutingPolicyAction = false }

        do {
            let res = try await store.decideApprovalWithJit(
                ext,
                ttlSecs: JitGrantModel.defaultTtlSecs,
                scope: .host(ext.host_name),
                reason: "HUD 15m JIT approval for \(ext.host_name)"
            )
            store.trackUiEvent(
                kind: "ui_action",
                name: "approval.approved_with_jit",
                detail: "host=\(ext.host_name) ttl=\(JitGrantModel.defaultTtlSecs)"
            )
            if res.jit_grant != nil {
                store.showToast("已批准并授予「\(ext.host_name)」15 分钟 L2 JIT 免批")
            } else {
                store.showToast("已批准 AI 在「\(ext.host_name)」上执行操作")
            }
        } catch {
            inlineError = error.localizedDescription
        }
    }

    private func performApproveAndRemember(pattern: String) async {
        guard !isBusy else { return }
        let ext = resolvedExtendedRecord
        guard ext.canGrantJit else {
            inlineError = "高危、sudo 或只读主机操作禁止记住自动放行"
            return
        }

        isExecutingPolicyAction = true
        inlineError = nil
        defer { isExecutingPolicyAction = false }

        do {
            _ = try await store.addScopedPolicyRule(
                pattern: pattern,
                riskLevel: "controlled",
                reason: "审批弹窗记住",
                scope: .host(ext.host_name),
                effect: .allow
            )
            await store.decideApproval(record, approve: true)
            store.trackUiEvent(
                kind: "ui_action",
                name: "approval.approved_and_remembered",
                detail: "host=\(ext.host_name) pattern=\(pattern)"
            )
            store.showToast("已放行并记住：「\(ext.host_name)」以后自动放行「\(pattern)」")
        } catch {
            inlineError = error.localizedDescription
        }
    }

    private func performApproveSudoWithTouchId() async {
        guard !isBusy else { return }
        let ext = resolvedExtendedRecord

        isExecutingPolicyAction = true
        inlineError = nil
        defer { isExecutingPolicyAction = false }

        let outcome = await store.approveSudoWithTouchId(ext)
        switch outcome {
        case .approved:
            store.trackUiEvent(
                kind: "ui_action",
                name: "approval.approved_sudo_touchid",
                detail: "host=\(ext.host_name)"
            )
        case .deniedReadOnly:
            inlineError = "只读主机禁止执行 sudo 操作"
        case .disabledForHost:
            inlineError = "该主机未启用指纹 sudo，请改用「终端接管」执行"
        case .notSudoCommand:
            inlineError = "当前命令非 sudo 提权操作"
        case .authFailed(let result):
            switch result {
            case .cancelled:
                inlineError = nil
            case .unavailable(let reason), .failed(let reason):
                inlineError = reason
            case .authenticated:
                inlineError = nil
            }
        case .rpcFailed(let message):
            inlineError = message
        }
    }

    private func performApproveSudoWithPassword() async {
        guard !isBusy else { return }
        let ext = resolvedExtendedRecord
        let secret = sudoPassword
        let shouldSave = saveSudoForTouchId
        guard !secret.isEmpty else {
            inlineError = "请输入 sudo 密码，或点击「终端接管」亲自执行"
            return
        }

        isExecutingPolicyAction = true
        inlineError = nil
        defer { isExecutingPolicyAction = false }

        let outcome = await store.approveSudoWithPassword(
            ext,
            password: secret,
            saveForTouchId: shouldSave
        )
        switch outcome {
        case .approved:
            sudoPassword = ""
            store.trackUiEvent(
                kind: "ui_action",
                name: "approval.approved_sudo_password",
                detail: "host=\(ext.host_name) saved=\(shouldSave)"
            )
        case .emptyPassword:
            inlineError = "请输入 sudo 密码"
        case .deniedReadOnly:
            inlineError = "只读主机禁止执行 sudo 操作"
        case .notSudoCommand:
            inlineError = "当前命令非 sudo 提权操作"
        case .rpcFailed(let message):
            inlineError = message
        }
    }
}
