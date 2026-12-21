import SwiftUI

/// Compact, non-intrusive floating approval card for AI remote operations.
/// Click-to-approve by default (optional Touch ID in Settings); Agent waits and continues automatically.
struct AiApprovalSheet: View {
    @ObservedObject var store: AppStore
    let record: AiApprovalRecord

    private var matchedHost: Host? {
        store.hostMatchingApproval(record)
    }

    private var requiresBiometric: Bool {
        store.aiApprovalBiometricPolicy.requiresBiometric(forRisk: record.risk)
    }

    private var biometricUI: (icon: String, shortLabel: String) {
        LocalDeviceKeyStore.biometricDescriptor()
    }

    private var queuePositionText: String? {
        guard store.pendingApprovals.count > 1,
              let idx = store.pendingApprovals.firstIndex(where: { $0.id == record.id })
        else {
            return nil
        }
        return "\(idx + 1)/\(store.pendingApprovals.count)"
    }

    private var needsInteractivePassword: Bool {
        let lower = record.command.lowercased()
        return lower.contains("sudo ") || lower.hasPrefix("sudo") || lower.contains("passwd") || lower.contains("su ")
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            // Compact Top Header: risk pill + host + source + close
            HStack(spacing: 7) {
                Text(record.riskBadgeTitle)
                    .font(.system(size: 10.5, weight: .semibold))
                    .foregroundStyle(record.isHighRisk ? PorticoTheme.danger : PorticoTheme.warn)
                    .padding(.horizontal, 7)
                    .padding(.vertical, 2.5)
                    .background(
                        record.isHighRisk ? PorticoTheme.dangerSoft : PorticoTheme.warnSoft,
                        in: RoundedRectangle(cornerRadius: 5, style: .continuous)
                    )

                Text(record.host_name)
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(1)

                if let ep = matchedHost?.endpoints.first {
                    Text(ep.address)
                        .font(.system(size: 10.5, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }

                Spacer(minLength: 4)

                if let pos = queuePositionText {
                    Text(pos)
                        .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(PorticoTheme.subBg, in: Capsule())
                }

                Text(record.sourceDisplayName)
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(1)

                Button {
                    store.dismissActiveApprovalTemporarily()
                } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .frame(width: 22, height: 22)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help("暂时收起")
            }

            // Compact Command Box
            ScrollView {
                Text(record.command)
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
            }
            .frame(minHeight: 34, maxHeight: 84)
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
            )

            // Concise caution / reason / sudo hint
            if let caution = record.host_cautions.first, !caution.isEmpty {
                HStack(spacing: 5) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .font(.system(size: 10.5))
                    Text(caution)
                        .font(.system(size: 11))
                        .lineLimit(2)
                }
                .foregroundStyle(PorticoTheme.warn)
            } else if needsInteractivePassword {
                HStack(spacing: 5) {
                    Image(systemName: "terminal")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.healthy)
                    Text("含 sudo / 密码：可点「终端执行」亲自输密码运行")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
            } else if !record.reason.isEmpty {
                Text(record.reason)
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(1)
            }

            // Compact Action Row (1-click approve, Agent auto-continues)
            HStack(spacing: 7) {
                Button("拒绝") {
                    Task { await store.decideApproval(record, approve: false) }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(store.isDecidingApproval)

                Spacer()

                if matchedHost != nil {
                    Button {
                        Task { await store.takeOverApprovalInTerminal(record) }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "terminal")
                                .font(.system(size: 10.5))
                            Text("终端执行")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .help("拒绝 AI 执行，直接打开 SSH 终端亲自运行（密码不经过 AI）")
                    .disabled(store.isDecidingApproval)
                }

                Button {
                    Task { await store.decideApproval(record, approve: true) }
                } label: {
                    HStack(spacing: 5) {
                        if store.isDecidingApproval {
                            ProgressView().controlSize(.small)
                        } else if requiresBiometric {
                            Image(systemName: biometricUI.icon)
                                .font(.system(size: 11, weight: .medium))
                        }
                        Text(requiresBiometric ? biometricUI.shortLabel : "批准执行")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                .disabled(store.isDecidingApproval)
            }
        }
        .padding(14)
        .frame(width: 416)
        .background(PorticoTheme.modalBg, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 14, style: .continuous)
                .strokeBorder(
                    record.isHighRisk ? PorticoTheme.danger.opacity(0.38) : PorticoTheme.cardBorder,
                    lineWidth: 1
                )
        )
    }
}
