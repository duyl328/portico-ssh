import SwiftUI

/// Streamlined Plan A AI permission control bar for `HostDetailView`:
/// - Single compact segmented switcher (`宽松 / 平衡 / 严格 / 只读`) + 1-line dynamic natural summary
/// - Inline countdown menu in Balanced mode (`3s / 5s / 10s / 15s`)
/// - Infrequent rules, directory boundaries, hardware guard, and Touch ID sudo live in `HostSecurityPolicySheet`
struct HostSecurityPolicySection: View {
    private enum PresetChoice: String, CaseIterable, Identifiable {
        case relaxed = "宽松"
        case balanced = "平衡"
        case strict = "严格"
        case readOnly = "只读"

        var id: String { rawValue }

        var accentColor: Color {
            switch self {
            case .relaxed: return PorticoTheme.healthy
            case .balanced: return PorticoTheme.gpuRingFill
            case .strict: return PorticoTheme.warn
            case .readOnly: return PorticoTheme.textSecondary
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

    @ObservedObject var store: AppStore
    let host: Host
    var compact: Bool = false

    @State private var showAdvancedSheet = false
    @State private var draft: HostSecurityPolicyDraft
    @State private var loadedHostId: String
    @State private var isSavingPolicy = false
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
            + (draft.tier == .hardware ? 1 : 0)
    }

    private var effectiveCountdownSecs: UInt64 {
        if case .success(let val) = HostSecurityPolicyValidator.parseCountdownSecs(draft.countdownSecsText), let val {
            return val
        }
        return 5
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 9) {
            if compact {
                compactHeaderAndControls
            } else {
                wideHeaderAndControls
            }

            summaryLine

            if let err = validationError, !err.isEmpty {
                errorBanner(err)
            }
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 12)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
        .sheet(isPresented: $showAdvancedSheet) {
            HostSecurityPolicySheet(
                store: store,
                host: host,
                draft: $draft,
                validationError: $validationError,
                isSavingPolicy: $isSavingPolicy,
                onSavePolicy: { toast in
                    Task { await savePolicyImmediately(toast: toast) }
                }
            )
        }
        .task(id: host.id) {
            loadedHostId = host.id
            validationError = nil
            await store.refreshHostSecurityMetadata()
            await store.refreshExtendedPolicyRules()
            _ = await store.refreshSudoCredentialStatus(for: host.id)
            draft = HostSecurityPolicyDraft(from: store.hostSecurityMetadata(for: host.id))
        }
        .onChange(of: store.securityPolicyState.hostSecurityById[host.id]) { _, updated in
            guard let updated else { return }
            if loadedHostId != host.id || !draft.hasPolicyChanges(comparedTo: updated) {
                draft = HostSecurityPolicyDraft(from: updated)
                loadedHostId = host.id
            }
        }
    }

    // MARK: - Top Control Row (Wide vs Compact)

    private var wideHeaderAndControls: some View {
        HStack(spacing: 10) {
            titleCluster
            Spacer(minLength: 8)
            presetSegmentedControl(fillWidth: false)
            advancedSheetButton
        }
    }

    private var compactHeaderAndControls: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 6) {
                titleCluster
                Spacer(minLength: 6)
                advancedSheetButton
            }
            presetSegmentedControl(fillWidth: true)
        }
    }

    private var titleCluster: some View {
        HStack(spacing: 7) {
            Image(systemName: draft.tier == .readOnly ? "lock.shield.fill" : "shield.lefthalf.filled")
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(currentPreset.accentColor)

            Text("AI 权限")
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)
                .fixedSize()

            if draft.tier == .hardware {
                pillBadge("物理真机", tint: PorticoTheme.danger, bg: PorticoTheme.dangerSoft)
            }
            if draft.touchIdSudoEnabled && draft.tier != .readOnly {
                pillBadge("指纹 sudo", tint: PorticoTheme.warn, bg: PorticoTheme.warnSoft)
            }
            if isSavingPolicy {
                ProgressView().controlSize(.mini)
            }
        }
    }

    private var advancedSheetButton: some View {
        Button {
            validationError = nil
            showAdvancedSheet = true
        } label: {
            HStack(spacing: 4) {
                Text(advancedBadgeCount > 0 ? "高级 (\(advancedBadgeCount))" : "高级")
                    .font(.system(size: 11.5, weight: .medium))
                Image(systemName: "chevron.right")
                    .font(.system(size: 9, weight: .semibold))
            }
            .foregroundStyle(PorticoTheme.textSecondary)
            .padding(.horizontal, 9)
            .padding(.vertical, 5)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 7, style: .continuous)
                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
            )
            .fixedSize()
        }
        .buttonStyle(.plain)
        .help("配置物理真机保护、指纹 sudo、目录边界与已记住规则")
    }

    // MARK: - Segmented Control

    private func presetSegmentedControl(fillWidth: Bool) -> some View {
        HStack(spacing: 2) {
            ForEach(PresetChoice.allCases) { preset in
                let selected = currentPreset == preset
                Button { selectPreset(preset) } label: {
                    HStack(spacing: 4.5) {
                        Circle()
                            .fill(selected ? preset.accentColor : PorticoTheme.textTertiary.opacity(0.35))
                            .frame(width: 5.5, height: 5.5)
                        Text(preset.rawValue)
                            .font(.system(size: 11.5, weight: selected ? .semibold : .medium))
                            .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                            .lineLimit(1)
                        if preset == .readOnly {
                            Image(systemName: "lock.fill")
                                .font(.system(size: 8.5))
                                .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textTertiary)
                        }
                    }
                    .padding(.horizontal, fillWidth ? 6 : 10)
                    .padding(.vertical, 5)
                    .frame(maxWidth: fillWidth ? .infinity : nil)
                    .background(
                        selected ? PorticoTheme.cardBg : Color.clear,
                        in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                    )
                    .overlay(
                        RoundedRectangle(cornerRadius: 6, style: .continuous)
                            .strokeBorder(selected ? PorticoTheme.cardBorder : Color.clear, lineWidth: 1)
                    )
                    .shadow(color: selected ? Color.black.opacity(0.05) : .clear, radius: 1.5, y: 0.5)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(isSavingPolicy)
            }
        }
        .padding(2.5)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }

    // MARK: - 1-Line Natural Summary

    @ViewBuilder
    private var summaryLine: some View {
        switch draft.tier {
        case .dev:
            let allowWord = Text("自动放行")
                .fontWeight(.semibold)
                .foregroundStyle(PorticoTheme.healthy)
            Text("查看与常规改动\(allowWord) · 仅高危与 sudo 需确认")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textSecondary)
                .fixedSize(horizontal: false, vertical: true)

        case .staging:
            HStack(spacing: 4) {
                Text("常规改动")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)

                Menu {
                    ForEach([UInt64(3), 5, 10, 15], id: \.self) { secs in
                        Button {
                            guard effectiveCountdownSecs != secs else { return }
                            draft.countdownSecsText = secs == 5 ? "" : String(secs)
                            Task { await savePolicyImmediately(toast: "平衡模式倒计时已设为 \(secs) 秒") }
                        } label: {
                            if effectiveCountdownSecs == secs {
                                Label("\(secs) 秒后自动放行", systemImage: "checkmark")
                            } else {
                                Text("\(secs) 秒后自动放行")
                            }
                        }
                    }
                } label: {
                    HStack(spacing: 3) {
                        Text("\(effectiveCountdownSecs) 秒后自动")
                            .font(.system(size: 11, weight: .semibold))
                        Image(systemName: "chevron.down")
                            .font(.system(size: 8.5, weight: .semibold))
                    }
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                    .padding(.horizontal, 6.5)
                    .padding(.vertical, 2)
                    .background(PorticoTheme.gpuRingFill.opacity(0.12), in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                }
                .menuStyle(.button)
                .buttonStyle(.plain)
                .menuIndicator(.hidden)
                .fixedSize()
                .disabled(isSavingPolicy)

                Text(compact ? "· 高危需确认" : "（期间可随时取消）· 高危与 sudo 需确认")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .lineLimit(2)
            }

        case .prod:
            Text("仅查看与日志自动放行 · 改文件与重启需弹窗确认 · 高危与 sudo 必须确认")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textSecondary)
                .fixedSize(horizontal: false, vertical: true)

        case .hardware:
            let hwGuard = Text("物理真机：高危仅人工接管")
                .fontWeight(.semibold)
                .foregroundStyle(PorticoTheme.danger)
            Text("仅查看与日志自动放行 · 改文件与重启需确认 · \(hwGuard)")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textSecondary)
                .fixedSize(horizontal: false, vertical: true)

        case .readOnly:
            let denyAll = Text("禁止一切写入、重启与 sudo")
                .fontWeight(.semibold)
                .foregroundStyle(PorticoTheme.danger)
            Text("仅允许查看与日志 · \(denyAll)")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textSecondary)
                .fixedSize(horizontal: false, vertical: true)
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
}
