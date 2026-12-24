import SwiftUI

/// Collapsible provenance strip showing what this AI session executed right before the
/// current approval prompt (e.g. `上传 gitea-runner → 写入 config.yaml → 写入 plist`).
struct ApprovalContextSummaryStrip: View {
    let steps: [ApprovalContextStepModel]
    var onLayoutChanged: (() -> Void)? = nil

    @State private var isExpanded = false

    private var collapsedChainText: String {
        steps.map(\.summary).joined(separator: " → ")
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            Button {
                withAnimation(.easeInOut(duration: 0.15)) {
                    isExpanded.toggle()
                }
                onLayoutChanged?()
            } label: {
                HStack(spacing: 5) {
                    Image(systemName: "clock.arrow.circlepath")
                        .font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)

                    Text("此前 \(steps.count) 步")
                        .font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .fixedSize()

                    if !isExpanded {
                        Text(collapsedChainText)
                            .font(.system(size: 10.5))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .lineLimit(1)
                            .truncationMode(.tail)
                    }

                    Spacer(minLength: 4)

                    Image(systemName: isExpanded ? "chevron.up" : "chevron.down")
                        .font(.system(size: 8.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)

            if isExpanded {
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(steps) { step in
                        HStack(alignment: .top, spacing: 6) {
                            Text(step.shortTimeLabel)
                                .font(.system(size: 9.5, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .frame(width: 48, alignment: .leading)

                            Text(step.actionBadgeLabel)
                                .font(.system(size: 9.5, weight: .medium))
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .padding(.horizontal, 5)
                                .padding(.vertical, 1)
                                .background(PorticoTheme.modalBg, in: RoundedRectangle(cornerRadius: 4, style: .continuous))
                                .fixedSize()

                            Text(step.summary)
                                .font(.system(size: 10.5))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .fixedSize(horizontal: false, vertical: true)

                            Spacer(minLength: 0)
                        }
                    }
                }
                .padding(.top, 2)
            }
        }
        .padding(.horizontal, 9)
        .padding(.vertical, 6)
        .background(PorticoTheme.subBg.opacity(0.75), in: RoundedRectangle(cornerRadius: 7, style: .continuous))
    }
}
