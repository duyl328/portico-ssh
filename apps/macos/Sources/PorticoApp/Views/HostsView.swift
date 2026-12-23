import AppKit
import SwiftUI

struct VaultView: View {
    @ObservedObject var store: AppStore

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                HStack(spacing: 14) {
                    Image(systemName: (store.vaultStatus?.unlocked ?? false) ? "lock.open" : "lock")
                        .font(.system(size: 18, weight: .medium))
                        .foregroundStyle((store.vaultStatus?.unlocked ?? false) ? PorticoTheme.healthy : PorticoTheme.warn)
                        .frame(width: 40, height: 40)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))

                    VStack(alignment: .leading, spacing: 3) {
                        Text(vaultTitle)
                            .font(.system(size: 14, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Text("Argon2id + XChaCha20-Poly1305 · \(store.deviceKeyStorageKind.title) · 私钥仅驻留内存")
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }

                    Spacer()

                    if store.vaultStatus?.unlocked == true {
                        HStack(spacing: 8) {
                            Button("导出备份") {
                                store.showExportBackupSheet = true
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                            Button("恢复备份") {
                                store.showImportBackupSheet = true
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                            Button("手动锁定") {
                                Task { await store.lockVault() }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }
                    } else if store.vaultAutoManaged {
                        Button("一键解锁") {
                            Task { await store.unlockVaultAutomatically() }
                        }
                        .buttonStyle(TahoePrimaryButtonStyle())
                    } else {
                        Button((store.vaultStatus?.initialized ?? false) ? "输入主密码解锁" : "自动就绪中...") {
                            Task { await store.unlockVaultAutomatically() }
                        }
                        .buttonStyle(TahoePrimaryButtonStyle())
                    }
                }
                .porticoCard(cornerRadius: 16, padding: 20)

                if store.discovery.onePasswordAppInstalled || store.discovery.onePasswordCliPath != nil {
                    HStack(spacing: 12) {
                        Image(systemName: "key.viewfinder")
                            .font(.system(size: 16, weight: .medium))
                            .foregroundStyle(PorticoTheme.gpuRingFill)
                            .frame(width: 36, height: 36)
                            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))

                        VStack(alignment: .leading, spacing: 2) {
                            Text(
                                store.discovery.onePasswordCliPath != nil
                                    ? "已检测到本机 1Password 与官方 CLI（op），可直接扫描导入 SSH 密钥"
                                    : "已检测到本机安装 1Password，可引导连接 CLI 或导出迁入 SSH 密钥"
                            )
                            .font(.system(size: 13, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)

                            Text(
                                store.discovery.onePasswordCliPath != nil
                                    ? "私钥经 Touch ID 授权直接读入内存并加密写入 Portico Vault，全程零明文落盘"
                                    : "点击右侧按钮查看一键启用 CLI 引导，或直接将 1Password 导出的私钥安全迁入本地库"
                            )
                            .font(.system(size: 11.5))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        }

                        Spacer()

                        Button("识别并导入") {
                            store.showOnePasswordSheet = true
                        }
                        .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                    }
                    .porticoCard(cornerRadius: 14, padding: 16)
                }

                if !store.hosts.isEmpty {
                    HostSecurityTierRosterCard(store: store)
                }

                VStack(alignment: .leading, spacing: 0) {
                    HStack {
                        Text("已托管密钥（按主机隔离 SSH Agent 注入）")
                            .font(.system(size: 12, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                        Spacer()
                        HStack(spacing: 8) {
                            Button("从 1Password 识别导入") {
                                store.showOnePasswordSheet = true
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                            Button("导入 / 粘贴私钥") {
                                store.showImportKeySheet = true
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }
                    }
                    .padding(.horizontal, 20)
                    .padding(.vertical, 12)

                    Rectangle().fill(PorticoTheme.divider).frame(height: 1)

                    if store.vaultStatus?.unlocked != true {
                        Text("解锁密钥库后可查看已托管的一机一钥元数据。")
                            .font(.system(size: 12))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 32)
                    } else if store.vaultSecrets.isEmpty {
                        Text("当前暂无托管密钥。在任意主机上点击“自动建钥”即可一键生成 Ed25519 专属密钥并部署验证。")
                            .font(.system(size: 12))
                            .foregroundStyle(PorticoTheme.textTertiary)
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 32)
                    } else {
                        ForEach(Array(store.vaultSecrets.enumerated()), id: \.element.id) { idx, secret in
                            if idx > 0 {
                                Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                            }
                            HStack(spacing: 12) {
                                VStack(alignment: .leading, spacing: 3) {
                                    HStack(spacing: 8) {
                                        Text(secret.name)
                                            .font(.system(size: 13, weight: .medium))
                                            .foregroundStyle(PorticoTheme.textPrimary)
                                        Text(secret.kind == "ssh_private_key" ? "SSH 密钥" : "登录密码")
                                            .font(.system(size: 10.5))
                                            .foregroundStyle(PorticoTheme.textSecondary)
                                            .padding(.horizontal, 7)
                                            .padding(.vertical, 2)
                                            .background(PorticoTheme.subBg, in: Capsule())
                                    }
                                    if let pub = secret.public_key {
                                        Text(pub)
                                            .font(PorticoTheme.monoSmall)
                                            .foregroundStyle(PorticoTheme.textTertiary)
                                            .lineLimit(1)
                                    } else {
                                        Text("点击右侧「查看详情」可受控查看完整内容或导出")
                                            .font(.system(size: 11))
                                            .foregroundStyle(PorticoTheme.textTertiary)
                                    }
                                }
                                Spacer()
                                HStack(spacing: 6) {
                                    if let pub = secret.public_key {
                                        Button("复制公钥") {
                                            store.copyText(pub, toast: "已复制公钥 \(secret.name)")
                                        }
                                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                    }
                                    Button("查看详情") {
                                        store.inspectingSecret = secret
                                    }
                                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                }
                            }
                            .padding(.horizontal, 20)
                            .padding(.vertical, 14)
                            .contentShape(Rectangle())
                            .onTapGesture {
                                store.inspectingSecret = secret
                            }
                        }
                    }
                }
                .porticoCard(cornerRadius: 16, padding: 0)
            }
            .frame(maxWidth: 960, alignment: .leading)
            .padding(.horizontal, 24)
            .padding(.top, 6)
            .padding(.bottom, 28)
            .frame(maxWidth: .infinity, alignment: .center)
        }
        .accessibilityIdentifier("portico-page-keys")
        .task {
            await store.refreshHostSecurityMetadata()
        }
    }

    private var vaultTitle: String {
        guard let st = store.vaultStatus else { return "正在连接本地守护进程..." }
        if !st.initialized { return "正在自动准备本地加密密钥库..." }
        return st.unlocked ? "本地加密密钥库已就绪 · \(st.secret_count) 条托管凭证" : "密钥库已锁定（内存密钥已清零）"
    }
}

/// Compact host list displaying per-host `HostTierBadge` (`DEV`/`STG`/`PROD`/`HW`/`RO`) and security mode badges.
struct HostSecurityTierRosterCard: View {
    @ObservedObject var store: AppStore

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                Text("主机安全分级与授权概览")
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
                Spacer()
                Text("\(store.hosts.count) 台主机")
                    .font(.system(size: 11, design: .monospaced))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 11)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ForEach(Array(store.hosts.enumerated()), id: \.element.id) { idx, host in
                let meta = store.hostSecurityMetadata(for: host.id)
                let primaryAddr = store.snapshots[host.id]?.active_endpoint?.address
                    ?? host.endpoints.first?.address ?? "-"
                if idx > 0 {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                }
                HStack(spacing: 10) {
                    OsBadgeIcon(kind: DetectedOsKind.detect(host: host, snapshot: store.snapshots[host.id]), size: 13.5)

                    Text(host.name)
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .lineLimit(1)

                    HostTierBadge(tier: meta.tier, compact: true)

                    if case .bastionShell = meta.transport_mode {
                        Text("BastionShell")
                            .font(.system(size: 10, weight: .medium))
                            .foregroundStyle(PorticoTheme.gpuRingFill)
                            .padding(.horizontal, 6.5)
                            .padding(.vertical, 2)
                            .background(PorticoTheme.subBg, in: Capsule())
                    }

                    if meta.security_policy.touch_id_sudo_enabled && meta.tier != .readOnly {
                        Text("Touch ID sudo")
                            .font(.system(size: 10, weight: .medium))
                            .foregroundStyle(PorticoTheme.warn)
                            .padding(.horizontal, 6.5)
                            .padding(.vertical, 2)
                            .background(PorticoTheme.warnSoft, in: Capsule())
                    }

                    Spacer(minLength: 6)

                    Text("\(host.username)@\(primaryAddr) · \(host.auth.displayLabel)")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                }
                .padding(.horizontal, 20)
                .padding(.vertical, 10)
            }
        }
        .porticoCard(cornerRadius: 16, padding: 0)
    }
}

struct SecondarySectionView: View {
    @ObservedObject var store: AppStore
    let section: SidebarSection

    private struct SampleSnippet: Identifiable {
        let id: String
        let name: String
        let risk: String
        let desc: String
        let cmd: String
        let tags: [String]
    }

    private let sampleSnippets: [SampleSnippet] = [
        SampleSnippet(
            id: "s1",
            name: "检查机器狗雷达与网络延迟",
            risk: "L1",
            desc: "只读排查雷达串口、底盘连通性与容器状态",
            cmd: "ping -c 3 192.168.123.161 && ls -l /dev/ttyUSB* && docker ps --filter name=lidar",
            tags: ["jetson", "robot"]
        ),
        SampleSnippet(
            id: "s2",
            name: "清理大日志与悬空 Docker 镜像",
            risk: "L2",
            desc: "释放磁盘空间，需桌面端轻确认后执行",
            cmd: "docker image prune -f && journalctl --vacuum-size=200M",
            tags: ["vps", "docker"]
        ),
        SampleSnippet(
            id: "s3",
            name: "重启指定容器并采样 3 秒日志",
            risk: "L2",
            desc: "带参数原子命令，人类与 AI Agent 共享调用",
            cmd: "docker restart {{container}} && timeout 3 docker logs -f --tail 30 {{container}}",
            tags: ["docker"]
        ),
        SampleSnippet(
            id: "s4",
            name: "电机固件刷写 / 驱动总线重置",
            risk: "L3",
            desc: "高危物理硬件操作，强制弹窗人工二次确认",
            cmd: "sudo /opt/dog_ws/scripts/reset_motor_bus.sh --check-only",
            tags: ["robot"]
        )
    ]

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                switch section {
                case .snippets:
                    snippetsContent
                case .ai:
                    aiContent
                default:
                    EmptyView()
                }
            }
            .frame(maxWidth: 980, alignment: .leading)
            .padding(.horizontal, 24)
            .padding(.top, 6)
            .padding(.bottom, 28)
            .frame(maxWidth: .infinity, alignment: .center)
        }
    }

    private var snippetsContent: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text("人机共享的原子化运维积木——既供一键点击组合执行，也自动暴露为 AI Agent 的标准受控工具（Phase 2 接入 Core）")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)
                Spacer()
            }

            LazyVGrid(columns: [GridItem(.flexible(), spacing: 16), GridItem(.flexible(), spacing: 16)], spacing: 16) {
                ForEach(sampleSnippets) { item in
                    VStack(alignment: .leading, spacing: 10) {
                        HStack {
                            Text(item.name)
                                .font(.system(size: 14, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textPrimary)
                            Spacer()
                            riskTag(item.risk)
                        }

                        Text(item.desc)
                            .font(.system(size: 12))
                            .foregroundStyle(PorticoTheme.textSecondary)

                        Text(item.cmd)
                            .font(PorticoTheme.monoSmall)
                            .foregroundStyle(PorticoTheme.textPrimary)
                            .padding(10)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .textSelection(.enabled)

                        HStack {
                            HStack(spacing: 6) {
                                ForEach(item.tags, id: \.self) { t in
                                    Text("#\(t)")
                                        .font(.system(size: 11))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                        .padding(.horizontal, 8)
                                        .padding(.vertical, 2)
                                        .background(PorticoTheme.subBg, in: Capsule())
                                }
                            }
                            Spacer()
                            Button(item.risk == "L3" ? "模拟高危审批" : "复制指令") {
                                if item.risk == "L3" {
                                    store.showApprovalDemoSheet = true
                                } else {
                                    NSPasteboard.general.clearContents()
                                    NSPasteboard.general.setString(item.cmd, forType: .string)
                                    store.showToast("已复制指令：\(item.name)")
                                }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }
                    }
                    .porticoCard(cornerRadius: 16, padding: 18)
                }
            }
        }
    }

    @ViewBuilder
    private func riskTag(_ risk: String) -> some View {
        switch risk {
        case "L1":
            Text("L1 只读自动")
                .font(.system(size: 10.5, design: .monospaced))
                .foregroundStyle(PorticoTheme.textSecondary)
                .padding(.horizontal, 8)
                .padding(.vertical, 3)
                .background(PorticoTheme.subBg, in: Capsule())
        case "L2":
            Text("L2 轻确认")
                .font(.system(size: 10.5, design: .monospaced))
                .foregroundStyle(PorticoTheme.warn)
                .padding(.horizontal, 8)
                .padding(.vertical, 3)
                .background(PorticoTheme.warnSoft, in: Capsule())
        default:
            Text("L3 高危强拦截")
                .font(.system(size: 10.5, weight: .medium, design: .monospaced))
                .foregroundStyle(PorticoTheme.danger)
                .padding(.horizontal, 8)
                .padding(.vertical, 3)
                .background(PorticoTheme.dangerSoft, in: Capsule())
        }
    }

    private var aiContent: some View {
        HStack(alignment: .top, spacing: 16) {
            VStack(alignment: .leading, spacing: 14) {
                HStack {
                    Text("省 Token 安全接入协议（MCP + 一等 CLI）")
                        .font(.system(size: 14, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Spacer()
                    Text("本地守护进程就绪")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(PorticoTheme.healthy)
                        .padding(.horizontal, 9)
                        .padding(.vertical, 3)
                        .background(PorticoTheme.subBg, in: Capsule())
                }

                Text("本机运行的 Claude Code / Cursor / Codex 可直接通过结构化快照读取多机状态与压缩日志，彻底告别复制粘贴。任何写操作与物理设备指令均受桌面端三级安全闸门保护。")
                    .font(.system(size: 12.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .lineSpacing(3)

                Text("portico status --json\nportico host list --json\nportico connect <主机名> --external")
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .textSelection(.enabled)
                    .padding(14)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))

                HStack(spacing: 8) {
                    Button("预览 L3 高危桌面审批弹窗") {
                        store.showApprovalDemoSheet = true
                    }
                    .buttonStyle(TahoePrimaryButtonStyle())

                    Button("复制 CLI 路径") {
                        let binPath = Bundle.main.executableURL?.deletingLastPathComponent().appendingPathComponent("portico").path ?? "portico"
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString(binPath, forType: .string)
                        store.showToast("已复制 portico CLI 绝对路径")
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                }
            }
            .frame(maxWidth: .infinity)
            .porticoCard(cornerRadius: 16, padding: 20)

            VStack(alignment: .leading, spacing: 10) {
                Text("主机分级与四层安全闸门")
                    .font(.system(size: 14, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)

                HStack(spacing: 5) {
                    ForEach(HostTier.allCases) { tier in
                        HostTierBadge(tier: tier, compact: true)
                    }
                }

                gateCard(title: "L1 只读与白名单静默放行", desc: "快照、容器状态、日志尾与单机白名单自动放行", titleColor: PorticoTheme.healthy)
                gateCard(title: "L2 分级渐进放行（DEV / STG / JIT）", desc: "DEV 静默、STG 倒计时可撤回、支持 15m JIT 免批与写频熔断", titleColor: PorticoTheme.warn)
                gateCard(title: "L3 高危与 sudo 永不自动放行", desc: "标红主机分级与完整指令，强制人工确认、Touch ID sudo 或终端接管", titleColor: PorticoTheme.danger)
            }
            .frame(width: 280)
            .porticoCard(cornerRadius: 16, padding: 20)
        }
    }

    private func gateCard(title: String, desc: String, titleColor: Color) -> some View {
        VStack(alignment: .leading, spacing: 3) {
            Text(title)
                .font(.system(size: 12, weight: .semibold))
                .foregroundStyle(titleColor)
            Text(desc)
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textTertiary)
        }
        .padding(10)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
    }
}
