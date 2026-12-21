import SwiftUI

/// Native macOS AI bridge approval dialog (L2 Controlled / L3 High-Risk) with Touch ID verification.
/// Intentionally stays lightweight and bridge-focused (no code diff viewer).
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
        return "\(idx + 1) / \(store.pendingApprovals.count)"
    }

    var body: some View {
        VStack(spacing: 0) {
            headerBar
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(alignment: .leading, spacing: 14) {
                targetHostCard

                if !record.host_cautions.isEmpty {
                    cautionsBanner
                }

                commandSummaryBlock
            }
            .padding(22)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
            actionFooter
        }
        .frame(width: 540)
        .background(PorticoTheme.modalBg)
    }

    private var headerBar: some View {
        HStack(spacing: 10) {
            HStack(spacing: 8) {
                Text(record.riskBadgeTitle)
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(record.isHighRisk ? PorticoTheme.danger : PorticoTheme.warn)
                    .padding(.horizontal, 8)
                    .padding(.vertical, 3)
                    .background(
                        record.isHighRisk ? PorticoTheme.dangerSoft : PorticoTheme.warnSoft,
                        in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                    )

                Text("AI 请求执行远程操作")
                    .font(.system(size: 15, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
            }

            Spacer()

            HStack(spacing: 8) {
                if let pos = queuePositionText {
                    Text("队列 \(pos)")
                        .font(.system(size: 11, weight: .medium, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .padding(.horizontal, 7)
                        .padding(.vertical, 2)
                        .background(PorticoTheme.subBg, in: Capsule())
                }

                Text("来源：\(record.sourceDisplayName)")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
        }
        .padding(.horizontal, 22)
        .padding(.vertical, 15)
        .background(
            (record.isHighRisk ? PorticoTheme.dangerSoft : PorticoTheme.warnSoft).opacity(0.42)
        )
    }

    private var targetHostCard: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 3) {
                Text("目标设备")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
                HStack(spacing: 6) {
                    Text(record.host_name)
                        .font(.system(size: 14, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    if let hw = matchedHost?.profile.hardware, !hw.isEmpty {
                        Text(hw)
                            .font(.system(size: 11.5))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                }
            }

            Spacer()

            if let ep = matchedHost?.endpoints.first {
                Text("\(ep.label) · \(ep.address)")
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .padding(.horizontal, 10)
                    .padding(.vertical, 5)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            }
        }
        .padding(14)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 11, style: .continuous)
                .strokeBorder(PorticoTheme.divider, lineWidth: 1)
        )
    }

    private var cautionsBanner: some View {
        VStack(alignment: .leading, spacing: 6) {
            ForEach(record.host_cautions, id: \.self) { caution in
                HStack(alignment: .top, spacing: 8) {
                    Image(systemName: "shield.lefthalf.filled")
                        .font(.system(size: 12))
                        .padding(.top, 1)
                    Text(caution)
                        .font(.system(size: 12))
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .foregroundStyle(PorticoTheme.warn)
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
    }

    private var needsInteractivePassword: Bool {
        let lower = record.command.lowercased()
        return lower.contains("sudo ") || lower.hasPrefix("sudo") || lower.contains("passwd") || lower.contains("su ")
    }

    private var commandSummaryBlock: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text("触发原因：\(record.reason)")
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)
                .fixedSize(horizontal: false, vertical: true)

            ScrollView {
                Text(record.command)
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
            }
            .frame(minHeight: 42, maxHeight: 110)
            .padding(12)
            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
            )

            if needsInteractivePassword {
                HStack(spacing: 6) {
                    Image(systemName: "lock.shield")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.healthy)
                    Text("含 sudo / 密码交互：建议点「终端亲自执行」，直接打开你的 SSH 终端输密码运行（密码绝不经过 AI）。")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .padding(.top, 2)
            }
        }
    }

    private var actionFooter: some View {
        HStack(spacing: 10) {
            Button("拒绝") {
                Task { await store.decideApproval(record, approve: false) }
            }
            .buttonStyle(TahoeSecondaryButtonStyle())
            .disabled(store.isDecidingApproval)

            Button("稍后") {
                store.dismissActiveApprovalTemporarily()
            }
            .buttonStyle(TahoeSecondaryButtonStyle())
            .disabled(store.isDecidingApproval)

            Spacer()

            HStack(spacing: 8) {
                if needsInteractivePassword && matchedHost != nil {
                    Button {
                        Task { await store.decideApproval(record, approve: true) }
                    } label: {
                        HStack(spacing: 5) {
                            if requiresBiometric {
                                Image(systemName: biometricUI.icon)
                                    .font(.system(size: 11.5, weight: .medium))
                            }
                            Text("仅允许 AI")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                    .disabled(store.isDecidingApproval)

                    Button {
                        Task { await store.takeOverApprovalInTerminal(record) }
                    } label: {
                        HStack(spacing: 6) {
                            if store.isDecidingApproval {
                                ProgressView().controlSize(.small)
                            } else {
                                Image(systemName: "terminal")
                                    .font(.system(size: 12))
                            }
                            Text("终端亲自执行")
                        }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle())
                    .help("打开你的 SSH 终端并直接运行该命令，方便输入 sudo 密码（密码不经过 AI）")
                    .disabled(store.isDecidingApproval)
                } else {
                    if matchedHost != nil {
                        Button {
                            Task { await store.takeOverApprovalInTerminal(record) }
                        } label: {
                            HStack(spacing: 5) {
                                Image(systemName: "terminal")
                                    .font(.system(size: 11.5))
                                Text("终端亲自执行")
                            }
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle())
                        .help("拒绝 AI 执行，改为打开你的 SSH 终端亲自运行该命令")
                        .disabled(store.isDecidingApproval)
                    }

                    Button {
                        Task { await store.decideApproval(record, approve: true) }
                    } label: {
                        HStack(spacing: 6) {
                            if store.isDecidingApproval {
                                ProgressView()
                                    .controlSize(.small)
                            } else if requiresBiometric {
                                Image(systemName: biometricUI.icon)
                                    .font(.system(size: 12.5, weight: .medium))
                            }
                            Text(requiresBiometric ? biometricUI.shortLabel : "允许执行")
                        }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle())
                    .disabled(store.isDecidingApproval)
                }
            }
        }
        .padding(.horizontal, 22)
        .padding(.vertical, 15)
    }
}
