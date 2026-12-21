import AppKit
import SwiftUI

private struct CustomPortRule: Identifiable, Equatable {
    let id = UUID()
    var remoteHost: String
    var remotePortText: String
    var exposedPortText: String
    var label: String
}

/// Interactive multi-port discovery & forwarding workbench for a host:
/// - Automatically scans all live listening TCP services & Docker ports on `sourceHost`
/// - Lets users multi-select 1 or more running services, customize each mapped port, and detect local conflicts
/// - Supports adding arbitrary custom manual port rules in the same batch
/// - Supports 3 destinations: Local (`127.0.0.1`), Direct LAN Sharing (`0.0.0.0`), and Cross-Host Relay
struct PortForwardSheet: View {
    @ObservedObject var store: AppStore
    let draft: PortForwardDraft
    @Environment(\.dismiss) private var dismiss

    @State private var mode: PortForwardMode = .lanShared
    @State private var targetHostId: String
    @State private var targetExposeLan: Bool = true

    // Live remote listening ports discovered via `host.listening_ports`
    @State private var discoveredPorts: [ListeningPortModel] = []
    @State private var isScanning = false
    @State private var scanError: String?
    @State private var searchText = ""
    @State private var showSystemPorts = false

    // Multi-selection & per-port custom mapped port overrides
    @State private var selectedRemotePorts: Set<UInt16> = []
    @State private var mappedPortTextByRemote: [UInt16: String] = [:]
    @State private var occupiedLocalPorts: Set<UInt16> = []

    // Optional manual custom port rules (for not-yet-started services or Docker internal bridge IPs)
    @State private var customRules: [CustomPortRule] = []

    // Dynamic SOCKS5 (-D) & persistence controls
    @State private var socksLocalPortText = "1080"
    @State private var socksBindLan = false
    @State private var socksLabelText = ""
    @State private var saveAsPersistentRule = true
    @State private var persistentAutoStart = true

    @State private var submitting = false
    @State private var localError: String?

    private let lanIp: String

    init(store: AppStore, draft: PortForwardDraft) {
        self.store = store
        self.draft = draft
        self.lanIp = LocalNetworkHelper.primaryLanIPv4() ?? "127.0.0.1"
        let firstOther = store.hosts.first(where: { $0.id != draft.sourceHost.id })?.id ?? draft.sourceHost.id
        _targetHostId = State(initialValue: firstOther)

        // If opened from a specific Docker container port button, pre-select it cleanly
        if let port = draft.remotePort {
            if draft.remoteTargetHost == "127.0.0.1" || draft.remoteTargetHost == "localhost" {
                _selectedRemotePorts = State(initialValue: [port])
                _mappedPortTextByRemote = State(initialValue: [port: String(port)])
            } else {
                // Container internal bridge IP (e.g. 172.17.x.x): place directly in custom rule row
                _customRules = State(initialValue: [
                    CustomPortRule(
                        remoteHost: draft.remoteTargetHost,
                        remotePortText: String(port),
                        exposedPortText: String(port),
                        label: draft.serviceLabel
                    )
                ])
            }
        }
    }

    private var selectedTargetHost: Host? {
        store.hosts.first(where: { $0.id == targetHostId })
    }

    private var activeForwardsForHost: [ManagedPortForward] {
        store.portForwards.filter { $0.sourceHost.id == draft.sourceHost.id }
    }

    private var visibleDiscoveredPorts: [ListeningPortModel] {
        let q = searchText.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return discoveredPorts.filter { item in
            if !showSystemPorts && item.isSystemPort && !selectedRemotePorts.contains(item.port) {
                return false
            }
            if q.isEmpty { return true }
            return String(item.port).contains(q)
                || item.primaryLabel.lowercased().contains(q)
                || (item.process_name?.lowercased().contains(q) ?? false)
                || (item.container_name?.lowercased().contains(q) ?? false)
                || (item.service_hint?.lowercased().contains(q) ?? false)
                || item.bind_address.lowercased().contains(q)
        }
    }

    private var hiddenSystemPortCount: Int {
        discoveredPorts.filter { $0.isSystemPort }.count
    }

    private var destinationAccessHost: String {
        switch mode {
        case .localOnly:
            return "127.0.0.1"
        case .lanShared:
            return lanIp
        case .targetHost:
            let tgt = selectedTargetHost
            let addr = tgt.flatMap { store.snapshots[$0.id]?.active_endpoint?.address ?? $0.endpoints.first?.address } ?? "目标主机"
            return targetExposeLan ? addr : "127.0.0.1"
        case .dynamicSocks5:
            return socksBindLan ? lanIp : "127.0.0.1"
        }
    }

    private var validCustomRuleCount: Int {
        customRules.filter {
            UInt16($0.remotePortText.trimmingCharacters(in: .whitespaces)) != nil
                && UInt16($0.exposedPortText.trimmingCharacters(in: .whitespaces)) != nil
        }.count
    }

    private var totalSelectedCount: Int {
        if mode == .dynamicSocks5 {
            return UInt16(socksLocalPortText.trimmingCharacters(in: .whitespaces)) != nil ? 1 : 0
        }
        return selectedRemotePorts.count + validCustomRuleCount
    }

    var body: some View {
        VStack(spacing: 0) {
            headerBar
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    destinationPickerSection
                    if !activeForwardsForHost.isEmpty {
                        ActivePortForwardsStrip(store: store, filterHostId: draft.sourceHost.id)
                    }
                    SavedPortForwardRulesSection(store: store, filterHostId: draft.sourceHost.id)
                    if mode == .dynamicSocks5 {
                        Socks5DynamicConfigCard(
                            hostName: draft.sourceHost.name,
                            lanIp: lanIp,
                            localPortText: $socksLocalPortText,
                            bindLan: $socksBindLan,
                            labelText: $socksLabelText,
                            savePersistent: $saveAsPersistentRule,
                            autoStart: $persistentAutoStart
                        )
                    } else {
                        discoveredPortsSection
                        customRulesSection
                    }

                    if let localError {
                        HStack(spacing: 7) {
                            Image(systemName: "exclamationmark.triangle.fill")
                                .font(.system(size: 12))
                                .foregroundStyle(PorticoTheme.danger)
                            Text(localError)
                                .font(.system(size: 12))
                                .foregroundStyle(PorticoTheme.danger)
                                .textSelection(.enabled)
                        }
                        .padding(11)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                    }
                }
                .padding(.horizontal, 22)
                .padding(.vertical, 16)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
            footerBar
        }
        .frame(width: 680, height: 610)
        .background(PorticoTheme.modalBg)
        .task {
            await store.refreshSavedPortForwardRules()
            await scanRemotePorts()
        }
    }

    // MARK: - Header
    private var headerBar: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 8) {
                    Text("端口服务与映射 · \(draft.sourceHost.name)")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    if isScanning {
                        ProgressView().controlSize(.small)
                    }
                }
                Text("自动探测「\(draft.sourceHost.name)」正在监听的服务端口，可勾选一个或多个端口一键映射出来直接访问")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
            Spacer()

            Button {
                Task { await scanRemotePorts() }
            } label: {
                HStack(spacing: 4) {
                    Image(systemName: "arrow.clockwise")
                        .font(.system(size: 11))
                    Text(isScanning ? "扫描中" : "重新扫描")
                }
            }
            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            .disabled(isScanning)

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
        .padding(.vertical, 14)
    }

    // MARK: - Destination Selector
    private var destinationPickerSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("映射目标")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                Text(destinationHintText)
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.gpuRingFill)
            }

            HStack(spacing: 6) {
                ForEach(PortForwardMode.allCases) { m in
                    let selected = mode == m
                    Button {
                        mode = m
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: modeIcon(m))
                                .font(.system(size: 11))
                            Text(modeButtonTitle(m))
                                .font(.system(size: 12, weight: selected ? .semibold : .regular))
                        }
                        .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 7.5)
                        .background(
                            selected ? PorticoTheme.cardBg : Color.clear,
                            in: RoundedRectangle(cornerRadius: 8, style: .continuous)
                        )
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(selected ? PorticoTheme.cardBorder : Color.clear, lineWidth: 1)
                        )
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(3)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))

            if mode == .targetHost {
                HStack(spacing: 12) {
                    Text("出口主机")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Picker("", selection: $targetHostId) {
                        ForEach(store.hosts) { h in
                            let suffix = h.id == draft.sourceHost.id ? "（同机）" : ""
                            Text("\(h.name)\(suffix)").tag(h.id)
                        }
                    }
                    .labelsHidden()
                    .frame(width: 190)

                    Spacer()

                    Toggle("对外开放 0.0.0.0（同网段可访问）", isOn: $targetExposeLan)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 8)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
            }
        }
    }

    private func modeIcon(_ m: PortForwardMode) -> String {
        switch m {
        case .localOnly: return "laptopcomputer"
        case .lanShared: return "wifi"
        case .targetHost: return "arrow.triangle.branch"
        case .dynamicSocks5: return "network.badge.shield.half.filled"
        }
    }

    private func modeButtonTitle(_ m: PortForwardMode) -> String {
        switch m {
        case .localOnly: return "仅本机 (-L)"
        case .lanShared: return "局域网共享"
        case .targetHost: return "映射到主机 (-R)"
        case .dynamicSocks5: return "SOCKS5 (-D)"
        }
    }

    private var destinationHintText: String {
        switch mode {
        case .localOnly: return "仅当前 Mac 访问 → 127.0.0.1:<端口>"
        case .lanShared: return "局域网同事可直连 → http://\(lanIp):<端口>"
        case .targetHost: return "中转暴露至 \(selectedTargetHost?.name ?? "目标主机") → \(destinationAccessHost):<端口>"
        case .dynamicSocks5: return "SOCKS5 动态代理 → socks5h://\(destinationAccessHost):\(socksLocalPortText)"
        }
    }

    // MARK: - Live Discovered Listening Ports
    private var discoveredPortsSection: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Text("「\(draft.sourceHost.name)」正在监听的服务端口")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)

                if !discoveredPorts.isEmpty {
                    Text("\(visibleDiscoveredPorts.count) 个")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .padding(.horizontal, 7)
                        .padding(.vertical, 2)
                        .background(PorticoTheme.subBg, in: Capsule())
                }

                Spacer()

                if hiddenSystemPortCount > 0 {
                    Toggle("显示系统端口 (\(hiddenSystemPortCount))", isOn: $showSystemPorts)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }

                // Compact live filter
                HStack(spacing: 5) {
                    Image(systemName: "magnifyingglass")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    TextField("筛选端口 / 服务", text: $searchText)
                        .textFieldStyle(.plain)
                        .font(.system(size: 11.5))
                        .frame(width: 120)
                    if !searchText.isEmpty {
                        Button { searchText = "" } label: {
                            Image(systemName: "xmark.circle.fill")
                                .font(.system(size: 10.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                        .buttonStyle(.plain)
                    }
                }
                .padding(.horizontal, 8)
                .padding(.vertical, 4.5)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                        .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
                )
            }

            if isScanning && discoveredPorts.isEmpty {
                HStack(spacing: 10) {
                    ProgressView().controlSize(.small)
                    Text("正在通过 SSH 实时探测「\(draft.sourceHost.name)」正在监听的端口与容器服务…")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(16)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
            } else if let scanError, discoveredPorts.isEmpty {
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle")
                        .foregroundStyle(PorticoTheme.warn)
                    Text("自动探测端口失败（\(scanError)），你可以点右上角重试或在下方手动添加端口。")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(14)
                .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
            } else if visibleDiscoveredPorts.isEmpty {
                HStack(spacing: 8) {
                    Image(systemName: "network.slash")
                        .foregroundStyle(PorticoTheme.textTertiary)
                    Text(
                        discoveredPorts.isEmpty
                            ? "未检测到正在监听的业务端口，可在下方点击「+ 添加自定义端口」手动映射。"
                            : "当前筛选条件下无匹配端口。"
                    )
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(14)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
            } else {
                VStack(spacing: 0) {
                    // Column headers
                    HStack(spacing: 10) {
                        Text("远端服务与端口")
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        Spacer()
                        Text(mode == .targetHost ? "映射至目标主机端口" : "映射至本机端口")
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(width: 210, alignment: .leading)
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 6)
                    .background(PorticoTheme.subBg.opacity(0.85))

                    Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                    ForEach(Array(visibleDiscoveredPorts.enumerated()), id: \.element.id) { idx, item in
                        discoveredPortRow(item)
                        if idx < visibleDiscoveredPorts.count - 1 {
                            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                        }
                    }
                }
                .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 11, style: .continuous)
                        .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                )
            }
        }
    }

    private func discoveredPortRow(_ item: ListeningPortModel) -> some View {
        let existingFwd = activeForwardsForHost.first(where: { $0.remotePort == item.port })
        let isSelected = selectedRemotePorts.contains(item.port)
        let mappedBinding = Binding<String>(
            get: { mappedPortTextByRemote[item.port] ?? String(item.port) },
            set: { mappedPortTextByRemote[item.port] = $0 }
        )
        let parsedMapped = UInt16(mappedBinding.wrappedValue.trimmingCharacters(in: .whitespaces))
        let isOccupied = mode != .targetHost && parsedMapped.map { occupiedLocalPorts.contains($0) } == true

        return HStack(spacing: 10) {
            // Checkbox / active state indicator
            Button {
                guard existingFwd == nil else { return }
                togglePortSelection(item)
            } label: {
                if existingFwd != nil {
                    Image(systemName: "checkmark.circle.fill")
                        .font(.system(size: 15))
                        .foregroundStyle(PorticoTheme.healthy)
                } else {
                    Image(systemName: isSelected ? "checkmark.square.fill" : "square")
                        .font(.system(size: 15))
                        .foregroundStyle(isSelected ? PorticoTheme.healthy : PorticoTheme.textTertiary)
                }
            }
            .buttonStyle(.plain)

            // Remote port + service identity (clicking toggles selection cleanly)
            Button {
                guard existingFwd == nil else { return }
                togglePortSelection(item)
            } label: {
                HStack(spacing: 8) {
                    Text(verbatim: ":\(item.port)")
                        .font(.system(size: 12.5, weight: .semibold, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .frame(width: 56, alignment: .leading)

                    VStack(alignment: .leading, spacing: 2) {
                        HStack(spacing: 6) {
                            Text(item.primaryLabel)
                                .font(.system(size: 12.5, weight: .medium))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .lineLimit(1)

                            Text(item.local_only ? "仅远端本机" : item.bind_address)
                                .font(.system(size: 10, weight: .medium))
                                .foregroundStyle(item.local_only ? PorticoTheme.warn : PorticoTheme.textTertiary)
                                .padding(.horizontal, 5.5)
                                .padding(.vertical, 1.5)
                                .background(
                                    item.local_only ? PorticoTheme.warnSoft : PorticoTheme.subBg,
                                    in: Capsule()
                                )
                        }

                        if let detail = item.secondaryDetail {
                            Text(detail)
                                .font(.system(size: 10.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .lineLimit(1)
                        }
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)

            // Right side: active forward info OR editable mapped port control
            if let fwd = existingFwd {
                HStack(spacing: 6) {
                    Text(verbatim: "→ :\(fwd.exposedPort)")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.healthy)
                    Button("复制") {
                        store.copyText(fwd.accessUrl, toast: "已复制 \(fwd.accessUrl)")
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    Button("停止") {
                        store.stopPortForward(fwd.id)
                    }
                    .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                }
                .frame(width: 210, alignment: .trailing)
            } else {
                HStack(spacing: 6) {
                    Image(systemName: "arrow.right")
                        .font(.system(size: 10))
                        .foregroundStyle(isSelected ? PorticoTheme.gpuRingFill : PorticoTheme.textTertiary)

                    TextField(String(item.port), text: mappedBinding)
                        .textFieldStyle(.plain)
                        .font(.system(size: 12, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .frame(width: 64)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 4.5)
                        .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 6, style: .continuous)
                                .strokeBorder(
                                    isSelected && isOccupied ? PorticoTheme.warn : PorticoTheme.inputBorder,
                                    lineWidth: 1
                                )
                        )
                        .onChange(of: mappedBinding.wrappedValue) { _, newVal in
                            if !selectedRemotePorts.contains(item.port),
                               !newVal.trimmingCharacters(in: .whitespaces).isEmpty
                            {
                                selectedRemotePorts.insert(item.port)
                            }
                        }

                    if isSelected && isOccupied {
                        Button("换空闲") {
                            let used = currentChosenExposedPorts(excludingRemote: item.port)
                            let free = LocalNetworkHelper.suggestAvailableLocalPort(near: item.port, excluding: used)
                            mappedPortTextByRemote[item.port] = String(free)
                            occupiedLocalPorts.remove(free)
                        }
                        .buttonStyle(.plain)
                        .font(.system(size: 10.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.warn)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 3)
                        .background(PorticoTheme.warnSoft, in: Capsule())
                        .help("本机该端口已被占用，点击自动分配空闲端口")
                    } else if isSelected, let p = parsedMapped {
                        Text(verbatim: "\(destinationAccessHost):\(p)")
                            .font(.system(size: 10.5, design: .monospaced))
                            .foregroundStyle(PorticoTheme.gpuRingFill)
                            .lineLimit(1)
                            .truncationMode(.middle)
                    } else {
                        Text("未选")
                            .font(.system(size: 10.5))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                }
                .frame(width: 210, alignment: .leading)
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8.5)
        .background(isSelected ? PorticoTheme.healthy.opacity(0.055) : Color.clear)
    }

    // MARK: - Optional Manual Custom Port Rules
    private var customRulesSection: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text("手动自定义端口（可选）")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textSecondary)
                Spacer()
                Button {
                    customRules.append(
                        CustomPortRule(
                            remoteHost: "127.0.0.1",
                            remotePortText: "",
                            exposedPortText: "",
                            label: ""
                        )
                    )
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "plus")
                            .font(.system(size: 10.5, weight: .semibold))
                        Text("添加自定义端口")
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }

            if !customRules.isEmpty {
                VStack(spacing: 7) {
                    ForEach($customRules) { $rule in
                        HStack(spacing: 8) {
                            TextField("远端地址 (127.0.0.1)", text: $rule.remoteHost)
                                .textFieldStyle(.plain)
                                .font(.system(size: 12, design: .monospaced))
                                .padding(.horizontal, 8)
                                .padding(.vertical, 6)
                                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                                .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                                .frame(width: 150)

                            TextField("远端端口", text: $rule.remotePortText)
                                .textFieldStyle(.plain)
                                .font(.system(size: 12, design: .monospaced))
                                .padding(.horizontal, 8)
                                .padding(.vertical, 6)
                                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                                .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                                .frame(width: 82)
                                .onChange(of: rule.remotePortText) { oldVal, newVal in
                                    if rule.exposedPortText.isEmpty || rule.exposedPortText == oldVal {
                                        rule.exposedPortText = newVal
                                    }
                                }

                            Image(systemName: "arrow.right")
                                .font(.system(size: 10.5))
                                .foregroundStyle(PorticoTheme.textTertiary)

                            TextField("映射端口", text: $rule.exposedPortText)
                                .textFieldStyle(.plain)
                                .font(.system(size: 12, design: .monospaced))
                                .padding(.horizontal, 8)
                                .padding(.vertical, 6)
                                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                                .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                                .frame(width: 82)

                            TextField("备注名（可选）", text: $rule.label)
                                .textFieldStyle(.plain)
                                .font(.system(size: 12))
                                .padding(.horizontal, 8)
                                .padding(.vertical, 6)
                                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                                .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))

                            Button {
                                customRules.removeAll(where: { $0.id == rule.id })
                            } label: {
                                Image(systemName: "minus.circle")
                                    .font(.system(size: 13))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                            .buttonStyle(.plain)
                        }
                        .padding(8)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                    }
                }
            }
        }
    }

    // MARK: - Footer
    private var footerBar: some View {
        HStack {
            if mode != .dynamicSocks5 {
                Toggle("保存为持久规则", isOn: $saveAsPersistentRule)
                    .toggleStyle(.checkbox)
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
            } else if totalSelectedCount > 0 {
                Text("SOCKS5 动态代理 · socks5h://\(destinationAccessHost):\(socksLocalPortText)")
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
            } else {
                Text("请输入有效的本地代理端口号（1–65535）")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }

            Spacer()

            Button("取消") { dismiss() }
                .buttonStyle(TahoeSecondaryButtonStyle())

            Button {
                Task { await submitBatch() }
            } label: {
                HStack(spacing: 6) {
                    if submitting {
                        ProgressView().controlSize(.small)
                    } else {
                        Image(systemName: "network")
                            .font(.system(size: 11.5))
                    }
                    Text(
                        submitting
                            ? "正在启动隧道…"
                            : (totalSelectedCount > 1 ? "启动 \(totalSelectedCount) 个端口映射" : "立即启动映射")
                    )
                }
            }
            .buttonStyle(TahoePrimaryButtonStyle())
            .disabled(submitting || totalSelectedCount == 0)
        }
        .padding(.horizontal, 22)
        .padding(.vertical, 14)
    }

    // MARK: - Helpers & Actions
    private func togglePortSelection(_ item: ListeningPortModel) {
        localError = nil
        if selectedRemotePorts.contains(item.port) {
            selectedRemotePorts.remove(item.port)
            return
        }
        selectedRemotePorts.insert(item.port)
        if mappedPortTextByRemote[item.port] == nil {
            if mode != .targetHost && occupiedLocalPorts.contains(item.port) {
                let used = currentChosenExposedPorts(excludingRemote: item.port)
                let suggested = LocalNetworkHelper.suggestAvailableLocalPort(near: item.port, excluding: used)
                mappedPortTextByRemote[item.port] = String(suggested)
            } else {
                mappedPortTextByRemote[item.port] = String(item.port)
            }
        }
    }

    private func currentChosenExposedPorts(excludingRemote: UInt16) -> Set<UInt16> {
        var used = Set(store.portForwards.map(\.exposedPort))
        for p in selectedRemotePorts where p != excludingRemote {
            if let text = mappedPortTextByRemote[p], let v = UInt16(text) {
                used.insert(v)
            } else {
                used.insert(p)
            }
        }
        return used
    }

    private func scanRemotePorts() async {
        isScanning = true
        scanError = nil
        defer { isScanning = false }

        do {
            let ports = try await store.fetchListeningPorts(for: draft.sourceHost)
            discoveredPorts = ports

            // Check local port occupancy off the main thread for instant conflict indicators
            let candidatePorts = ports.map(\.port)
            let busy = await Task.detached(priority: .utility) {
                var set = Set<UInt16>()
                for p in candidatePorts {
                    if !LocalNetworkHelper.isLocalPortAvailable(p, bindAll: true) {
                        set.insert(p)
                    }
                }
                return set
            }.value
            occupiedLocalPorts = busy

            // If user clicked a specific container port that wasn't in the discovered list, put it into customRules
            if let prePort = draft.remotePort,
               !ports.contains(where: { $0.port == prePort }),
               selectedRemotePorts.contains(prePort)
            {
                selectedRemotePorts.remove(prePort)
                if !customRules.contains(where: { $0.remotePortText == String(prePort) }) {
                    customRules.append(
                        CustomPortRule(
                            remoteHost: draft.remoteTargetHost,
                            remotePortText: String(prePort),
                            exposedPortText: String(prePort),
                            label: draft.serviceLabel
                        )
                    )
                }
            }
        } catch {
            scanError = error.localizedDescription
        }
    }

    private func submitBatch() async {
        localError = nil

        // Special fast-path for Dynamic SOCKS5 (-D)
        if mode == .dynamicSocks5 {
            guard let localPort = UInt16(socksLocalPortText.trimmingCharacters(in: .whitespaces)), localPort > 0 else {
                localError = "请输入有效的 SOCKS5 监听端口（1–65535）"
                return
            }
            let bindAddr = socksBindLan ? "0.0.0.0" : "127.0.0.1"
            let label = socksLabelText.trimmingCharacters(in: .whitespaces).isEmpty
                ? "\(draft.sourceHost.name) · SOCKS5 :\(localPort)"
                : socksLabelText.trimmingCharacters(in: .whitespaces)
            submitting = true
            defer { submitting = false }

            let err: String?
            if saveAsPersistentRule {
                err = await store.saveAndStartPortForwardRule(
                    host: draft.sourceHost,
                    kind: "dynamic_socks5",
                    label: label,
                    bindAddress: bindAddr,
                    localPort: localPort,
                    autoStart: persistentAutoStart,
                    startNow: true
                )
            } else {
                err = await store.startPortForward(
                    sourceHost: draft.sourceHost,
                    targetHost: nil,
                    mode: .dynamicSocks5,
                    serviceLabel: label,
                    remoteTargetHost: "127.0.0.1",
                    remotePort: 0,
                    exposedPort: localPort,
                    bindAllInterfaces: socksBindLan
                )
            }
            if let err {
                localError = err
            } else {
                dismiss()
            }
            return
        }

        struct ForwardItem {
            let remoteHost: String
            let remotePort: UInt16
            let exposedPort: UInt16
            let label: String
        }

        var items: [ForwardItem] = []

        // 1. Selected discovered ports
        for port in selectedRemotePorts.sorted() {
            let mappedStr = (mappedPortTextByRemote[port] ?? String(port)).trimmingCharacters(in: .whitespaces)
            guard let exposed = UInt16(mappedStr), exposed > 0 else {
                localError = "远端端口 :\(port) 对应的映射端口号无效（需为 1–65535）"
                return
            }
            let info = discoveredPorts.first(where: { $0.port == port })
            let label = info.map { "\(draft.sourceHost.name) · \($0.primaryLabel)" } ?? "\(draft.sourceHost.name):\(port)"
            items.append(ForwardItem(remoteHost: "127.0.0.1", remotePort: port, exposedPort: exposed, label: label))
        }

        // 2. Manual custom port rules
        for rule in customRules {
            let rStr = rule.remotePortText.trimmingCharacters(in: .whitespaces)
            let eStr = rule.exposedPortText.trimmingCharacters(in: .whitespaces)
            if rStr.isEmpty && eStr.isEmpty { continue }
            guard let rPort = UInt16(rStr), rPort > 0, let ePort = UInt16(eStr), ePort > 0 else {
                localError = "自定义规则中的端口号必须为 1–65535 之间的整数"
                return
            }
            let rHost = rule.remoteHost.trimmingCharacters(in: .whitespaces)
            let effectiveHost = rHost.isEmpty ? "127.0.0.1" : rHost
            let cleanLabel = rule.label.trimmingCharacters(in: .whitespaces)
            let label = cleanLabel.isEmpty ? "\(draft.sourceHost.name):\(rPort)" : "\(draft.sourceHost.name) · \(cleanLabel)"
            items.append(ForwardItem(remoteHost: effectiveHost, remotePort: rPort, exposedPort: ePort, label: label))
        }

        guard !items.isEmpty else {
            localError = "请至少选择一个端口"
            return
        }

        // Prevent duplicate target exposed ports within the same batch
        var seenExposed = Set<UInt16>()
        for item in items {
            if !seenExposed.insert(item.exposedPort).inserted {
                localError = "映射端口 :\(item.exposedPort) 重复冲突，请为每个服务分配不同的映射端口"
                return
            }
        }

        let bindAll: Bool
        let target: Host?
        switch mode {
        case .localOnly:
            bindAll = false
            target = nil
        case .lanShared:
            bindAll = true
            target = nil
        case .targetHost:
            bindAll = targetExposeLan
            target = selectedTargetHost
        case .dynamicSocks5:
            bindAll = socksBindLan
            target = nil
        }

        submitting = true
        defer { submitting = false }

        var errors: [String] = []
        var succeeded = 0
        for item in items {
            let err: String?
            if saveAsPersistentRule && (mode == .localOnly || mode == .lanShared) {
                err = await store.saveAndStartPortForwardRule(
                    host: draft.sourceHost,
                    kind: "local",
                    label: item.label,
                    bindAddress: bindAll ? "0.0.0.0" : "127.0.0.1",
                    localPort: item.exposedPort,
                    remoteHost: item.remoteHost,
                    remotePort: item.remotePort,
                    autoStart: persistentAutoStart,
                    startNow: true
                )
            } else if saveAsPersistentRule && mode == .targetHost && (target == nil || target?.id == draft.sourceHost.id) {
                err = await store.saveAndStartPortForwardRule(
                    host: draft.sourceHost,
                    kind: "remote",
                    label: item.label,
                    bindAddress: bindAll ? "0.0.0.0" : "127.0.0.1",
                    localPort: item.remotePort,
                    remoteHost: item.remoteHost,
                    remotePort: item.exposedPort,
                    autoStart: persistentAutoStart,
                    startNow: true
                )
            } else {
                err = await store.startPortForward(
                    sourceHost: draft.sourceHost,
                    targetHost: target,
                    mode: mode,
                    serviceLabel: item.label,
                    remoteTargetHost: item.remoteHost,
                    remotePort: item.remotePort,
                    exposedPort: item.exposedPort,
                    bindAllInterfaces: bindAll
                )
            }
            if let err {
                errors.append(":\(item.remotePort) → :\(item.exposedPort) 失败：\(err)")
            } else {
                succeeded += 1
                selectedRemotePorts.remove(item.remotePort)
            }
        }

        if errors.isEmpty {
            if succeeded > 1 {
                store.showToast("已批量启动 \(succeeded) 个端口映射")
            }
            dismiss()
        } else {
            localError = errors.joined(separator: "\n")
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
