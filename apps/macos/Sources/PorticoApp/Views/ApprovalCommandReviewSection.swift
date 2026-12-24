import SwiftUI

/// Readable, non-clipping command review box for the floating approval HUD:
/// - Always wraps vertically (never horizontal single-line truncation)
/// - Surfaces deterministic Chinese impact chips (`改权限 · chmod`, `后台服务 · launchctl`, ...)
/// - Automatically splits chained `&&` / `;` commands into numbered steps with high-risk step highlighting
/// - Supports toggling between Step View / Raw Command and expanding long commands in place.
struct ApprovalCommandReviewSection: View {
    let command: String
    let analysis: ApprovalCommandAnalysis
    var onLayoutChanged: (() -> Void)? = nil

    enum DisplayMode: Equatable {
        case steps
        case raw
    }

    @State private var displayMode: DisplayMode = .steps
    @State private var isExpanded: Bool = false

    private var effectiveMode: DisplayMode {
        analysis.isMultiStep ? displayMode : .raw
    }

    private var maxBoxHeight: CGFloat {
        if isExpanded {
            return 320
        }
        return analysis.isMultiStep ? 168 : 124
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if !analysis.impacts.isEmpty {
                impactChipsRow
            }

            if analysis.isMultiStep || analysis.isLongCommand {
                toolbarRow
            }

            commandContentBox
        }
        .onChange(of: command) { _, _ in
            displayMode = .steps
            isExpanded = false
        }
    }

    // MARK: - Impact Summary Chips

    private var impactChipsRow: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 5) {
                ForEach(analysis.impacts) { impact in
                    HStack(spacing: 3.5) {
                        Circle()
                            .fill(impactDotColor(impact.severity))
                            .frame(width: 5, height: 5)
                        Text(impact.label)
                            .font(.system(size: 10, weight: .semibold))
                        Text(impact.keyword)
                            .font(.system(size: 9.5, weight: .medium, design: .monospaced))
                            .opacity(0.85)
                    }
                    .foregroundStyle(impactTextColor(impact.severity))
                    .padding(.horizontal, 6.5)
                    .padding(.vertical, 2.5)
                    .background(impactBgColor(impact.severity), in: Capsule())
                }
            }
        }
    }

    private func impactDotColor(_ severity: ApprovalCommandImpact.Severity) -> Color {
        switch severity {
        case .high: return PorticoTheme.danger
        case .medium: return PorticoTheme.warn
        case .info: return PorticoTheme.textSecondary
        }
    }

    private func impactTextColor(_ severity: ApprovalCommandImpact.Severity) -> Color {
        switch severity {
        case .high: return PorticoTheme.danger
        case .medium: return PorticoTheme.warn
        case .info: return PorticoTheme.textSecondary
        }
    }

    private func impactBgColor(_ severity: ApprovalCommandImpact.Severity) -> Color {
        switch severity {
        case .high: return PorticoTheme.dangerSoft
        case .medium: return PorticoTheme.warnSoft
        case .info: return PorticoTheme.subBg
        }
    }

    // MARK: - Mode / Expand Toolbar

    private var toolbarRow: some View {
        HStack(spacing: 6) {
            if analysis.isMultiStep {
                HStack(spacing: 2) {
                    modeButton(title: "步骤拆解 (\(analysis.steps.count))", mode: .steps)
                    modeButton(title: "完整原文", mode: .raw)
                }
                .padding(2)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
            } else {
                Text("完整指令")
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
            }

            Spacer(minLength: 4)

            if analysis.isLongCommand {
                Button {
                    withAnimation(.easeInOut(duration: 0.16)) {
                        isExpanded.toggle()
                    }
                    onLayoutChanged?()
                } label: {
                    HStack(spacing: 3) {
                        Image(systemName: isExpanded ? "chevron.up" : "chevron.down")
                            .font(.system(size: 8.5, weight: .semibold))
                        Text(isExpanded ? "收起" : "展开全部")
                            .font(.system(size: 10.5, weight: .medium))
                    }
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                    .padding(.horizontal, 6.5)
                    .padding(.vertical, 2.5)
                    .background(PorticoTheme.gpuRingFill.opacity(0.1), in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                }
                .buttonStyle(.plain)
            }
        }
    }

    private func modeButton(title: String, mode: DisplayMode) -> some View {
        let active = effectiveMode == mode
        return Button {
            guard displayMode != mode else { return }
            withAnimation(.easeInOut(duration: 0.14)) {
                displayMode = mode
            }
            onLayoutChanged?()
        } label: {
            Text(title)
                .font(.system(size: 10, weight: active ? .semibold : .medium))
                .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                .padding(.horizontal, 7)
                .padding(.vertical, 2.5)
                .background(
                    active ? PorticoTheme.modalBg : Color.clear,
                    in: RoundedRectangle(cornerRadius: 4.5, style: .continuous)
                )
        }
        .buttonStyle(.plain)
    }

    // MARK: - Command Content Box

    private var commandContentBox: some View {
        ZStack(alignment: .topTrailing) {
            ScrollView(.vertical, showsIndicators: true) {
                Group {
                    if effectiveMode == .steps {
                        stepBreakdownList
                    } else {
                        rawWrappedCommand
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.trailing, 24)
            }
            .frame(minHeight: 40, maxHeight: maxBoxHeight)
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
            )

            InlineCopyButton(text: command, helpText: "复制完整命令")
                .padding(.top, 4)
                .padding(.trailing, 4)
        }
    }

    private var rawWrappedCommand: some View {
        Text(command)
            .font(PorticoTheme.monoSmall)
            .foregroundStyle(PorticoTheme.textPrimary)
            .fixedSize(horizontal: false, vertical: true)
            .frame(maxWidth: .infinity, alignment: .leading)
            .textSelection(.enabled)
    }

    private var stepBreakdownList: some View {
        VStack(alignment: .leading, spacing: 5) {
            ForEach(analysis.steps) { step in
                HStack(alignment: .top, spacing: 6) {
                    Text("\(step.id)")
                        .font(.system(size: 9.5, weight: .bold, design: .monospaced))
                        .foregroundStyle(step.isRiskTrigger ? PorticoTheme.danger : PorticoTheme.textTertiary)
                        .frame(width: 16, height: 16)
                        .background(
                            step.isRiskTrigger ? PorticoTheme.dangerSoft : PorticoTheme.subBg,
                            in: RoundedRectangle(cornerRadius: 4, style: .continuous)
                        )
                        .padding(.top, 1)

                    VStack(alignment: .leading, spacing: 3) {
                        if step.isRiskTrigger || step.connector != nil {
                            HStack(spacing: 4) {
                                if let conn = step.connector, conn != "↵" {
                                    Text(conn)
                                        .font(.system(size: 9, weight: .semibold, design: .monospaced))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                }
                                if step.isRiskTrigger {
                                    Text(step.triggerKeyword.map { "高危命中 · \($0)" } ?? "高危命中")
                                        .font(.system(size: 9.5, weight: .semibold))
                                        .foregroundStyle(PorticoTheme.danger)
                                        .padding(.horizontal, 5)
                                        .padding(.vertical, 1)
                                        .background(PorticoTheme.dangerSoft, in: Capsule())
                                }
                            }
                        }

                        Text(step.command)
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(step.isRiskTrigger ? PorticoTheme.textPrimary : PorticoTheme.textPrimary.opacity(0.92))
                            .fixedSize(horizontal: false, vertical: true)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .textSelection(.enabled)
                    }
                }
                .padding(.horizontal, 6)
                .padding(.vertical, 4)
                .background(
                    step.isRiskTrigger ? PorticoTheme.dangerSoft.opacity(0.45) : Color.clear,
                    in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                )
                .overlay(
                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                        .strokeBorder(
                            step.isRiskTrigger ? PorticoTheme.danger.opacity(0.35) : Color.clear,
                            lineWidth: 0.75
                        )
                )
            }
        }
    }
}
