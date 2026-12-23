import AppKit
import SwiftUI

// MARK: - 1. Edit Host Profile Sheet (Clean Top-Label Grid)
struct EditProfileSheet: View {
    @ObservedObject var store: AppStore
    let host: Host
    @Environment(\.dismiss) private var dismiss

    @State private var purpose: String
    @State private var architecture: String
    @State private var hardware: String
    @State private var workDir: String
    @State private var services: String
    @State private var notes: String
    @State private var cautions: String

    init(store: AppStore, host: Host) {
        self.store = store
        self.host = host
        _purpose = State(initialValue: host.profile.purpose ?? "")
        _architecture = State(initialValue: host.profile.architecture ?? "")
        _hardware = State(initialValue: host.profile.hardware ?? "")
        _workDir = State(initialValue: host.profile.work_dir ?? "")
        _services = State(initialValue: host.profile.key_services.joined(separator: ", "))
        _notes = State(initialValue: host.profile.notes ?? "")
        _cautions = State(initialValue: host.profile.cautions.joined(separator: "\n"))
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("编辑设备画像 — \(host.name)")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("结构化记录设备上下文，便于团队协作与 AI 接入时自动读取")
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
                VStack(alignment: .leading, spacing: 14) {
                    HStack(spacing: 12) {
                        labeledField("硬件形态", placeholder: "如 Jetson Nano 4GB", text: $hardware)
                        labeledField("默认工作目录", placeholder: "/opt/dog_ws", text: $workDir, mono: true)
                    }
                    labeledField("设备用途", placeholder: "如 自主导航与激光雷达联调真机 / 美西网关节点", text: $purpose)
                    VStack(alignment: .leading, spacing: 6) {
                        Text("架构链路与设计备忘（人工保存后将锁定，AI 不会覆盖）")
                            .font(.system(size: 12, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                        TextEditor(text: $architecture)
                            .font(.system(size: 12.5))
                            .scrollContentBackground(.hidden)
                            .padding(8)
                            .frame(height: 68)
                            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                    }
                    labeledField("关键服务（英文逗号分隔）", placeholder: "nav2, lidar_driver, caddy", text: $services)
                    labeledField("补充备注", placeholder: "静态 IP、端口约定等", text: $notes)

                    VStack(alignment: .leading, spacing: 6) {
                        Text("安全注意事项 / 操作禁忌（每行一条）")
                            .font(.system(size: 12, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                        TextEditor(text: $cautions)
                            .font(.system(size: 12.5))
                            .scrollContentBackground(.hidden)
                            .padding(8)
                            .frame(height: 82)
                            .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                    }
                }
                .padding(22)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Spacer()
                Button("取消") { dismiss() }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Button("保存画像") {
                    Task {
                        let ok = await store.updateProfile(
                            host: host,
                            purpose: purpose,
                            architecture: architecture,
                            hardware: hardware,
                            workDir: workDir,
                            servicesRaw: services,
                            notes: notes,
                            cautionsRaw: cautions
                        )
                        if ok { dismiss() }
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 13)
            .background(PorticoTheme.subBg)
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 540, height: 590)
    }

    private func labeledField(_ label: String, placeholder: String, text: Binding<String>, mono: Bool = false) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(label)
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(PorticoTheme.textSecondary)
            TextField(placeholder, text: text)
                .porticoInputField()
                .font(mono ? PorticoTheme.monoSmall : .system(size: 13))
        }
    }
}

// MARK: - 2. Vault Unlock / Initialize Sheet
struct VaultSheet: View {
    @ObservedObject var store: AppStore
    @Environment(\.dismiss) private var dismiss

    @State private var passphrase = ""
    @State private var busy = false

    private var isInit: Bool { store.vaultStatus?.initialized ?? false }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text(isInit ? "解锁本地加密密钥库" : "初始化加密密钥库")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("Argon2id + XChaCha20-Poly1305 · 私钥永不落盘")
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

            VStack(alignment: .leading, spacing: 14) {
                Text(
                    isInit
                        ? "输入主密码以在本地守护进程内存中解锁 SSH 凭证，锁库时自动清零内存。"
                        : "设置一个本地主密码，用于强加密托管每台设备的专属 SSH 密钥，支持离线加密导出迁移。"
                )
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textSecondary)
                .lineSpacing(2)

                VStack(alignment: .leading, spacing: 6) {
                    Text("主密码")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    SecureField("输入主密码", text: $passphrase)
                        .porticoInputField()
                }
            }
            .padding(22)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Spacer()
                Button("取消") { dismiss() }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Button(isInit ? "解锁" : "初始化") {
                    busy = true
                    Task {
                        let ok = await store.initOrUnlockVault(passphrase: passphrase)
                        busy = false
                        if ok { dismiss() }
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(busy || passphrase.isEmpty)
                .opacity((busy || passphrase.isEmpty) ? 0.45 : 1)
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 13)
            .background(PorticoTheme.subBg)
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 430)
    }
}

// MARK: - 3. First-Time Key Enrollment 3-Step Wizard
struct EnrollKeySheet: View {
    @ObservedObject var store: AppStore
    let host: Host
    @Environment(\.dismiss) private var dismiss

    @State private var password = ""
    @State private var keyName = ""
    @State private var busy = false

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("首次密码自动建钥 — \(host.name)")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("一机一钥隔离 · 实测新密钥免密登录通过后才切换")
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

            VStack(alignment: .leading, spacing: 16) {
                HStack(spacing: 8) {
                    stepPill("1. 密码连入", "兼容 Linux / OpenWrt")
                    stepPill("2. 生成部署", "专属 Ed25519 公钥")
                    stepPill("3. 免密验证", "通过后写入 Vault")
                }

                VStack(alignment: .leading, spacing: 6) {
                    Text("SSH 登录密码（\(host.username)@\(host.endpoints.first?.address ?? "-")）")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    SecureField("仅用于本次建钥，不会被明文保存", text: $password)
                        .porticoInputField()
                }

                VStack(alignment: .leading, spacing: 6) {
                    Text("密钥名称（可选）")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextField("portico-\(host.name.lowercased())", text: $keyName)
                        .porticoInputField()
                        .font(PorticoTheme.monoSmall)
                }
            }
            .padding(22)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Spacer()
                Button("取消") { dismiss() }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Button(busy ? "部署验证中..." : "开始建钥并验证") {
                    busy = true
                    Task {
                        let ok = await store.enrollKey(host: host, password: password, keyName: keyName)
                        busy = false
                        if ok { dismiss() }
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(busy || password.isEmpty)
                .opacity((busy || password.isEmpty) ? 0.45 : 1)
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 13)
            .background(PorticoTheme.subBg)
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 480)
    }

    private func stepPill(_ title: String, _ sub: String) -> some View {
        VStack(spacing: 2) {
            Text(title)
                .font(.system(size: 11.5, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)
            Text(sub)
                .font(.system(size: 10.5))
                .foregroundStyle(PorticoTheme.textTertiary)
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 9)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
    }
}

// MARK: - 4. AI L3 High-Risk Approval Gate Preview Sheet
struct AiApprovalDemoSheet: View {
    @ObservedObject var store: AppStore
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                HStack(spacing: 8) {
                    Text("L3 高危拦截")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(PorticoTheme.danger)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                    Text("AI 请求执行受控命令")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                }
                Spacer()
                Text("来源：Claude Code (MCP)")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 15)
            .background(PorticoTheme.dangerSoft.opacity(0.45))

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(alignment: .leading, spacing: 14) {
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("目标设备")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                        Text(store.selectedHost?.name ?? "Go2-03 机器狗")
                            .font(.system(size: 14, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                    }
                    Spacer()
                    Text(store.selectedHost?.endpoints.first.map { "\($0.label) · \($0.address)" } ?? "LAN · 192.168.123.15")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .padding(.horizontal, 10)
                        .padding(.vertical, 5)
                        .background(PorticoTheme.cardBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                }
                .padding(14)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 11, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))

                HStack(alignment: .top, spacing: 8) {
                    Image(systemName: "shield.lefthalf.filled")
                        .font(.system(size: 12))
                        .padding(.top, 1)
                    Text("设备安全禁忌提醒：未架起安全支架前严禁执行电机使能或标定脚本")
                        .font(.system(size: 12))
                }
                .foregroundStyle(PorticoTheme.warn)
                .padding(12)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 10, style: .continuous))

                VStack(alignment: .leading, spacing: 6) {
                    Text("待执行完整指令（已通过词法检查 · 命中 sudo 提权规则）")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    Text("sudo /opt/dog_ws/scripts/reset_motor_bus.sh --check-only")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .padding(12)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                        .textSelection(.enabled)
                }
            }
            .padding(22)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Button("拒绝") {
                    dismiss()
                    store.showToast("已拒绝 AI 的高危执行请求")
                }
                .buttonStyle(TahoeSecondaryButtonStyle())

                Spacer()

                HStack(spacing: 8) {
                    Button("转交外部终端") {
                        dismiss()
                        store.showToast("已准备将指令交由外部终端人工接管")
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle())

                    Button("允许本次执行") {
                        dismiss()
                        store.showToast("演示：已单次授权，输出将压缩后返回 AI")
                    }
                    .buttonStyle(TahoePrimaryButtonStyle())
                }
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 13)
            .background(PorticoTheme.subBg)
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 520)
    }
}
