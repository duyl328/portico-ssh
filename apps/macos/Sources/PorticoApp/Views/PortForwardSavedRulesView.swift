import AppKit
import SwiftUI

/// Dedicated SOCKS5 (`-D`) configuration card and daemon-persisted rule list
/// collaborator for `PortForwardSheet` (keeps `PortForwardSheet.swift` compact).
struct Socks5DynamicConfigCard: View {
    let hostName: String
    let lanIp: String
    @Binding var localPortText: String
    @Binding var bindLan: Bool
    @Binding var labelText: String
    @Binding var savePersistent: Bool
    @Binding var autoStart: Bool

    private var previewBind: String {
        bindLan ? lanIp : "127.0.0.1"
    }

    private var previewPort: String {
        let trimmed = localPortText.trimmingCharacters(in: .whitespaces)
        return trimmed.isEmpty ? "1080" : trimmed
    }

    private var proxyUrl: String {
        "socks5h://\(previewBind):\(previewPort)"
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 8) {
                Image(systemName: "network.badge.shield.half.filled")
                    .font(.system(size: 13))
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                Text("动态 SOCKS5 代理（SSH -D）")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                Text("支持远端 DNS 解析 (socks5h)")
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }

            HStack(spacing: 12) {
                VStack(alignment: .leading, spacing: 4) {
                    Text("本地监听端口")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextField("1080", text: $localPortText)
                        .textFieldStyle(.plain)
                        .font(PorticoTheme.monoSmall)
                        .padding(.horizontal, 10)
                        .padding(.vertical, 6)
                        .frame(width: 110)
                        .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                }

                VStack(alignment: .leading, spacing: 4) {
                    Text("备注名称（可选）")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextField("\(hostName) · SOCKS5 代理", text: $labelText)
                        .textFieldStyle(.plain)
                        .font(.system(size: 12))
                        .padding(.horizontal, 10)
                        .padding(.vertical, 6)
                        .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                }
            }

            HStack(spacing: 16) {
                Toggle("允许局域网设备接入 (0.0.0.0)", isOn: $bindLan)
                    .toggleStyle(.checkbox)
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)

                Toggle("保存为持久规则", isOn: $savePersistent)
                    .toggleStyle(.checkbox)
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)

                if savePersistent {
                    Toggle("启动/唤醒自动恢复", isOn: $autoStart)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
            }

            HStack(spacing: 8) {
                Text("代理地址：\(proxyUrl)")
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                    .textSelection(.enabled)
                Spacer()
                Text("export ALL_PROXY=\(proxyUrl)")
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .lineLimit(1)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 7)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        }
        .padding(14)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 11, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }
}

/// Lists daemon-persisted (`tunnels.json`) port-forwarding rules (`-L`, `-R`, `-D`) with
/// one-click Start / Stop / Auto-Start / Copy / Delete controls.
struct SavedPortForwardRulesSection: View {
    @ObservedObject var store: AppStore
    var filterHostId: String? = nil

    private var visibleRules: [PortForwardRuleStatusModel] {
        if let hid = filterHostId {
            return store.savedPortForwardRules.filter { $0.rule.host_id == hid }
        }
        return store.savedPortForwardRules
    }

    var body: some View {
        if !visibleRules.isEmpty {
            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Text("已保存的持久转发规则（\(visibleRules.count)）")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Spacer()
                    Text("重启 Portico / 休眠唤醒后保留")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }

                VStack(spacing: 6) {
                    ForEach(visibleRules) { item in
                        HStack(spacing: 10) {
                            Circle()
                                .fill(item.active ? PorticoTheme.healthy : PorticoTheme.textTertiary.opacity(0.45))
                                .frame(width: 7, height: 7)

                            VStack(alignment: .leading, spacing: 2) {
                                HStack(spacing: 6) {
                                    Text(item.rule.label)
                                        .font(.system(size: 12.5, weight: .medium))
                                        .foregroundStyle(PorticoTheme.textPrimary)
                                    Text(item.rule.kindFlag)
                                        .font(.system(size: 10, weight: .semibold, design: .monospaced))
                                        .padding(.horizontal, 6)
                                        .padding(.vertical, 1.5)
                                        .background(PorticoTheme.subBg, in: Capsule())
                                        .foregroundStyle(PorticoTheme.gpuRingFill)
                                    if item.rule.auto_start {
                                        Text("自动恢复")
                                            .font(.system(size: 10))
                                            .foregroundStyle(PorticoTheme.textTertiary)
                                    }
                                }
                                Text(item.rule.routeDescription)
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textTertiary)
                                    .lineLimit(1)
                                if let err = item.last_error, !err.isEmpty {
                                    Text(err)
                                        .font(.system(size: 10.5))
                                        .foregroundStyle(PorticoTheme.danger)
                                        .lineLimit(1)
                                }
                            }

                            Spacer(minLength: 8)

                            HStack(spacing: 6) {
                                Button(item.rule.kind == "dynamic_socks5" ? "复制 Proxy" : "复制地址") {
                                    let text = item.rule.kind == "dynamic_socks5"
                                        ? "export ALL_PROXY=\(item.access_url)"
                                        : item.access_url
                                    store.copyText(text, toast: "已复制 \(text)")
                                }
                                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                                Button(item.active ? "停止" : "启动") {
                                    Task {
                                        if item.active {
                                            await store.stopSavedPortForwardRule(item.rule.id)
                                        } else {
                                            await store.startSavedPortForwardRule(item.rule.id)
                                        }
                                    }
                                }
                                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                                Button {
                                    Task { await store.removeSavedPortForwardRule(item.rule.id) }
                                } label: {
                                    Image(systemName: "trash")
                                        .font(.system(size: 11))
                                }
                                .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                                .help("删除持久规则")
                            }
                        }
                        .padding(.horizontal, 12)
                        .padding(.vertical, 9)
                        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 10, style: .continuous)
                                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                        )
                    }
                }
            }
        }
    }
}
