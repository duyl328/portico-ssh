import AppKit
import SwiftUI

/// Collapsible auto-detected Server Hardware & OS Spec Card (default collapsed, click any item to copy).
struct HostSystemSpecsCard: View {
    let snapshot: HostSnapshot
    var compact: Bool = false
    let onCopy: (String, String) -> Void

    @State private var isExpanded = false

    private var sys: SystemInfo? { snapshot.system_info }
    private var gpus: [GpuUsage] { snapshot.gpus }
    private var memTotal: UInt64? { snapshot.memory?.total_bytes }

    private var summaryChips: [String] {
        var items: [String] = []
        if let os = sys?.os_name { items.append(os) }
        if let cores = sys?.cpu_cores { items.append("\(cores) 核") }
        if let mem = memTotal { items.append("\(formatBytes(mem)) 内存") }
        if let firstGpu = gpus.first { items.append(firstGpu.name) }
        return items
    }

    var body: some View {
        if sys != nil || !gpus.isEmpty || memTotal != nil {
            VStack(alignment: .leading, spacing: 0) {
                Button {
                    withAnimation(.easeOut(duration: 0.18)) {
                        isExpanded.toggle()
                    }
                } label: {
                    HStack(spacing: 10) {
                        Image(systemName: isExpanded ? "chevron.down" : "chevron.right")
                            .font(.system(size: 10, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(width: 12)

                        Text("服务器配置")
                            .font(.system(size: 12.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)

                        if !isExpanded && !compact && !summaryChips.isEmpty {
                            Text(summaryChips.joined(separator: " · "))
                                .font(.system(size: 11.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .lineLimit(1)
                        }

                        Spacer(minLength: 8)

                        if let up = sys?.uptime_secs {
                            Text("已运行 \(formatUptime(up))")
                                .font(.system(size: 11, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }

                        Text(isExpanded ? "收起" : "展开")
                            .font(.system(size: 11.5))
                            .foregroundStyle(PorticoTheme.textSecondary)
                    }
                    .padding(.horizontal, 14)
                    .padding(.vertical, 11)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)

                if isExpanded {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                    VStack(spacing: 2) {
                        if let os = sys?.os_name {
                            let extra = [sys?.arch, sys?.kernel].compactMap { $0 }.joined(separator: " · ")
                            let fullOs = extra.isEmpty ? os : "\(os)（\(extra)）"
                            CopyableSpecRow(label: "系统", value: fullOs) {
                                onCopy(fullOs, "已复制系统信息")
                            }
                        }
                        if let cpu = sys?.cpu_model {
                            let cores = sys?.cpu_cores.map { " · \($0) 核" } ?? ""
                            let fullCpu = "\(cpu)\(cores)"
                            CopyableSpecRow(label: "处理器", value: fullCpu) {
                                onCopy(fullCpu, "已复制处理器型号")
                            }
                        } else if let cores = sys?.cpu_cores {
                            let fullCpu = "\(cores) 核"
                            CopyableSpecRow(label: "处理器", value: fullCpu) {
                                onCopy(fullCpu, "已复制处理器核数")
                            }
                        }
                        if !gpus.isEmpty {
                            let gpuDesc = gpus.map { gpu -> String in
                                if let totalMb = gpu.memory_total_mb, totalMb > 0 {
                                    return "\(gpu.name)（\(formatMegabytes(totalMb)) 显存）"
                                }
                                return gpu.name
                            }.joined(separator: " / ")
                            CopyableSpecRow(label: "显卡", value: gpuDesc) {
                                onCopy(gpuDesc, "已复制显卡信息")
                            }
                        }
                        if let mem = memTotal {
                            let memValue: String = {
                                if let spec = sys?.memory_spec, !spec.isEmpty {
                                    return "\(formatBytes(mem)) · \(spec)"
                                }
                                return formatBytes(mem)
                            }()
                            CopyableSpecRow(label: "物理内存", value: memValue, mono: true) {
                                onCopy(memValue, "已复制内存规格与型号")
                            }
                        } else if let spec = sys?.memory_spec, !spec.isEmpty {
                            CopyableSpecRow(label: "物理内存", value: spec, mono: true) {
                                onCopy(spec, "已复制内存规格与型号")
                            }
                        }
                        if let board = sys?.board_model, !board.isEmpty {
                            CopyableSpecRow(label: "主板", value: board) {
                                onCopy(board, "已复制主板型号")
                            }
                        }
                    }
                    .padding(.horizontal, 8)
                    .padding(.vertical, 8)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
        }
    }
}

/// Quiet click-to-copy spec row: no hover highlight or tooltip; shows inline `已复制` on click.
struct CopyableSpecRow: View {
    let label: String
    let value: String
    var mono: Bool = false
    let onCopy: () -> Void

    @State private var copied = false

    var body: some View {
        Button {
            onCopy()
            copied = true
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.3) {
                copied = false
            }
        } label: {
            HStack(spacing: 14) {
                Text(label)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 60, alignment: .leading)

                Text(value)
                    .font(mono ? PorticoTheme.monoSmall : .system(size: 12))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(2)
                    .multilineTextAlignment(.leading)

                Spacer(minLength: 8)

                if copied {
                    HStack(spacing: 3) {
                        Image(systemName: "checkmark")
                            .font(.system(size: 10, weight: .semibold))
                        Text("已复制")
                            .font(.system(size: 11, weight: .medium))
                    }
                    .foregroundStyle(PorticoTheme.healthy)
                }
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 5.5)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
    }
}

/// Horizontal ring-left / structured-list-right telemetry overview + multi-disk storage bars
/// using Portico's 3-tier semantic color scale (green/teal → amber → red).
struct HostTelemetrySection: View {
    let snapshot: HostSnapshot
    var compactColumn: Bool = false

    private var realDisks: [DiskUsage] {
        snapshot.disks.filter {
            $0.mount_point != "/boot/efi" && !$0.mount_point.hasPrefix("/boot/efi/")
        }
    }

    var body: some View {
        let mem = snapshot.memory
        let gpus = snapshot.gpus
        let primaryGpu = gpus.first
        let cpuRatio = snapshot.cpu_percent.map { min(max($0 / 100.0, 0), 1) }
        let gpuUtilRatio = primaryGpu?.utilization_percent.map { min(max($0 / 100.0, 0), 1) }
        let ramRatio = mem.map { usageRatio(used: $0.used_bytes, total: $0.total_bytes) }
        let vramRatio: Double? = {
            guard let used = primaryGpu?.memory_used_mb, let total = primaryGpu?.memory_total_mb, total > 0 else { return nil }
            return min(max(Double(used) / Double(total), 0), 1)
        }()

        let disks = realDisks
        let totalDiskBytes = disks.reduce(UInt64(0)) { $0 + $1.total_bytes }
        let usedDiskBytes = disks.reduce(UInt64(0)) { $0 + $1.used_bytes }
        let freeDiskBytes = totalDiskBytes > usedDiskBytes ? totalDiskBytes - usedDiskBytes : 0
        let totalDiskRatio: Double? = totalDiskBytes > 0 ? usageRatio(used: usedDiskBytes, total: totalDiskBytes) : nil

        return VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 10) {
                Text("实时资源采样")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textSecondary)

                Spacer()

                if let net = snapshot.network {
                    HStack(spacing: 10) {
                        HStack(spacing: 3) {
                            Image(systemName: "arrow.down")
                                .font(.system(size: 9.5, weight: .semibold))
                                .foregroundStyle(PorticoTheme.healthy)
                            Text(formatNetworkSpeed(net.rx_bytes_per_sec))
                                .font(.system(size: 11, weight: .medium, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textPrimary)
                        }

                        HStack(spacing: 3) {
                            Image(systemName: "arrow.up")
                                .font(.system(size: 9.5, weight: .semibold))
                                .foregroundStyle(PorticoTheme.gpuRingFill)
                            Text(formatNetworkSpeed(net.tx_bytes_per_sec))
                                .font(.system(size: 11, weight: .medium, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textPrimary)
                        }
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 4)
                    .background(PorticoTheme.cardBg, in: Capsule())
                    .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                    .help("实时整机网络吞吐（非环回网卡汇总）· 累计 ↓ \(formatBytes(net.rx_bytes_total)) / ↑ \(formatBytes(net.tx_bytes_total))")
                }
            }

            // Adaptive 3-card layout: horizontal 3-column in full Overview, vertical 1-column stack in split left pane
            let ringSize: CGFloat = compactColumn ? 42 : 50
            let cardMinHeight: CGFloat = compactColumn ? 64 : 78
            let cardVPad: CGFloat = compactColumn ? 10 : 12
            let computeCard = HStack(spacing: 12) {
                MetricRingView(
                    progress: cpuRatio,
                    caption: "",
                    secondaryProgress: gpuUtilRatio,
                    showCaption: false,
                    size: ringSize
                )

                VStack(alignment: .leading, spacing: 3.5) {
                    Text(primaryGpu != nil ? "CPU / GPU" : "CPU 负载")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)

                    if let cpu = snapshot.cpu_percent, let r = cpuRatio {
                        let coresHint = snapshot.system_info?.cpu_cores.map { " · \($0)核" } ?? ""
                        ringLegendLine(
                            color: PorticoTheme.usageColor(for: r, isSecondary: false),
                            text: String(format: "CPU %.1f%%%@", cpu, coresHint)
                        )
                    } else {
                        ringLegendLine(color: PorticoTheme.ringTrack, text: "CPU -")
                    }

                    if let gpu = primaryGpu {
                        let utilStr = gpu.utilization_percent.map { String(format: "%.0f%%", $0) } ?? "-"
                        let tempStr = gpu.temperature_celsius.map { String(format: " · %.0f°C", $0) } ?? ""
                        let gpuColor: Color = {
                            if (gpu.temperature_celsius ?? 0) >= 85 { return PorticoTheme.danger }
                            if (gpu.temperature_celsius ?? 0) >= 75 { return PorticoTheme.warn }
                            return PorticoTheme.usageColor(for: gpuUtilRatio ?? 0, isSecondary: true)
                        }()
                        ringLegendLine(color: gpuColor, text: "GPU \(utilStr)\(tempStr)")
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(.horizontal, 13)
            .padding(.vertical, cardVPad)
            .frame(maxWidth: .infinity, minHeight: cardMinHeight, alignment: .leading)
            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))

            let memoryCard = HStack(spacing: 12) {
                MetricRingView(
                    progress: ramRatio,
                    caption: "",
                    secondaryProgress: vramRatio,
                    showCaption: false,
                    size: ringSize
                )

                VStack(alignment: .leading, spacing: 3.5) {
                    Text(vramRatio != nil ? "内存 / 显存" : "内存")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)

                    if let m = mem, let r = ramRatio {
                        ringLegendLine(
                            color: PorticoTheme.usageColor(for: r, isSecondary: false),
                            text: "内存 \(formatBytes(m.used_bytes)) / \(formatBytes(m.total_bytes))"
                        )
                    } else {
                        ringLegendLine(color: PorticoTheme.ringTrack, text: "内存 -")
                    }

                    if let usedMb = primaryGpu?.memory_used_mb, let totalMb = primaryGpu?.memory_total_mb, totalMb > 0, let vr = vramRatio {
                        ringLegendLine(
                            color: PorticoTheme.usageColor(for: vr, isSecondary: true),
                            text: "显存 \(formatMegabytes(usedMb)) / \(formatMegabytes(totalMb))"
                        )
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(.horizontal, 13)
            .padding(.vertical, cardVPad)
            .frame(maxWidth: .infinity, minHeight: cardMinHeight, alignment: .leading)
            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))

            let storageTitle: String = {
                if disks.count > 1 { return "总存储（\(disks.count) 盘）" }
                if let only = disks.first { return "存储 · \(only.mount_point)" }
                return "存储空间"
            }()
            let storageCard = HStack(spacing: 12) {
                MetricRingView(
                    progress: totalDiskRatio,
                    caption: "",
                    showCaption: false,
                    size: ringSize,
                    isDisk: true
                )

                VStack(alignment: .leading, spacing: 3.5) {
                    Text(storageTitle)
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .lineLimit(1)

                    if totalDiskBytes > 0, let dr = totalDiskRatio {
                        ringLegendLine(
                            color: PorticoTheme.diskUsageColor(for: dr),
                            text: "已用 \(formatBytes(usedDiskBytes)) / \(formatBytes(totalDiskBytes))"
                        )
                        ringLegendLine(
                            color: PorticoTheme.ringTrack,
                            text: "可用 \(formatBytes(freeDiskBytes))"
                        )
                    } else {
                        ringLegendLine(color: PorticoTheme.ringTrack, text: "磁盘 -")
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(.horizontal, 13)
            .padding(.vertical, cardVPad)
            .frame(maxWidth: .infinity, minHeight: cardMinHeight, alignment: .leading)
            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))

            if compactColumn {
                VStack(spacing: 8) {
                    computeCard
                    memoryCard
                    storageCard
                }
            } else {
                HStack(spacing: 10) {
                    computeCard
                    memoryCard
                    storageCard
                }
            }

            // Multi-GPU breakdown ONLY when a workstation has 2+ GPUs
            if gpus.count > 1 {
                VStack(alignment: .leading, spacing: 8) {
                    Text("多卡详情（\(gpus.count) 张 GPU）")
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)

                    VStack(spacing: 8) {
                        ForEach(Array(gpus.enumerated()), id: \.offset) { idx, gpu in
                            HStack(spacing: 10) {
                                Text("GPU \(idx) · \(gpu.name)")
                                    .font(.system(size: 12, weight: .medium))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                Spacer()
                                if let util = gpu.utilization_percent {
                                    Text(String(format: "%.0f%%", util))
                                        .font(PorticoTheme.monoSmall)
                                        .foregroundStyle(PorticoTheme.usageColor(for: util / 100.0, isSecondary: true))
                                }
                                if let used = gpu.memory_used_mb, let total = gpu.memory_total_mb, total > 0 {
                                    Text("\(formatMegabytes(used))/\(formatMegabytes(total))")
                                        .font(PorticoTheme.monoSmall)
                                        .foregroundStyle(PorticoTheme.usageColor(for: Double(used) / Double(total), isSecondary: true))
                                }
                                if let temp = gpu.temperature_celsius {
                                    Text(String(format: "%.0f°C", temp))
                                        .font(PorticoTheme.monoSmall)
                                        .foregroundStyle(temp >= 85 ? PorticoTheme.danger : (temp >= 75 ? PorticoTheme.warn : PorticoTheme.textTertiary))
                                }
                            }
                        }
                    }
                    .padding(14)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                }
            }

            // Compact 2-column Disks breakdown ONLY when 2+ volumes are mounted
            // (single-disk hosts already show full occupancy right in the Storage ring card above)
            if disks.count > 1 {
                VStack(alignment: .leading, spacing: 8) {
                    Text("磁盘与外置存储（\(disks.count)）")
                        .font(.system(size: 11.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)

                    LazyVGrid(
                        columns: compactColumn
                            ? [GridItem(.flexible())]
                            : [
                                GridItem(.flexible(), spacing: 14),
                                GridItem(.flexible(), spacing: 14)
                            ],
                        spacing: 10
                    ) {
                        ForEach(disks) { disk in
                            let ratio = usageRatio(used: disk.used_bytes, total: disk.total_bytes)
                            let barColor = PorticoTheme.diskUsageColor(for: ratio)
                            VStack(alignment: .leading, spacing: 4) {
                                HStack(spacing: 6) {
                                    Text(disk.mount_point)
                                        .font(.system(size: 11.5, weight: .medium, design: .monospaced))
                                        .foregroundStyle(PorticoTheme.textPrimary)
                                        .lineLimit(1)
                                        .truncationMode(.middle)
                                    Spacer(minLength: 4)
                                    Text("\(formatBytes(disk.used_bytes))/\(formatBytes(disk.total_bytes))")
                                        .font(.system(size: 10.5, design: .monospaced))
                                        .foregroundStyle(PorticoTheme.textSecondary)
                                        .fixedSize()
                                    Text("\(Int((ratio * 100).rounded()))%")
                                        .font(.system(size: 10.5, weight: .semibold, design: .monospaced))
                                        .foregroundStyle(ratio >= 0.80 ? barColor : PorticoTheme.textTertiary)
                                        .fixedSize()
                                }

                                GeometryReader { geo in
                                    ZStack(alignment: .leading) {
                                        Capsule().fill(PorticoTheme.ringTrack)
                                        Capsule()
                                            .fill(barColor)
                                            .frame(width: max(3, geo.size.width * ratio))
                                    }
                                }
                                .frame(height: 5)
                            }
                        }
                    }
                    .padding(.horizontal, 14)
                    .padding(.vertical, 11)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                }
            }
        }
    }

    private func ringLegendLine(color: Color, text: String) -> some View {
        HStack(spacing: 6) {
            Circle()
                .fill(color)
                .frame(width: 6, height: 6)
            Text(text)
                .font(.system(size: 11, design: .monospaced))
                .foregroundStyle(PorticoTheme.textSecondary)
                .lineLimit(1)
        }
    }
}
