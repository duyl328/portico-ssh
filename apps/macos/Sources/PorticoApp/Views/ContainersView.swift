import AppKit
import SwiftUI

/// Cross-host Docker Containers control plane with:
/// - Collapsible host groups (fold/unfold 20+ containers per host cleanly)
/// - In-place inline container details with zero top-sliding overlap, full text selection & 1-click copy
///   (container IPs, Compose project/dir, mounts, ports, disk size, I/O, GPU VRAM)
/// - Bottom-docked resizable multi-tab terminal/log drawer (with height persistence and expand-to-fullscreen)
struct ContainersView: View {
    @ObservedObject var store: AppStore
    @State private var filter: ContainerFilter = .all
    @State private var searchQuery: String = ""
    @State private var expandedKey: String?
    @State private var collapsedHostIds: Set<String> = []

    private static let savedDrawerHeightKey = "portico.containerDrawerHeight"
    @State private var drawerHeight: CGFloat = {
        let saved = UserDefaults.standard.double(forKey: "portico.containerDrawerHeight")
        return saved > 100 ? CGFloat(saved) : 320
    }()

    enum ContainerFilter: String, CaseIterable, Identifiable {
        case all = "全部"
        case running = "运行中"
        case stopped = "异常 / 已停止"
        var id: String { rawValue }
    }

    private var trimmedSearchQuery: String {
        searchQuery.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private var groupedContainers: [(Host, [ContainerSummary])] {
        let q = trimmedSearchQuery.lowercased()
        return store.filteredHosts.compactMap { host in
            guard let snap = store.snapshots[host.id], !snap.containers.isEmpty else { return nil }
            let hostAddr = snap.active_endpoint?.address ?? host.endpoints.first?.address ?? ""
            let hostMatches = !q.isEmpty && (
                host.name.lowercased().contains(q)
                || hostAddr.lowercased().contains(q)
                || host.endpoints.contains(where: { $0.address.lowercased().contains(q) })
            )

            let filtered = snap.containers.filter { c in
                let stateOk: Bool = {
                    switch filter {
                    case .all: return true
                    case .running: return c.state == "running"
                    case .stopped: return c.state != "running"
                    }
                }()
                guard stateOk else { return false }
                guard !q.isEmpty else { return true }
                if hostMatches { return true }

                if c.name.lowercased().contains(q)
                    || c.image.lowercased().contains(q)
                    || c.status.lowercased().contains(q)
                    || c.id.lowercased().contains(q)
                    || (c.ports?.lowercased().contains(q) ?? false)
                {
                    return true
                }
                if let insp = store.containerInspects["\(host.id):\(c.id)"] {
                    if (insp.compose_project?.lowercased().contains(q) ?? false)
                        || (insp.compose_dir?.lowercased().contains(q) ?? false)
                        || insp.network_endpoints.contains(where: {
                            $0.ip_address.lowercased().contains(q) || $0.network.lowercased().contains(q)
                        })
                        || insp.mounts.contains(where: {
                            $0.source.lowercased().contains(q) || $0.destination.lowercased().contains(q)
                        })
                    {
                        return true
                    }
                }
                return false
            }
            return filtered.isEmpty ? nil : (host, filtered)
        }
    }

    var body: some View {
        GeometryReader { geo in
            let maxDrawerHeight = max(220, geo.size.height - 56)
            let clampedDrawerHeight = min(maxDrawerHeight, max(160, drawerHeight))
            let heightBinding = Binding<CGFloat>(
                get: { clampedDrawerHeight },
                set: { drawerHeight = $0 }
            )

            VStack(spacing: 0) {
                ScrollView {
                    VStack(alignment: .leading, spacing: 16) {
                        // Filter pill strip + quick restore for hidden container drawer
                        HStack(spacing: 8) {
                            ForEach(ContainerFilter.allCases) { f in
                                Button {
                                    filter = f
                                } label: {
                                    Text(f.rawValue)
                                        .font(.system(size: 12, weight: .medium))
                                        .foregroundStyle(filter == f ? PorticoTheme.primaryBtnFg : PorticoTheme.textPrimary)
                                        .padding(.horizontal, 13)
                                        .padding(.vertical, 6)
                                        .background(
                                            filter == f ? PorticoTheme.primaryBtnBg : PorticoTheme.secondaryBtnBg,
                                            in: Capsule()
                                        )
                                        .overlay(
                                            Capsule().strokeBorder(
                                                filter == f ? Color.clear : PorticoTheme.secondaryBtnBorder,
                                                lineWidth: 1
                                            )
                                        )
                                        .contentShape(Capsule())
                                }
                                .buttonStyle(.plain)
                            }

                            Spacer()

                            if store.activeContainerDrawerSession == nil,
                               let lastSession = store.containerDrawerSessions.last {
                                Button {
                                    store.selectContainerDrawerSession(lastSession.id)
                                } label: {
                                    HStack(spacing: 5) {
                                        Circle()
                                            .fill(PorticoTheme.healthy)
                                            .frame(width: 6, height: 6)
                                        Text("展开日志 / 终端抽屉（\(store.containerDrawerSessions.count)）")
                                            .font(.system(size: 11.5, weight: .medium))
                                    }
                                }
                                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            }

                            // Instant in-memory real-time container/host/IP search box
                            HStack(spacing: 6) {
                                Image(systemName: "magnifyingglass")
                                    .font(.system(size: 11))
                                    .foregroundStyle(PorticoTheme.textTertiary)

                                TextField("搜索容器、服务、IP 或宿主机…", text: $searchQuery)
                                    .textFieldStyle(.plain)
                                    .font(.system(size: 12))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .frame(width: 205)

                                if !searchQuery.isEmpty {
                                    Button {
                                        searchQuery = ""
                                    } label: {
                                        Image(systemName: "xmark.circle.fill")
                                            .font(.system(size: 11.5))
                                            .foregroundStyle(PorticoTheme.textTertiary)
                                    }
                                    .buttonStyle(.plain)
                                    .help("清空搜索")
                                }
                            }
                            .padding(.horizontal, 10)
                            .frame(height: 28)
                            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 8, style: .continuous)
                                    .strokeBorder(
                                        trimmedSearchQuery.isEmpty ? PorticoTheme.inputBorder : PorticoTheme.gpuRingFill.opacity(0.55),
                                        lineWidth: 1
                                    )
                            )
                        }

                        if !store.portForwards.isEmpty {
                            ActivePortForwardsStrip(store: store)
                        }

                        if groupedContainers.isEmpty {
                            emptyState
                        } else {
                            ForEach(groupedContainers, id: \.0.id) { host, containers in
                                hostContainerGroupCard(host: host, containers: containers)
                            }
                        }
                    }
                    .frame(maxWidth: 1120, alignment: .leading)
                    .padding(.horizontal, 24)
                    .padding(.top, 6)
                    .padding(.bottom, 28)
                    .frame(maxWidth: .infinity, alignment: .center)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)

                // Bottom-Docked Resizable Multi-Tab Container Log / Shell Drawer
                if let activeSession = store.activeContainerDrawerSession,
                   store.fullScreenTerminalSessionId == nil {
                    DockedContainerTerminalView(
                        store: store,
                        sessions: store.containerDrawerSessions,
                        activeSession: activeSession,
                        height: heightBinding,
                        maxHeight: maxDrawerHeight,
                        onCommitHeight: { committed in
                            UserDefaults.standard.set(Double(committed), forKey: Self.savedDrawerHeightKey)
                        }
                    )
                    .transition(.move(edge: .bottom).combined(with: .opacity))
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .accessibilityIdentifier("portico-page-containers")
        .onAppear {
            Task { await store.probeContainerHosts(silent: true) }
        }
    }

    private var emptyState: some View {
        VStack(spacing: 12) {
            Spacer().frame(height: 56)
            Image(systemName: trimmedSearchQuery.isEmpty ? "square.stack.3d.up" : "magnifyingglass")
                .font(.system(size: 28, weight: .light))
                .foregroundStyle(PorticoTheme.textTertiary)
            Text(trimmedSearchQuery.isEmpty ? "暂无匹配的 Docker 容器" : "未找到包含「\(trimmedSearchQuery)」的容器或宿主机")
                .font(.system(size: 14, weight: .medium))
                .foregroundStyle(PorticoTheme.textPrimary)
            Text(trimmedSearchQuery.isEmpty ? "刷新主机状态后，各设备运行中与已停止的容器将按主机汇聚展示。" : "支持按容器名称、镜像名、端口、内部 IP 或宿主机名称/地址实时筛选。")
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textSecondary)
            if trimmedSearchQuery.isEmpty {
                Button("立即刷新全部主机") {
                    Task { await store.probeAllHosts() }
                }
                .buttonStyle(TahoeSecondaryButtonStyle())
                .padding(.top, 4)
            } else {
                Button("清空搜索") {
                    searchQuery = ""
                }
                .buttonStyle(TahoeSecondaryButtonStyle())
                .padding(.top, 4)
            }
        }
        .frame(maxWidth: .infinity)
        .porticoCard(cornerRadius: 16, padding: 28)
    }

    private func hostContainerGroupCard(host: Host, containers: [ContainerSummary]) -> some View {
        let snap = store.snapshots[host.id]
        let hostAddress = snap?.active_endpoint?.address ?? host.endpoints.first?.address ?? ""
        let isSearching = !trimmedSearchQuery.isEmpty
        let isHostCollapsed = !isSearching && collapsedHostIds.contains(host.id)
        let runningCount = containers.filter { $0.state == "running" }.count

        return VStack(alignment: .leading, spacing: isHostCollapsed ? 0 : 12) {
            HStack(spacing: 8) {
                Button {
                    withAnimation(.easeOut(duration: 0.16)) {
                        if collapsedHostIds.contains(host.id) {
                            collapsedHostIds.remove(host.id)
                        } else {
                            collapsedHostIds.insert(host.id)
                        }
                    }
                } label: {
                    HStack(spacing: 8) {
                        Image(systemName: isHostCollapsed ? "chevron.right" : "chevron.down")
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(width: 14)

                        OsBadgeIcon(kind: DetectedOsKind.detect(host: host, snapshot: snap), size: 15)

                        HighlightedMatchText(
                            text: host.name,
                            query: trimmedSearchQuery,
                            font: .system(size: 14, weight: .semibold),
                            baseColor: PorticoTheme.textPrimary
                        )

                        Text("\(runningCount)/\(containers.count) 运行中")
                            .font(.system(size: 12))
                            .foregroundStyle(PorticoTheme.textTertiary)

                        if !hostAddress.isEmpty {
                            HighlightedMatchText(
                                text: "· \(hostAddress)",
                                query: trimmedSearchQuery,
                                font: PorticoTheme.monoSmall,
                                baseColor: PorticoTheme.textTertiary
                            )
                        }
                    }
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .focusEffectDisabled()

                Spacer()

                Button {
                    Task { await store.probeHost(host, includeDockerStats: true) }
                } label: {
                    Image(systemName: "arrow.clockwise")
                        .font(.system(size: 11))
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .help("刷新「\(host.name)」容器列表与资源占用")

                Button {
                    Task { await store.launchTerminal(for: host, workingDir: host.profile.work_dir) }
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "apple.terminal").font(.system(size: 11))
                        Text("宿主机终端")
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }

            if !isHostCollapsed {
                VStack(spacing: 0) {
                    ForEach(Array(containers.enumerated()), id: \.element.id) { idx, c in
                        let rowKey = "\(host.id):\(c.id)"
                        let isExpanded = expandedKey == rowKey
                        if idx > 0 {
                            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                        }
                        ContainerExpandableRow(
                            store: store,
                            host: host,
                            hostAddress: hostAddress,
                            container: c,
                            highlightQuery: trimmedSearchQuery,
                            isExpanded: isExpanded,
                            inspectInfo: store.containerInspects[rowKey],
                            isInspecting: store.inspectingContainerKeys.contains(rowKey),
                            isBusy: store.busyContainerKeys.contains(rowKey),
                            onToggleExpand: {
                                withAnimation(.easeOut(duration: 0.14)) {
                                    expandedKey = isExpanded ? nil : rowKey
                                }
                                if !isExpanded {
                                    Task { await store.inspectContainer(host: host, containerId: c.id) }
                                }
                            }
                        )
                    }
                }
                .transition(.opacity)
            }
        }
        .clipped()
        .porticoCard(cornerRadius: 16, padding: 20)
    }
}

/// Expandable container row displaying live CPU/RAM/I/O, selectable/copyable container IPs,
/// Compose dir, command, mounts, clickable Web ports, lifecycle controls, port forwarding, and drawer log/shell launch.
struct ContainerExpandableRow: View {
    @ObservedObject var store: AppStore
    let host: Host
    let hostAddress: String
    let container: ContainerSummary
    var highlightQuery: String = ""
    let isExpanded: Bool
    let inspectInfo: ContainerInspectInfo?
    let isInspecting: Bool
    let isBusy: Bool
    let onToggleExpand: () -> Void
    var onLaunchLogs: (() -> Void)? = nil
    var onLaunchShell: (() -> Void)? = nil

    @State private var isHovered = false

    private var isRunning: Bool {
        container.state == "running"
    }

    private var dedupedBindings: [ContainerPortBinding] {
        guard let raw = inspectInfo?.port_bindings, !raw.isEmpty else { return [] }
        var seen = Set<String>()
        var result: [ContainerPortBinding] = []
        for b in raw {
            let key = "\(b.host_port)->\(b.container_port)|\(b.isLocalOnly)"
            if seen.insert(key).inserted {
                result.append(b)
            }
        }
        return result.sorted { $0.host_port < $1.host_port }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            // Primary compact row (click to expand in place)
            HStack(spacing: 10) {
                Image(systemName: isExpanded ? "chevron.down" : "chevron.right")
                    .font(.system(size: 9.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 12)

                Circle()
                    .fill(isRunning ? PorticoTheme.healthy : PorticoTheme.warn)
                    .frame(width: 7, height: 7)

                VStack(alignment: .leading, spacing: 2) {
                    HighlightedMatchText(
                        text: container.name,
                        query: highlightQuery,
                        font: .system(size: 13, weight: .medium),
                        baseColor: PorticoTheme.textPrimary
                    )
                    .lineLimit(1)

                    HighlightedMatchText(
                        text: "\(container.image) · \(container.status)",
                        query: highlightQuery,
                        font: PorticoTheme.monoSmall,
                        baseColor: PorticoTheme.textTertiary
                    )
                    .lineLimit(1)
                }

                Spacer(minLength: 8)

                if isRunning, let cpu = container.cpu_percent, let mem = container.memory_used_bytes {
                    HStack(spacing: 10) {
                        Text(String(format: "CPU %.1f%%", cpu))
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.usageColor(for: cpu / 100.0))

                        let memPctText = container.memory_percent.map { String(format: " (%.1f%%)", $0) } ?? ""
                        let memRatio = (container.memory_percent ?? 0) / 100.0
                        Text("\(formatBytes(mem))\(memPctText)")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(memRatio >= 0.70 ? PorticoTheme.usageColor(for: memRatio) : PorticoTheme.textSecondary)
                    }
                }

                HStack(spacing: 6) {
                    if isRunning {
                        Button("Shell") {
                            openContainerShell()
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        .help("在底部抽屉进入容器内部 Shell")
                    }

                    Button("实时日志") {
                        openContainerLogs()
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .help("在底部抽屉查看容器实时日志")
                }
            }
            .padding(.horizontal, 6)
            .padding(.vertical, 10)
            .background(
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .fill(isHovered && !isExpanded ? PorticoTheme.navHover : Color.clear)
            )
            .contentShape(Rectangle())
            .onHover { isHovered = $0 }
            .onTapGesture(perform: onToggleExpand)

            // Clean in-place disclosure without vertical slide overlap
            if isExpanded {
                expandedDetailView
                    .padding(.leading, 26)
                    .padding(.trailing, 8)
                    .padding(.top, 4)
                    .padding(.bottom, 14)
                    .transition(.opacity)
            }
        }
        .clipped()
    }

    private var expandedDetailView: some View {
        VStack(alignment: .leading, spacing: 12) {
            // Action toolbar: Shell, Logs, Compose Dir Terminal, Restart, Stop/Start, Refresh inspect
            HStack(spacing: 8) {
                if isRunning {
                    Button {
                        openContainerShell()
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: "apple.terminal").font(.system(size: 11))
                            Text("进入容器 Shell")
                        }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                }

                Button {
                    openContainerLogs()
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "doc.text").font(.system(size: 11))
                        Text("实时日志")
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                if let composeDir = inspectInfo?.compose_dir, !composeDir.isEmpty {
                    Button {
                        Task {
                            await store.launchTerminal(
                                for: host,
                                workingDir: composeDir,
                                titleOverride: "\(host.name) · \(inspectInfo?.compose_project ?? container.name)"
                            )
                        }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "folder").font(.system(size: 10.5))
                            Text("编排目录")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .help("在宿主机 Compose 目录打开终端：\(composeDir)")
                }

                Button {
                    openPortForward(
                        remoteHost: dedupedBindings.first != nil ? "127.0.0.1" : (inspectInfo?.network_endpoints.first?.ip_address ?? "127.0.0.1"),
                        remotePort: dedupedBindings.first?.host_port ?? 8080
                    )
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "network").font(.system(size: 10.5))
                        Text("端口映射")
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .help("将该容器端口映射到本机、局域网（0.0.0.0）或指定目标主机")

                if isRunning {
                    Button {
                        Task { await store.performDockerAction(host: host, container: container, action: "restart") }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "arrow.clockwise").font(.system(size: 10.5))
                            Text(isBusy ? "执行中…" : "重启")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    .disabled(isBusy)

                    Button {
                        Task { await store.performDockerAction(host: host, container: container, action: "stop") }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "stop.fill").font(.system(size: 9.5))
                            Text("停止")
                        }
                    }
                    .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                    .disabled(isBusy)
                } else {
                    Button {
                        Task { await store.performDockerAction(host: host, container: container, action: "start") }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "play.fill").font(.system(size: 9.5))
                            Text(isBusy ? "启动中…" : "启动容器")
                        }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                    .disabled(isBusy)
                }

                Spacer()

                Button {
                    Task { await store.inspectContainer(host: host, containerId: container.id, force: true) }
                } label: {
                    Image(systemName: "arrow.triangle.2.circlepath")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                .buttonStyle(.plain)
                .disabled(isInspecting)
                .help("重新查询容器 IP、磁盘占用、挂载与端口")
            }

            // Resource & I/O Telemetry strip (selectable)
            LazyVGrid(columns: [GridItem(.adaptive(minimum: 165, maximum: 250), spacing: 10)], spacing: 8) {
                if let mem = container.memory_used_bytes {
                    let limitStr = container.memory_limit_bytes.map { " / \(formatBytes($0))" } ?? ""
                    let pctStr = container.memory_percent.map { String(format: " · %.1f%%", $0) } ?? ""
                    metricChip(label: "内存占用", value: "\(formatBytes(mem))\(limitStr)\(pctStr)")
                }
                if let net = container.net_io {
                    metricChip(label: "网络 I/O", value: net)
                }
                if let blk = container.block_io {
                    metricChip(label: "磁盘读写 I/O", value: blk)
                }
                if let size = inspectInfo?.size_display {
                    metricChip(label: "容器磁盘体积", value: size)
                } else if isInspecting {
                    metricChip(label: "容器磁盘体积", value: "查询中…")
                }
                if let gpuMb = inspectInfo?.gpu_memory_mb, gpuMb > 0 {
                    metricChip(label: "GPU 显存", value: formatMegabytes(gpuMb))
                }
                if let restart = inspectInfo?.restart_policy {
                    metricChip(label: "重启策略", value: restart)
                }
            }

            // Detailed Selectable & Copyable Metadata (Container ID, IPs, Image, Compose, Workdir, Cmd)
            VStack(alignment: .leading, spacing: 6) {
                detailCopyRow(
                    label: "容器 ID",
                    value: inspectInfo?.full_id ?? container.id,
                    copyLabel: "已复制容器 ID"
                )
                detailCopyRow(
                    label: "镜像",
                    value: inspectInfo?.image ?? container.image,
                    copyLabel: "已复制镜像名"
                )
                if let endpoints = inspectInfo?.network_endpoints, !endpoints.isEmpty {
                    ForEach(endpoints) { ep in
                        let gwHint = ep.gateway.map { "  (网关 \($0))" } ?? ""
                        detailCopyRow(
                            label: "容器 IP",
                            value: "\(ep.ip_address)  ·  \(ep.network)\(gwHint)",
                            copyValue: ep.ip_address,
                            copyLabel: "已复制容器 IP \(ep.ip_address)"
                        )
                    }
                } else if let nets = inspectInfo?.networks, !nets.isEmpty {
                    detailCopyRow(
                        label: "容器网络",
                        value: nets.joined(separator: " · "),
                        copyLabel: "已复制容器网络"
                    )
                }
                if let dir = inspectInfo?.compose_dir, !dir.isEmpty {
                    let projectPrefix = inspectInfo?.compose_project.map { "[\($0)] " } ?? ""
                    detailCopyRow(
                        label: "编排路径",
                        value: "\(projectPrefix)\(dir)",
                        copyValue: dir,
                        copyLabel: "已复制 Compose 路径"
                    )
                }
                if let workdir = inspectInfo?.working_dir, !workdir.isEmpty {
                    detailCopyRow(
                        label: "工作目录",
                        value: workdir,
                        copyLabel: "已复制工作目录"
                    )
                }
                if let cmd = inspectInfo?.command, !cmd.isEmpty {
                    detailCopyRow(
                        label: "启动命令",
                        value: cmd,
                        copyLabel: "已复制启动命令"
                    )
                }
            }
            .padding(11)
            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 9, style: .continuous)
                    .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
            )

            // Published Ports & Direct Web Service Launch
            if !dedupedBindings.isEmpty {
                VStack(alignment: .leading, spacing: 6) {
                    Text("端口映射与服务入口")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(PorticoTheme.textTertiary)

                    HStack(spacing: 6) {
                        ForEach(dedupedBindings) { binding in
                            if !binding.isLocalOnly && !hostAddress.isEmpty {
                                let urlStr = "http://\(hostAddress):\(binding.host_port)"
                                HStack(spacing: 3) {
                                    Button {
                                        if let url = URL(string: urlStr) {
                                            NSWorkspace.shared.open(url)
                                        }
                                    } label: {
                                        HStack(spacing: 4) {
                                            Text(":\(String(binding.host_port)) → \(binding.container_port)")
                                                .font(PorticoTheme.monoSmall)
                                            Image(systemName: "arrow.up.right")
                                                .font(.system(size: 9, weight: .semibold))
                                        }
                                        .foregroundStyle(PorticoTheme.gpuRingFill)
                                        .padding(.leading, 9)
                                        .padding(.trailing, 5)
                                        .padding(.vertical, 4)
                                    }
                                    .buttonStyle(.plain)
                                    .help("在浏览器打开 \(urlStr)")

                                    Button {
                                        openPortForward(remoteHost: "127.0.0.1", remotePort: binding.host_port)
                                    } label: {
                                        Text("映射")
                                            .font(.system(size: 10, weight: .medium))
                                            .foregroundStyle(PorticoTheme.textSecondary)
                                            .padding(.horizontal, 6)
                                            .padding(.vertical, 2)
                                            .background(PorticoTheme.subBg, in: Capsule())
                                    }
                                    .buttonStyle(.plain)
                                    .padding(.trailing, 4)
                                    .help("将此端口映射到本机、内网或指定主机")
                                }
                                .background(PorticoTheme.cardBg, in: Capsule())
                                .overlay(Capsule().strokeBorder(PorticoTheme.gpuRingFill.opacity(0.35), lineWidth: 1))
                            } else {
                                HStack(spacing: 3) {
                                    Button {
                                        let text = "\(binding.host_ip):\(binding.host_port)"
                                        store.copyText(text, toast: "已复制端口 \(text)")
                                    } label: {
                                        Text("\(binding.host_ip):\(String(binding.host_port)) → \(binding.container_port)")
                                            .font(PorticoTheme.monoSmall)
                                            .foregroundStyle(PorticoTheme.textSecondary)
                                            .padding(.leading, 9)
                                            .padding(.trailing, 5)
                                            .padding(.vertical, 4)
                                    }
                                    .buttonStyle(.plain)
                                    .help("仅本机监听端口，点击复制")

                                    Button {
                                        openPortForward(remoteHost: "127.0.0.1", remotePort: binding.host_port)
                                    } label: {
                                        Text("映射")
                                            .font(.system(size: 10, weight: .medium))
                                            .foregroundStyle(PorticoTheme.gpuRingFill)
                                            .padding(.horizontal, 6)
                                            .padding(.vertical, 2)
                                            .background(PorticoTheme.subBg, in: Capsule())
                                    }
                                    .buttonStyle(.plain)
                                    .padding(.trailing, 4)
                                    .help("将此仅本机端口映射到本机或局域网共享访问")
                                }
                                .background(PorticoTheme.cardBg, in: Capsule())
                                .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                            }
                        }
                    }
                }
            } else if let rawPorts = container.ports, !rawPorts.isEmpty {
                Text("端口：\(rawPorts)")
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .textSelection(.enabled)
            }

            // Mounts (Volumes & Bind Mounts) — selectable text + quick copy host path
            if let mounts = inspectInfo?.mounts, !mounts.isEmpty {
                VStack(alignment: .leading, spacing: 5) {
                    Text("挂载卷与目录（\(mounts.count)）")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(PorticoTheme.textTertiary)

                    VStack(alignment: .leading, spacing: 5) {
                        ForEach(mounts) { m in
                            HStack(spacing: 8) {
                                Text(m.read_write ? "RW" : "RO")
                                    .font(.system(size: 9.5, weight: .semibold, design: .monospaced))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                                    .padding(.horizontal, 5)
                                    .padding(.vertical, 1.5)
                                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 4, style: .continuous))

                                Text("\(m.source)  →  \(m.destination)")
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .textSelection(.enabled)
                                    .lineLimit(2)

                                Spacer(minLength: 6)

                                InlineCopyButton(
                                    text: m.source,
                                    helpText: "复制宿主机路径 \(m.source)",
                                    onCopied: { store.showToast("已复制路径 \(m.source)") }
                                )
                            }
                        }
                    }
                    .padding(10)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 9, style: .continuous)
                            .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                    )
                }
            }
        }
        .padding(14)
        .background(PorticoTheme.subBg.opacity(0.65), in: RoundedRectangle(cornerRadius: 11, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 11, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }

    private func detailCopyRow(
        label: String,
        value: String,
        copyValue: String? = nil,
        copyLabel: String
    ) -> some View {
        let toCopy = copyValue ?? value
        return HStack(alignment: .top, spacing: 10) {
            Text(label)
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textTertiary)
                .frame(width: 56, alignment: .leading)

            Text(value)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textPrimary)
                .textSelection(.enabled)
                .lineLimit(2)
                .frame(maxWidth: .infinity, alignment: .leading)

            InlineCopyButton(
                text: toCopy,
                helpText: "复制",
                onCopied: { store.showToast(copyLabel) }
            )
        }
    }

    private func metricChip(label: String, value: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(label)
                .font(.system(size: 10.5))
                .foregroundStyle(PorticoTheme.textTertiary)
            Text(value)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textPrimary)
                .textSelection(.enabled)
                .lineLimit(1)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }

    private func openPortForward(remoteHost: String, remotePort: UInt16) {
        store.portForwardDraft = PortForwardDraft(
            sourceHost: host,
            remoteTargetHost: remoteHost,
            remotePort: remotePort,
            serviceLabel: "\(host.name) · \(container.name)"
        )
    }

    private func openContainerLogs() {
        if let onLaunchLogs {
            onLaunchLogs()
            return
        }
        Task {
            await store.launchContainerDrawerSession(
                for: host,
                remoteCommand: "docker logs --tail 100 -f \(container.id)",
                title: "\(container.name) · 日志"
            )
        }
    }

    private func openContainerShell() {
        if let onLaunchShell {
            onLaunchShell()
            return
        }
        Task {
            await store.launchContainerDrawerSession(
                for: host,
                remoteCommand: "docker exec -it \(container.id) sh -c 'command -v bash >/dev/null 2>&1 && exec bash || exec sh'",
                title: "\(container.name) · Shell"
            )
        }
    }
}
