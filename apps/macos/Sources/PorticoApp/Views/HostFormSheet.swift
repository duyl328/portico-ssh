import AppKit
import Darwin
import SwiftUI

/// Unified Portico Tahoe top-label Add / Edit Host sheet:
/// - Clean top labels with quick group presets & clear `@` / `:` visual separators (no manual symbols needed)
/// - Full multi-endpoint editing (LAN / Wi-Fi / VPN / Public auto-routing)
/// - Segmented authentication (Default Agent / Vault Secret / Local Key File / Password with default-OFF auto-enroll)
/// - Built-in live TCP + SSH banner `测试连接` action in the footer
struct HostFormSheet: View {
    @ObservedObject var store: AppStore
    let editingHost: Host?
    @Environment(\.dismiss) private var dismiss

    enum AuthMode: String, CaseIterable, Identifiable {
        case agent = "自动匹配（推荐）"
        case vaultSecret = "密钥库托管"
        case keyFile = "本地私钥"
        case password = "密码登录"
        var id: String { rawValue }
    }

    enum ConnectionTestState: Equatable {
        case idle
        case testing
        case success(rttMs: Int, banner: String?)
        case failed(String)
    }

    private let hardwarePresets = ["Jetson Nano", "Jetson Orin", "树莓派", "GPU 工作站"]

    @State private var quickPaste = ""
    @State private var name: String
    @State private var group: String
    @State private var tags: [String]
    @State private var tagDraft = ""
    @State private var username: String
    @State private var endpoints: [EndpointDraft]
    @State private var activeEndpointId: UUID?
    @State private var authMode: AuthMode
    @State private var selectedSecretId: String
    @State private var identityFile: String
    @State private var password = ""
    @State private var showPassword = false
    @State private var autoEnrollKey: Bool
    @State private var workDir: String
    @State private var proxyJump: String
    @State private var showInStatus: Bool

    @State private var showProfileSection = false
    @State private var hardware: String
    @State private var purpose: String
    @State private var caution: String

    @State private var testState: ConnectionTestState = .idle
    @State private var submitting = false

    init(store: AppStore, editingHost: Host? = nil) {
        self.store = store
        self.editingHost = editingHost

        if let h = editingHost {
            _name = State(initialValue: h.name)
            _group = State(initialValue: h.displayGroup ?? "")
            _tags = State(initialValue: h.tags.filter { $0.lowercased() != "ssh-config" })
            _username = State(initialValue: h.username)
            _autoEnrollKey = State(initialValue: true)
            _endpoints = State(initialValue: h.endpoints.isEmpty
                ? [EndpointDraft(label: "LAN", address: "", port: "22")]
                : h.endpoints.map {
                    EndpointDraft(
                        existingId: $0.id,
                        label: $0.label,
                        address: $0.address,
                        port: String($0.port),
                        locked: $0.locked
                    )
                }
            )
            _workDir = State(initialValue: h.profile.work_dir ?? "")
            _proxyJump = State(initialValue: h.proxy_jump ?? "")
            _showInStatus = State(initialValue: h.probe_policy.mode != "off")
            _hardware = State(initialValue: h.profile.hardware ?? "")
            _purpose = State(initialValue: h.profile.purpose ?? "")
            _caution = State(initialValue: h.profile.cautions.first ?? "")

            switch h.auth.type {
            case "vault_secret":
                _authMode = State(initialValue: .vaultSecret)
                _selectedSecretId = State(initialValue: h.auth.secret_id ?? store.vaultSecrets.first?.id ?? "")
                _identityFile = State(initialValue: "")
            case "external_key_file":
                _authMode = State(initialValue: .keyFile)
                _selectedSecretId = State(initialValue: store.vaultSecrets.first?.id ?? "")
                _identityFile = State(initialValue: h.auth.path ?? "")
            default:
                _authMode = State(initialValue: .agent)
                _selectedSecretId = State(initialValue: store.vaultSecrets.first?.id ?? "")
                _identityFile = State(initialValue: "")
            }
        } else {
            _name = State(initialValue: "")
            _group = State(initialValue: "实验室")
            _tags = State(initialValue: [])
            _username = State(initialValue: "root")
            _autoEnrollKey = State(initialValue: true)
            _endpoints = State(initialValue: [EndpointDraft(label: "LAN", address: "", port: "22")])
            _authMode = State(initialValue: .agent)
            _selectedSecretId = State(initialValue: store.vaultSecrets.first?.id ?? "")
            _identityFile = State(initialValue: "")
            _workDir = State(initialValue: "")
            _proxyJump = State(initialValue: "")
            _showInStatus = State(initialValue: true)
            _hardware = State(initialValue: "")
            _purpose = State(initialValue: "")
            _caution = State(initialValue: "")
        }
    }

    private var isEditing: Bool { editingHost != nil }

    private var firstValidEndpoint: (address: String, port: UInt16)? {
        guard let ep = endpoints.first(where: { !$0.address.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }) else {
            return nil
        }
        return (
            ep.address.trimmingCharacters(in: .whitespacesAndNewlines),
            UInt16(ep.port.trimmingCharacters(in: .whitespacesAndNewlines)) ?? 22
        )
    }

    private var canSubmit: Bool {
        guard !submitting else { return false }
        guard !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return false }
        guard firstValidEndpoint != nil else { return false }
        if authMode == .vaultSecret && selectedSecretId.isEmpty { return false }
        if authMode == .keyFile && identityFile.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return false }
        return true
    }

    var body: some View {
        VStack(spacing: 0) {
            // Header
            HStack(alignment: .center) {
                VStack(alignment: .leading, spacing: 3) {
                    Text(isEditing ? "编辑主机 · \(editingHost?.name ?? "")" : "添加主机")
                        .font(.system(size: 16, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(isEditing
                        ? "修改连接地址、多入口列表、登录用户或认证方式，保存后自动重新测速"
                        : "配置一次，之后免记 IP 与密码，一键直连内嵌终端")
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
                .focusEffectDisabled()
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 16)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            // Body
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    // Quick Paste Bar (Add mode)
                    if !isEditing {
                        HStack(spacing: 10) {
                            Text("快捷粘贴")
                                .font(.system(size: 12, weight: .medium))
                                .foregroundStyle(PorticoTheme.textSecondary)
                            TextField("粘贴 ssh unitree@192.168.123.15 -p 22 自动填充...", text: $quickPaste)
                                .textFieldStyle(.plain)
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textPrimary)
                                .onChange(of: quickPaste) { _, newValue in
                                    parseQuickSsh(newValue)
                                }
                            Button("粘贴") {
                                if let clip = NSPasteboard.general.string(forType: .string) {
                                    quickPaste = clip
                                    parseQuickSsh(clip)
                                }
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }
                        .padding(.horizontal, 12)
                        .padding(.vertical, 9)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))
                    }

                    // Row 1: Name + Group
                    HStack(alignment: .top, spacing: 12) {
                        VStack(alignment: .leading, spacing: 6) {
                            fieldLabel("主机名称", required: true)
                            TextField("如 5090 工作站、Go2-03、杭州 VPS", text: $name)
                                .porticoInputField()
                        }
                        .frame(maxWidth: .infinity)

                        VStack(alignment: .leading, spacing: 6) {
                            fieldLabel("分组")
                            TextField("输入分组，回车存为标签", text: $group)
                                .porticoInputField()
                                .frame(width: 185)
                                .onSubmit {
                                    commitCustomGroup()
                                }
                        }
                    }

                    // Dynamic Remembered Group Presets (auto-saves custom groups)
                    ScrollView(.horizontal, showsIndicators: false) {
                        HStack(spacing: 6) {
                            Text("常用分组")
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textTertiary)
                            ForEach(store.rememberedGroupPresets, id: \.self) { preset in
                                let isSelected = group.trimmingCharacters(in: .whitespacesAndNewlines)
                                    .caseInsensitiveCompare(preset) == .orderedSame
                                Button(preset) { group = preset }
                                    .buttonStyle(.plain)
                                    .font(.system(size: 11))
                                    .foregroundStyle(isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                    .padding(.horizontal, 8)
                                    .padding(.vertical, 3)
                                    .background(isSelected ? PorticoTheme.navActive : PorticoTheme.subBg, in: Capsule())
                                    .contextMenu {
                                        if !AppStore.defaultGroupPresets.contains(preset) {
                                            Button("移除自定义分组「\(preset)」", role: .destructive) {
                                                store.removeCustomGroup(preset)
                                            }
                                        }
                                    }
                            }
                            let trimmedGroup = group.trimmingCharacters(in: .whitespacesAndNewlines)
                            if !trimmedGroup.isEmpty
                                && !store.rememberedGroupPresets.contains(where: { $0.caseInsensitiveCompare(trimmedGroup) == .orderedSame })
                            {
                                Button {
                                    commitCustomGroup()
                                } label: {
                                    HStack(spacing: 3) {
                                        Image(systemName: "plus").font(.system(size: 9.5, weight: .semibold))
                                        Text("记为标签「\(trimmedGroup)」")
                                    }
                                    .font(.system(size: 11, weight: .medium))
                                    .foregroundStyle(PorticoTheme.healthy)
                                    .padding(.horizontal, 8)
                                    .padding(.vertical, 3)
                                    .background(PorticoTheme.healthy.opacity(0.14), in: Capsule())
                                }
                                .buttonStyle(.plain)
                            }
                        }
                    }
                    .padding(.top, -10)

                    // Row 1b: Host Tags (type + Enter/comma -> capsule chip & remembered for reuse)
                    VStack(alignment: .leading, spacing: 6) {
                        fieldLabel("标签（可选 · 回车生成标签并自动记忆）")

                        HStack(spacing: 6) {
                            TextField("输入如 日本、生产、GPU，按回车生成标签...", text: $tagDraft)
                                .porticoInputField()
                                .onSubmit {
                                    commitTagDraft()
                                }
                                .onChange(of: tagDraft) { _, newValue in
                                    if newValue.contains(",") || newValue.contains("，") {
                                        commitTagDraft()
                                    }
                                }

                            Button("添加标签") {
                                commitTagDraft()
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .disabled(tagDraft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                        }

                        if !tags.isEmpty {
                            ScrollView(.horizontal, showsIndicators: false) {
                                HStack(spacing: 6) {
                                    ForEach(tags, id: \.self) { tag in
                                        HStack(spacing: 4) {
                                            Text("#\(tag)")
                                                .font(.system(size: 11, weight: .medium))
                                            Button {
                                                tags.removeAll { $0 == tag }
                                            } label: {
                                                Image(systemName: "xmark")
                                                    .font(.system(size: 8.5, weight: .bold))
                                            }
                                            .buttonStyle(.plain)
                                        }
                                        .foregroundStyle(PorticoTheme.textPrimary)
                                        .padding(.horizontal, 8)
                                        .padding(.vertical, 3.5)
                                        .background(PorticoTheme.navActive, in: Capsule())
                                    }
                                }
                            }
                        }

                        let reusableTags = store.rememberedHostTags.filter { remembered in
                            !tags.contains(where: { $0.caseInsensitiveCompare(remembered) == .orderedSame })
                        }
                        if !reusableTags.isEmpty {
                            ScrollView(.horizontal, showsIndicators: false) {
                                HStack(spacing: 5) {
                                    Text("常用标签")
                                        .font(.system(size: 10.5))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                    ForEach(reusableTags, id: \.self) { remembered in
                                        Button("+ \(remembered)") {
                                            addTag(remembered)
                                        }
                                        .buttonStyle(.plain)
                                        .font(.system(size: 10.5))
                                        .foregroundStyle(PorticoTheme.textSecondary)
                                        .padding(.horizontal, 7)
                                        .padding(.vertical, 2.5)
                                        .background(PorticoTheme.subBg, in: Capsule())
                                        .contextMenu {
                                            Button("移除常用标签「\(remembered)」", role: .destructive) {
                                                store.removeCustomHostTag(remembered)
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // Row 2: Username @ Endpoints (Label + IP : Port)
                    VStack(alignment: .leading, spacing: 8) {
                        HStack {
                            fieldLabel("登录用户与网络入口（无需手敲 @ 或冒号）", required: true)
                            Spacer()
                            Button("+ 添加备用入口") {
                                let labels = store.rememberedEndpointLabels
                                let nextLabel = labels[endpoints.count % max(1, labels.count)]
                                endpoints.append(EndpointDraft(label: nextLabel, address: "", port: "22"))
                            }
                            .buttonStyle(.plain)
                            .font(.system(size: 12, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                        }

                        HStack(alignment: .top, spacing: 8) {
                            VStack(alignment: .leading, spacing: 5) {
                                Text("SSH 用户名")
                                    .font(.system(size: 11))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                                TextField("root", text: $username)
                                    .porticoInputField()
                                    .font(PorticoTheme.monoSmall)
                            }
                            .frame(width: 116)

                            Text("@")
                                .font(.system(size: 13, weight: .medium, design: .monospaced))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .padding(.top, 27)

                            VStack(alignment: .leading, spacing: 5) {
                                HStack(spacing: 6) {
                                    Text("入口标签")
                                        .frame(width: 72, alignment: .leading)
                                    Text("IP 或域名")
                                        .frame(maxWidth: .infinity, alignment: .leading)
                                    Text("端口")
                                        .frame(width: 58, alignment: .center)
                                    if endpoints.count > 1 {
                                        Spacer().frame(width: 30)
                                    }
                                }
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textTertiary)

                                VStack(spacing: 8) {
                                    ForEach($endpoints) { $ep in
                                        HStack(spacing: 5) {
                                            TextField("LAN", text: $ep.label)
                                                .porticoInputField()
                                                .frame(width: 72)
                                                .onTapGesture {
                                                    activeEndpointId = ep.id
                                                }
                                                .onChange(of: ep.label) { _, _ in
                                                    activeEndpointId = ep.id
                                                }
                                                .onSubmit {
                                                    store.rememberEndpointLabels([ep.label])
                                                }

                                            TextField("192.168.x.x 或域名", text: $ep.address)
                                                .porticoInputField()
                                                .font(PorticoTheme.monoSmall)
                                                .onChange(of: ep.address) { _, _ in
                                                    if testState != .idle { testState = .idle }
                                                }

                                            Text(":")
                                                .font(.system(size: 13, weight: .medium, design: .monospaced))
                                                .foregroundStyle(PorticoTheme.textTertiary)

                                            TextField("22", text: $ep.port)
                                                .multilineTextAlignment(.center)
                                                .porticoInputField()
                                                .font(PorticoTheme.monoSmall)
                                                .frame(width: 58)
                                                .onChange(of: ep.port) { _, _ in
                                                    if testState != .idle { testState = .idle }
                                                }

                                            if endpoints.count > 1 {
                                                Button {
                                                    endpoints.removeAll { $0.id == ep.id }
                                                } label: {
                                                    Image(systemName: "minus")
                                                        .font(.system(size: 11, weight: .semibold))
                                                        .foregroundStyle(PorticoTheme.textSecondary)
                                                        .frame(width: 30, height: 34)
                                                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                                                        .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1))
                                                }
                                                .buttonStyle(.plain)
                                            }
                                        }
                                    }

                                    // Remembered network label quick chips (applies to active or last endpoint row)
                                    ScrollView(.horizontal, showsIndicators: false) {
                                        let targetIndex = endpoints.firstIndex(where: { $0.id == activeEndpointId }) ?? max(0, endpoints.count - 1)
                                        let currentLabel = endpoints.indices.contains(targetIndex)
                                            ? endpoints[targetIndex].label.trimmingCharacters(in: .whitespacesAndNewlines)
                                            : ""
                                        HStack(spacing: 5) {
                                            Text("常用网络")
                                                .font(.system(size: 10.5))
                                                .foregroundStyle(PorticoTheme.textTertiary)
                                            ForEach(store.rememberedEndpointLabels, id: \.self) { lbl in
                                                let active = !currentLabel.isEmpty
                                                    && currentLabel.caseInsensitiveCompare(lbl) == .orderedSame
                                                Button(lbl) {
                                                    if endpoints.indices.contains(targetIndex) {
                                                        endpoints[targetIndex].label = lbl
                                                    }
                                                }
                                                .buttonStyle(.plain)
                                                .font(.system(size: 10.5))
                                                .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                                .padding(.horizontal, 7)
                                                .padding(.vertical, 2.5)
                                                .background(active ? PorticoTheme.navActive : PorticoTheme.subBg, in: Capsule())
                                                .contextMenu {
                                                    if !AppStore.defaultEndpointLabels.contains(lbl) {
                                                        Button("移除常用网络「\(lbl)」", role: .destructive) {
                                                            store.removeCustomEndpointLabel(lbl)
                                                        }
                                                    }
                                                }
                                            }
                                            if !currentLabel.isEmpty
                                                && !store.rememberedEndpointLabels.contains(where: { $0.caseInsensitiveCompare(currentLabel) == .orderedSame })
                                            {
                                                Button("+ 记住「\(currentLabel)」") {
                                                    store.rememberEndpointLabels([currentLabel])
                                                }
                                                .buttonStyle(.plain)
                                                .font(.system(size: 10.5, weight: .medium))
                                                .foregroundStyle(PorticoTheme.healthy)
                                                .padding(.horizontal, 7)
                                                .padding(.vertical, 2.5)
                                                .background(PorticoTheme.healthy.opacity(0.14), in: Capsule())
                                            }
                                        }
                                    }
                                    .padding(.top, 2)
                                }
                            }
                        }
                    }

                    // Row 3: Authentication Segmented Control
                    VStack(alignment: .leading, spacing: 8) {
                        fieldLabel("认证方式")

                        HStack(spacing: 4) {
                            ForEach(AuthMode.allCases) { mode in
                                let selected = authMode == mode
                                Button(mode.rawValue) {
                                    authMode = mode
                                }
                                .buttonStyle(.plain)
                                .font(.system(size: 12, weight: .medium))
                                .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 7)
                                .background(selected ? PorticoTheme.cardBg : Color.clear, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                            }
                        }
                        .padding(4)
                        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))

                        switch authMode {
                        case .agent:
                            Text("保存后按顺序自动尝试：Portico 密钥库 → 本机 ~/.ssh 密钥与系统 Agent → 1Password 授权；若都未匹配则直接引导输入密码或一键接管免密。")
                                .font(.system(size: 11.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .fixedSize(horizontal: false, vertical: true)
                                .padding(.horizontal, 2)

                        case .vaultSecret:
                            if store.vaultSecrets.isEmpty {
                                Text("当前密钥库暂无托管凭证，请先在左侧「密钥」页导入或使用密码登录。")
                                    .font(.system(size: 11.5))
                                    .foregroundStyle(PorticoTheme.warn)
                            } else {
                                Picker("选择托管凭证", selection: $selectedSecretId) {
                                    ForEach(store.vaultSecrets) { secret in
                                        Text("\(secret.name)（\(secret.kind == "ssh_private_key" ? "SSH 密钥" : "登录密码")）")
                                            .tag(secret.id)
                                    }
                                }
                                .labelsHidden()
                                .pickerStyle(.menu)
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .frame(height: 34)
                                .padding(.horizontal, 8)
                                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                                .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                            }

                        case .keyFile:
                            HStack(spacing: 8) {
                                TextField("本地私钥路径（如 ~/.ssh/id_ed25519）", text: $identityFile)
                                    .porticoInputField()
                                    .font(PorticoTheme.monoSmall)
                                Button("选择文件") { chooseKeyFile() }
                                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            }

                        case .password:
                            VStack(alignment: .leading, spacing: 10) {
                                HStack(spacing: 8) {
                                    Group {
                                        if showPassword {
                                            TextField("SSH 登录密码（可选，留空连接时输入）", text: $password)
                                        } else {
                                            SecureField("SSH 登录密码（可选，留空连接时输入）", text: $password)
                                        }
                                    }
                                    .porticoInputField()

                                    Button {
                                        showPassword.toggle()
                                    } label: {
                                        Image(systemName: showPassword ? "eye.slash" : "eye")
                                            .font(.system(size: 12.5))
                                            .foregroundStyle(PorticoTheme.textSecondary)
                                            .frame(width: 34, height: 34)
                                            .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                                            .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1))
                                    }
                                    .buttonStyle(.plain)
                                    .help(showPassword ? "隐藏密码" : "显示密码")
                                }

                                Toggle(isOn: $autoEnrollKey) {
                                    Text("保存后自动生成并部署专属 Ed25519 免密密钥")
                                        .font(.system(size: 12, weight: .medium))
                                        .foregroundStyle(PorticoTheme.textPrimary)
                                }
                                .toggleStyle(.checkbox)

                                Text(
                                    autoEnrollKey
                                        ? "推荐默认开启：将向远端 ~/.ssh/authorized_keys 追加 Portico 专属 Ed25519 公钥并验证免密登录（绝不关闭原密码）。"
                                        : "已关闭自动建钥：仅将密码加密保存在本地密钥库，不修改远端服务器配置（连上后仍可随时一键升级）。"
                                )
                                .font(.system(size: 11.5))
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .fixedSize(horizontal: false, vertical: true)
                            }
                            .padding(12)
                            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))
                        }
                    }

                    // Row 4: Working Dir + ProxyJump
                    HStack(alignment: .top, spacing: 12) {
                        VStack(alignment: .leading, spacing: 6) {
                            fieldLabel("默认工作目录（可选）")
                            TextField("/opt/workspace", text: $workDir)
                                .porticoInputField()
                                .font(PorticoTheme.monoSmall)
                        }
                        .frame(maxWidth: .infinity)

                        VStack(alignment: .leading, spacing: 6) {
                            fieldLabel("跳板机 ProxyJump（可选）")
                            TextField("bastion@jump:22", text: $proxyJump)
                                .porticoInputField()
                                .font(PorticoTheme.monoSmall)
                        }
                        .frame(maxWidth: .infinity)
                    }

                    // Row 5: Real-Time Telemetry Probe Switch
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text("自动探测实时状态")
                                .font(.system(size: 12.5, weight: .medium))
                                .foregroundStyle(PorticoTheme.textPrimary)
                            Text("关闭后不自动采样 CPU / 内存 / 磁盘，主机仍保留在列表中（适合低打扰或仅作跳板机）")
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        }
                        Spacer()
                        Toggle("", isOn: $showInStatus)
                            .labelsHidden()
                            .toggleStyle(.switch)
                            .controlSize(.small)
                    }
                    .padding(.horizontal, 14)
                    .padding(.vertical, 10)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))

                    // Row 6: Optional Collapsible Device Profile (Add mode)
                    if !isEditing {
                        VStack(spacing: 0) {
                            Button {
                                withAnimation(.easeOut(duration: 0.16)) {
                                    showProfileSection.toggle()
                                }
                            } label: {
                                HStack {
                                    Text("设备画像（可选 · 硬件形态、用途与 AI 安全禁忌）")
                                        .font(.system(size: 12, weight: .medium))
                                        .foregroundStyle(PorticoTheme.textPrimary)
                                    Spacer()
                                    Text(showProfileSection ? "收起 ▴" : "展开 ▾")
                                        .font(PorticoTheme.monoSmall)
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                }
                                .padding(.horizontal, 14)
                                .padding(.vertical, 10)
                                .background(PorticoTheme.subBg)
                                .contentShape(Rectangle())
                            }
                            .buttonStyle(.plain)

                            if showProfileSection {
                                Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                                VStack(alignment: .leading, spacing: 12) {
                                    VStack(alignment: .leading, spacing: 6) {
                                        HStack {
                                            Text("硬件形态")
                                                .font(.system(size: 12))
                                                .foregroundStyle(PorticoTheme.textSecondary)
                                            Spacer()
                                            HStack(spacing: 5) {
                                                ForEach(hardwarePresets, id: \.self) { preset in
                                                    Button(preset) { hardware = preset }
                                                        .buttonStyle(.plain)
                                                        .font(.system(size: 10.5))
                                                        .foregroundStyle(PorticoTheme.textSecondary)
                                                        .padding(.horizontal, 7)
                                                        .padding(.vertical, 3)
                                                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
                                                }
                                            }
                                        }
                                        TextField("如 RTX 5090 / Jetson Nano 4GB", text: $hardware)
                                            .porticoInputField()
                                    }

                                    VStack(alignment: .leading, spacing: 6) {
                                        Text("用途说明")
                                            .font(.system(size: 12))
                                            .foregroundStyle(PorticoTheme.textSecondary)
                                        TextField("如 模型训练、视觉抓取联调", text: $purpose)
                                            .porticoInputField()
                                    }

                                    VStack(alignment: .leading, spacing: 6) {
                                        Text("安全禁忌（AI 接入该设备时自动读取提醒）")
                                            .font(.system(size: 12))
                                            .foregroundStyle(PorticoTheme.textSecondary)
                                        TextField("如：未架起安全支架前严禁执行电机标定", text: $caution)
                                            .porticoInputField()
                                    }
                                }
                                .padding(14)
                            }
                        }
                        .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))
                    }
                }
                .padding(.horizontal, 22)
                .padding(.vertical, 18)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            // Footer with live Test Connection + Import / Save
            HStack(spacing: 10) {
                Button {
                    runConnectionTest()
                } label: {
                    HStack(spacing: 6) {
                        switch testState {
                        case .idle:
                            Image(systemName: "antenna.radiowaves.left.and.right").font(.system(size: 11))
                            Text("测试连接")
                        case .testing:
                            Text("探测中…")
                        case .success(let rtt, _):
                            Circle().fill(PorticoTheme.healthy).frame(width: 6, height: 6)
                            Text("可达 · \(String(rtt))ms")
                                .foregroundStyle(PorticoTheme.healthy)
                        case .failed(let msg):
                            Circle().fill(PorticoTheme.warn).frame(width: 6, height: 6)
                            Text(msg)
                                .foregroundStyle(PorticoTheme.warn)
                        }
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(firstValidEndpoint == nil || testState == .testing)
                .opacity((firstValidEndpoint == nil) ? 0.5 : 1)

                if !isEditing {
                    Button("导入 ~/.ssh/config") {
                        dismiss()
                        Task { await store.importDefaultSshConfig() }
                    }
                    .buttonStyle(.plain)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)
                }

                Spacer()

                HStack(spacing: 8) {
                    Button("取消") { dismiss() }
                        .buttonStyle(TahoeSecondaryButtonStyle())

                    Button(submitting ? "保存中..." : (isEditing ? "保存更改" : "添加主机")) {
                        submit()
                    }
                    .buttonStyle(TahoePrimaryButtonStyle())
                    .disabled(!canSubmit)
                    .opacity(canSubmit ? 1 : 0.45)
                }
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 13)
            .background(PorticoTheme.subBg)
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 590, height: isEditing ? 590 : (showProfileSection ? 680 : 600))
        .onAppear {
            autoEnrollKey = store.autoEnrollOnPassword
        }
    }

    // MARK: - Helpers
    private func fieldLabel(_ text: String, required: Bool = false) -> some View {
        HStack(spacing: 3) {
            Text(text)
                .font(.system(size: 12, weight: .medium))
                .foregroundStyle(PorticoTheme.textPrimary)
            if required {
                Text("*")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(PorticoTheme.warn)
            }
        }
    }

    private func chooseKeyFile() {
        let panel = NSOpenPanel()
        panel.title = "选择本地 SSH 私钥文件"
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        panel.showsHiddenFiles = true
        panel.directoryURL = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".ssh")
        if panel.runModal() == .OK, let url = panel.url {
            identityFile = url.path
        }
    }

    private func commitCustomGroup() {
        let trimmed = group.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        group = trimmed
        store.rememberGroup(trimmed)
    }

    private func commitTagDraft() {
        let parts = tagDraft
            .replacingOccurrences(of: "，", with: ",")
            .split(separator: ",")
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        for part in parts {
            addTag(part)
        }
        tagDraft = ""
    }

    private func addTag(_ raw: String) {
        let cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleaned.isEmpty else { return }
        if !tags.contains(where: { $0.caseInsensitiveCompare(cleaned) == .orderedSame }) {
            tags.append(cleaned)
        }
        store.rememberHostTags([cleaned])
    }

    private func submit() {
        commitTagDraft()
        commitCustomGroup()
        submitting = true
        let authDict: [String: Any]
        switch authMode {
        case .agent, .password:
            authDict = ["type": "agent_or_default"]
        case .vaultSecret:
            authDict = ["type": "vault_secret", "secret_id": selectedSecretId]
        case .keyFile:
            authDict = [
                "type": "external_key_file",
                "path": identityFile.trimmingCharacters(in: .whitespacesAndNewlines)
            ]
        }

        let pw = (authMode == .password && !password.isEmpty) ? password : nil
        let shouldAutoEnroll = (authMode == .password && !password.isEmpty && autoEnrollKey)

        Task {
            let ok: Bool
            if let existing = editingHost {
                ok = await store.updateHost(
                    host: existing,
                    name: name,
                    group: group,
                    tags: tags,
                    username: username,
                    endpoints: endpoints,
                    authDict: authDict,
                    proxyJump: proxyJump,
                    workDir: workDir,
                    hardware: hardware,
                    showInStatus: showInStatus,
                    password: pw,
                    autoEnrollKey: shouldAutoEnroll
                )
            } else {
                ok = await store.addHost(
                    name: name,
                    group: group,
                    tags: tags,
                    username: username,
                    endpoints: endpoints,
                    authDict: authDict,
                    proxyJump: proxyJump,
                    hardware: hardware,
                    purpose: purpose,
                    workDir: workDir,
                    caution: caution,
                    showInStatus: showInStatus,
                    enrollPassword: pw,
                    autoEnrollKey: shouldAutoEnroll
                )
            }
            submitting = false
            if ok { dismiss() }
        }
    }

    private func parseQuickSsh(_ raw: String) {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        let tokens = trimmed.split(whereSeparator: { $0.isWhitespace }).map(String.init)
        var parsedPort: String?
        var idx = 0
        while idx < tokens.count {
            let tok = tokens[idx]
            if tok == "-p", idx + 1 < tokens.count {
                parsedPort = tokens[idx + 1]
                idx += 2
                continue
            }
            if tok == "-i", idx + 1 < tokens.count {
                authMode = .keyFile
                identityFile = tokens[idx + 1]
                idx += 2
                continue
            }
            if tok.contains("@") && !tok.hasPrefix("-") {
                let parts = tok.split(separator: "@", maxSplits: 1).map(String.init)
                if parts.count == 2 {
                    username = parts[0]
                    if !endpoints.isEmpty {
                        endpoints[0].address = parts[1]
                    }
                    if name.trimmingCharacters(in: .whitespaces).isEmpty {
                        name = parts[1]
                    }
                }
            }
            idx += 1
        }
        if let port = parsedPort, !endpoints.isEmpty {
            endpoints[0].port = port
        }
    }

    private func runConnectionTest() {
        guard let target = firstValidEndpoint else { return }
        testState = .testing
        Task {
            let result = await Task.detached(priority: .userInitiated) {
                Self.probeTcpSsh(host: target.address, port: target.port, timeoutMs: 1800)
            }.value
            self.testState = result
        }
    }

    private nonisolated static func probeTcpSsh(host: String, port: UInt16, timeoutMs: Int32) -> ConnectionTestState {
        var hints = addrinfo()
        hints.ai_socktype = SOCK_STREAM
        hints.ai_family = AF_UNSPEC

        var resPtr: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(host, String(port), &hints, &resPtr) == 0, let first = resPtr else {
            return .failed("无法解析主机名")
        }
        defer { freeaddrinfo(first) }

        let start = CFAbsoluteTimeGetCurrent()
        var lastError = "连接超时"
        var curr: UnsafeMutablePointer<addrinfo>? = first

        while let info = curr {
            let fd = socket(info.pointee.ai_family, info.pointee.ai_socktype, info.pointee.ai_protocol)
            if fd < 0 {
                curr = info.pointee.ai_next
                continue
            }
            defer { close(fd) }

            let flags = fcntl(fd, F_GETFL, 0)
            _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)

            let rc = connect(fd, info.pointee.ai_addr, info.pointee.ai_addrlen)
            var connected = (rc == 0)
            if !connected && errno == EINPROGRESS {
                var pfd = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
                if poll(&pfd, 1, timeoutMs) > 0 {
                    var soErr: Int32 = 0
                    var len = socklen_t(MemoryLayout<Int32>.size)
                    getsockopt(fd, SOL_SOCKET, SO_ERROR, &soErr, &len)
                    if soErr == 0 {
                        connected = true
                    } else if soErr == ECONNREFUSED {
                        lastError = "端口拒绝连接"
                    } else {
                        lastError = "无法连接主机"
                    }
                } else {
                    lastError = "连接超时"
                }
            } else if !connected {
                lastError = (errno == ECONNREFUSED) ? "端口拒绝连接" : "网络不可达"
            }

            if connected {
                let rttMs = max(1, Int((CFAbsoluteTimeGetCurrent() - start) * 1000))
                var readPfd = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
                var banner: String?
                if poll(&readPfd, 1, 600) > 0 {
                    var buf = [UInt8](repeating: 0, count: 128)
                    let n = recv(fd, &buf, buf.count, 0)
                    if n > 0 {
                        let text = String(decoding: buf[0..<n], as: UTF8.self)
                        banner = text.components(separatedBy: .newlines).first?.trimmingCharacters(in: .whitespacesAndNewlines)
                    }
                }
                return .success(rttMs: rttMs, banner: banner)
            }

            curr = info.pointee.ai_next
        }
        return .failed(lastError)
    }
}
