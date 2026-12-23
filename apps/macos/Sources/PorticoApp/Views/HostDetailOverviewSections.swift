import AppKit
import SwiftUI

/// Connection failure diagnostic card with macOS local-network guidance and deep step-by-step probe.
struct HostConnectionDiagnosticCard: View {
    @ObservedObject var store: AppStore
    let host: Host
    let primaryAddress: String
    let primaryPort: UInt16
    let errorMessage: String
    @Binding var runningDiagnostic: Bool
    @Binding var diagnosticReport: HostDiagnosticReport?

    var body: some View {
        let lower = errorMessage.lowercased()
        let isLikelyLocalNet = ConnectionDiagnostics.isPrivateLanHost(primaryAddress)
            && (lower.contains("local network") || lower.contains("unreachable"))

        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 8) {
                Image(systemName: "exclamationmark.triangle.fill")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.warn)
                Text("连接诊断")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.warn)

                Spacer()

                if isLikelyLocalNet || (diagnosticReport?.likelyLocalNetworkBlocked == true) {
                    Button {
                        ConnectionDiagnostics.openLocalNetworkSettings()
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: "gearshape").font(.system(size: 10.5))
                            Text("打开本地网络设置")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }

                Button {
                    guard !primaryAddress.isEmpty else { return }
                    runningDiagnostic = true
                    Task {
                        let report = await ConnectionDiagnostics.diagnose(address: primaryAddress, port: primaryPort)
                        diagnosticReport = report
                        runningDiagnostic = false
                        // Re-probe via daemon right after triggering permission/check
                        await store.probeHost(host)
                    }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "stethoscope").font(.system(size: 10.5))
                        Text(runningDiagnostic ? "排查中…" : "深度排查")
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(runningDiagnostic || primaryAddress.isEmpty)
            }

            Text(errorMessage)
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.warn)
                .fixedSize(horizontal: false, vertical: true)
                .textSelection(.enabled)

            if isLikelyLocalNet && diagnosticReport == nil {
                Text("提示：在 macOS 上访问局域网 IP（如 \(primaryAddress)）需要授予 Portico「本地网络」权限；如果终端可以 ping 通但这里提示不可达，请点击上方「打开本地网络设置」允许 Portico 访问后刷新。")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            if let report = diagnosticReport {
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                VStack(alignment: .leading, spacing: 6) {
                    ForEach(report.steps) { step in
                        HStack(alignment: .top, spacing: 8) {
                            Image(systemName: step.status == .pass ? "checkmark.circle.fill" : (step.status == .warn ? "exclamationmark.circle.fill" : "xmark.circle.fill"))
                                .font(.system(size: 11.5))
                                .foregroundStyle(step.status == .pass ? PorticoTheme.healthy : (step.status == .warn ? PorticoTheme.warn : PorticoTheme.danger))
                                .padding(.top, 1)

                            Text(step.stage)
                                .font(.system(size: 11.5, weight: .medium, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .frame(width: 118, alignment: .leading)

                            Text(step.detail)
                                .font(.system(size: 11.5))
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }

                    Text("诊断结论：\(report.summary)")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(.top, 4)
                }
            }
        }
        .padding(14)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
    }
}

/// Shared human & AI host profile card displaying hardware, purpose, cautions, and workspaces.
struct HostProfileOverviewCard: View {
    @ObservedObject var store: AppStore
    let host: Host

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            let p = host.profile
            HStack(spacing: 6) {
                Text("设备画像")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Text(dossierSourceLabel(for: p))
                    .font(.system(size: 10, weight: .medium))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .padding(.horizontal, 6)
                    .padding(.vertical, 1.5)
                    .background(PorticoTheme.subBg, in: Capsule())
                Spacer()
                Button("编辑") {
                    store.selectedHostId = host.id
                    store.showProfileSheet = true
                }
                .buttonStyle(.plain)
                .font(.system(size: 11.5, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)
                .underline()
            }

            if p.purpose == nil && p.architecture == nil && p.hardware == nil && p.work_dir == nil && p.notes == nil && p.key_services.isEmpty && p.cautions.isEmpty && p.workspaces.isEmpty {
                Text("AI 在探索或变更这台主机时会自动沉淀定位、架构链路、项目路径与硬件红线；也可点“编辑”手动设定（人工编辑项受保护）。")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .fixedSize(horizontal: false, vertical: true)
                    .lineSpacing(2)
            } else {
                Grid(alignment: .leading, horizontalSpacing: 14, verticalSpacing: 6) {
                    if let hw = p.hardware {
                        profileRow("硬件", hw)
                    }
                    if let purpose = p.purpose {
                        profileRow("定位", purpose)
                    }
                    if let dir = p.work_dir {
                        profileRow("工作目录", dir, mono: true)
                    }
                    if !p.key_services.isEmpty {
                        profileRow("关键服务", p.key_services.joined(separator: ", "))
                    }
                    if let notes = p.notes {
                        profileRow("备注", notes)
                    }
                }

                if let arch = p.architecture, !arch.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1).padding(.vertical, 4)
                    VStack(alignment: .leading, spacing: 4) {
                        Text("架构链路与设计备忘")
                            .font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        Text(arch)
                            .font(.system(size: 12))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .lineSpacing(3)
                            .fixedSize(horizontal: false, vertical: true)
                            .textSelection(.enabled)
                    }
                }

                if !p.cautions.isEmpty {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1).padding(.vertical, 4)
                    VStack(alignment: .leading, spacing: 5) {
                        ForEach(p.cautions, id: \.self) { caution in
                            HStack(alignment: .top, spacing: 6) {
                                Image(systemName: "shield.lefthalf.filled")
                                    .font(.system(size: 11))
                                    .padding(.top, 2)
                                Text(caution)
                                    .font(.system(size: 12))
                                    .fixedSize(horizontal: false, vertical: true)
                            }
                            .foregroundStyle(PorticoTheme.warn)
                        }
                    }
                }
                if !p.workspaces.isEmpty {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1).padding(.vertical, 4)
                    VStack(alignment: .leading, spacing: 6) {
                        Text("远程研发工作区 (Workspaces)")
                            .font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        ForEach(p.workspaces) { ws in
                            HStack(spacing: 8) {
                                Image(systemName: "folder.badge.gearshape")
                                    .font(.system(size: 11))
                                    .foregroundStyle(PorticoTheme.textSecondary)
                                VStack(alignment: .leading, spacing: 1) {
                                    Text(ws.name)
                                        .font(.system(size: 12, weight: .semibold))
                                        .foregroundStyle(PorticoTheme.textPrimary)
                                    Text(ws.root + (ws.build_cmd.map { " · build: \($0)" } ?? ""))
                                        .font(.system(size: 11, design: .monospaced))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                        .lineLimit(1)
                                        .truncationMode(.middle)
                                }
                                Spacer()
                                Button("终端") {
                                    Task {
                                        await store.launchTerminal(for: host, workingDir: ws.root, docked: true)
                                    }
                                }
                                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            }
                        }
                    }
                }
            }
        }
        .padding(14)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }

    private func dossierSourceLabel(for profile: HostProfile) -> String {
        guard let by = profile.dossier_updated_by?.trimmingCharacters(in: .whitespacesAndNewlines),
              !by.isEmpty
        else { return "AI 活体档案" }
        if by == "human" { return "人工维护" }
        if by.hasPrefix("agent:") {
            let name = String(by.dropFirst("agent:".count))
            return name.isEmpty ? "AI 维护" : "AI 维护 · \(name)"
        }
        return "AI 维护"
    }

    private func profileRow(_ label: String, _ value: String, mono: Bool = false) -> some View {
        GridRow {
            Text(label)
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textTertiary)
                .frame(width: 60, alignment: .leading)
            Text(value)
                .font(mono ? PorticoTheme.monoSmall : .system(size: 12))
                .foregroundStyle(PorticoTheme.textPrimary)
                .fixedSize(horizontal: false, vertical: true)
                .textSelection(.enabled)
        }
    }
}

/// Multi-endpoint smart routing card with live latency probes and per-endpoint lock controls.
struct HostEndpointsOverviewCard: View {
    @ObservedObject var store: AppStore
    let host: Host
    let snapshot: HostSnapshot?
    let selection: EndpointSelection?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("多入口智能选路")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                if let fp = host.fingerprint {
                    Text(fp)
                        .font(.system(size: 10, design: .monospaced))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .textSelection(.enabled)
                        .frame(maxWidth: 190, alignment: .trailing)
                }
            }

            VStack(spacing: 6) {
                ForEach(host.endpoints) { ep in
                    let probe = selection?.candidates.first(where: { $0.endpoint_id == ep.id })
                    let isActive = snapshot?.active_endpoint?.endpoint_id == ep.id
                    HStack(spacing: 7) {
                        Circle()
                            .fill(probe == nil ? PorticoTheme.textTertiary.opacity(0.4) : (probe!.reachable ? PorticoTheme.healthy : PorticoTheme.warn))
                            .frame(width: 6, height: 6)

                        Text(ep.label)
                            .font(.system(size: 11.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .fixedSize()

                        Text("\(ep.address):\(String(ep.port))")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .lineLimit(1)
                            .truncationMode(.middle)
                            .textSelection(.enabled)

                        InlineCopyButton(
                            text: ep.address,
                            helpText: "复制地址 \(ep.address)",
                            onCopied: { store.showToast("已复制地址 \(ep.address)") }
                        )

                        Spacer(minLength: 4)

                        if isActive, let rtt = snapshot?.active_endpoint?.rtt_ms {
                            Text("已命中 · \(rtt)ms")
                                .font(.system(size: 10, weight: .medium))
                                .foregroundStyle(PorticoTheme.latencyColor(for: rtt))
                                .padding(.horizontal, 7)
                                .padding(.vertical, 2)
                                .background(PorticoTheme.subBg, in: Capsule())
                                .fixedSize()
                                .help("延迟评级：\(PorticoTheme.latencyLevelLabel(for: rtt))")
                        } else if let p = probe {
                            if p.reachable {
                                Text("\(p.rtt_ms ?? 0)ms")
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            } else {
                                Text(p.error ?? "不可达")
                                    .font(.system(size: 10.5))
                                    .foregroundStyle(PorticoTheme.warn)
                                    .lineLimit(1)
                            }
                        }

                        Button(ep.locked ? "解锁" : "锁定") {
                            Task {
                                await store.lockEndpoint(host: host, label: ep.locked ? nil : ep.label)
                            }
                        }
                        .buttonStyle(.plain)
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .fixedSize()
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 7)
                    .background(PorticoTheme.subBg.opacity(0.65), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                }
            }
        }
        .padding(14)
        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
    }
}

/// Concise Docker daemon unavailability / permission diagnostic card.
struct HostDockerDiagnosticCard: View {
    let username: String
    let rawError: String

    private var statusLine: String {
        let parts = rawError.components(separatedBy: " | ")
        if parts.count >= 2 {
            return parts[0]
        }
        if rawError.contains("Docker Server") || rawError.contains("Docker Desktop") {
            return rawError
        }
        let lower = rawError.lowercased()
        if lower.contains("desktop/docker.sock") {
            return "Docker Desktop 未启动"
        }
        if lower.contains("permission denied") {
            return "Docker 权限不足（当前用户 \(username) 无法访问 docker.sock）"
        }
        if lower.contains("cannot connect") || lower.contains("failed to connect") || lower.contains("no such file") {
            return "Docker 未启动"
        }
        return rawError
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Docker 容器")
                .font(.system(size: 12, weight: .semibold))
                .foregroundStyle(PorticoTheme.textSecondary)

            HStack(spacing: 9) {
                Image(systemName: "shippingbox")
                    .font(.system(size: 12.5))
                    .foregroundStyle(PorticoTheme.textTertiary)

                Text(statusLine)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)

                Spacer()
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 12)
            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
        }
    }
}

/// Searchable Docker containers list used inside the Host Detail services inspector.
struct HostContainersSectionView: View {
    @ObservedObject var store: AppStore
    let host: Host
    let primaryAddress: String
    let containers: [ContainerSummary]
    @Binding var expandedContainerKey: String?
    @Binding var searchQuery: String

    var body: some View {
        let q = searchQuery.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let filtered = q.isEmpty ? containers : containers.filter { c in
            c.name.lowercased().contains(q)
                || c.image.lowercased().contains(q)
                || c.status.lowercased().contains(q)
                || (c.ports?.lowercased().contains(q) ?? false)
        }

        VStack(alignment: .leading, spacing: 10) {
            if containers.count > 4 {
                HStack(spacing: 5) {
                    Image(systemName: "magnifyingglass")
                        .font(.system(size: 10))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    TextField("筛选容器名、镜像或端口…", text: $searchQuery)
                        .textFieldStyle(.plain)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .frame(maxWidth: 240)
                    if !searchQuery.isEmpty {
                        Button { searchQuery = "" } label: {
                            Image(systemName: "xmark.circle.fill")
                                .font(.system(size: 10.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                        .buttonStyle(.plain)
                    }
                    Spacer()
                }
                .padding(.horizontal, 10)
                .frame(height: 28)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
            }

            if filtered.isEmpty {
                Text("未找到匹配「\(searchQuery)」的容器")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .padding(.vertical, 20)
                    .frame(maxWidth: .infinity)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            } else {
                VStack(spacing: 0) {
                    ForEach(Array(filtered.enumerated()), id: \.element.id) { idx, c in
                        let rowKey = "\(host.id):\(c.id)"
                        let isExpanded = expandedContainerKey == rowKey
                        if idx > 0 {
                            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                        }
                        ContainerExpandableRow(
                            store: store,
                            host: host,
                            hostAddress: primaryAddress,
                            container: c,
                            highlightQuery: searchQuery.trimmingCharacters(in: .whitespacesAndNewlines),
                            isExpanded: isExpanded,
                            inspectInfo: store.containerInspects[rowKey],
                            isInspecting: store.inspectingContainerKeys.contains(rowKey),
                            isBusy: store.busyContainerKeys.contains(rowKey),
                            onToggleExpand: {
                                withAnimation(.easeOut(duration: 0.14)) {
                                    expandedContainerKey = isExpanded ? nil : rowKey
                                }
                                if !isExpanded {
                                    Task { await store.inspectContainer(host: host, containerId: c.id) }
                                }
                            },
                            onLaunchLogs: {
                                Task {
                                    await store.launchTerminal(
                                        for: host,
                                        remoteCommand: "docker logs --tail 100 -f \(c.id)",
                                        titleOverride: "\(c.name) · 日志",
                                        docked: true,
                                        forceNew: true
                                    )
                                }
                            },
                            onLaunchShell: {
                                Task {
                                    await store.launchTerminal(
                                        for: host,
                                        remoteCommand: "docker exec -it \(c.id) sh -c 'command -v bash >/dev/null 2>&1 && exec bash || exec sh'",
                                        titleOverride: "\(c.name) · Shell",
                                        docked: true,
                                        forceNew: true
                                    )
                                }
                            }
                        )
                    }
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 6)
                .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            }
        }
    }
}

/// Color-coded semantic menu row used inside the top-right Host Detail popover menu.
struct HostDetailMenuRow: View {
    let title: String
    let symbol: String
    let iconColor: Color
    var isDestructive: Bool = false
    let action: () -> Void

    @State private var isHovered = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 9) {
                Image(systemName: symbol)
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(iconColor)
                    .frame(width: 16, alignment: .center)

                Text(title)
                    .font(.system(size: 12.5, weight: isDestructive ? .medium : .regular))
                    .foregroundStyle(isDestructive ? PorticoTheme.danger : PorticoTheme.textPrimary)

                Spacer(minLength: 4)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 7)
            .background(
                RoundedRectangle(cornerRadius: 6, style: .continuous)
                    .fill(isHovered ? (isDestructive ? PorticoTheme.dangerSoft : PorticoTheme.navHover) : Color.clear)
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .onHover { isHovered = $0 }
    }
}
