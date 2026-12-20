import AppKit
import SwiftUI

/// Modal sheet for creating a direct port forward:
/// - Local loopback (`127.0.0.1`)
/// - Direct LAN sharing (`0.0.0.0` — immediately exposes `http://<Mac LAN IP>:<port>` for teammates)
/// - Target-host relay (exposes source service directly onto any other managed host via `-R`)
struct PortForwardSheet: View {
    @ObservedObject var store: AppStore
    let draft: PortForwardDraft
    @Environment(\.dismiss) private var dismiss

    @State private var mode: PortForwardMode = .lanShared
    @State private var remoteTargetHost: String
    @State private var remotePortText: String
    @State private var exposedPortText: String
    @State private var targetHostId: String
    @State private var targetExposeLan: Bool = true
    @State private var submitting = false
    @State private var localError: String?

    private let lanIp: String

    init(store: AppStore, draft: PortForwardDraft) {
        self.store = store
        self.draft = draft
        self.lanIp = LocalNetworkHelper.primaryLanIPv4() ?? "127.0.0.1"
        _remoteTargetHost = State(initialValue: draft.remoteTargetHost)
        _remotePortText = State(initialValue: String(draft.remotePort))
        _exposedPortText = State(initialValue: String(draft.remotePort))
        let firstOther = store.hosts.first(where: { $0.id != draft.sourceHost.id })?.id ?? draft.sourceHost.id
        _targetHostId = State(initialValue: firstOther)
    }

    private var selectedTargetHost: Host? {
        store.hosts.first(where: { $0.id == targetHostId })
    }

    private var previewUrl: String {
        let port = exposedPortText.trimmingCharacters(in: .whitespacesAndNewlines)
        let p = port.isEmpty ? "8080" : port
        switch mode {
        case .localOnly:
            return "http://127.0.0.1:\(p)"
        case .lanShared:
            return "http://\(lanIp):\(p)"
        case .targetHost:
            let tgt = selectedTargetHost
            let addr = tgt.flatMap { store.snapshots[$0.id]?.active_endpoint?.address ?? $0.endpoints.first?.address } ?? "目标主机IP"
            return "http://\(targetExposeLan ? addr : "127.0.0.1"):\(p)"
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            // Header
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("端口映射与内网直达 · \(draft.serviceLabel)")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("无需额外鉴权或修改远端配置，主动把「\(draft.sourceHost.name)」的服务端口映射出来直接使用")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                Spacer()
                Button { dismiss() } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 28, height: 28)
                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1))
                }
                .buttonStyle(.plain)
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 16)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    // 1. Mode segmented picker
                    VStack(alignment: .leading, spacing: 6) {
                        Text("映射方式")
                            .font(.system(size: 12, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)

                        HStack(spacing: 6) {
                            ForEach(PortForwardMode.allCases) { m in
                                let selected = mode == m
                                Button(m.title) {
                                    mode = m
                                }
                                .buttonStyle(.plain)
                                .font(.system(size: 12, weight: selected ? .semibold : .regular))
                                .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 8)
                                .background(
                                    selected ? PorticoTheme.cardBg : Color.clear,
                                    in: RoundedRectangle(cornerRadius: 8, style: .continuous)
                                )
                                .overlay(
                                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                                        .strokeBorder(selected ? PorticoTheme.cardBorder : Color.clear, lineWidth: 1)
                                )
                            }
                        }
                        .padding(3)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                    }

                    // 2. Source service endpoint on sourceHost
                    HStack(spacing: 12) {
                        VStack(alignment: .leading, spacing: 5) {
                            Text("源服务地址（在「\(draft.sourceHost.name)」内部视角）")
                                .font(.system(size: 11.5, weight: .medium))
                                .foregroundStyle(PorticoTheme.textSecondary)
                            TextField("127.0.0.1 或容器内部 IP", text: $remoteTargetHost)
                                .porticoInputField()
                                .font(PorticoTheme.monoSmall)
                        }
                        .frame(maxWidth: .infinity)

                        VStack(alignment: .leading, spacing: 5) {
                            Text("源端口")
                                .font(.system(size: 11.5, weight: .medium))
                                .foregroundStyle(PorticoTheme.textSecondary)
                            TextField("3000", text: $remotePortText)
                                .porticoInputField()
                                .font(PorticoTheme.monoSmall)
                        }
                        .frame(width: 110)
                    }

                    // 3. Target host & exposed port
                    if mode == .targetHost {
                        VStack(alignment: .leading, spacing: 10) {
                            HStack(spacing: 12) {
                                VStack(alignment: .leading, spacing: 5) {
                                    Text("指定映射目标主机")
                                        .font(.system(size: 11.5, weight: .medium))
                                        .foregroundStyle(PorticoTheme.textSecondary)
                                    Picker("", selection: $targetHostId) {
                                        ForEach(store.hosts) { h in
                                            let addr = store.snapshots[h.id]?.active_endpoint?.address ?? h.endpoints.first?.address ?? ""
                                            Text("\(h.name) (\(addr))").tag(h.id)
                                        }
                                    }
                                    .labelsHidden()
                                    .frame(maxWidth: .infinity)
                                }

                                VStack(alignment: .leading, spacing: 5) {
                                    Text("目标暴露端口")
                                        .font(.system(size: 11.5, weight: .medium))
                                        .foregroundStyle(PorticoTheme.textSecondary)
                                    TextField("8080", text: $exposedPortText)
                                        .porticoInputField()
                                        .font(PorticoTheme.monoSmall)
                                }
                                .frame(width: 120)
                            }

                            Toggle("绑定目标主机 0.0.0.0（允许该主机所在内网 / 同事直接访问）", isOn: $targetExposeLan)
                                .font(.system(size: 12))
                                .foregroundStyle(PorticoTheme.textSecondary)

                            Text("提示：跨机反向暴露到 0.0.0.0 需目标主机 sshd 已开启 GatewayPorts（如未开启，将回落为仅目标主机本机 127.0.0.1 可访）。")
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                    } else {
                        HStack(spacing: 12) {
                            VStack(alignment: .leading, spacing: 5) {
                                Text(mode == .lanShared ? "本机内网监听端口（0.0.0.0）" : "本机监听端口（127.0.0.1）")
                                    .font(.system(size: 11.5, weight: .medium))
                                    .foregroundStyle(PorticoTheme.textSecondary)
                                TextField("3000", text: $exposedPortText)
                                    .porticoInputField()
                                    .font(PorticoTheme.monoSmall)
                            }
                            .frame(width: 210)

                            VStack(alignment: .leading, spacing: 5) {
                                Text("当前本机局域网 IP")
                                    .font(.system(size: 11.5, weight: .medium))
                                    .foregroundStyle(PorticoTheme.textSecondary)
                                Text(mode == .lanShared ? lanIp : "127.0.0.1（仅本机）")
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .frame(maxWidth: .infinity, minHeight: 34, alignment: .leading)
                                    .padding(.horizontal, 10)
                                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            }
                        }
                    }

                    // Live Access URL Preview Card
                    VStack(alignment: .leading, spacing: 5) {
                        Text("启动后的直接访问路径")
                            .font(.system(size: 11.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        HStack {
                            Text(previewUrl)
                                .font(.system(size: 13, weight: .semibold, design: .monospaced))
                                .foregroundStyle(PorticoTheme.gpuRingFill)
                                .textSelection(.enabled)
                            Spacer()
                            Text(mode == .lanShared ? "同局域网他人可直接访问" : (mode == .targetHost ? "通过目标主机直达" : "仅本机访问"))
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                    }
                    .padding(12)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))

                    if let localError {
                        Text(localError)
                            .font(.system(size: 12))
                            .foregroundStyle(PorticoTheme.danger)
                    }
                }
                .padding(22)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Spacer()
                Button("取消") { dismiss() }
                    .buttonStyle(TahoeSecondaryButtonStyle())

                Button(submitting ? "建立映射中…" : "立即启动映射") {
                    startForward()
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(submitting)
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 14)
            .background(PorticoTheme.subBg.opacity(0.65))
        }
        .frame(width: 560, height: 470)
        .background(PorticoTheme.modalBg)
    }

    private func startForward() {
        let rHost = remoteTargetHost.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !rHost.isEmpty else {
            localError = "请填写源服务地址（如 127.0.0.1 或容器内部 IP）"
            return
        }
        guard let rPort = UInt16(remotePortText.trimmingCharacters(in: .whitespacesAndNewlines)), rPort > 0 else {
            localError = "请输入有效的源端口号（1–65535）"
            return
        }
        guard let ePort = UInt16(exposedPortText.trimmingCharacters(in: .whitespacesAndNewlines)), ePort > 0 else {
            localError = "请输入有效的暴露端口号（1–65535）"
            return
        }

        localError = nil
        submitting = true
        Task {
            let err = await store.startPortForward(
                sourceHost: draft.sourceHost,
                targetHost: mode == .targetHost ? selectedTargetHost : nil,
                mode: mode,
                serviceLabel: draft.serviceLabel,
                remoteTargetHost: rHost,
                remotePort: rPort,
                exposedPort: ePort,
                bindAllInterfaces: mode == .lanShared || (mode == .targetHost && targetExposeLan)
            )
            submitting = false
            if let err {
                localError = err
            } else {
                dismiss()
            }
        }
    }
}

/// Compact live banner showing active SSH port forwards with 1-click open, copy URL, and stop controls.
struct ActivePortForwardsStrip: View {
    @ObservedObject var store: AppStore
    var filterHostId: String? = nil

    private var visibleForwards: [ManagedPortForward] {
        if let hid = filterHostId {
            return store.portForwards.filter { $0.sourceHost.id == hid || $0.targetHost?.id == hid }
        }
        return store.portForwards
    }

    var body: some View {
        if !visibleForwards.isEmpty {
            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Text("活跃端口映射（\(visibleForwards.count)）")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Spacer()
                }

                VStack(spacing: 6) {
                    ForEach(visibleForwards) { fwd in
                        ActiveForwardRow(store: store, forward: fwd)
                    }
                }
            }
        }
    }
}

private struct ActiveForwardRow: View {
    @ObservedObject var store: AppStore
    @ObservedObject var forward: ManagedPortForward

    var body: some View {
        HStack(spacing: 10) {
            Circle()
                .fill(stateColor)
                .frame(width: 7, height: 7)

            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 7) {
                    Text(forward.serviceLabel)
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)

                    Text(forward.mode.shortBadge)
                        .font(.system(size: 10, weight: .medium))
                        .foregroundStyle(forward.mode == .localOnly ? PorticoTheme.textSecondary : PorticoTheme.gpuRingFill)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 1.5)
                        .background(PorticoTheme.subBg, in: Capsule())

                    Text(forward.routeSummary)
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }

                if case .failed(let msg) = forward.state {
                    Text("隧道异常：\(msg)")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.danger)
                        .lineLimit(2)
                } else {
                    Text("访问路径：\(forward.accessUrl)")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.gpuRingFill)
                        .textSelection(.enabled)
                }
            }

            Spacer(minLength: 8)

            HStack(spacing: 6) {
                Button("复制链接") {
                    store.copyText(forward.accessUrl, toast: "已复制访问地址 \(forward.accessUrl)")
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                Button {
                    if let url = URL(string: forward.accessUrl) {
                        NSWorkspace.shared.open(url)
                    }
                } label: {
                    HStack(spacing: 3) {
                        Text("打开")
                        Image(systemName: "arrow.up.right").font(.system(size: 9.5))
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                Button("停止") {
                    store.stopPortForward(forward.id)
                }
                .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
            }
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 11, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }

    private var stateColor: Color {
        switch forward.state {
        case .running: return PorticoTheme.healthy
        case .starting: return PorticoTheme.warn
        case .failed: return PorticoTheme.danger
        }
    }
}
