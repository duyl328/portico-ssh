import SwiftUI

/// Compact, non-intrusive floating approval HUD for AI remote operations.
/// Automatically renders a single card (`AiApprovalCountdownCard`) for 1 item or a scrollable
/// batch list (`AiApprovalBatchCard`) for >=2 queued items, with inline host tier switching,
/// Agent + Task visibility, and a high-frequency L2 fatigue-reduction banner.
struct AiApprovalSheet: View {
    @ObservedObject var store: AppStore
    @ObservedObject private var policyState: SecurityPolicyStoreState
    let record: AiApprovalRecord
    private let explicitExtendedRecord: ExtendedApprovalRecord?

    @State private var inlineError: String?
    @State private var isExecutingPolicyAction = false
    @State private var sudoPassword = ""
    @State private var saveSudoForTouchId = true
    @State private var selectedBatchIds: Set<String> = []
    @State private var focusedRecordId: String?

    init(store: AppStore, record: AiApprovalRecord, extendedRecord: ExtendedApprovalRecord? = nil) {
        self.store = store
        self._policyState = ObservedObject(wrappedValue: store.securityPolicyState)
        self.record = record
        self.explicitExtendedRecord = extendedRecord
    }

    private var allPendingLegacy: [AiApprovalRecord] {
        if store.pendingApprovals.isEmpty {
            return [record]
        }
        return store.pendingApprovals
    }

    private var resolvedPendingRecords: [ExtendedApprovalRecord] {
        if let explicitExtendedRecord, store.pendingApprovals.count <= 1 {
            return [explicitExtendedRecord]
        }
        return allPendingLegacy.map { legacy in
            let host = store.hostMatchingApproval(legacy)
            let hostSec = host.flatMap { policyState.hostSecurityById[$0.id] }
            return ApprovalHudResolver.resolveExtendedRecord(
                from: legacy,
                extendedApprovals: policyState.extendedApprovals,
                hostSecurity: hostSec
            )
        }
    }

    private var showBatchList: Bool {
        explicitExtendedRecord == nil
            && resolvedPendingRecords.count >= 2
            && focusedRecordId == nil
    }

    private var activeLegacyRecord: AiApprovalRecord {
        if let focusedId = focusedRecordId,
           let matched = allPendingLegacy.first(where: { $0.id == focusedId })
        {
            return matched
        }
        return record
    }

    private var activeExtendedRecord: ExtendedApprovalRecord {
        if let explicitExtendedRecord, focusedRecordId == nil {
            return explicitExtendedRecord
        }
        let target = activeLegacyRecord
        if let found = resolvedPendingRecords.first(where: { $0.id == target.id }) {
            return found
        }
        let host = store.hostMatchingApproval(target)
        let hostSec = host.flatMap { policyState.hostSecurityById[$0.id] }
        return ApprovalHudResolver.resolveExtendedRecord(
            from: target,
            extendedApprovals: policyState.extendedApprovals,
            hostSecurity: hostSec
        )
    }

    private var matchedHostForActive: Host? {
        store.hostMatchingApproval(activeLegacyRecord)
    }

    private var hostSecurityForActive: HostSecurityMetadata? {
        guard let host = matchedHostForActive else { return nil }
        return policyState.hostSecurityById[host.id]
    }

    private var biometricDescriptor: TouchIdDescriptor {
        policyState.touchIdAuthenticator.descriptor()
    }

    private var isBusy: Bool {
        store.isDecidingApproval || isExecutingPolicyAction
    }

    private func fatigueCountIfTriggered(for hostName: String, hostTier: HostTier, hasEligibleL2: Bool) -> Int? {
        guard policyState.approvalFatigueTracker.shouldShowFatigueBanner(
            for: hostName,
            hostTier: hostTier,
            hasBatchEligibleL2: hasEligibleL2
        ) else {
            return nil
        }
        return policyState.approvalFatigueTracker.recentL2Count(for: hostName)
    }

    var body: some View {
        Group {
            if showBatchList {
                batchListBody
            } else {
                singleCardBody
            }
        }
        .onAppear {
            syncBatchSelectionAndFatigue()
        }
        .onChange(of: resolvedPendingRecords.map(\.id)) { _, ids in
            if let focusedId = focusedRecordId, !ids.contains(focusedId) {
                focusedRecordId = nil
            }
            syncBatchSelectionAndFatigue()
            AiApprovalWindowController.shared.refreshApprovalPanelLayout()
        }
        .onChange(of: focusedRecordId) { _, newId in
            inlineError = nil
            sudoPassword = ""
            let needsInput = newId != nil && singleActionSpec(for: activeExtendedRecord).showInlineSudoPasswordBox
            AiApprovalWindowController.shared.refreshApprovalPanelLayout(needsKeyInput: needsInput)
        }
        .onChange(of: record.id) { _, _ in
            inlineError = nil
            sudoPassword = ""
            saveSudoForTouchId = true
        }
    }

    // MARK: - Batch List Presentation

    private var batchListBody: some View {
        let records = resolvedPendingRecords
        let primaryHost = records.first.flatMap { ext in
            allPendingLegacy.first(where: { $0.id == ext.id }).flatMap { store.hostMatchingApproval($0) }
        }
        let primaryHostName = records.first?.host_name
        let primaryHostTier = primaryHost.map { policyState.hostSecurityById[$0.id]?.tier ?? .dev }
            ?? records.first?.host_tier
        let hasEligible = records.contains(where: \.isBatchApproveEligible)
        let uniqueHosts = Set(records.map { $0.host_name.lowercased() })
        let fatigueCount: Int? = (uniqueHosts.count == 1 && primaryHostName != nil && primaryHostTier != nil)
            ? fatigueCountIfTriggered(for: primaryHostName!, hostTier: primaryHostTier!, hasEligibleL2: hasEligible)
            : nil

        return AiApprovalBatchCard(
            records: records,
            primaryHostName: primaryHostName,
            primaryHostTier: primaryHostTier,
            fatigueCount: fatigueCount,
            isBusy: isBusy,
            inlineError: inlineError,
            selectedIds: $selectedBatchIds,
            onDismiss: { store.dismissActiveApprovalTemporarily() },
            onSwitchTier: primaryHost.map { host in
                { nextTier in Task { await performSwitchHostTier(nextTier, for: host) } }
            },
            onInspectSingle: { item in
                focusedRecordId = item.id
            },
            onDecideSingle: { item, approve in
                if let legacy = allPendingLegacy.first(where: { $0.id == item.id }) {
                    inlineError = nil
                    Task { await store.decideApproval(legacy, approve: approve) }
                }
            },
            onApproveBatchSelected: { ids in
                Task { await performBatchDecide(ids: ids, approve: true) }
            },
            onRejectAll: { ids in
                Task { await performBatchDecide(ids: ids, approve: false) }
            },
            onApproveWithJit15m: { item in
                Task { await performApproveWithJit15m(for: item) }
            },
            onDismissFatigue: {
                if let hostName = primaryHostName {
                    policyState.approvalFatigueTracker.dismissBanner(for: hostName)
                    AiApprovalWindowController.shared.refreshApprovalPanelLayout()
                }
            }
        )
    }

    // MARK: - Single Card Presentation

    private var singleCardBody: some View {
        let ext = activeExtendedRecord
        let legacy = activeLegacyRecord
        let matchedHost = matchedHostForActive
        let actionSpec = singleActionSpec(for: ext)
        let showBack = focusedRecordId != nil && resolvedPendingRecords.count >= 2
        let queuePos: String? = {
            guard store.pendingApprovals.count > 1,
                  let idx = store.pendingApprovals.firstIndex(where: { $0.id == legacy.id })
            else { return nil }
            return "\(idx + 1)/\(store.pendingApprovals.count)"
        }()
        let fatigueCount = fatigueCountIfTriggered(
            for: ext.host_name,
            hostTier: ext.host_tier,
            hasEligibleL2: ext.isBatchApproveEligible
        )
        let recentSteps = resolvedRecentContext(for: ext)

        return AiApprovalCountdownCard(
            record: ext,
            hostAddress: matchedHost?.endpoints.first?.address,
            queuePositionText: queuePos,
            actionSpec: actionSpec,
            biometricDescriptor: biometricDescriptor,
            isBusy: isBusy,
            inlineError: inlineError,
            onBackToList: showBack ? { focusedRecordId = nil } : nil,
            onSwitchTier: matchedHost.map { host in
                { nextTier in Task { await performSwitchHostTier(nextTier, for: host) } }
            },
            fatigueCount: fatigueCount,
            onDismissFatigue: {
                policyState.approvalFatigueTracker.dismissBanner(for: ext.host_name)
                AiApprovalWindowController.shared.refreshApprovalPanelLayout()
            },
            recentContextSteps: recentSteps,
            onLayoutChanged: {
                AiApprovalWindowController.shared.refreshApprovalPanelLayout()
            },
            onDismiss: {
                store.dismissActiveApprovalTemporarily()
            },
            onReject: {
                inlineError = nil
                Task { await store.decideApproval(legacy, approve: false) }
            },
            onApprove: {
                inlineError = nil
                Task { await store.decideApproval(legacy, approve: true) }
            },
            onApproveWithJit15m: {
                Task { await performApproveWithJit15m(for: ext) }
            },
            onApproveAndRemember: { pattern in
                Task { await performApproveAndRemember(pattern: pattern, legacy: legacy, ext: ext) }
            },
            onApproveSudoWithTouchId: {
                Task { await performApproveSudoWithTouchId(for: ext) }
            },
            onApproveSudoWithPassword: {
                Task { await performApproveSudoWithPassword(for: ext) }
            },
            onHandoverTerminal: {
                inlineError = nil
                Task { await store.takeOverApprovalInTerminal(legacy) }
            },
            sudoPassword: $sudoPassword,
            saveSudoForTouchId: $saveSudoForTouchId
        )
    }

    private func resolvedRecentContext(for ext: ExtendedApprovalRecord) -> [ApprovalContextStepModel] {
        if !ext.recent_context.isEmpty {
            return ext.recent_context
        }
        let noisyActions: Set<String> = ["exec_poll", "read_output", "overview", "inspect", "tunnel_list", "fs_list"]
        let candidates = store.aiActivity.recent_events.filter { ev in
            guard !noisyActions.contains(ev.action) else { return false }
            if let sid = ext.session_id, !sid.isEmpty {
                return ev.session_id == sid
            }
            return ev.host?.caseInsensitiveCompare(ext.host_name) == .orderedSame
        }
        var out: [ApprovalContextStepModel] = []
        for ev in candidates {
            let summary: String = {
                if let task = ev.task?.trimmingCharacters(in: .whitespacesAndNewlines), !task.isEmpty {
                    return task
                }
                return ev.command.count > 64 ? String(ev.command.prefix(64)) + "…" : ev.command
            }()
            if out.last?.summary == summary && out.last?.action == ev.action {
                continue
            }
            out.append(
                ApprovalContextStepModel(
                    action: ev.action,
                    summary: summary,
                    host: ev.host,
                    timestamp: ev.timestamp
                )
            )
            if out.count >= 3 { break }
        }
        return out.reversed()
    }

    private func singleActionSpec(for ext: ExtendedApprovalRecord) -> ApprovalHudActionSpec {
        let hostTouchId = hostSecurityForActive?.security_policy.touch_id_sudo_enabled
        let globalBiometric = store.aiApprovalBiometricPolicy.requiresBiometric(forRisk: ext.risk)
        return ApprovalHudActionSpec.resolve(
            record: ext,
            hostTouchIdSudoEnabled: hostTouchId,
            hasMatchedHost: matchedHostForActive != nil,
            globalBiometricRequired: globalBiometric
        )
    }

    private func syncBatchSelectionAndFatigue() {
        let liveIds = Set(resolvedPendingRecords.map(\.id))
        selectedBatchIds = selectedBatchIds.intersection(liveIds)
        for item in resolvedPendingRecords {
            policyState.approvalFatigueTracker.recordIfEligible(item)
            if item.isBatchApproveEligible && !selectedBatchIds.contains(item.id) {
                selectedBatchIds.insert(item.id)
            }
        }
    }

    // MARK: - Policy Actions

    private func performBatchDecide(ids: [String], approve: Bool) async {
        guard !isBusy, !ids.isEmpty else { return }
        isExecutingPolicyAction = true
        inlineError = nil
        defer { isExecutingPolicyAction = false }

        do {
            let res = try await store.decideApprovalsBatch(ids: ids, approve: approve)
            if approve {
                let count = res.approved_ids.count
                let skippedCount = res.skipped.count
                if skippedCount > 0 {
                    store.showToast("已批量放行 \(count) 条常规变更，\(skippedCount) 条高危/sudo 请单独确认")
                } else {
                    store.showToast("已批量放行 \(count) 条常规变更，Agent 已继续执行")
                }
            } else {
                store.showToast("已批量拒绝 \(res.rejected_ids.count) 条请求")
            }
        } catch {
            inlineError = error.localizedDescription
        }
    }

    private func performSwitchHostTier(_ nextTier: HostTier, for host: Host) async {
        guard !isBusy else { return }
        isExecutingPolicyAction = true
        inlineError = nil
        defer { isExecutingPolicyAction = false }

        do {
            let meta = store.hostSecurityMetadata(for: host.id)
            _ = try await store.updateHostSecurityPolicy(
                host: host.id,
                tier: nextTier,
                allowedWritePaths: meta.security_policy.allowed_write_paths,
                denyPaths: meta.security_policy.deny_paths,
                touchIdSudoEnabled: nextTier == .readOnly ? false : meta.security_policy.touch_id_sudo_enabled,
                countdownSecs: nil
            )
            policyState.approvalFatigueTracker.dismissBanner(for: host.name)

            // When relaxing to `.dev` (宽松), smoothly drain eligible same-host L2 queue items
            // while strictly leaving any L3/sudo items intact for individual confirmation.
            if nextTier == .dev {
                let eligibleIds = resolvedPendingRecords
                    .filter { $0.host_name.caseInsensitiveCompare(host.name) == .orderedSame && $0.isBatchApproveEligible }
                    .map(\.id)
                if !eligibleIds.isEmpty {
                    let res = try await store.decideApprovalsBatch(ids: eligibleIds, approve: true)
                    store.showToast("「\(host.name)」已切为「宽松」，并放行队列中 \(res.approved_ids.count) 条常规变更")
                    return
                }
            }
            let tierName: String = switch nextTier {
            case .dev: "宽松"
            case .staging: "平衡"
            case .prod, .hardware: "严格"
            case .readOnly: "只读"
            }
            store.showToast("「\(host.name)」AI 权限已切换为「\(tierName)」")
        } catch {
            inlineError = error.localizedDescription
        }
    }

    private func performApproveWithJit15m(for ext: ExtendedApprovalRecord) async {
        guard !isBusy else { return }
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
            let extra = res.auto_approved_ids?.count ?? 0
            if extra > 0 {
                store.showToast("已授予「\(ext.host_name)」15 分钟免批，并顺带放行队列中 \(extra + 1) 条常规变更")
            } else if res.jit_grant != nil {
                store.showToast("已批准并授予「\(ext.host_name)」15 分钟 L2 免批")
            } else {
                store.showToast("已批准 AI 在「\(ext.host_name)」上执行操作")
            }
        } catch {
            inlineError = error.localizedDescription
        }
    }

    private func performApproveAndRemember(
        pattern: String,
        legacy: AiApprovalRecord,
        ext: ExtendedApprovalRecord
    ) async {
        guard !isBusy else { return }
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
            await store.decideApproval(legacy, approve: true)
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

    private func performApproveSudoWithTouchId(for ext: ExtendedApprovalRecord) async {
        guard !isBusy else { return }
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
            case .cancelled: inlineError = nil
            case .unavailable(let reason), .failed(let reason): inlineError = reason
            case .authenticated: inlineError = nil
            }
        case .rpcFailed(let message):
            inlineError = message
        }
    }

    private func performApproveSudoWithPassword(for ext: ExtendedApprovalRecord) async {
        guard !isBusy else { return }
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
