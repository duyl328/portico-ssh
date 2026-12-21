import SwiftUI

/// Expandable operational detail drawer for a single host service (P0 diagnostics + P1 lifecycle + P2 auto-start).
struct HostServiceDetailDrawer: View {
    @ObservedObject var store: AppStore
    let host: Host
    let service: HostServiceEntryModel
    let onOpenDirectory: ((String) -> Void)?

    @State private var showUnitFile = false
    @State private var pendingConfirmAction: HostServiceActionKind?

    private var stateKey: String { store.serviceStateKey(hostId: host.id, service: service) }
    private var inspectInfo: ServiceInspectInfoModel? { store.serviceInspects[stateKey] }
    private var isInspecting: Bool { store.inspectingServiceKeys.contains(stateKey) }
    private var isBusy: Bool { store.busyServiceKeys.contains(stateKey) }
    private var privilegePrompt: ServiceActionResultModel? { store.servicePrivilegePrompts[stateKey] }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            actionToolbar

            if let priv = privilegePrompt {
                privilegeBanner(priv)
            }

            if isInspecting && inspectInfo == nil {
                HStack(spacing: 8) {
                    ProgressView().controlSize(.small)
                    Text("正在拉取启动命令、配置、监听端口与最近错误…")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    Spacer()
                }
                .padding(.vertical, 4)
            } else if let info = inspectInfo {
                metadataSection(info)
                portsSection(info.listening_ports)
                errorsSection(info.recent_errors)
                unitFileSection(info)
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 10)
        .background(PorticoTheme.subBg.opacity(0.65), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
        )
        .padding(.horizontal, 4)
        .padding(.bottom, 8)
        .confirmationDialog(
            pendingConfirmAction.map { "确认对「\(service.name)」执行「\($0.title)」？" } ?? "",
            isPresented: Binding(
                get: { pendingConfirmAction != nil },
                set: { if !$0 { pendingConfirmAction = nil } }
            ),
            titleVisibility: .visible
        ) {
            if let act = pendingConfirmAction {
                Button(act.title, role: act == .stop || act == .disable ? .destructive : nil) {
                    pendingConfirmAction = nil
                    Task { await store.runHostServiceAction(host: host, service: service, action: act) }
                }
            }
            Button("取消", role: .cancel) { pendingConfirmAction = nil }
        }
    }

    private var actionToolbar: some View {
        HStack(spacing: 6) {
            if service.supportsLifecycleActions {
                if !service.isRunning && !service.isStarting {
                    actionChip("启动", symbol: "play.fill", tint: PorticoTheme.healthy) {
                        triggerAction(.start)
                    }
                }
                if service.isRunning || service.isStarting {
                    actionChip("重启", symbol: "arrow.clockwise", tint: PorticoTheme.textPrimary) {
                        triggerAction(.restart)
                    }
                    actionChip("停止", symbol: "stop.fill", tint: PorticoTheme.danger) {
                        triggerAction(.stop)
                    }
                }
                if service.supportsReload && service.isRunning {
                    actionChip("重载", symbol: "arrow.triangle.2.circlepath", tint: PorticoTheme.textSecondary) {
                        triggerAction(.reload)
                    }
                }
                if service.supportsResetFailed && service.isFailed {
                    actionChip("重置失败", symbol: "checkmark.arrow.trianglehead.counterclockwise", tint: PorticoTheme.warn) {
                        triggerAction(.resetFailed)
                    }
                }

                Rectangle()
                    .fill(PorticoTheme.divider)
                    .frame(width: 1, height: 14)

                actionChip(
                    service.auto_start ? "禁用自启" : "启用自启",
                    symbol: service.auto_start ? "power.dotted" : "power.circle",
                    tint: service.auto_start ? PorticoTheme.warn : PorticoTheme.gpuRingFill
                ) {
                    triggerAction(service.auto_start ? .disable : .enable)
                }
            }

            Spacer(minLength: 4)

            if let logCmd = service.suggestedLogCommand {
                actionChip("实时日志", symbol: "doc.text.magnifyingglass", tint: PorticoTheme.textSecondary) {
                    launchDocked(command: logCmd, title: "\(service.name) · 日志")
                }
            }

            if let errCmd = service.suggestedErrorLogCommand {
                actionChip("仅看报错", symbol: "exclamationmark.bubble", tint: PorticoTheme.warn) {
                    launchDocked(command: errCmd, title: "\(service.name) · 报错日志")
                }
            }

            Button {
                Task { await store.inspectHostService(host: host, service: service, force: true) }
            } label: {
                if isBusy || isInspecting {
                    ProgressView().controlSize(.mini).frame(width: 22, height: 22)
                } else {
                    Image(systemName: "arrow.clockwise")
                        .font(.system(size: 10))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 22, height: 22)
                        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 5, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 5, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                }
            }
            .buttonStyle(.plain)
            .disabled(isBusy || isInspecting)
            .help("刷新该服务详情")
        }
    }

    private func privilegeBanner(_ priv: ServiceActionResultModel) -> some View {
        HStack(spacing: 8) {
            Image(systemName: "lock.shield.fill")
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.warn)
            Text(priv.message)
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.warn)
                .lineLimit(2)
            Spacer(minLength: 6)
            if let cmd = priv.suggested_terminal_command {
                Button("在终端执行 sudo") {
                    store.servicePrivilegePrompts[stateKey] = nil
                    launchDocked(command: cmd, title: "\(service.name) · 提权操作")
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
    }

    private func metadataSection(_ info: ServiceInspectInfoModel) -> some View {
        VStack(alignment: .leading, spacing: 5) {
            // Concise telemetry metrics strip (PID, RAM, Tasks, Boot duration, Exit)
            HStack(spacing: 10) {
                if let pid = info.main_pid ?? service.pid {
                    metricPill("PID \(pid)", color: PorticoTheme.textSecondary)
                }
                if let mem = info.memory_bytes, mem > 0 {
                    metricPill("内存 \(formatBytes(mem))", color: PorticoTheme.textSecondary)
                }
                if let tasks = info.tasks_current, tasks > 0 {
                    metricPill("\(tasks) 进程/线程", color: PorticoTheme.textSecondary)
                }
                if let ms = info.startup_duration_ms ?? service.startup_duration_ms, ms > 0 {
                    let durText = ms >= 1000 ? String(format: "启动耗时 %.2fs", Double(ms) / 1000.0) : "启动耗时 \(ms)ms"
                    metricPill(durText, color: ms >= 3000 ? PorticoTheme.warn : PorticoTheme.gpuRingFill)
                }
                if let exit = info.exit_code, !exit.isEmpty {
                    metricPill(exit, color: PorticoTheme.danger)
                }
                Spacer(minLength: 0)
            }

            Grid(alignment: .leading, horizontalSpacing: 10, verticalSpacing: 4) {
                if let ts = info.active_enter_timestamp, !ts.isEmpty {
                    metaRow("状态变更", ts, copyable: false)
                }
                if let exec = info.exec_start ?? service.command_or_path, !exec.isEmpty {
                    metaRow("启动命令", exec, copyable: true)
                }
                if let wd = info.working_dir, !wd.isEmpty {
                    GridRow {
                        Text("工作目录")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(width: 56, alignment: .leading)
                        HStack(spacing: 6) {
                            Text(wd)
                                .font(.system(size: 11, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .lineLimit(1)
                                .truncationMode(.middle)
                                .textSelection(.enabled)
                            if let onOpenDirectory {
                                Button("打开目录") {
                                    onOpenDirectory(wd)
                                }
                                .buttonStyle(.plain)
                                .font(.system(size: 10.5, weight: .medium))
                                .foregroundStyle(PorticoTheme.gpuRingFill)
                                .underline()
                                .fixedSize()
                            }
                        }
                    }
                }
                if let path = info.unit_file_path, !path.isEmpty {
                    metaRow("配置文件", path, copyable: true)
                }
            }
        }
    }

    @ViewBuilder
    private func portsSection(_ ports: [UInt16]) -> some View {
        if !ports.isEmpty {
            HStack(spacing: 6) {
                Text("监听端口")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .frame(width: 56, alignment: .leading)

                ForEach(ports, id: \.self) { port in
                    Button {
                        store.portForwardDraft = PortForwardDraft(
                            sourceHost: host,
                            remoteTargetHost: "127.0.0.1",
                            remotePort: port,
                            serviceLabel: "\(service.name):\(port)"
                        )
                    } label: {
                        HStack(spacing: 3) {
                            Image(systemName: "network")
                                .font(.system(size: 9.5))
                            Text(":\(String(port))")
                                .font(.system(size: 11, weight: .medium, design: .monospaced))
                        }
                        .foregroundStyle(PorticoTheme.healthy)
                        .padding(.horizontal, 7)
                        .padding(.vertical, 2.5)
                        .background(PorticoTheme.cardBg, in: Capsule())
                        .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                    }
                    .buttonStyle(.plain)
                    .help("点击为远端端口 \(port) 建立本地 SSH 端口转发")
                }
                Spacer()
            }
        }
    }

    @ViewBuilder
    private func errorsSection(_ errors: [String]) -> some View {
        if !errors.isEmpty {
            VStack(alignment: .leading, spacing: 4) {
                Text("最近报错 / 警告（\(errors.count) 条）")
                    .font(.system(size: 10.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.danger)

                VStack(alignment: .leading, spacing: 2) {
                    ForEach(Array(errors.prefix(6).enumerated()), id: \.offset) { _, line in
                        Text(line)
                            .font(.system(size: 10.5, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .lineLimit(2)
                            .textSelection(.enabled)
                    }
                }
                .padding(8)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(PorticoTheme.dangerSoft.opacity(0.75), in: RoundedRectangle(cornerRadius: 6, style: .continuous))
            }
        }
    }

    @ViewBuilder
    private func unitFileSection(_ info: ServiceInspectInfoModel) -> some View {
        if let content = info.unit_file_content, !content.isEmpty {
            VStack(alignment: .leading, spacing: 5) {
                HStack {
                    Button {
                        withAnimation(.easeOut(duration: 0.15)) {
                            showUnitFile.toggle()
                        }
                    } label: {
                        HStack(spacing: 4) {
                            Image(systemName: showUnitFile ? "chevron.down" : "chevron.right")
                                .font(.system(size: 9.5, weight: .semibold))
                            Text(showUnitFile ? "收起配置 / Unit 文件" : "查看配置 / Unit 文件")
                                .font(.system(size: 11, weight: .medium))
                        }
                        .foregroundStyle(PorticoTheme.textSecondary)
                    }
                    .buttonStyle(.plain)

                    Spacer()

                    if showUnitFile {
                        Button("复制全文") {
                            store.copyText(content, toast: "已复制 \(service.name) 配置内容")
                        }
                        .buttonStyle(.plain)
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                    }
                }

                if showUnitFile {
                    ScrollView {
                        Text(content)
                            .font(.system(size: 10.5, design: .monospaced))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .textSelection(.enabled)
                    }
                    .frame(maxHeight: 160)
                    .padding(8)
                    .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                }
            }
        }
    }

    private func triggerAction(_ action: HostServiceActionKind) {
        if action.requiresConfirm {
            pendingConfirmAction = action
        } else {
            Task { await store.runHostServiceAction(host: host, service: service, action: action) }
        }
    }

    private func launchDocked(command: String, title: String) {
        Task {
            await store.launchTerminal(
                for: host,
                remoteCommand: command,
                titleOverride: title,
                docked: true,
                forceNew: true
            )
        }
    }

    private func actionChip(_ title: String, symbol: String, tint: Color, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 4) {
                Image(systemName: symbol)
                    .font(.system(size: 9.5, weight: .semibold))
                Text(title)
                    .font(.system(size: 11, weight: .medium))
                    .fixedSize()
            }
            .foregroundStyle(tint)
            .padding(.horizontal, 8)
            .frame(height: 23)
            .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous).strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .disabled(isBusy)
    }

    private func metricPill(_ text: String, color: Color) -> some View {
        Text(text)
            .font(.system(size: 10, weight: .medium, design: .monospaced))
            .foregroundStyle(color)
            .padding(.horizontal, 6.5)
            .padding(.vertical, 2)
            .background(PorticoTheme.cardBg, in: Capsule())
            .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
            .fixedSize()
    }

    private func metaRow(_ label: String, _ value: String, copyable: Bool) -> some View {
        GridRow {
            Text(label)
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textTertiary)
                .frame(width: 56, alignment: .leading)
            HStack(spacing: 5) {
                Text(value)
                    .font(.system(size: 11, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(2)
                    .truncationMode(.middle)
                    .textSelection(.enabled)
                if copyable {
                    Button {
                        store.copyText(value, toast: "已复制\(label)")
                    } label: {
                        Image(systemName: "doc.on.doc")
                            .font(.system(size: 9.5))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                    .buttonStyle(.plain)
                    .help("复制\(label)")
                }
            }
        }
    }
}
