import AppKit
import SwiftUI

/// Dedicated configurable Settings view covering:
/// 1. Appearance (Light/Dark/System) & Global Hotkey
/// 2. Terminal color themes (live preview + hot update), font size, scrollback & window behavior
/// 3. Connection & network policy (probe/connect timeouts, KeepAlive, wake-up tunnel recovery)
/// 4. Auto-refresh cadence & alert thresholds
/// 5. Vault security & migration (macOS Keychain, Touch ID gate, encrypted backup/restore)
/// 6. Local daemon & data directory utilities
struct SettingsView: View {
    @ObservedObject var store: AppStore
    @ObservedObject private var filesCoordinator = RemoteFilesCoordinator.shared

    var body: some View {
        ScrollView {
            IntegerCenteredColumnLayout(maxWidth: 880, minHorizontalPadding: 24) {
                VStack(alignment: .leading, spacing: 16) {
                    PorticoBrandSettingsBanner()
                    appearanceAndHotkeyCard
                    terminalCard
                    networkPolicyCard
                    sftpHelperPolicyCard
                    vaultSecurityCard
                    autoRefreshAndThresholdsCard
                    DiagnosticsSettingsCard(store: store)
                    daemonAndDataCard
                }
                .padding(.top, 6)
                .padding(.bottom, 28)
            }
        }
        .background(PorticoTheme.workspaceBg)
        .accessibilityIdentifier("portico-page-settings")
        .onAppear {
            store.refreshDeviceKeyStorageKind()
            Task { await filesCoordinator.refreshBundledHelpers(client: store.client) }
        }
    }

    // MARK: - 3.5 Remote Files & Bundled SFTP Helper Policy
    private var sftpHelperPolicyCard: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("远程文件与 SFTP 组件")
                .font(.system(size: 14, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)

            optionRow(
                title: "目标主机缺少 SFTP 服务时的处理策略",
                subtitle: filesCoordinator.sftpMissingPolicy.descriptionText
            ) {
                HStack(spacing: 4) {
                    ForEach(SftpMissingPolicy.allCases) { policy in
                        let selected = filesCoordinator.sftpMissingPolicy == policy
                        Button {
                            filesCoordinator.sftpMissingPolicy = policy
                            store.showToast("缺 SFTP 策略已切换为「\(policy.title)」")
                        } label: {
                            Text(policy.title)
                                .font(.system(size: 11.5, weight: selected ? .semibold : .regular))
                                .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                .padding(.horizontal, 10)
                                .padding(.vertical, 5)
                                .background(
                                    selected ? PorticoTheme.cardBg : Color.clear,
                                    in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                                )
                                .overlay(
                                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                                        .strokeBorder(selected ? PorticoTheme.cardBorder : Color.clear, lineWidth: 1)
                                )
                                .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
                        }
                        .buttonStyle(.plain)
                    }
                }
                .padding(2.5)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack(alignment: .center, spacing: 10) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("安装包内置静态 SFTP 组件")
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("按需部署至远端 ~/.portico/bin/portico-sftp-server，不改动系统目录、无需 root 且支持离线设备")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                Spacer(minLength: 8)
                if filesCoordinator.bundledHelpers.isEmpty {
                    Text("未检测到内置二进制")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                } else {
                    HStack(spacing: 6) {
                        ForEach(filesCoordinator.bundledHelpers) { helper in
                            Text("\(helper.os)-\(helper.arch) · \(formatFileSize(helper.size_bytes))")
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .padding(.horizontal, 8)
                                .padding(.vertical, 3)
                                .background(PorticoTheme.subBg, in: Capsule())
                                .overlay(Capsule().strokeBorder(PorticoTheme.cardBorder, lineWidth: 1))
                        }
                    }
                }
            }
        }
        .padding(18)
        .porticoCard()
    }

    // MARK: - 1. Appearance & Global Hotkey
    private var appearanceAndHotkeyCard: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("外观与全局快捷键")
                .font(.system(size: 14, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)

            optionRow(
                title: "界面外观模式",
                subtitle: "浅色 / 深色 / 跟随 macOS 系统外观即时切换"
            ) {
                HStack(spacing: 4) {
                    ForEach(AppAppearanceMode.allCases) { mode in
                        let selected = store.appearanceMode == mode
                        Button {
                            store.appearanceMode = mode
                        } label: {
                            HStack(spacing: 4) {
                                Image(systemName: mode.icon)
                                    .font(.system(size: 10.5))
                                Text(mode.title)
                                    .font(.system(size: 11.5, weight: selected ? .semibold : .regular))
                            }
                            .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                            .padding(.horizontal, 10)
                            .padding(.vertical, 5)
                            .background(
                                selected ? PorticoTheme.cardBg : Color.clear,
                                in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                            )
                            .overlay(
                                RoundedRectangle(cornerRadius: 6, style: .continuous)
                                    .strokeBorder(selected ? PorticoTheme.cardBorder : Color.clear, lineWidth: 1)
                            )
                            .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
                        }
                        .buttonStyle(.plain)
                    }
                }
                .padding(2.5)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            optionRow(
                title: "全局快捷键唤出 / 隐藏窗口",
                subtitle: "在任意应用中一键切出 Portico，再按一次收起并返回原应用（无需辅助功能权限）"
            ) {
                Toggle("", isOn: $store.globalHotkeyEnabled)
                    .labelsHidden()
                    .toggleStyle(.switch)
            }

            if store.globalHotkeyEnabled {
                VStack(alignment: .leading, spacing: 8) {
                    HStack(spacing: 8) {
                        GlobalHotkeyRecorderButton(
                            spec: $store.globalHotkeySpec,
                            isRegistered: store.globalHotkeyRegistered
                        ) { _ in
                            store.syncGlobalHotkey()
                        }

                        if !store.globalHotkeyRegistered {
                            Label("该快捷键可能与其他应用冲突，请换一个组合", systemImage: "exclamationmark.triangle.fill")
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.danger)
                        } else {
                            Text("常用预设：")
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textTertiary)
                            ForEach(GlobalHotkeySpec.presets, id: \.label) { preset in
                                let active = store.globalHotkeySpec == preset.spec
                                Button {
                                    store.globalHotkeySpec = preset.spec
                                    store.showToast("全局快捷键已设为 \(preset.label)")
                                } label: {
                                    Text(preset.label)
                                        .font(.system(size: 11, weight: active ? .semibold : .regular, design: .monospaced))
                                        .foregroundStyle(active ? PorticoTheme.primaryBtnFg : PorticoTheme.textSecondary)
                                        .padding(.horizontal, 8)
                                        .padding(.vertical, 4)
                                        .background(
                                            active ? PorticoTheme.primaryBtnBg : PorticoTheme.subBg,
                                            in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                                        )
                                        .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
                                }
                                .buttonStyle(.plain)
                            }
                        }
                    }
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            optionRow(
                title: "主机页默认布局",
                subtitle: "可在主机页右上角随时一键切换"
            ) {
                HStack(spacing: 6) {
                    ForEach(HostsDisplayMode.allCases) { mode in
                        let selected = store.hostsDisplayMode == mode
                        Button {
                            store.hostsDisplayMode = mode
                        } label: {
                            Text(mode == .card ? "状态卡片" : "紧凑列表")
                                .font(.system(size: 11.5, weight: selected ? .semibold : .regular))
                                .foregroundStyle(selected ? PorticoTheme.primaryBtnFg : PorticoTheme.textPrimary)
                                .padding(.horizontal, 11)
                                .padding(.vertical, 5)
                                .background(
                                    selected ? PorticoTheme.primaryBtnBg : PorticoTheme.secondaryBtnBg,
                                    in: RoundedRectangle(cornerRadius: 7, style: .continuous)
                                )
                                .overlay(
                                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                                        .strokeBorder(selected ? Color.clear : PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                                )
                                .contentShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
                        }
                        .buttonStyle(.plain)
                    }
                }
            }
        }
        .porticoCard(cornerRadius: 16, padding: 20)
    }

    // MARK: - 2. Terminal Color Themes, Scrollback & Window Policy
    private var terminalCard: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("终端配色与交互习惯")
                .font(.system(size: 14, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)

            VStack(alignment: .leading, spacing: 8) {
                Text("内嵌终端配色方案")
                    .font(.system(size: 12.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Text("切换后立即热更新所有已打开的底部抽屉与全屏 Metal 终端，不中断 SSH 会话。")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)

                LazyVGrid(
                    columns: [GridItem(.adaptive(minimum: 132, maximum: 180), spacing: 8)],
                    spacing: 8
                ) {
                    ForEach(TerminalColorTheme.allCases) { theme in
                        terminalThemeTile(theme)
                    }
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            optionRow(
                title: "内嵌终端字号",
                subtitle: "实时作用于当前与新开终端"
            ) {
                segmentedChoices(
                    options: [(11, "11pt"), (12, "12pt"), (13, "13pt"), (14, "14pt"), (15, "15pt")],
                    selection: $store.terminalFontSize
                )
            }

            optionRow(
                title: "终端回滚缓冲行数",
                subtitle: "查看长日志时保留的历史输出行数"
            ) {
                segmentedChoices(
                    options: [(2000, "2,000"), (5000, "5,000"), (10000, "10,000"), (50000, "50,000")],
                    selection: $store.terminalScrollbackLines
                )
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            optionRow(
                title: "点击左上角红灯关闭窗口",
                subtitle: "推荐仅隐藏窗口，保持后台 SSH 终端与端口映射不断开（全局快捷键或点 Dock 瞬时恢复）"
            ) {
                Toggle("仅隐藏窗口，不退出", isOn: $store.hideWindowOnClose)
                    .toggleStyle(.switch)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)
            }

            optionRow(
                title: "关闭运行中终端前二次确认",
                subtitle: "按 ⌘W 关闭仍在运行中的 SSH 会话时弹窗拦截防误杀"
            ) {
                Toggle("", isOn: $store.confirmCloseRunningTerminal)
                    .labelsHidden()
                    .toggleStyle(.switch)
            }

            VStack(alignment: .leading, spacing: 8) {
                Text("外部系统终端偏好")
                    .font(.system(size: 12.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textPrimary)
                HStack(spacing: 8) {
                    ForEach(TerminalPreference.allCases) { pref in
                        Button {
                            store.terminalPreference = pref
                            store.showToast("默认外部终端已设为 \(pref.title)")
                        } label: {
                            Text(pref.title)
                                .font(.system(size: 12, weight: .medium))
                                .foregroundStyle(store.terminalPreference == pref ? PorticoTheme.primaryBtnFg : PorticoTheme.textPrimary)
                                .padding(.horizontal, 12)
                                .padding(.vertical, 6)
                                .background(
                                    store.terminalPreference == pref ? PorticoTheme.primaryBtnBg : PorticoTheme.secondaryBtnBg,
                                    in: RoundedRectangle(cornerRadius: 8, style: .continuous)
                                )
                                .overlay(
                                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                                        .strokeBorder(store.terminalPreference == pref ? Color.clear : PorticoTheme.secondaryBtnBorder, lineWidth: 1)
                                )
                                .contentShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                        }
                        .buttonStyle(.plain)
                    }
                }
            }
        }
        .porticoCard(cornerRadius: 16, padding: 20)
    }

    private func terminalThemeTile(_ theme: TerminalColorTheme) -> some View {
        let selected = store.terminalColorTheme == theme
        let palette = theme.resolvedPalette(appearance: store.appearanceMode)
        return Button {
            store.terminalColorTheme = theme
        } label: {
            VStack(alignment: .leading, spacing: 6) {
                // Mini terminal preview bar
                HStack(spacing: 4) {
                    Text("$ ssh")
                        .font(.system(size: 10, weight: .medium, design: .monospaced))
                        .foregroundStyle(Color(nsColor: palette.foreground))
                    Spacer()
                    ForEach(Array(palette.previewAccents.enumerated()), id: \.offset) { _, dot in
                        Circle().fill(dot).frame(width: 5.5, height: 5.5)
                    }
                }
                .padding(.horizontal, 8)
                .padding(.vertical, 7)
                .background(Color(nsColor: palette.background), in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                        .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                )

                HStack(spacing: 4) {
                    Text(theme.title)
                        .font(.system(size: 11.5, weight: selected ? .semibold : .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Spacer()
                    if selected {
                        Image(systemName: "checkmark.circle.fill")
                            .font(.system(size: 11.5))
                            .foregroundStyle(PorticoTheme.healthy)
                    }
                }
            }
            .padding(8)
            .background(
                selected ? PorticoTheme.cardBg : PorticoTheme.subBg.opacity(0.75),
                in: RoundedRectangle(cornerRadius: 10, style: .continuous)
            )
            .overlay(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .strokeBorder(selected ? PorticoTheme.healthy.opacity(0.7) : PorticoTheme.cardBorder, lineWidth: selected ? 1.5 : 1)
            )
            .contentShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        }
        .buttonStyle(.plain)
    }

    // MARK: - 3. Connection & Network Policy
    private var networkPolicyCard: some View {
        VStack(alignment: .leading, spacing: 14) {
            VStack(alignment: .leading, spacing: 3) {
                Text("连接与网络策略")
                    .font(.system(size: 14, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Text("同步持久化至后台守护进程，对状态探针、内嵌终端、外部终端与端口映射统一生效。")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)
            }

            optionRow(
                title: "多入口探测超时",
                subtitle: "海外高延迟 VPS 或慢速 VPN 建议调大至 2.5s 以上"
            ) {
                networkSegmentedChoices(
                    options: [(800, "0.8 秒"), (1200, "1.2 秒"), (2500, "2.5 秒"), (5000, "5 秒")],
                    current: store.networkPolicy.probe_timeout_ms
                ) { val in
                    var next = store.networkPolicy
                    next.probe_timeout_ms = val
                    Task { await store.updateNetworkPolicy(next) }
                }
            }

            optionRow(
                title: "SSH 连接超时 (ConnectTimeout)",
                subtitle: "握手与建连阶段最大等待时长"
            ) {
                networkSegmentedChoices(
                    options: [(5, "5 秒"), (10, "10 秒"), (15, "15 秒"), (30, "30 秒")],
                    current: store.networkPolicy.connect_timeout_secs
                ) { val in
                    var next = store.networkPolicy
                    next.connect_timeout_secs = val
                    Task { await store.updateNetworkPolicy(next) }
                }
            }

            optionRow(
                title: "KeepAlive 心跳保活间隔",
                subtitle: "向远端发送 ServerAliveInterval 保活包，防止 NAT / Wi-Fi 静默断流"
            ) {
                networkSegmentedChoices(
                    options: [(0, "关闭"), (15, "15 秒"), (20, "20 秒"), (30, "30 秒"), (60, "60 秒")],
                    current: store.networkPolicy.keepalive_interval_secs
                ) { val in
                    var next = store.networkPolicy
                    next.keepalive_interval_secs = val
                    Task { await store.updateNetworkPolicy(next) }
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            optionRow(
                title: "终端断线自愈（远端 tmux 持久会话）",
                subtitle: "默认关闭；开启后 Linux / macOS 交互终端自动挂入远端 tmux，合盖休眠或跨公网断线后自动重连恢复现场（如运行中的 codex），无 tmux 时静默回退普通 Shell"
            ) {
                Toggle("", isOn: Binding(
                    get: { store.networkPolicy.persistent_terminal_tmux },
                    set: { enabled in
                        var next = store.networkPolicy
                        next.persistent_terminal_tmux = enabled
                        Task { await store.updateNetworkPolicy(next) }
                    }
                ))
                .labelsHidden()
                .toggleStyle(.switch)
            }

            if store.networkPolicy.persistent_terminal_tmux {
                optionRow(
                    title: "断连闲置自动销毁时长",
                    subtitle: "远端 tmux 会话在无客户端连接且无任何活动输出超过此时长后自动清理，避免残留孤儿进程"
                ) {
                    networkSegmentedChoices(
                        options: [
                            (30, "30 分钟"),
                            (120, "2 小时"),
                            (480, "8 小时"),
                            (1440, "24 小时"),
                            (4320, "72 小时"),
                            (0, "永不")
                        ],
                        current: store.networkPolicy.tmux_idle_ttl_mins
                    ) { val in
                        var next = store.networkPolicy
                        next.tmux_idle_ttl_mins = val
                        Task { await store.updateNetworkPolicy(next) }
                    }
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            optionRow(
                title: "休眠唤醒后自动恢复端口映射",
                subtitle: "Mac 合盖休眠唤醒或切网后自动清空僵死连接池，并重建之前开启的本机/内网/跨机端口映射"
            ) {
                Toggle("", isOn: $store.autoReconnectPortForwardsOnWake)
                    .labelsHidden()
                    .toggleStyle(.switch)
            }

            optionRow(
                title: "首次密码登录自动建钥",
                subtitle: "默认关闭；开启后添加密码主机时默认勾选生成专属 Ed25519 密钥并实测免密"
            ) {
                Toggle("", isOn: $store.autoEnrollOnPassword)
                    .labelsHidden()
                    .toggleStyle(.switch)
            }
        }
        .porticoCard(cornerRadius: 16, padding: 20)
    }

    // MARK: - 4. Vault Security & Migration
    private var vaultSecurityCard: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .center) {
                VStack(alignment: .leading, spacing: 3) {
                    Text("密钥库安全与跨机迁移")
                        .font(.system(size: 14, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("所有私钥与密码以 Argon2id + XChaCha20-Poly1305 本地加密存储，支持钥匙串托管与独立口令加密迁移。")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
                Spacer(minLength: 10)
            }

            // Keychain storage status banner
            HStack(spacing: 12) {
                Image(systemName: store.deviceKeyStorageKind.isProtectedByKeychain ? "checkmark.shield.fill" : "key.fill")
                    .font(.system(size: 16))
                    .foregroundStyle(store.deviceKeyStorageKind.isProtectedByKeychain ? PorticoTheme.healthy : PorticoTheme.warn)

                VStack(alignment: .leading, spacing: 2) {
                    Text("本机解锁密钥托管方式：\(store.deviceKeyStorageKind.title)")
                        .font(.system(size: 12.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(
                        store.deviceKeyStorageKind.isProtectedByKeychain
                            ? "设备密钥已存入 macOS 系统钥匙串（仅限本机），磁盘上无明文 .device_key 文件。"
                            : "迁移后会将本机解锁密钥写入 macOS 钥匙串，校验一致后自动覆写粉碎旧 .device_key 文件。"
                    )
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)
                }

                Spacer()

                if store.deviceKeyStorageKind == .legacyFile || store.deviceKeyStorageKind == .keychainWithLegacyFile {
                    Button(store.deviceKeyStorageKind == .legacyFile ? "迁入 macOS 钥匙串" : "清理旧密钥文件") {
                        store.migrateDeviceKeyToKeychain()
                    }
                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                }
            }
            .padding(12)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .strokeBorder(
                        store.deviceKeyStorageKind.isProtectedByKeychain
                            ? PorticoTheme.healthy.opacity(0.35)
                            : PorticoTheme.warn.opacity(0.45),
                        lineWidth: 1
                    )
            )

            optionRow(
                title: "敏感操作前要求 Touch ID / 系统密码验证",
                subtitle: "查看私钥明文或导出迁移备份前触发 macOS 原生身份认证"
            ) {
                Toggle("", isOn: $store.requireBiometricForSensitiveActions)
                    .labelsHidden()
                    .toggleStyle(.switch)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            optionRow(
                title: "AI 审批与放行模式",
                subtitle: store.aiApprovalMode.subtitle
            ) {
                Picker("", selection: Binding(
                    get: { store.aiApprovalMode },
                    set: { newMode in
                        Task { await store.updateAiApprovalMode(newMode) }
                    }
                )) {
                    ForEach(AiApprovalModeModel.allCases) { mode in
                        Text(mode.title).tag(mode)
                    }
                }
                .labelsHidden()
                .pickerStyle(.menu)
                .frame(width: 176)
            }

            optionRow(
                title: "收到 AI 远程变更请求时自动弹出审批窗",
                subtitle: "当命中 Portico 审核规则时自动唤起桌面确认"
            ) {
                Toggle("", isOn: $store.aiApprovalPopupEnabled)
                    .labelsHidden()
                    .toggleStyle(.switch)
            }

            optionRow(
                title: "AI 审批指纹验证策略",
                subtitle: "批准 AI 执行受控或高危远程操作前触发 Touch ID / 系统密码"
            ) {
                Picker("", selection: $store.aiApprovalBiometricPolicy) {
                    ForEach(AiApprovalBiometricPolicy.allCases) { policy in
                        Text(policy.title).tag(policy)
                    }
                }
                .labelsHidden()
                .pickerStyle(.menu)
                .frame(width: 146)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack(spacing: 10) {
                Button {
                    store.showExportBackupSheet = true
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "square.and.arrow.up")
                            .font(.system(size: 11.5))
                        Text("导出加密备份…")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))

                Button {
                    store.showImportBackupSheet = true
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "square.and.arrow.down")
                            .font(.system(size: 11.5))
                        Text("从备份恢复…")
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                Spacer()

                if store.vaultStatus?.unlocked == true {
                    Button {
                        Task { await store.lockVault() }
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: "lock")
                                .font(.system(size: 11))
                            Text("立即锁定密钥库")
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
            }
        }
        .porticoCard(cornerRadius: 16, padding: 20)
    }

    // MARK: - 5. Auto-Refresh & Alert Thresholds
    private var autoRefreshAndThresholdsCard: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .center) {
                VStack(alignment: .leading, spacing: 3) {
                    Text("自动刷新与告警阈值")
                        .font(.system(size: 14, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("仅在 Portico 窗口聚焦可见时按需轮询；隐藏窗口、切后台或锁屏自动暂停。")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
                Spacer(minLength: 12)
                Toggle("", isOn: $store.autoRefreshEnabled)
                    .labelsHidden()
                    .toggleStyle(.switch)
            }

            if store.autoRefreshEnabled {
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                VStack(spacing: 12) {
                    optionRow(
                        title: "单台主机详情页刷新间隔",
                        subtitle: "查看单机负载、显存与温度时的实时采样频率"
                    ) {
                        segmentedChoices(
                            options: [(3, "3 秒"), (4, "4 秒"), (5, "5 秒"), (10, "10 秒"), (0, "关闭")],
                            selection: $store.detailRefreshSeconds
                        )
                    }

                    optionRow(
                        title: "主机总览页刷新间隔",
                        subtitle: "在线主机静默刷新周期"
                    ) {
                        segmentedChoices(
                            options: [(10, "10 秒"), (15, "15 秒"), (30, "30 秒"), (60, "60 秒"), (0, "关闭")],
                            selection: $store.overviewRefreshSeconds
                        )
                    }

                    optionRow(
                        title: "容器页资源统计间隔",
                        subtitle: "仅停留在容器页时拉取 docker stats"
                    ) {
                        segmentedChoices(
                            options: [(8, "8 秒"), (12, "12 秒"), (20, "20 秒"), (30, "30 秒"), (0, "关闭")],
                            selection: $store.containerRefreshSeconds
                        )
                    }

                    optionRow(
                        title: "离线主机自动退避间隔",
                        subtitle: "避免对关机或不在当前网段的设备高频超时重试"
                    ) {
                        segmentedChoices(
                            options: [(30, "30 秒"), (60, "60 秒"), (120, "2 分钟"), (0, "仅手动")],
                            selection: $store.offlineBackoffSeconds
                        )
                    }
                }
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            optionRow(
                title: "磁盘占用警告阈值（变黄）",
                subtitle: "低于阈值显示绿色，达到阈值变琥珀黄，超过 90% 变红"
            ) {
                segmentedChoices(
                    options: [(75, "75%"), (80, "80%"), (85, "85%"), (90, "90%")],
                    selection: $store.diskWarnThresholdPercent
                )
            }

            optionRow(
                title: "CPU / 内存 / GPU 负载警告阈值",
                subtitle: "低于阈值显示绿色/青色，达到阈值变琥珀黄，超过 88% 变红"
            ) {
                segmentedChoices(
                    options: [(65, "65%"), (70, "70%"), (80, "80%"), (85, "85%")],
                    selection: $store.loadWarnThresholdPercent
                )
            }
        }
        .porticoCard(cornerRadius: 16, padding: 20)
    }

    // MARK: - 6. Local Daemon & Data Directory
    private var daemonAndDataCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("本地守护进程与数据目录")
                    .font(.system(size: 14, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                HStack(spacing: 8) {
                    Button("重置 SSH 连接池") {
                        Task { await store.resetDaemonSshPool() }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                    Button("重新检测本机环境") {
                        store.refreshDiscovery()
                        store.showToast("已重新检测本机 SSH 配置与 1Password")
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                    Button("在 Finder 中打开数据目录") {
                        let dir = store.daemonStatus?.data_dir ?? store.client.dataDir
                        NSWorkspace.shared.selectFile(nil, inFileViewerRootedAtPath: dir)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
            }

            if let st = store.daemonStatus {
                Grid(alignment: .leading, horizontalSpacing: 16, verticalSpacing: 6) {
                    metaRow("进程 PID", "\(st.pid)")
                    metaRow("协议版本", st.protocol_version)
                    metaRow("托管主机", "\(st.host_count) 台 · 活跃端口映射 \(store.portForwards.count) 条")
                    metaRow("数据目录", st.data_dir)
                    metaRow("IPC Socket", st.socket_path)
                }
            } else {
                Text("守护进程未连接")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.warn)
            }
        }
        .porticoCard(cornerRadius: 16, padding: 20)
    }

    // MARK: - Shared Controls
    private func optionRow<Control: View>(
        title: String,
        subtitle: String,
        @ViewBuilder control: () -> Control
    ) -> some View {
        HStack(alignment: .center, spacing: 14) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.system(size: 12.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Text(subtitle)
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 10)
            control()
        }
    }

    private func segmentedChoices(
        options: [(Int, String)],
        selection: Binding<Int>
    ) -> some View {
        HStack(spacing: 3) {
            ForEach(options, id: \.0) { value, label in
                let active = selection.wrappedValue == value
                Button {
                    selection.wrappedValue = value
                } label: {
                    Text(label)
                        .font(.system(size: 11.5, weight: active ? .semibold : .regular))
                        .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                        .padding(.horizontal, 9)
                        .padding(.vertical, 5)
                        .background(
                            active ? PorticoTheme.cardBg : Color.clear,
                            in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                        )
                        .overlay(
                            RoundedRectangle(cornerRadius: 6, style: .continuous)
                                .strokeBorder(active ? PorticoTheme.cardBorder : Color.clear, lineWidth: 1)
                        )
                        .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
                }
                .buttonStyle(.plain)
            }
        }
        .padding(2.5)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    private func networkSegmentedChoices(
        options: [(UInt64, String)],
        current: UInt64,
        onSelect: @escaping (UInt64) -> Void
    ) -> some View {
        HStack(spacing: 3) {
            ForEach(options, id: \.0) { value, label in
                let active = current == value
                Button {
                    onSelect(value)
                } label: {
                    Text(label)
                        .font(.system(size: 11.5, weight: active ? .semibold : .regular))
                        .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                        .padding(.horizontal, 9)
                        .padding(.vertical, 5)
                        .background(
                            active ? PorticoTheme.cardBg : Color.clear,
                            in: RoundedRectangle(cornerRadius: 6, style: .continuous)
                        )
                        .overlay(
                            RoundedRectangle(cornerRadius: 6, style: .continuous)
                                .strokeBorder(active ? PorticoTheme.cardBorder : Color.clear, lineWidth: 1)
                        )
                        .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
                }
                .buttonStyle(.plain)
            }
        }
        .padding(2.5)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
    }

    private func metaRow(_ label: String, _ value: String) -> some View {
        GridRow {
            Text(label)
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textTertiary)
            Text(value)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textPrimary)
                .textSelection(.enabled)
        }
    }
}
