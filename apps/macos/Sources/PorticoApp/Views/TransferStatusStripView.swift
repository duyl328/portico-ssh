import AppKit
import SwiftUI

// MARK: - Quiet Bottom Transfer, Multi-Select & Clipboard Strip (Real Resumable Queue)
struct TransferStatusStripView: View {
    @ObservedObject var store: AppStore
    @ObservedObject var coordinator: RemoteFilesCoordinator
    let host: Host
    let currentDir: String
    var totalItemCount: Int = 0
    var compactWidth: Bool = false
    let selectedEntries: [RemoteFileEntry]
    let onPasteHere: () -> Void
    let onBatchCopy: () -> Void
    let onBatchCut: () -> Void
    let onBatchDelete: () -> Void

    private struct DiskUsageSummary {
        let totalBytes: UInt64
        let usedBytes: UInt64
        let freeBytes: UInt64
        let usedPercent: Double
        let tooltip: String
    }

    private var hostDiskUsageStats: DiskUsageSummary? {
        guard let snap = store.snapshots[host.id], !snap.disks.isEmpty else { return nil }
        let realDisks = snap.disks.filter {
            $0.mount_point != "/boot/efi" && !$0.mount_point.hasPrefix("/boot/efi/")
        }
        let disks = realDisks.isEmpty ? snap.disks : realDisks
        let total = disks.reduce(UInt64(0)) { $0 + $1.total_bytes }
        let used = disks.reduce(UInt64(0)) { $0 + $1.used_bytes }
        guard total > 0 else { return nil }
        let free = total > used ? total - used : 0
        let pct = (Double(used) / Double(total)) * 100.0
        let lines = disks.map { d in
            let dp = d.total_bytes > 0 ? (Double(d.used_bytes) / Double(d.total_bytes)) * 100.0 : 0
            return String(format: "%@: %.0f%% (%@ / %@)", d.mount_point, dp, formatBytes(d.used_bytes), formatBytes(d.total_bytes))
        }
        return DiskUsageSummary(
            totalBytes: total,
            usedBytes: used,
            freeBytes: free,
            usedPercent: pct,
            tooltip: "主机磁盘总容量占比\n" + lines.joined(separator: "\n")
        )
    }

    var body: some View {
        VStack(spacing: 0) {
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack(spacing: 12) {
                Button {
                    withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                        coordinator.queueExpanded.toggle()
                    }
                } label: {
                    HStack(spacing: 8) {
                        Circle()
                            .fill(
                                coordinator.runningTransferCount > 0
                                    ? PorticoTheme.healthy
                                    : (coordinator.pausedTransferCount > 0 ? PorticoTheme.warn : PorticoTheme.textTertiary.opacity(0.45))
                            )
                            .frame(width: 6, height: 6)

                        Text("传输队列")
                            .font(.system(size: 11.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .fixedSize()

                        if coordinator.runningTransferCount > 0 {
                            let mbps = coordinator.totalSpeedBytesPerSec / 1_000_000.0
                            Text(String(format: "%d 进行中 · %.1f MB/s", coordinator.runningTransferCount, mbps))
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .padding(.horizontal, 7)
                                .padding(.vertical, 2)
                                .background(PorticoTheme.subBg, in: Capsule())
                                .fixedSize()
                        } else if coordinator.pausedTransferCount > 0 {
                            Text("已暂停 \(coordinator.pausedTransferCount) 项（可续传）")
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.warn)
                                .padding(.horizontal, 7)
                                .padding(.vertical, 2)
                                .background(PorticoTheme.warnSoft, in: Capsule())
                                .fixedSize()
                        } else {
                            Text(coordinator.transfers.isEmpty ? "空闲" : "记录 \(coordinator.transfers.count)")
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .fixedSize()
                        }

                        Image(systemName: coordinator.queueExpanded ? "chevron.down" : "chevron.up")
                            .font(.system(size: 9.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                    .frame(maxHeight: .infinity)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)

                if coordinator.injectingHostIds.contains(host.id) {
                    HStack(spacing: 5) {
                        ProgressView().controlSize(.mini)
                        Text("正在注入 SFTP…")
                            .font(.system(size: 10.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                    }
                    .padding(.horizontal, 8)
                    .padding(.vertical, 2)
                    .background(PorticoTheme.subBg, in: Capsule())
                    .fixedSize()
                } else if coordinator.hostTransportModes[host.id] == "shell_fallback" {
                    Button {
                        Task { await coordinator.requestInjectPrompt(for: host, client: store.client, userTriggered: true) }
                    } label: {
                        HStack(spacing: 4) {
                            Circle().fill(PorticoTheme.warn).frame(width: 5, height: 5)
                            Text("兼容模式 · 注入 SFTP")
                                .font(.system(size: 10.5, weight: .medium))
                                .foregroundStyle(PorticoTheme.textSecondary)
                        }
                        .padding(.horizontal, 8)
                        .padding(.vertical, 2.5)
                        .background(PorticoTheme.subBg, in: Capsule())
                        .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                        .contentShape(Capsule())
                    }
                    .buttonStyle(.plain)
                    .help("当前主机未安装 sftp-server，点击注入 Portico 内置轻量 SFTP 组件以启用断点续传")
                }

                if selectedEntries.count > 1 {
                    let totalBytes = selectedEntries.reduce(UInt64(0)) { $0 + $1.sizeBytes }
                    HStack(spacing: 6) {
                        Text("已选 \(selectedEntries.count) 项 · \(formatFileSize(totalBytes))")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Button("复制", action: onBatchCopy)
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        Button("剪切", action: onBatchCut)
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        Button("删除", action: onBatchDelete)
                            .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                    }
                    .transition(.opacity.combined(with: .scale(scale: 0.96)))
                }

                Spacer(minLength: 8)

                if let clip = coordinator.clipboard {
                    HStack(spacing: 8) {
                        Text("剪贴板（\(clip.operation.verbLabel)）：\(clip.summaryName) · 来自 \(clip.sourceHostName)")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .lineLimit(1)

                        Button("粘贴到此处 (⌘V)", action: onPasteHere)
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .fixedSize()

                        Button {
                            withAnimation(.easeOut(duration: 0.14)) {
                                coordinator.clipboard = nil
                            }
                        } label: {
                            Image(systemName: "xmark")
                                .font(.system(size: 9.5, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                        .buttonStyle(.plain)
                    }
                }

                if totalItemCount > 0 {
                    Text(
                        selectedEntries.isEmpty
                            ? "共 \(totalItemCount) 项"
                            : "已选 \(selectedEntries.count) / \(totalItemCount) 项"
                    )
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .fixedSize()
                }

                if let diskStats = hostDiskUsageStats {
                    if coordinator.clipboard != nil || totalItemCount > 0 {
                        Rectangle()
                            .fill(PorticoTheme.divider)
                            .frame(width: 1, height: 14)
                    }
                    HStack(spacing: 6) {
                        Image(systemName: "internaldrive")
                            .font(.system(size: 10.5))
                            .foregroundStyle(PorticoTheme.textTertiary)

                        if !compactWidth {
                            GeometryReader { geo in
                                ZStack(alignment: .leading) {
                                    Capsule().fill(PorticoTheme.ringTrack)
                                    Capsule()
                                        .fill(diskStats.usedPercent >= Double(store.diskWarnThresholdPercent) ? PorticoTheme.warn : PorticoTheme.ringFill)
                                        .frame(width: max(3, geo.size.width * min(max(diskStats.usedPercent / 100.0, 0), 1)))
                                }
                            }
                            .frame(width: 44, height: 4)
                        }

                        Text(
                            compactWidth
                                ? String(format: "%.0f%% · 可用 %@", diskStats.usedPercent, formatBytes(diskStats.freeBytes))
                                : String(format: "容量 %.0f%% · 可用 %@ / %@", diskStats.usedPercent, formatBytes(diskStats.freeBytes), formatBytes(diskStats.totalBytes))
                        )
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .lineLimit(1)
                        .truncationMode(.tail)
                    }
                    .help(diskStats.tooltip)
                }
            }
            .padding(.horizontal, compactWidth ? 12 : 16)
            .frame(maxWidth: .infinity)
            .frame(height: 36)
            .clipped()
            .background(PorticoTheme.cardBg)

            if coordinator.queueExpanded {
                VStack(spacing: 0) {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                    HStack(spacing: 10) {
                        Text("跨机策略：")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        Button(coordinator.directTransferPreferred ? "同网受控直连优先（自动回退）" : "仅本机内存流式转发") {
                            coordinator.directTransferPreferred.toggle()
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                        Text("同名冲突：")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .padding(.leading, 4)

                        Menu {
                            ForEach(TransferConflictPolicy.allCases) { policy in
                                Button {
                                    coordinator.conflictPolicy = policy
                                } label: {
                                    HStack {
                                        Text(policy.title)
                                        if coordinator.conflictPolicy == policy {
                                            Image(systemName: "checkmark")
                                        }
                                    }
                                }
                            }
                        } label: {
                            HStack(spacing: 4) {
                                Text(coordinator.conflictPolicy.title)
                                    .font(.system(size: 11, weight: .medium))
                                Image(systemName: "chevron.down")
                                    .font(.system(size: 8.5))
                            }
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .padding(.horizontal, 8)
                            .frame(height: 22)
                            .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: 6, style: .continuous)
                                    .strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                            )
                        }
                        .menuStyle(.borderlessButton)
                        .fixedSize()

                        Spacer()

                        if !coordinator.transfers.isEmpty {
                            Button("清理已完成") {
                                Task { await coordinator.clearFinishedTransfers(client: store.client) }
                            }
                            .buttonStyle(.plain)
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textSecondary)
                        }
                    }
                    .padding(.horizontal, 16)
                    .padding(.vertical, 6)
                    .background(PorticoTheme.subBg)

                    if coordinator.transfers.isEmpty {
                        Text("暂无传输任务。复制/剪切文件后到另一主机按 ⌘V，或直接跨窗口与 Finder 拖拽即可开始断点续传。")
                            .font(.system(size: 11.5))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 18)
                    } else {
                        ScrollView {
                            VStack(spacing: 0) {
                                ForEach(Array(coordinator.transfers.enumerated()), id: \.element.id) { idx, job in
                                    if idx > 0 {
                                        Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                                    }
                                    transferRow(job)
                                }
                            }
                        }
                        .frame(maxHeight: 170)
                    }
                }
                .transition(.move(edge: .bottom).combined(with: .opacity))
            }
        }
        .animation(.spring(response: 0.28, dampingFraction: 0.88), value: coordinator.queueExpanded)
    }

    private func transferRow(_ job: FileTransferJob) -> some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    Text(job.fileName)
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .lineLimit(1)

                    Text(job.mode.badgeTitle)
                        .font(.system(size: 10, weight: .medium))
                        .foregroundStyle(
                            job.mode == .directServerToServer
                                ? PorticoTheme.healthy
                                : (job.mode == .localStreamRelay ? PorticoTheme.warn : PorticoTheme.textSecondary)
                        )
                        .padding(.horizontal, 6)
                        .padding(.vertical, 1.5)
                        .background(PorticoTheme.subBg, in: Capsule())

                    if job.resumedFromBytes > 0 {
                        Text("续传自 \(formatFileSize(job.resumedFromBytes))")
                            .font(.system(size: 10, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 1.5)
                            .background(PorticoTheme.subBg, in: Capsule())
                    }

                    Text("\(job.sourceLabel) → \(job.targetLabel)\(job.operation == .cut ? "（移动）" : "")")
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }

                HStack(spacing: 8) {
                    GeometryReader { geo in
                        ZStack(alignment: .leading) {
                            Capsule().fill(PorticoTheme.ringTrack)
                            Capsule()
                                .fill(progressColor(for: job.status))
                                .frame(width: max(4, geo.size.width * job.progress))
                                .animation(.easeOut(duration: 0.25), value: job.progress)
                        }
                    }
                    .frame(height: 4)

                    statusText(for: job)
                        .font(PorticoTheme.monoSmall)
                        .frame(width: 158, alignment: .trailing)
                }

                if case .failed(let msg) = job.status {
                    Text(msg)
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.danger)
                        .lineLimit(1)
                }
            }

            HStack(spacing: 6) {
                switch job.status {
                case .running:
                    Button("暂停") {
                        Task { await coordinator.pauseTransfer(job.id, client: store.client) }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    Button("取消") {
                        Task { await coordinator.cancelTransfer(job.id, client: store.client) }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                case .paused:
                    Button("继续续传") {
                        Task { await coordinator.resumeTransfer(job.id, client: store.client, hostsHint: store.hosts) }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                    Button("取消") {
                        Task { await coordinator.cancelTransfer(job.id, client: store.client) }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                case .failed:
                    Button("重试续传") {
                        Task { await coordinator.resumeTransfer(job.id, client: store.client, hostsHint: store.hosts) }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                case .completed:
                    if job.isDownload {
                        Button("在 Finder 中显示") {
                            NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: job.targetPath)])
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    } else {
                        Image(systemName: "checkmark")
                            .font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(PorticoTheme.healthy)
                    }
                case .cancelled:
                    Text("已取消")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 8)
        .background(PorticoTheme.cardBg)
    }

    private func progressColor(for status: FileTransferStatus) -> Color {
        switch status {
        case .completed: return PorticoTheme.healthy
        case .paused: return PorticoTheme.warn
        case .failed: return PorticoTheme.danger
        case .cancelled: return PorticoTheme.textTertiary
        case .running: return PorticoTheme.ringFill
        }
    }

    @ViewBuilder
    private func statusText(for job: FileTransferJob) -> some View {
        switch job.status {
        case .completed:
            Text("已完成 · \(formatFileSize(job.totalBytes))")
                .foregroundStyle(PorticoTheme.textSecondary)
        case .paused:
            Text(String(format: "已暂停 · %.0f%%", job.progress * 100))
                .foregroundStyle(PorticoTheme.warn)
        case .failed:
            Text("失败（可续传）")
                .foregroundStyle(PorticoTheme.danger)
        case .cancelled:
            Text("已取消")
                .foregroundStyle(PorticoTheme.textTertiary)
        case .running:
            let mbps = job.speedBytesPerSec / 1_000_000.0
            Text(String(format: "%.0f%% · %.1f MB/s", job.progress * 100, mbps))
                .foregroundStyle(PorticoTheme.textSecondary)
        }
    }
}

// MARK: - Interactive POSIX Permissions (`chmod`) Sheet
struct RemoteChmodSheet: View {
    let entry: RemoteFileEntry
    let onApply: (String) -> Void
    @Environment(\.dismiss) private var dismiss

    @State private var uR = true
    @State private var uW = true
    @State private var uX = false
    @State private var gR = true
    @State private var gW = false
    @State private var gX = false
    @State private var oR = true
    @State private var oW = false
    @State private var oX = false

    init(entry: RemoteFileEntry, onApply: @escaping (String) -> Void) {
        self.entry = entry
        self.onApply = onApply
        let chars = Array(entry.permissions)
        if chars.count >= 10 {
            _uR = State(initialValue: chars[1] == "r")
            _uW = State(initialValue: chars[2] == "w")
            _uX = State(initialValue: chars[3] == "x" || chars[3] == "s")
            _gR = State(initialValue: chars[4] == "r")
            _gW = State(initialValue: chars[5] == "w")
            _gX = State(initialValue: chars[6] == "x" || chars[6] == "s")
            _oR = State(initialValue: chars[7] == "r")
            _oW = State(initialValue: chars[8] == "w")
            _oX = State(initialValue: chars[9] == "x" || chars[9] == "t")
        }
    }

    private var octalValue: String {
        let u = (uR ? 4 : 0) + (uW ? 2 : 0) + (uX ? 1 : 0)
        let g = (gR ? 4 : 0) + (gW ? 2 : 0) + (gX ? 1 : 0)
        let o = (oR ? 4 : 0) + (oW ? 2 : 0) + (oX ? 1 : 0)
        return "\(u)\(g)\(o)"
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text("修改权限 (chmod) — \(entry.name)")
                        .font(.system(size: 14.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(entry.path)
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
                Spacer()
                Text("0\(octalValue)")
                    .font(.system(size: 14, weight: .semibold, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .padding(.horizontal, 10)
                    .padding(.vertical, 4)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 14)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(spacing: 12) {
                HStack(spacing: 8) {
                    presetBtn("0644 (常规文件)", "644")
                    presetBtn("0755 (可执行脚本)", "755")
                    presetBtn("0600 (仅所有者私钥)", "600")
                }

                VStack(spacing: 8) {
                    permRow("所有者 (Owner)", r: $uR, w: $uW, x: $uX)
                    permRow("用户组 (Group)", r: $gR, w: $gW, x: $gX)
                    permRow("其他人 (Other)", r: $oR, w: $oW, x: $oX)
                }
                .padding(14)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            }
            .padding(20)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Spacer()
                Button("取消") { dismiss() }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Button("应用 chmod 0\(octalValue)") {
                    onApply(octalValue)
                }
                .buttonStyle(TahoePrimaryButtonStyle())
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 12)
            .background(PorticoTheme.subBg)
        }
        .frame(width: 440)
        .background(PorticoTheme.modalBg)
    }

    private func presetBtn(_ label: String, _ oct: String) -> some View {
        Button(label) {
            let digits = oct.compactMap { Int(String($0)) }
            guard digits.count == 3 else { return }
            uR = (digits[0] & 4) != 0; uW = (digits[0] & 2) != 0; uX = (digits[0] & 1) != 0
            gR = (digits[1] & 4) != 0; gW = (digits[1] & 2) != 0; gX = (digits[1] & 1) != 0
            oR = (digits[2] & 4) != 0; oW = (digits[2] & 2) != 0; oX = (digits[2] & 1) != 0
        }
        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
    }

    private func permRow(_ label: String, r: Binding<Bool>, w: Binding<Bool>, x: Binding<Bool>) -> some View {
        HStack {
            Text(label)
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(PorticoTheme.textPrimary)
                .frame(width: 118, alignment: .leading)
            Spacer()
            Toggle("读 (r)", isOn: r).toggleStyle(.checkbox).font(.system(size: 12))
            Toggle("写 (w)", isOn: w).toggleStyle(.checkbox).font(.system(size: 12))
            Toggle("执行 (x)", isOn: x).toggleStyle(.checkbox).font(.system(size: 12))
        }
    }
}

// MARK: - Conflict Resolution Modal (Local Edit Conflict Guard)
enum RemoteConflictDecision {
    case overwrite
    case saveAsCopy
    case discard
}

struct RemoteEditConflictSheet: View {
    let conflict: RemoteEditConflict
    let onDecide: (RemoteConflictDecision) -> Void

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                HStack(spacing: 8) {
                    Text("远端冲突")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(Color.white)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(PorticoTheme.warn, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                    Text("检测到远端文件在本地编辑期间已被修改")
                        .font(.system(size: 14.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                }
                Spacer()
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 15)
            .background(PorticoTheme.warnSoft)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(alignment: .leading, spacing: 14) {
                VStack(spacing: 8) {
                    infoRow("远端文件", "\(conflict.session.hostName) : \(conflict.session.remotePath)")
                    infoRow("打开时快照", "\(formatRelativeFileDate(conflict.session.baselineModifiedAt)) · \(formatFileSize(conflict.session.baselineSizeBytes))")
                    infoRow(
                        "当前远端最新",
                        "\(formatRelativeFileDate(conflict.remoteLatestModifiedAt)) · \(formatFileSize(conflict.remoteLatestSizeBytes))（已变化）",
                        highlight: true
                    )
                }
                .padding(14)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))

                Text("你在本机默认软件保存了修改，但回传前检测到远端文件已变化。为防止静默覆盖他人或远端服务写入的配置，请选择处理方式：")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .lineSpacing(3)
            }
            .padding(22)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Button("放弃回传") { onDecide(.discard) }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Spacer()
                HStack(spacing: 8) {
                    Button("另存为副本") { onDecide(.saveAsCopy) }
                        .buttonStyle(TahoeSecondaryButtonStyle())
                    Button("覆盖远端") { onDecide(.overwrite) }
                        .buttonStyle(TahoePrimaryButtonStyle())
                }
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 13)
            .background(PorticoTheme.subBg)
        }
        .frame(width: 500)
        .background(PorticoTheme.modalBg)
    }

    private func infoRow(_ label: String, _ value: String, highlight: Bool = false) -> some View {
        HStack {
            Text(label)
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textTertiary)
            Spacer()
            Text(value)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(highlight ? PorticoTheme.warn : PorticoTheme.textPrimary)
        }
    }
}
