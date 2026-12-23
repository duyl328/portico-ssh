import AppKit
import SwiftUI

// MARK: - Host Security Tier Visual Semantics

/// Semantic color and badge metadata for each `HostTier` rendered on the floating approval HUD.
struct HostTierBadgeStyle: Equatable {
    let tier: HostTier
    let shortLabel: String
    let fullLabel: String
    let icon: String
    let foreground: Color
    let background: Color
    let border: Color

    static func style(for tier: HostTier) -> HostTierBadgeStyle {
        switch tier {
        case .dev:
            return HostTierBadgeStyle(
                tier: .dev,
                shortLabel: "DEV",
                fullLabel: tier.displayLabel,
                icon: "hammer.fill",
                foreground: PorticoTheme.healthy,
                background: adaptive(
                    light: NSColor(red: 0.063, green: 0.725, blue: 0.506, alpha: 0.12),
                    dark: NSColor(red: 0.204, green: 0.827, blue: 0.600, alpha: 0.16)
                ),
                border: PorticoTheme.healthy.opacity(0.32)
            )
        case .staging:
            return HostTierBadgeStyle(
                tier: .staging,
                shortLabel: "STAGING",
                fullLabel: tier.displayLabel,
                icon: "dial.medium.fill",
                foreground: PorticoTheme.warn,
                background: PorticoTheme.warnSoft,
                border: PorticoTheme.warn.opacity(0.35)
            )
        case .prod:
            return HostTierBadgeStyle(
                tier: .prod,
                shortLabel: "PROD",
                fullLabel: tier.displayLabel,
                icon: "exclamationmark.octagon.fill",
                foreground: PorticoTheme.danger,
                background: PorticoTheme.dangerSoft,
                border: PorticoTheme.danger.opacity(0.42)
            )
        case .hardware:
            let purple = adaptive(
                light: NSColor(red: 0.486, green: 0.227, blue: 0.929, alpha: 1.0),
                dark: NSColor(red: 0.655, green: 0.545, blue: 0.980, alpha: 1.0)
            )
            return HostTierBadgeStyle(
                tier: .hardware,
                shortLabel: "HW",
                fullLabel: tier.displayLabel,
                icon: "cpu.fill",
                foreground: purple,
                background: adaptive(
                    light: NSColor(red: 0.486, green: 0.227, blue: 0.929, alpha: 0.11),
                    dark: NSColor(red: 0.655, green: 0.545, blue: 0.980, alpha: 0.17)
                ),
                border: purple.opacity(0.38)
            )
        case .readOnly:
            return HostTierBadgeStyle(
                tier: .readOnly,
                shortLabel: "RO",
                fullLabel: tier.displayLabel,
                icon: "lock.fill",
                foreground: PorticoTheme.textSecondary,
                background: PorticoTheme.subBg,
                border: PorticoTheme.inputBorder
            )
        }
    }

    private static func adaptive(light: NSColor, dark: NSColor) -> Color {
        Color(nsColor: NSColor(name: nil) { appearance in
            appearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? dark : light
        })
    }
}

// MARK: - Countdown State Machine

/// Lifecycle state of an L2 `CountdownAuto` approval progress bar.
enum ApprovalCountdownPhase: Equatable, Sendable {
    case disabled
    case running(remainingSeconds: Double, totalSeconds: Double, progress: Double)
    case expired
    case cancelled

    var isRunning: Bool {
        if case .running = self { return true }
        return false
    }

    var displayRemainingSeconds: Int {
        switch self {
        case .running(let remaining, _, _):
            return max(1, Int(ceil(remaining)))
        case .expired, .cancelled, .disabled:
            return 0
        }
    }

    var progressFraction: Double {
        switch self {
        case .running(_, _, let progress):
            return min(1.0, max(0.0, progress))
        case .expired, .cancelled, .disabled:
            return 0.0
        }
    }
}

/// Deterministic, unit-testable state machine governing `CountdownAuto` progress and 1-click cancellation.
/// Hard safety invariant: L3 (`high_risk`), `sudo`, and `read_only` hosts stay `.disabled` forever.
struct ApprovalCountdownStateMachine: Equatable, Sendable {
    let recordId: String
    let isAllowed: Bool
    let totalSeconds: Double
    let startedAt: Date
    private(set) var isCancelled: Bool
    private(set) var phase: ApprovalCountdownPhase

    init(record: ExtendedApprovalRecord, now: Date = Date()) {
        self.recordId = record.id
        let secs = Double(record.countdown_secs ?? 0)
        self.isAllowed = record.isCountdownAllowed && secs > 0
        self.totalSeconds = max(0, secs)
        self.startedAt = SecurityPolicyDateParser.parse(record.created_at) ?? now
        self.isCancelled = false
        self.phase = .disabled
        self.phase = evaluate(at: now)
    }

    var deadline: Date {
        startedAt.addingTimeInterval(totalSeconds)
    }

    /// Pure evaluation at an arbitrary wall-clock timestamp (safe inside SwiftUI `TimelineView`).
    func evaluate(at now: Date) -> ApprovalCountdownPhase {
        guard isAllowed, totalSeconds > 0 else { return .disabled }
        guard !isCancelled else { return .cancelled }
        let remaining = deadline.timeIntervalSince(now)
        if remaining <= 0 {
            return .expired
        }
        let clampedRemaining = min(totalSeconds, remaining)
        let progress = min(1.0, max(0.0, clampedRemaining / totalSeconds))
        return .running(remainingSeconds: clampedRemaining, totalSeconds: totalSeconds, progress: progress)
    }

    @discardableResult
    mutating func tick(now: Date) -> ApprovalCountdownPhase {
        let next = evaluate(at: now)
        phase = next
        return next
    }

    mutating func cancel() {
        guard isAllowed else { return }
        isCancelled = true
        phase = .cancelled
    }
}

// MARK: - Action Visibility Matrix & Record Resolver

/// Primary confirmation action shown at the trailing edge of the approval HUD.
enum ApprovalHudPrimaryAction: Equatable, Sendable {
    case touchIdSudo
    case inlineSudoPassword
    case handoverTerminal
    case approveNow(requiresGlobalBiometric: Bool)
    case none
}

/// Pure, unit-testable button visibility specification derived from policy invariants.
struct ApprovalHudActionSpec: Equatable, Sendable {
    let showCountdownBar: Bool
    let showCancelCountdownButton: Bool
    let showJit15mButton: Bool
    let showRememberAllowButton: Bool
    let suggestedRememberPattern: String?
    let showTouchIdSudoButton: Bool
    let showInlineSudoPasswordBox: Bool
    let showSecondaryHandoverButton: Bool
    let showRejectButton: Bool
    let primaryAction: ApprovalHudPrimaryAction

    var rejectButtonTitle: String {
        showCancelCountdownButton ? "取消并拒绝" : "拒绝"
    }

    var jitButtonTitle: String {
        "15 分钟免批"
    }

    var rememberAllowButtonTitle: String {
        "以后自动放行"
    }

    var touchIdPrimaryTitle: String {
        "指纹批准执行"
    }

    var inlineSudoPasswordPrimaryTitle: String {
        "密码批准执行"
    }

    var handoverPrimaryTitle: String {
        "终端接管执行"
    }

    var handoverSecondaryTitle: String {
        "终端接管"
    }

    static func resolve(
        record: ExtendedApprovalRecord,
        hostTouchIdSudoEnabled: Bool?,
        hasMatchedHost: Bool,
        globalBiometricRequired: Bool
    ) -> ApprovalHudActionSpec {
        // Hard invariant 1: L3 HighRisk, sudo, and read_only hosts NEVER show countdown auto-approve.
        let showCountdown = record.isCountdownAllowed && (record.countdown_secs ?? 0) > 0

        // Hard invariant 2: JIT 15m exemption is ONLY offered on L2 Ask (never L3, sudo, RO, handover_only, deny, or countdown).
        let showJit = record.effect == .ask && record.canGrantJit

        // Hard invariant 3: Learn-from-Popup ("以后自动放行") is ONLY offered for simple single-command L2
        // Ask/CountdownAuto approvals (NEVER L3, sudo, RO, handover_only, deny, or shell-chained/redirected commands).
        let rememberPattern = (record.effect == .ask || record.effect == .countdownAuto) && record.canGrantJit
            ? Self.extractSafeRememberPattern(from: record.command)
            : nil
        let showRememberAllow = rememberPattern != nil

        // Touch ID sudo primary action is offered ONLY when command invokes sudo (or daemon flagged requires_touch_id),
        // the target host has Touch ID sudo explicitly enabled, host is not read_only, and effect is Ask.
        let effectiveTouchIdEnabled = hostTouchIdSudoEnabled ?? record.requires_touch_id
        let showTouchIdSudo = (record.isSudo || record.requires_touch_id)
            && effectiveTouchIdEnabled
            && record.host_tier != .readOnly
            && record.effect == .ask

        // When sudo is requested on a host without Touch ID sudo enabled yet, surface an inline password box
        // directly inside the HUD (with optional one-click Vault save for future Touch ID runs).
        let showInlineSudoPassword = (record.isSudo || record.requires_touch_id)
            && !showTouchIdSudo
            && record.host_tier != .readOnly
            && record.effect == .ask

        let primary: ApprovalHudPrimaryAction
        if record.effect == .deny {
            primary = .none
        } else if record.effect == .handoverOnly {
            primary = .handoverTerminal
        } else if showTouchIdSudo {
            primary = .touchIdSudo
        } else if showInlineSudoPassword {
            primary = .inlineSudoPassword
        } else {
            primary = .approveNow(requiresGlobalBiometric: globalBiometricRequired)
        }

        let showSecondaryHandover = (hasMatchedHost || record.isSudo || showCountdown)
            && primary != .handoverTerminal
            && record.effect != .deny

        return ApprovalHudActionSpec(
            showCountdownBar: showCountdown,
            showCancelCountdownButton: showCountdown,
            showJit15mButton: showJit,
            showRememberAllowButton: showRememberAllow,
            suggestedRememberPattern: rememberPattern,
            showTouchIdSudoButton: showTouchIdSudo,
            showInlineSudoPasswordBox: showInlineSudoPassword,
            showSecondaryHandoverButton: showSecondaryHandover,
            showRejectButton: true,
            primaryAction: primary
        )
    }

    /// Extracts a concise, safe command prefix for one-click "remember & auto-allow on this host".
    /// Rejects shell chains, pipes, redirections, and substitutions so compound payloads are never whitelisted.
    static func extractSafeRememberPattern(from rawCommand: String) -> String? {
        let trimmed = rawCommand.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, !trimmed.contains("\n") else { return nil }
        let forbiddenOperators = [";", "&&", "||", "|", ">", "<", "$(", "`"]
        if forbiddenOperators.contains(where: { trimmed.contains($0) }) {
            return nil
        }
        let tokens = trimmed.split(whereSeparator: { $0.isWhitespace }).map(String.init)
        var idx = 0
        while idx < tokens.count,
              tokens[idx].contains("="),
              !tokens[idx].hasPrefix("-") {
            idx += 1
        }
        let cmdTokens = Array(tokens[idx...])
        guard let first = cmdTokens.first, !first.isEmpty else { return nil }
        let base = (first as NSString).lastPathComponent.lowercased()
        let forbiddenBases: Set<String> = ["sudo", "su", "doas", "rm", "dd", "mkfs", "reboot", "shutdown", "sh", "bash", "zsh"]
        if forbiddenBases.contains(base) {
            return nil
        }

        // Keep up to 2-3 leading subcommand tokens (stopping before flags or absolute paths)
        var prefix: [String] = [first]
        let maxTokens = (base == "docker" || base == "git" || base == "kubectl" || base == "systemctl") ? 3 : 2
        for tok in cmdTokens.dropFirst() {
            if prefix.count >= maxTokens { break }
            if tok.hasPrefix("-") || tok.hasPrefix("/") || tok.hasPrefix("~") || tok.contains("=") {
                break
            }
            prefix.append(tok)
        }
        let candidate = prefix.joined(separator: " ")
        return candidate.count >= 2 ? candidate : nil
    }
}

/// Bridges legacy `AiApprovalRecord` with live `ExtendedApprovalRecord` and `HostSecurityMetadata`.
enum ApprovalHudResolver {
    static func resolveExtendedRecord(
        from legacy: AiApprovalRecord,
        extendedApprovals: [ExtendedApprovalRecord],
        hostSecurity: HostSecurityMetadata?
    ) -> ExtendedApprovalRecord {
        if let matched = extendedApprovals.first(where: { $0.id == legacy.id }) {
            return matched
        }
        let isSudo = SudoCommandInspector.requiresSudo(legacy.command)
        let hostTouchId = hostSecurity?.security_policy.touch_id_sudo_enabled ?? false
        return ExtendedApprovalRecord(
            id: legacy.id,
            host_name: legacy.host_name,
            command: legacy.command,
            risk: legacy.risk,
            reason: legacy.reason,
            host_cautions: legacy.host_cautions,
            source: legacy.source,
            task: legacy.task,
            state: legacy.state,
            created_at: legacy.created_at,
            host_tier: hostSecurity?.tier ?? .dev,
            effect: .ask,
            countdown_secs: nil,
            matched_rule: nil,
            requires_touch_id: isSudo && hostTouchId
        )
    }
}

// MARK: - Upgraded Floating Approval Card View

/// Floating approval card displaying host tier badge, policy reason, device cautions,
/// scrollable monospace command preview, smooth L2 countdown bar, 15m JIT button, and Touch ID sudo action.
struct AiApprovalCountdownCard: View {
    let record: ExtendedApprovalRecord
    let hostAddress: String?
    let queuePositionText: String?
    let actionSpec: ApprovalHudActionSpec
    let biometricDescriptor: TouchIdDescriptor
    let isBusy: Bool
    let inlineError: String?
    var onBackToList: (() -> Void)? = nil
    var onSwitchTier: ((HostTier) -> Void)? = nil
    var fatigueCount: Int? = nil
    var onDismissFatigue: (() -> Void)? = nil
    let onDismiss: () -> Void
    let onReject: () -> Void
    let onApprove: () -> Void
    let onApproveWithJit15m: () -> Void
    var onApproveAndRemember: ((String) -> Void)? = nil
    let onApproveSudoWithTouchId: () -> Void
    let onApproveSudoWithPassword: () -> Void
    let onHandoverTerminal: () -> Void
    @Binding var sudoPassword: String
    @Binding var saveSudoForTouchId: Bool

    @State private var countdownCancelled = false

    private var tierStyle: HostTierBadgeStyle {
        HostTierBadgeStyle.style(for: record.host_tier)
    }

    private var countdownMachine: ApprovalCountdownStateMachine {
        ApprovalCountdownStateMachine(record: record)
    }

    private var riskBadgeTitle: String {
        switch record.risk {
        case "high_risk": return "L3 高危"
        case "controlled": return "L2 受控"
        default: return "L1 只读"
        }
    }

    private var sourceDisplayName: String {
        guard let raw = record.source?.trimmingCharacters(in: .whitespacesAndNewlines), !raw.isEmpty else {
            return "AI Agent"
        }
        switch raw.lowercased() {
        case "mcp": return "MCP Agent"
        case "cli-ai": return "Portico CLI"
        default: return raw
        }
    }

    private var nonEmptyCautions: [String] {
        record.host_cautions
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
    }

    private var cardBorderColor: Color {
        if record.isHighRisk || record.host_tier == .prod {
            return PorticoTheme.danger.opacity(0.42)
        }
        if actionSpec.showCountdownBar {
            return PorticoTheme.warn.opacity(0.45)
        }
        if record.host_tier == .hardware {
            return tierStyle.border
        }
        return PorticoTheme.cardBorder
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            headerRow
            if let task = record.displayTask {
                taskIntentRow(task)
            }
            commandPreviewBox
            policyMetadataSection
            if !nonEmptyCautions.isEmpty {
                cautionsSection
            }
            if actionSpec.showCountdownBar {
                countdownBanner
            }
            if actionSpec.showInlineSudoPasswordBox {
                AiApprovalSudoPasswordBox(
                    hostName: record.host_name,
                    biometricDescriptor: biometricDescriptor,
                    password: $sudoPassword,
                    saveForTouchId: $saveSudoForTouchId,
                    isBusy: isBusy,
                    onSubmit: onApproveSudoWithPassword,
                    onRunWithoutPassword: onApprove
                )
            }
            if let guidance = sudoOrHandoverGuidance {
                guidanceRow(guidance)
            }
            if let inlineError, !inlineError.isEmpty {
                errorBanner(inlineError)
            }
            actionFooter
            if let fatigueCount,
               record.isBatchApproveEligible,
               let onDismissFatigue
            {
                AiApprovalFatigueBanner(
                    hostName: record.host_name,
                    recentCount: fatigueCount,
                    currentTier: record.host_tier,
                    isBusy: isBusy,
                    onGrantJit15m: onApproveWithJit15m,
                    onSwitchBalanced: { onSwitchTier?(.staging) },
                    onDismiss: onDismissFatigue
                )
            }
        }
        .padding(14)
        .frame(width: 440)
        .background(PorticoTheme.modalBg, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 14, style: .continuous)
                .strokeBorder(cardBorderColor, lineWidth: 1)
        )
        .onChange(of: record.id) { _, _ in
            countdownCancelled = false
        }
    }

    // MARK: - Subviews

    private var headerRow: some View {
        HStack(spacing: 6) {
            if let onBackToList {
                Button(action: onBackToList) {
                    HStack(spacing: 2.5) {
                        Image(systemName: "chevron.left")
                            .font(.system(size: 8.5, weight: .semibold))
                        Text("列表")
                            .font(.system(size: 10.5, weight: .medium))
                    }
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .padding(.horizontal, 6.5)
                    .padding(.vertical, 3)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                }
                .buttonStyle(.plain)
                .help("返回待审批列表")
            }

            // Risk Level Pill
            Text(riskBadgeTitle)
                .font(.system(size: 10, weight: .semibold))
                .foregroundStyle(record.isHighRisk ? PorticoTheme.danger : PorticoTheme.warn)
                .padding(.horizontal, 6)
                .padding(.vertical, 2.5)
                .background(
                    record.isHighRisk ? PorticoTheme.dangerSoft : PorticoTheme.warnSoft,
                    in: RoundedRectangle(cornerRadius: 5, style: .continuous)
                )

            if record.isSudo {
                Text("SUDO")
                    .font(.system(size: 9.5, weight: .bold, design: .monospaced))
                    .foregroundStyle(PorticoTheme.danger)
                    .padding(.horizontal, 5)
                    .padding(.vertical, 2.5)
                    .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 4, style: .continuous))
            }

            Text(record.host_name)
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)
                .lineLimit(1)

            AiApprovalAgentBadge(source: record.source)

            Spacer(minLength: 4)

            if let onSwitchTier {
                AiApprovalHeaderTierMenu(
                    currentTier: record.host_tier,
                    hostName: record.host_name,
                    disabled: isBusy,
                    onSelectTier: onSwitchTier
                )
            } else {
                HStack(spacing: 3.5) {
                    Image(systemName: tierStyle.icon)
                        .font(.system(size: 9.5, weight: .semibold))
                    Text(tierStyle.shortLabel)
                        .font(.system(size: 10, weight: .bold, design: .monospaced))
                }
                .foregroundStyle(tierStyle.foreground)
                .padding(.horizontal, 6.5)
                .padding(.vertical, 2.5)
                .background(tierStyle.background, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 5, style: .continuous)
                        .strokeBorder(tierStyle.border, lineWidth: 0.75)
                )
                .help(tierStyle.fullLabel)
            }

            if let pos = queuePositionText, onBackToList == nil {
                Text(pos)
                    .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .padding(.horizontal, 6)
                    .padding(.vertical, 2)
                    .background(PorticoTheme.subBg, in: Capsule())
            }

            Button(action: onDismiss) {
                Image(systemName: "xmark")
                    .font(.system(size: 10, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 22, height: 22)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("暂时收起")
        }
    }

    private func taskIntentRow(_ task: String) -> some View {
        HStack(alignment: .top, spacing: 6) {
            Text("任务")
                .font(.system(size: 10, weight: .semibold))
                .foregroundStyle(PorticoTheme.textSecondary)
                .padding(.horizontal, 5.5)
                .padding(.vertical, 2)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 4, style: .continuous))
            Text(task)
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(PorticoTheme.textPrimary)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
    }

    private var commandPreviewBox: some View {
        ZStack(alignment: .topTrailing) {
            ScrollView([.vertical, .horizontal], showsIndicators: true) {
                Text(record.command)
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
                    .padding(.trailing, 24)
            }
            .frame(minHeight: 36, maxHeight: 92)
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
            )

            InlineCopyButton(text: record.command, helpText: "复制命令")
                .padding(.top, 4)
                .padding(.trailing, 4)
        }
    }

    private var policyMetadataSection: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 6) {
                Text(record.effect.displayLabel)
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .padding(.horizontal, 6)
                    .padding(.vertical, 2)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 4, style: .continuous))

                if let rule = record.matched_rule, !rule.isEmpty {
                    Text("规则: \(rule)")
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                }
            }

            if !record.reason.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                Text(record.reason)
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .lineLimit(2)
            }
        }
    }

    private var cautionsSection: some View {
        VStack(alignment: .leading, spacing: 4) {
            ForEach(Array(nonEmptyCautions.prefix(3).enumerated()), id: \.offset) { _, caution in
                HStack(alignment: .top, spacing: 5) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .font(.system(size: 10.5))
                        .padding(.top, 1.5)
                    Text(caution)
                        .font(.system(size: 11, weight: .medium))
                        .lineLimit(2)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .foregroundStyle(PorticoTheme.warn)
            }
        }
        .padding(.horizontal, 9)
        .padding(.vertical, 6)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
    }

    private var countdownBanner: some View {
        TimelineView(.animation(minimumInterval: 0.05, paused: countdownCancelled || isBusy)) { context in
            let livePhase: ApprovalCountdownPhase = countdownCancelled
                ? .cancelled
                : countdownMachine.evaluate(at: context.date)

            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 6) {
                    Image(systemName: countdownCancelled ? "hand.raised.fill" : "timer")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(countdownCancelled ? PorticoTheme.danger : PorticoTheme.warn)

                    Text(countdownStatusLabel(for: livePhase))
                        .font(.system(size: 11.5, weight: .semibold))
                        .monospacedDigit()
                        .foregroundStyle(PorticoTheme.textPrimary)

                    Spacer()

                    if !countdownCancelled {
                        Button("1秒取消") {
                            countdownCancelled = true
                            onReject()
                        }
                        .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                        .disabled(isBusy)
                    }
                }

                GeometryReader { proxy in
                    let fraction = livePhase.progressFraction
                    ZStack(alignment: .leading) {
                        Capsule()
                            .fill(PorticoTheme.ringTrack)
                        Capsule()
                            .fill(countdownCancelled ? PorticoTheme.danger : PorticoTheme.warn)
                            .frame(width: max(0, proxy.size.width * fraction))
                            .animation(.linear(duration: 0.08), value: fraction)
                    }
                }
                .frame(height: 5)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(
                (countdownCancelled ? PorticoTheme.dangerSoft : PorticoTheme.warnSoft),
                in: RoundedRectangle(cornerRadius: 8, style: .continuous)
            )
        }
    }

    private func countdownStatusLabel(for phase: ApprovalCountdownPhase) -> String {
        switch phase {
        case .running:
            return "将在 \(phase.displayRemainingSeconds) 秒后自动放行（随时可取消）"
        case .expired:
            return "倒计时结束，正在自动放行…"
        case .cancelled:
            return "已取消自动放行，正在拒绝…"
        case .disabled:
            return ""
        }
    }

    private var sudoOrHandoverGuidance: (icon: String, text: String, color: Color)? {
        if actionSpec.showTouchIdSudoButton {
            return (
                icon: biometricDescriptor.icon,
                text: "受控 sudo：点击「\(actionSpec.touchIdPrimaryTitle)」经本机 \(biometricDescriptor.methodLabel) 验证后由守护进程安全注入提权",
                color: PorticoTheme.healthy
            )
        }
        if record.effect == .handoverOnly {
            return (
                icon: "terminal.fill",
                text: "策略要求仅终端接管：请在原生终端中亲自执行此高危或硬件操作",
                color: PorticoTheme.warn
            )
        }
        if record.isSudo && !actionSpec.showInlineSudoPasswordBox {
            return (
                icon: "terminal",
                text: "含 sudo 提权（当前主机未启用指纹 sudo）：建议点「终端接管」亲自输入密码执行",
                color: PorticoTheme.textSecondary
            )
        }
        return nil
    }

    private func guidanceRow(_ item: (icon: String, text: String, color: Color)) -> some View {
        HStack(alignment: .top, spacing: 5) {
            Image(systemName: item.icon)
                .font(.system(size: 10.5, weight: .medium))
                .foregroundStyle(item.color)
                .padding(.top, 1)
            Text(item.text)
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textSecondary)
                .lineLimit(2)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func errorBanner(_ message: String) -> some View {
        HStack(alignment: .top, spacing: 6) {
            Image(systemName: "xmark.circle.fill")
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.danger)
                .padding(.top, 1)
            Text(message)
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.danger)
                .lineLimit(3)
        }
        .padding(.horizontal, 9)
        .padding(.vertical, 6)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
    }

    private var actionFooter: some View {
        VStack(alignment: .trailing, spacing: 7) {
            if actionSpec.showJit15mButton || (actionSpec.showRememberAllowButton && onApproveAndRemember != nil) {
                HStack(spacing: 6) {
                    Spacer()
                    if actionSpec.showRememberAllowButton,
                       let pattern = actionSpec.suggestedRememberPattern,
                       let rememberHandler = onApproveAndRemember {
                        Button {
                            countdownCancelled = true
                            rememberHandler(pattern)
                        } label: {
                            HStack(spacing: 4) {
                                Image(systemName: "sparkles")
                                    .font(.system(size: 10, weight: .semibold))
                                Text(actionSpec.rememberAllowButtonTitle)
                            }
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        .help("批准本次，并记住在「\(record.host_name)」以后自动放行「\(pattern)」")
                        .disabled(isBusy)
                    }
                    if actionSpec.showJit15mButton {
                        Button {
                            onApproveWithJit15m()
                        } label: {
                            HStack(spacing: 4) {
                                Image(systemName: "bolt.shield.fill")
                                    .font(.system(size: 10.5, weight: .semibold))
                                Text(actionSpec.jitButtonTitle)
                            }
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        .help("批准本次操作，并在接下来 15 分钟内对该主机的一般变更免审批（高危与 sudo 永不免批）")
                        .disabled(isBusy)
                    }
                }
            }

            HStack(spacing: 7) {
                if actionSpec.showRejectButton {
                    if actionSpec.showCancelCountdownButton {
                        Button(actionSpec.rejectButtonTitle) {
                            countdownCancelled = true
                            onReject()
                        }
                        .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                        .disabled(isBusy)
                    } else {
                        Button(actionSpec.rejectButtonTitle) {
                            onReject()
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        .disabled(isBusy)
                    }
                }

                Spacer(minLength: 4)

                if actionSpec.showSecondaryHandoverButton {
                    Button {
                        countdownCancelled = true
                        onHandoverTerminal()
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "terminal")
                                .font(.system(size: 10.5))
                            Text(actionSpec.handoverSecondaryTitle)
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .help("取消 AI 执行，打开本地 SSH 终端亲自运行（密码绝不经过 AI）")
                    .disabled(isBusy)
                }

                primaryActionButton
            }
        }
    }

    @ViewBuilder
    private var primaryActionButton: some View {
        switch actionSpec.primaryAction {
        case .touchIdSudo:
            Button {
                onApproveSudoWithTouchId()
            } label: {
                HStack(spacing: 5) {
                    if isBusy {
                        ProgressView().controlSize(.small)
                    } else {
                        Image(systemName: biometricDescriptor.icon)
                            .font(.system(size: 11.5, weight: .semibold))
                    }
                    Text(actionSpec.touchIdPrimaryTitle)
                }
            }
            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            .disabled(isBusy)

        case .inlineSudoPassword:
            Button {
                onApproveSudoWithPassword()
            } label: {
                HStack(spacing: 5) {
                    if isBusy {
                        ProgressView().controlSize(.small)
                    } else {
                        Image(systemName: "key.fill")
                            .font(.system(size: 11, weight: .semibold))
                    }
                    Text(actionSpec.inlineSudoPasswordPrimaryTitle)
                }
            }
            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            .disabled(isBusy || sudoPassword.isEmpty)

        case .handoverTerminal:
            Button {
                onHandoverTerminal()
            } label: {
                HStack(spacing: 5) {
                    if isBusy {
                        ProgressView().controlSize(.small)
                    } else {
                        Image(systemName: "terminal.fill")
                            .font(.system(size: 11, weight: .semibold))
                    }
                    Text(actionSpec.handoverPrimaryTitle)
                }
            }
            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            .disabled(isBusy)

        case .approveNow(let requiresGlobalBiometric):
            Button {
                onApprove()
            } label: {
                HStack(spacing: 5) {
                    if isBusy {
                        ProgressView().controlSize(.small)
                    } else if requiresGlobalBiometric {
                        Image(systemName: biometricDescriptor.icon)
                            .font(.system(size: 11, weight: .medium))
                    }
                    Text(approveButtonTitle(requiresGlobalBiometric: requiresGlobalBiometric))
                }
            }
            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            .disabled(isBusy)

        case .none:
            EmptyView()
        }
    }

    private func approveButtonTitle(requiresGlobalBiometric: Bool) -> String {
        if actionSpec.showCountdownBar {
            return "立即放行"
        }
        if requiresGlobalBiometric {
            return biometricDescriptor.shortLabel
        }
        return "批准执行"
    }
}
