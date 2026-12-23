import SwiftUI

/// Unified Hosts overview supporting both telemetry card grid and compact list modes.
/// Master-Detail switching is coordinated directly by `MainView` so the overview header,
/// sidebar quick-device list, and Host Detail pane can never fall out of sync.
struct StatusGridView: View {
    @ObservedObject var store: AppStore
    @ObservedObject var nav: WindowNavigationState
    @Environment(\.openWindow) private var openWindow

    private let columns = [
        GridItem(.adaptive(minimum: 360, maximum: 540), spacing: 16)
    ]

    var body: some View {
        overviewGridView
            .accessibilityIdentifier("portico-page-status")
            .task {
                await store.refreshHostSecurityMetadata()
            }
    }

    // MARK: - Mode 1: Multi-Column Card Grid or Compact List Overview
    private var overviewGridView: some View {
        ScrollView {
            if store.filteredHosts.isEmpty {
                emptyState
            } else {
                VStack(alignment: .leading, spacing: 14) {
                    if !store.dismissedMergeBanner && !store.mergeSuggestions.isEmpty {
                        mergeSuggestionBanner
                            .padding(.horizontal, 24)
                            .padding(.top, 6)
                    }

                    if store.hostsDisplayMode == .card {
                        LazyVGrid(columns: columns, spacing: 16) {
                            ForEach(store.filteredHosts) { host in
                                let primaryAddr = store.snapshots[host.id]?.active_endpoint?.address
                                    ?? host.endpoints.first?.address ?? ""
                                StatusHostCard(
                                    host: host,
                                    tier: store.hostTier(for: host.id),
                                    snapshot: store.snapshots[host.id],
                                    isProbing: store.probingHostIds.contains(host.id),
                                    mergeTargets: store.hosts.filter { $0.id != host.id },
                                    onSelect: { nav.openInspector(for: host, tab: .overview) },
                                    onOpenFiles: { nav.openInspector(for: host, tab: .files) },
                                    onOpenFilesNewWindow: {
                                        openWindow(
                                            id: "portico-window",
                                            value: PorticoWindowRequest(section: .status, hostId: host.id, hostTab: .files)
                                        )
                                    },
                                    onConnect: {
                                        Task { await store.launchTerminal(for: host, workingDir: host.profile.work_dir) }
                                    },
                                    onExternalConnect: {
                                        Task { await store.launchExternalTerminal(for: host, workingDir: host.profile.work_dir) }
                                    },
                                    onProbe: {
                                        Task { await store.probeHost(host) }
                                    },
                                    onEnrollKey: {
                                        store.selectedHostId = host.id
                                        store.showEnrollKeySheet = true
                                    },
                                    onEdit: {
                                        store.editingHost = host
                                    },
                                    onCopyAddress: {
                                        guard !primaryAddr.isEmpty else { return }
                                        store.copyText(primaryAddr, toast: "已复制地址 \(primaryAddr)")
                                    },
                                    onCopySshCommand: {
                                        let cmd = store.sshCommand(for: host)
                                        store.copyText(cmd, toast: "已复制命令 \(cmd)")
                                    },
                                    onMergeInto: { target in
                                        Task { await store.mergeHosts(target: target, source: host) }
                                    },
                                    onRemove: {
                                        Task { await store.removeHost(host) }
                                    }
                                )
                                .accessibilityIdentifier("portico-host-card-\(host.name)")
                            }
                        }
                        .padding(.horizontal, 24)
                        .padding(.top, (!store.dismissedMergeBanner && !store.mergeSuggestions.isEmpty) ? 0 : 6)
                        .padding(.bottom, 28)
                    } else {
                        VStack(spacing: 0) {
                            ForEach(Array(store.filteredHosts.enumerated()), id: \.element.id) { idx, host in
                                let primaryAddr = store.snapshots[host.id]?.active_endpoint?.address
                                    ?? host.endpoints.first?.address ?? ""
                                if idx > 0 {
                                    Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                                }
                                StatusHostListRow(
                                    host: host,
                                    tier: store.hostTier(for: host.id),
                                    snapshot: store.snapshots[host.id],
                                    isProbing: store.probingHostIds.contains(host.id),
                                    mergeTargets: store.hosts.filter { $0.id != host.id },
                                    onSelect: { nav.openInspector(for: host, tab: .overview) },
                                    onOpenFiles: { nav.openInspector(for: host, tab: .files) },
                                    onOpenFilesNewWindow: {
                                        openWindow(
                                            id: "portico-window",
                                            value: PorticoWindowRequest(section: .status, hostId: host.id, hostTab: .files)
                                        )
                                    },
                                    onConnect: {
                                        Task { await store.launchTerminal(for: host, workingDir: host.profile.work_dir) }
                                    },
                                    onExternalConnect: {
                                        Task { await store.launchExternalTerminal(for: host, workingDir: host.profile.work_dir) }
                                    },
                                    onEdit: { store.editingHost = host },
                                    onProbe: { Task { await store.probeHost(host) } },
                                    onCopyAddress: {
                                        guard !primaryAddr.isEmpty else { return }
                                        store.copyText(primaryAddr, toast: "已复制地址 \(primaryAddr)")
                                    },
                                    onCopySshCommand: {
                                        let cmd = store.sshCommand(for: host)
                                        store.copyText(cmd, toast: "已复制命令 \(cmd)")
                                    },
                                    onMergeInto: { target in
                                        Task { await store.mergeHosts(target: target, source: host) }
                                    },
                                    onRemove: { Task { await store.removeHost(host) } }
                                )
                                .accessibilityIdentifier("portico-host-row-\(host.name)")
                            }
                        }
                        .porticoCard(cornerRadius: 14, padding: 0)
                        .padding(.horizontal, 24)
                        .padding(.top, (!store.dismissedMergeBanner && !store.mergeSuggestions.isEmpty) ? 0 : 6)
                        .padding(.bottom, 28)
                    }
                }
            }
        }
    }

    private var mergeSuggestionBanner: some View {
        let pairs = store.mergeSuggestions
        let summary = pairs.prefix(2).map { "\($0.target.name) + \($0.source.name)" }.joined(separator: "、")
        return HStack(spacing: 12) {
            Image(systemName: "arrow.triangle.merge")
                .font(.system(size: 13))
                .foregroundStyle(PorticoTheme.gpuRingFill)

            VStack(alignment: .leading, spacing: 2) {
                Text("识别到 \(pairs.count) 组同设备多网络入口（\(summary)\(pairs.count > 2 ? " 等" : "")）")
                    .font(.system(size: 12.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Text("合并为逻辑主机后自动按延迟择优切换（如内网 LAN ⇄ EasyTier / Tailscale），不重复弹指纹确认")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }

            Spacer(minLength: 8)

            Button("一键合并") {
                Task { await store.mergeAllSuggestedHosts() }
            }
            .buttonStyle(TahoePrimaryButtonStyle(compact: true))

            Button {
                withAnimation(.easeOut(duration: 0.16)) {
                    store.dismissedMergeBanner = true
                }
            } label: {
                Image(systemName: "xmark")
                    .font(.system(size: 10, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 22, height: 22)
            }
            .buttonStyle(.plain)
            .help("稍后再说")
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 11)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
    }

    // MARK: - Empty Onboarding State with Auto-Discovery
    private var emptyState: some View {
        VStack(spacing: 16) {
            Spacer().frame(height: 52)
            Image(systemName: "server.rack")
                .font(.system(size: 30, weight: .light))
                .foregroundStyle(PorticoTheme.textTertiary)

            Text(store.hosts.isEmpty ? "还没有托管任何主机" : "没有匹配的主机")
                .font(.system(size: 15, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)

            Text("你可以直接导入本机已识别的配置与密钥，或手动添加 VPS、内网服务器与 Jetson 设备。")
                .font(.system(size: 12.5))
                .foregroundStyle(PorticoTheme.textSecondary)
                .multilineTextAlignment(.center)
                .frame(maxWidth: 420)

            if store.hosts.isEmpty {
                VStack(spacing: 10) {
                    if store.discovery.sshConfigExists {
                        HStack(spacing: 12) {
                            Image(systemName: "doc.text")
                                .font(.system(size: 15))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .frame(width: 34, height: 34)
                                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))

                            VStack(alignment: .leading, spacing: 2) {
                                Text(
                                    store.discovery.sshConfigHostCount > 0
                                        ? "已自动识别本机 ~/.ssh/config（约 \(store.discovery.sshConfigHostCount) 台主机）"
                                        : "已检测到本机 ~/.ssh/config"
                                )
                                .font(.system(size: 13, weight: .medium))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                Text("无损导入主机地址与别名，绝不修改原有配置文件")
                                    .font(.system(size: 11.5))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }

                            Spacer()

                            Button("一键导入") {
                                Task { await store.importDefaultSshConfig() }
                            }
                            .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                        }
                        .porticoCard(cornerRadius: 12, padding: 14)
                    }

                    HStack(spacing: 12) {
                        Image(systemName: "key.viewfinder")
                            .font(.system(size: 15))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .frame(width: 34, height: 34)
                            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))

                        VStack(alignment: .leading, spacing: 2) {
                            Text(
                                store.discovery.onePasswordCliPath != nil
                                    ? "已检测到 1Password CLI，可直接识别并迁入 SSH 密钥"
                                    : (store.discovery.onePasswordAppInstalled ? "已检测到 1Password，可引导识别或导出密钥" : "从 1Password 或本地私钥迁入凭证")
                            )
                            .font(.system(size: 13, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            Text("私钥直接读入内存并加密写入本地 Vault，全程零明文落盘")
                                .font(.system(size: 11.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }

                        Spacer()

                        Button("尝试识别") {
                            store.showOnePasswordSheet = true
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    }
                    .porticoCard(cornerRadius: 12, padding: 14)
                }
                .frame(maxWidth: 560)
                .padding(.top, 4)

                HStack(spacing: 10) {
                    Button {
                        store.showAddHostSheet = true
                    } label: {
                        Label("手动添加主机", systemImage: "plus")
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle())

                    if !store.discovery.sshConfigExists {
                        Button {
                            Task { await store.importDefaultSshConfig() }
                        } label: {
                            Label("选择 ~/.ssh/config", systemImage: "square.and.arrow.down")
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle())
                    }
                }
                .padding(.top, 2)
            }
        }
        .frame(maxWidth: .infinity)
        .padding(.horizontal, 24)
    }
}

/// Pure value-driven host telemetry card (does NOT observe `AppStore` directly so unrelated state
/// changes never force SwiftUI to re-evaluate unchanged cards).
struct StatusHostCard: View {
    let host: Host
    var tier: HostTier = .dev
    let snapshot: HostSnapshot?
    let isProbing: Bool
    var mergeTargets: [Host] = []
    let onSelect: () -> Void
    let onOpenFiles: () -> Void
    let onOpenFilesNewWindow: () -> Void
    let onConnect: () -> Void
    let onExternalConnect: () -> Void
    let onProbe: () -> Void
    let onEnrollKey: () -> Void
    let onEdit: () -> Void
    let onCopyAddress: () -> Void
    let onCopySshCommand: () -> Void
    var onMergeInto: ((Host) -> Void)? = nil
    let onRemove: () -> Void

    @State private var isHovered = false

    private var isConnected: Bool {
        guard let snap = snapshot else { return false }
        return snap.reachable && snap.error == nil
    }

    private var isFailed: Bool {
        guard let snap = snapshot else { return false }
        return !snap.reachable || snap.error != nil
    }

    private var exitedContainerCount: Int {
        guard let snap = snapshot else { return 0 }
        return snap.containers.filter { $0.state != "running" }.count
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 20) {
            HStack(alignment: .top, spacing: 10) {
                VStack(alignment: .leading, spacing: 3) {
                    HStack(alignment: .center, spacing: 7) {
                        OsBadgeIcon(kind: DetectedOsKind.detect(host: host, snapshot: snapshot), size: 15)

                        HStack(alignment: .firstTextBaseline, spacing: 6) {
                            Text(host.name)
                                .font(.system(size: 15, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .lineLimit(1)

                            HostTierBadge(tier: tier, compact: true)

                            if let ep = snapshot?.active_endpoint, isConnected {
                                let routePrefix = ep.label.lowercased() == "default" ? "" : "\(ep.label) "
                                Text("\(routePrefix)\(ep.rtt_ms)ms")
                                    .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.latencyColor(for: ep.rtt_ms))
                                    .lineLimit(1)
                                    .help("延迟评级：\(PorticoTheme.latencyLevelLabel(for: ep.rtt_ms))")
                            }
                        }

                        if let hw = host.profile.hardware, !hw.isEmpty {
                            Text(hw)
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .padding(.horizontal, 8)
                                .padding(.vertical, 2)
                                .background(PorticoTheme.subBg, in: Capsule())
                                .lineLimit(1)
                        }
                    }

                    if let ep = snapshot?.active_endpoint, isConnected {
                        let portSuffix = ep.port == 22 ? "" : ":\(String(ep.port))"
                        Text("\(host.username)@\(ep.address)\(portSuffix)")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .lineLimit(1)
                            .truncationMode(.middle)
                    } else if let primary = host.endpoints.first {
                        Text("\(host.username)@\(primary.address):\(String(primary.port))")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .lineLimit(1)
                            .truncationMode(.middle)
                    }
                }

                Spacer(minLength: 6)

                HStack(spacing: 8) {
                    if isProbing {
                        // Pure lightweight capsule — avoids 10 simultaneous AppKit NSProgressIndicators
                        // compositing at 60fps over the vibrancy backdrop.
                        Text("检测中")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .padding(.horizontal, 7)
                            .padding(.vertical, 2.5)
                            .background(PorticoTheme.subBg, in: Capsule())
                    } else if host.probe_policy.mode == "off" && snapshot == nil {
                        Text("已关闭探测")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .padding(.horizontal, 7)
                            .padding(.vertical, 2.5)
                            .background(PorticoTheme.subBg, in: Capsule())
                    } else if isFailed {
                        Text("连接失败")
                            .font(.system(size: 12, weight: .medium))
                            .foregroundStyle(PorticoTheme.warn)
                            .help(snapshot?.error ?? "主机不可达")
                    } else if exitedContainerCount > 0 {
                        Text("\(exitedContainerCount) 容器退出")
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(PorticoTheme.warn)
                            .padding(.horizontal, 8)
                            .padding(.vertical, 3)
                            .background(PorticoTheme.warnSoft, in: Capsule())
                    }

                    Button(action: onOpenFiles) {
                        Image(systemName: "folder")
                            .font(.system(size: 12))
                            .foregroundStyle(isFailed ? PorticoTheme.textTertiary : PorticoTheme.textPrimary)
                            .frame(width: 28, height: 28)
                            .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 8, style: .continuous)
                                    .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                            )
                    }
                    .buttonStyle(.plain)
                    .help("浏览 \(host.name) 远程文件")

                    Button(action: onConnect) {
                        Image(systemName: "apple.terminal")
                            .font(.system(size: 12.5))
                            .foregroundStyle(isFailed ? PorticoTheme.textTertiary : PorticoTheme.textPrimary)
                            .frame(width: 28, height: 28)
                            .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 8, style: .continuous)
                                    .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                            )
                    }
                    .buttonStyle(.plain)
                    .help("在内嵌终端连接 \(host.name)")
                }
            }

            HStack(alignment: .center, spacing: 0) {
                let firstGpu = snapshot?.gpus.first
                let gpuUtilRatio = firstGpu?.utilization_percent.map { $0 / 100.0 }
                let vramRatio: Double? = {
                    guard let used = firstGpu?.memory_used_mb, let total = firstGpu?.memory_total_mb, total > 0 else { return nil }
                    return Double(used) / Double(total)
                }()

                MetricRingView(
                    progress: snapshot?.cpu_percent.map { $0 / 100.0 },
                    caption: gpuUtilRatio != nil ? "CPU/GPU" : "负载",
                    secondaryProgress: gpuUtilRatio
                )
                .frame(maxWidth: .infinity)

                MetricRingView(
                    progress: snapshot?.memory.map { usageRatio(used: $0.used_bytes, total: $0.total_bytes) },
                    caption: vramRatio != nil ? "内存/显存" : "内存",
                    secondaryProgress: vramRatio
                )
                .frame(maxWidth: .infinity)

                diskColumn
                    .frame(maxWidth: .infinity)

                gpuOrContainerColumn
                    .frame(maxWidth: .infinity)
            }

            if let net = snapshot?.network, isConnected {
                Rectangle()
                    .fill(PorticoTheme.divider)
                    .frame(height: 1)

                HStack(spacing: 12) {
                    HStack(spacing: 4) {
                        Image(systemName: "arrow.down")
                            .font(.system(size: 9, weight: .semibold))
                            .foregroundStyle(PorticoTheme.healthy)
                        Text(formatNetworkSpeed(net.rx_bytes_per_sec))
                            .font(.system(size: 11, weight: .medium, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textPrimary)
                    }

                    HStack(spacing: 4) {
                        Image(systemName: "arrow.up")
                            .font(.system(size: 9, weight: .semibold))
                            .foregroundStyle(PorticoTheme.gpuRingFill)
                        Text(formatNetworkSpeed(net.tx_bytes_per_sec))
                            .font(.system(size: 11, weight: .medium, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textPrimary)
                    }

                    Spacer()

                    Text("累计 ↓\(formatBytes(net.rx_bytes_total)) · ↑\(formatBytes(net.tx_bytes_total))")
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
            }
        }
        .porticoCard(cornerRadius: 14, padding: 20, isHovered: isHovered)
        .contentShape(Rectangle())
        .onHover { isHovered = $0 }
        // Single tap opens detail immediately with zero double-click disambiguation lag
        .onTapGesture(perform: onSelect)
        .nativeContextMenu {
            HostContextMenuBuilder.entries(
                onConnect: onConnect,
                onExternalConnect: onExternalConnect,
                onSelect: onSelect,
                onOpenFiles: onOpenFiles,
                onOpenFilesNewWindow: onOpenFilesNewWindow,
                onEdit: onEdit,
                onCopyAddress: onCopyAddress,
                onCopySshCommand: onCopySshCommand,
                onProbe: onProbe,
                onEnrollKey: onEnrollKey,
                mergeTargets: mergeTargets,
                onMergeInto: onMergeInto,
                onRemove: onRemove
            )
        }
    }

    private var realDisks: [DiskUsage] {
        (snapshot?.disks ?? []).filter { $0.mount_point != "/boot/efi" && !$0.mount_point.hasPrefix("/boot/efi/") }
    }

    private var diskColumn: some View {
        let disks = realDisks
        let totalBytes = disks.reduce(UInt64(0)) { $0 + $1.total_bytes }
        let usedBytes = disks.reduce(UInt64(0)) { $0 + $1.used_bytes }
        let freeBytes = totalBytes > usedBytes ? totalBytes - usedBytes : 0
        let usedPair = totalBytes > 0 ? formatBytesSplit(usedBytes) : ("0", "G")
        let freePair = totalBytes > 0 ? formatBytesSplit(freeBytes) : ("0", "G")
        let highDisk = disks.contains { usageRatio(used: $0.used_bytes, total: $0.total_bytes) >= 0.9 }
        let usedLabel = disks.count > 1 ? "总盘(\(disks.count))" : "已用盘"

        return StackedMetricColumn(
            topValue: usedPair.0,
            topUnit: usedPair.1,
            topLabel: usedLabel,
            bottomValue: freePair.0,
            bottomUnit: freePair.1,
            bottomLabel: "可用盘",
            topAlert: highDisk
        )
    }

    private var gpuOrContainerColumn: some View {
        let total = snapshot?.containers.count ?? 0
        let running = snapshot?.containers.filter { $0.state == "running" }.count ?? 0
        let rttMs = snapshot?.active_endpoint?.rtt_ms
        let rtt = rttMs.map { "\($0)" } ?? "-"
        let rttColor = rttMs.map { PorticoTheme.latencyColor(for: $0) }

        if let gpu = snapshot?.gpus.first, total == 0 {
            let tempStr = gpu.temperature_celsius.map { String(format: "%.0f", $0) } ?? "-"
            let highTemp = (gpu.temperature_celsius ?? 0) >= 80
            return StackedMetricColumn(
                topValue: tempStr,
                topUnit: tempStr == "-" ? "" : "°C",
                topLabel: "GPU 温度",
                bottomValue: rtt,
                bottomUnit: rtt == "-" ? "" : "ms",
                bottomLabel: "延迟",
                topAlert: highTemp,
                bottomColor: rttColor
            )
        } else {
            return StackedMetricColumn(
                topValue: total > 0 ? "\(running)/\(total)" : "-",
                topUnit: "",
                topLabel: "容器",
                bottomValue: rtt,
                bottomUnit: rtt == "-" ? "" : "ms",
                bottomLabel: "延迟",
                topAlert: total > 0 && running < total,
                bottomColor: rttColor
            )
        }
    }
}

/// Compact list row used when the unified Hosts view is switched to List mode.
private struct StatusHostListRow: View {
    let host: Host
    var tier: HostTier = .dev
    let snapshot: HostSnapshot?
    let isProbing: Bool
    var mergeTargets: [Host] = []
    let onSelect: () -> Void
    let onOpenFiles: () -> Void
    let onOpenFilesNewWindow: () -> Void
    let onConnect: () -> Void
    let onExternalConnect: () -> Void
    let onEdit: () -> Void
    let onProbe: () -> Void
    let onCopyAddress: () -> Void
    let onCopySshCommand: () -> Void
    let onMergeInto: (Host) -> Void
    let onRemove: () -> Void

    @State private var isHovered = false

    private var isConnected: Bool {
        (snapshot?.reachable == true) && (snapshot?.error == nil)
    }

    private var primaryAddress: String {
        snapshot?.active_endpoint?.address ?? host.endpoints.first?.address ?? "-"
    }

    private var primaryPort: UInt16 {
        snapshot?.active_endpoint?.port ?? host.endpoints.first?.port ?? 22
    }

    var body: some View {
        HStack(spacing: 14) {
            Circle()
                .fill(snapshot == nil ? PorticoTheme.textTertiary.opacity(0.4) : (isConnected ? PorticoTheme.healthy : PorticoTheme.warn))
                .frame(width: 7, height: 7)

            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 8) {
                    OsBadgeIcon(kind: DetectedOsKind.detect(host: host, snapshot: snapshot), size: 13.5)

                    Text(host.name)
                        .font(.system(size: 13.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)

                    HostTierBadge(tier: tier, compact: true)

                    if let group = host.displayGroup {
                        Text(group)
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .padding(.horizontal, 7)
                            .padding(.vertical, 1.5)
                            .background(PorticoTheme.subBg, in: Capsule())
                    }

                    ForEach(host.tags.filter { $0.lowercased() != "ssh-config" }.prefix(3), id: \.self) { tag in
                        Text("#\(tag)")
                            .font(.system(size: 10.5))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 1.5)
                            .background(PorticoTheme.subBg, in: Capsule())
                    }

                    Text(host.auth.displayLabel)
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }

                HStack(spacing: 8) {
                    Text("\(host.username)@\(primaryAddress):\(String(primaryPort))")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textSecondary)

                    if host.endpoints.count > 1 {
                        Text("+\(host.endpoints.count - 1) 备用入口")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }

                    if let hw = host.profile.hardware, !hw.isEmpty {
                        Text("· \(hw)")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                }
            }

            Spacer(minLength: 8)

            // Compact inline live metrics when connected
            if isProbing {
                Text("检测中")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
            } else if isConnected, let snap = snapshot {
                HStack(spacing: 14) {
                    if let cpu = snap.cpu_percent {
                        Text(String(format: "CPU %.0f%%", cpu))
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.usageColor(for: cpu / 100.0))
                    }
                    if let mem = snap.memory, mem.total_bytes > 0 {
                        let ratio = usageRatio(used: mem.used_bytes, total: mem.total_bytes)
                        Text("RAM \(Int((ratio * 100).rounded()))%")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.usageColor(for: ratio))
                    }
                    if let ep = snap.active_endpoint {
                        Text("\(ep.label) · \(ep.rtt_ms)ms")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.latencyColor(for: ep.rtt_ms))
                            .help("延迟评级：\(PorticoTheme.latencyLevelLabel(for: ep.rtt_ms))")
                    }
                }
            } else if host.probe_policy.mode == "off" {
                Text("已关闭探测")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
            } else if snapshot != nil {
                Text("离线")
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.warn)
            }

            HStack(spacing: 6) {
                Button(action: onOpenFiles) {
                    HStack(spacing: 4) {
                        Image(systemName: "folder")
                            .font(.system(size: 11))
                        Text("文件")
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .help("浏览 \(host.name) 远程文件")

                Button(action: onOpenFilesNewWindow) {
                    Image(systemName: "macwindow.badge.plus")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 26, height: 26)
                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 7, style: .continuous)
                                .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                        )
                }
                .buttonStyle(.plain)
                .help("在独立新窗口中打开 \(host.name) 文件")

                Button("编辑", action: onEdit)
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                Button(action: onConnect) {
                    Image(systemName: "apple.terminal")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .frame(width: 28, height: 26)
                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 7, style: .continuous)
                                .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                        )
                }
                .buttonStyle(.plain)
                .help("在内嵌终端连接 \(host.name)")
            }
        }
        .padding(.horizontal, 18)
        .padding(.vertical, 12)
        .background(isHovered ? PorticoTheme.navHover : Color.clear)
        .contentShape(Rectangle())
        .onHover { isHovered = $0 }
        .onTapGesture(perform: onSelect)
        .nativeContextMenu {
            HostContextMenuBuilder.entries(
                onConnect: onConnect,
                onExternalConnect: onExternalConnect,
                onSelect: onSelect,
                onOpenFiles: onOpenFiles,
                onOpenFilesNewWindow: onOpenFilesNewWindow,
                onEdit: onEdit,
                onCopyAddress: onCopyAddress,
                onCopySshCommand: onCopySshCommand,
                onProbe: onProbe,
                mergeTargets: mergeTargets,
                onMergeInto: onMergeInto,
                onRemove: onRemove
            )
        }
    }
}
