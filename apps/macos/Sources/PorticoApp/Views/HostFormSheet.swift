import AppKit
import SwiftUI

/// Clean Apple-HIG Add / Edit Host sheet with progressive disclosure:
/// - Core connection card surfaces Name, Username, and all Network Endpoints as a single source of truth
/// - Optional Group & Tags and Advanced / Device Profile stay neatly collapsed
/// - Supports 1-click clipboard `ssh user@host -p 22` parsing and concurrent multi-endpoint TCP+SSH test
struct HostFormSheet: View {
    @ObservedObject var store: AppStore
    let editingHost: Host?
    @Environment(\.dismiss) private var dismiss

    enum AuthMode: String, CaseIterable, Identifiable {
        case agent = "自动匹配"
        case vaultSecret = "密钥库"
        case keyFile = "本地私钥"
        case password = "密码登录"
        var id: String { rawValue }
    }

    private let hardwarePresets = ["Jetson Orin", "树莓派", "GPU 工作站", "路由器"]

    @State private var name: String
    @State private var group: String
    @State private var tags: [String]
    @State private var tagDraft = ""
    @State private var username: String
    @State private var endpoints: [EndpointDraft]
    @State private var authMode: AuthMode
    @State private var selectedSecretId: String
    @State private var identityFile: String
    @State private var password = ""
    @State private var showPassword = false
    @State private var autoEnrollKey: Bool
    @State private var workDir: String
    @State private var proxyJump: String
    @State private var showInStatus: Bool
    @State private var hardware: String
    @State private var purpose: String
    @State private var caution: String

    @State private var showOrganizationSection: Bool
    @State private var showAdvancedSection: Bool
    @State private var transportDraft: HostSecurityPolicyDraft
    @State private var transportValidationError: String?
    @State private var testState: HostConnectionTestState = .idle
    @State private var submitting = false

    init(store: AppStore, editingHost: Host? = nil) {
        self.store = store
        self.editingHost = editingHost

        if let h = editingHost {
            _name = State(initialValue: h.name)
            _group = State(initialValue: h.displayGroup ?? "")
            let cleanTags = h.tags.filter { $0.lowercased() != "ssh-config" }
            _tags = State(initialValue: cleanTags)
            _username = State(initialValue: h.username)
            _autoEnrollKey = State(initialValue: true)
            let drafts = h.endpoints.isEmpty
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
            _endpoints = State(initialValue: drafts)
            _workDir = State(initialValue: h.profile.work_dir ?? "")
            _proxyJump = State(initialValue: h.proxy_jump ?? "")
            _showInStatus = State(initialValue: h.probe_policy.mode != "off")
            _hardware = State(initialValue: h.profile.hardware ?? "")
            _purpose = State(initialValue: h.profile.purpose ?? "")
            _caution = State(initialValue: h.profile.cautions.first ?? "")
            _showOrganizationSection = State(initialValue: !cleanTags.isEmpty)
            let initialTransport = HostSecurityPolicyDraft(from: store.hostSecurityMetadata(for: h.id))
            _transportDraft = State(initialValue: initialTransport)
            _showAdvancedSection = State(initialValue: initialTransport.isBastionMode)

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
            _group = State(initialValue: "")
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
            _showOrganizationSection = State(initialValue: false)
            _transportDraft = State(initialValue: HostSecurityPolicyDraft(from: HostSecurityMetadata(id: "")))
            _showAdvancedSection = State(initialValue: false)
        }
    }

    private var isEditing: Bool { editingHost != nil }

    private var validProbeTargets: [HostProbeTarget] {
        EndpointDraftHelper.validTargets(from: endpoints)
    }

    private var canSubmit: Bool {
        guard !submitting else { return false }
        guard !name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return false }
        guard !validProbeTargets.isEmpty else { return false }
        if authMode == .vaultSecret && selectedSecretId.isEmpty { return false }
        if authMode == .keyFile && identityFile.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return false }
        return true
    }

    private var organizationSummary: String {
        var parts: [String] = []
        let g = group.trimmingCharacters(in: .whitespacesAndNewlines)
        if !g.isEmpty { parts.append(g) }
        if !tags.isEmpty { parts.append("\(tags.count) 标签") }
        return parts.isEmpty ? "默认分组" : parts.joined(separator: " · ")
    }

    private var computedHeight: CGFloat {
        var h: CGFloat
        switch authMode {
        case .password:
            h = 560
        case .keyFile, .vaultSecret:
            h = 508
        case .agent:
            h = 486
        }
        h += CGFloat(max(0, endpoints.count - 1)) * 40
        if showOrganizationSection { h += 148 }
        if showAdvancedSection {
            h += (isEditing && transportDraft.isBastionMode) ? 310 : 196
        }
        return min(740, h)
    }

    var body: some View {
        VStack(spacing: 0) {
            headerBar
            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    connectionSection
                    authSection
                    organizationDisclosure
                    advancedDisclosure
                }
                .padding(.horizontal, 22)
                .padding(.vertical, 16)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)
            footerBar
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 540, height: computedHeight)
        .accessibilityIdentifier("portico-sheet-host-form")
        .animation(.easeOut(duration: 0.18), value: endpoints.count)
        .animation(.easeOut(duration: 0.18), value: showOrganizationSection)
        .animation(.easeOut(duration: 0.18), value: showAdvancedSection)
        .animation(.easeOut(duration: 0.18), value: transportDraft.isBastionMode)
        .onAppear {
            autoEnrollKey = store.autoEnrollOnPassword
        }
        .task(id: editingHost?.id) {
            guard let h = editingHost else { return }
            await store.refreshHostSecurityMetadata()
            let refreshed = store.hostSecurityMetadata(for: h.id)
            if !transportDraft.hasTransportChanges(comparedTo: refreshed) {
                transportDraft = HostSecurityPolicyDraft(from: refreshed)
                if transportDraft.isBastionMode { showAdvancedSection = true }
            }
        }
    }

    // MARK: - Header
    private var headerBar: some View {
        HStack(alignment: .center, spacing: 10) {
            VStack(alignment: .leading, spacing: 2) {
                Text(isEditing ? "编辑主机 · \(editingHost?.name ?? "")" : "添加主机")
                    .font(.system(size: 15.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Text(isEditing ? "修改连接信息或认证方式，保存后自动重连测速" : "填写名称与 SSH 地址即可直连")
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
            }
            Spacer()
            if !isEditing {
                Button {
                    if let clip = NSPasteboard.general.string(forType: .string),
                       let firstId = endpoints.first?.id,
                       applyQuickSsh(clip, toEndpointId: firstId)
                    {
                        store.showToast("已解析剪贴板 SSH 命令")
                    } else {
                        store.showToast("剪贴板中未检测到有效的 SSH 地址")
                    }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "doc.on.clipboard").font(.system(size: 10.5))
                        Text("粘贴 SSH 命令")
                    }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .help("自动解析剪贴板中的 ssh user@ip -p 22")
            }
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
        .padding(.vertical, 14)
    }

    // MARK: - Core Connection Section
    private var connectionSection: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .top, spacing: 10) {
                VStack(alignment: .leading, spacing: 5) {
                    fieldLabel("主机名称", required: true)
                    TextField("如 5090 工作站、公司 MT6000", text: $name)
                        .porticoInputField()
                }

                VStack(alignment: .leading, spacing: 5) {
                    fieldLabel("用户名", required: true)
                    TextField("root", text: $username)
                        .porticoInputField()
                        .font(PorticoTheme.monoSmall)
                }
                .frame(width: 144)
            }

            VStack(alignment: .leading, spacing: 6) {
                HStack(alignment: .center, spacing: 8) {
                    fieldLabel("SSH 连接地址", required: true)
                    if endpoints.count > 1 {
                        Text("\(endpoints.count) 个入口 · 按顺序自动选路")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                    Spacer()
                    Button("+ 添加备用入口") {
                        let nextLabel = EndpointDraftHelper.nextLabel(
                            existing: endpoints,
                            remembered: store.rememberedEndpointLabels
                        )
                        endpoints.append(EndpointDraft(label: nextLabel, address: "", port: "22"))
                        if testState != .idle { testState = .idle }
                    }
                    .buttonStyle(.plain)
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.gpuRingFill)
                }

                VStack(spacing: 6) {
                    ForEach($endpoints) { $ep in
                        let idx = endpoints.firstIndex(where: { $0.id == ep.id }) ?? 0
                        endpointRow(endpoint: $ep, index: idx)
                    }
                }
            }
        }
        .padding(14)
        .background(PorticoTheme.subBg.opacity(0.65), in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))
    }

    private func endpointRow(endpoint: Binding<EndpointDraft>, index: Int) -> some View {
        let epId = endpoint.wrappedValue.id
        let isLocked = endpoint.wrappedValue.locked
        let isMultiple = endpoints.count > 1

        return HStack(spacing: 6) {
            TextField("LAN", text: endpoint.label)
                .porticoInputField()
                .frame(width: 78)
                .onSubmit { store.rememberEndpointLabels([endpoint.wrappedValue.label]) }

            TextField(
                index == 0 ? "192.168.x.x 或域名（可粘贴 ssh 命令）" : "备用 IP 或域名（如 Tailscale / 公网）",
                text: endpoint.address
            )
            .porticoInputField()
            .font(PorticoTheme.monoSmall)
            .onChange(of: endpoint.wrappedValue.address) { _, newValue in
                if testState != .idle { testState = .idle }
                if QuickSshCommandParser.shouldAutoParseOnEdit(newValue) {
                    _ = applyQuickSsh(newValue, toEndpointId: epId)
                }
            }

            Text(":")
                .font(.system(size: 13, weight: .medium, design: .monospaced))
                .foregroundStyle(PorticoTheme.textTertiary)

            TextField("22", text: endpoint.port)
                .multilineTextAlignment(.center)
                .porticoInputField()
                .font(PorticoTheme.monoSmall)
                .frame(width: 54)
                .onChange(of: endpoint.wrappedValue.port) { _, _ in
                    if testState != .idle { testState = .idle }
                }

            if isLocked {
                Image(systemName: "lock.fill")
                    .font(.system(size: 10))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .help("该入口当前在主机详情页已锁定")
            }

            if isMultiple {
                if index == 0 {
                    Text("主")
                        .font(.system(size: 10.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 26, height: 32)
                        .background(PorticoTheme.navActive.opacity(0.65), in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                        .help("默认优先连接的主入口")
                } else {
                    Button {
                        if EndpointDraftHelper.moveUp(id: epId, in: &endpoints), testState != .idle {
                            testState = .idle
                        }
                    } label: {
                        Image(systemName: "arrow.up")
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .frame(width: 26, height: 32)
                            .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1))
                    }
                    .buttonStyle(.plain)
                    .help("上移以提高选路优先级")
                }

                Button {
                    endpoints.removeAll { $0.id == epId }
                    if testState != .idle { testState = .idle }
                } label: {
                    Image(systemName: "minus")
                        .font(.system(size: 10.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 26, height: 32)
                        .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous).strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1))
                }
                .buttonStyle(.plain)
                .help("移除此入口")
            }
        }
    }

    // MARK: - Auth Section
    private var authSection: some View {
        VStack(alignment: .leading, spacing: 8) {
            fieldLabel("认证方式")

            HStack(spacing: 4) {
                ForEach(AuthMode.allCases) { mode in
                    let selected = authMode == mode
                    Button {
                        authMode = mode
                    } label: {
                        Text(mode.rawValue)
                            .font(.system(size: 12, weight: selected ? .semibold : .regular))
                            .foregroundStyle(selected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                            .frame(maxWidth: .infinity)
                            .frame(height: 28)
                            .background(selected ? PorticoTheme.cardBg : Color.clear, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                            .contentShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
                    }
                    .buttonStyle(.plain)
                    .focusEffectDisabled()
                }
            }
            .padding(3)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 9, style: .continuous))

            switch authMode {
            case .agent:
                Text("自动按序尝试密钥库、~/.ssh 与 1Password；未命中时连接会引导输入密码或一键免密。")
                    .font(.system(size: 11))
                    .foregroundStyle(PorticoTheme.textTertiary)

            case .vaultSecret:
                if store.vaultSecrets.isEmpty {
                    Text("密钥库暂无凭证，请先在左侧「密钥」页导入，或改用「密码登录」。")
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
                    .frame(height: 32)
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
                VStack(alignment: .leading, spacing: 8) {
                    HStack(spacing: 8) {
                        Group {
                            if showPassword {
                                TextField("SSH 登录密码（可留空，首次连接再填）", text: $password)
                            } else {
                                SecureField("SSH 登录密码（可留空，首次连接再填）", text: $password)
                            }
                        }
                        .porticoInputField()

                        Button {
                            showPassword.toggle()
                        } label: {
                            Image(systemName: showPassword ? "eye.slash" : "eye")
                                .font(.system(size: 12))
                                .foregroundStyle(PorticoTheme.textSecondary)
                                .frame(width: 32, height: 32)
                                .background(PorticoTheme.secondaryBtnBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                                .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.secondaryBtnBorder, lineWidth: 1))
                        }
                        .buttonStyle(.plain)
                    }

                    Toggle("保存后自动部署专属 Ed25519 免密密钥（不关闭原密码）", isOn: $autoEnrollKey)
                        .toggleStyle(.checkbox)
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
                .padding(10)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            }
        }
    }

    // MARK: - Collapsible Group & Tags Section
    private var organizationDisclosure: some View {
        collapsibleCard(
            title: "分组与标签",
            summary: organizationSummary,
            isExpanded: $showOrganizationSection
        ) {
            VStack(alignment: .leading, spacing: 12) {
                // Group
                VStack(alignment: .leading, spacing: 6) {
                    Text("分组")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    HStack(spacing: 6) {
                        TextField("输入或选择分组（可选）", text: $group)
                            .porticoInputField()
                            .frame(width: 170)
                            .onSubmit { commitCustomGroup() }

                        ScrollView(.horizontal, showsIndicators: false) {
                            HStack(spacing: 5) {
                                ForEach(store.rememberedGroupPresets, id: \.self) { preset in
                                    let active = group.trimmingCharacters(in: .whitespacesAndNewlines)
                                        .caseInsensitiveCompare(preset) == .orderedSame
                                    Button(preset) { group = active ? "" : preset }
                                        .buttonStyle(.plain)
                                        .font(.system(size: 11))
                                        .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                                        .padding(.horizontal, 8)
                                        .padding(.vertical, 3.5)
                                        .background(active ? PorticoTheme.navActive : PorticoTheme.subBg, in: Capsule())
                                }
                            }
                        }
                    }
                }

                // Tags
                VStack(alignment: .leading, spacing: 6) {
                    Text("标签（回车生成）")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    HStack(spacing: 6) {
                        TextField("如 GPU、公司、生产…", text: $tagDraft)
                            .porticoInputField()
                            .onSubmit { commitTagDraft() }
                            .onChange(of: tagDraft) { _, newValue in
                                if newValue.contains(",") || newValue.contains("，") { commitTagDraft() }
                            }
                        Button("添加") { commitTagDraft() }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                            .disabled(tagDraft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                    if !tags.isEmpty {
                        ScrollView(.horizontal, showsIndicators: false) {
                            HStack(spacing: 5) {
                                ForEach(tags, id: \.self) { tag in
                                    HStack(spacing: 4) {
                                        Text("#\(tag)").font(.system(size: 11))
                                        Button { tags.removeAll { $0 == tag } } label: {
                                            Image(systemName: "xmark").font(.system(size: 8.5, weight: .bold))
                                        }
                                        .buttonStyle(.plain)
                                    }
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .padding(.horizontal, 8)
                                    .padding(.vertical, 3)
                                    .background(PorticoTheme.navActive, in: Capsule())
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    // MARK: - Collapsible Advanced & Device Profile Section
    private var advancedSummary: String {
        if isEditing {
            return transportDraft.isBastionMode ? "工作目录 · 跳板机 · 堡垒机菜单" : "工作目录 · 跳板机 · 连接方式"
        }
        return "工作目录 · 跳板机 · AI 上下文"
    }

    private var advancedDisclosure: some View {
        collapsibleCard(
            title: isEditing ? "高级连接选项" : "高级选项与设备画像",
            summary: advancedSummary,
            isExpanded: $showAdvancedSection
        ) {
            VStack(alignment: .leading, spacing: 10) {
                HStack(spacing: 10) {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("默认工作目录").font(.system(size: 11.5)).foregroundStyle(PorticoTheme.textSecondary)
                        TextField("/opt/workspace", text: $workDir)
                            .porticoInputField()
                            .font(PorticoTheme.monoSmall)
                    }
                    VStack(alignment: .leading, spacing: 4) {
                        Text("跳板机 ProxyJump").font(.system(size: 11.5)).foregroundStyle(PorticoTheme.textSecondary)
                        TextField("bastion@jump:22", text: $proxyJump)
                            .porticoInputField()
                            .font(PorticoTheme.monoSmall)
                    }
                }

                Toggle("自动探测实时状态（CPU / 内存 / 磁盘 / GPU）", isOn: $showInStatus)
                    .toggleStyle(.switch)
                    .controlSize(.small)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textPrimary)

                if isEditing {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                    HostBastionStepsEditor(draft: $transportDraft, validationError: $transportValidationError)
                    if let err = transportValidationError, !err.isEmpty {
                        HStack(alignment: .top, spacing: 6) {
                            Image(systemName: "xmark.octagon.fill")
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.danger)
                                .padding(.top, 1)
                            Text(err)
                                .font(.system(size: 11))
                                .foregroundStyle(PorticoTheme.danger)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                        .padding(8)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                    }
                } else {
                    Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                    HStack(spacing: 10) {
                        VStack(alignment: .leading, spacing: 4) {
                            HStack {
                                Text("硬件形态").font(.system(size: 11.5)).foregroundStyle(PorticoTheme.textSecondary)
                                Spacer()
                                ForEach(hardwarePresets, id: \.self) { p in
                                    Button(p) { hardware = p }
                                        .buttonStyle(.plain)
                                        .font(.system(size: 10))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                }
                            }
                            TextField("如 RTX 5090 / MT6000 路由器", text: $hardware).porticoInputField()
                        }
                    }
                    TextField("用途说明（如 模型训练、公司主路由）", text: $purpose).porticoInputField()
                    TextField("AI 安全禁忌（AI 操作此设备时自动提醒）", text: $caution).porticoInputField()
                }
            }
        }
    }

    // MARK: - Footer
    private var footerBar: some View {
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
                    case .success(let summary, _):
                        Circle().fill(PorticoTheme.healthy).frame(width: 6, height: 6)
                        Text(summary).foregroundStyle(PorticoTheme.healthy).lineLimit(1)
                    case .failed(let summary, _):
                        Circle().fill(PorticoTheme.warn).frame(width: 6, height: 6)
                        Text(summary).foregroundStyle(PorticoTheme.warn).lineLimit(1)
                    }
                }
            }
            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            .disabled(validProbeTargets.isEmpty || testState == .testing)
            .opacity(validProbeTargets.isEmpty ? 0.5 : 1)
            .help(testHelpText)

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
                    .accessibilityIdentifier("portico-host-form-cancel")

                Button(submitting ? "保存中..." : (isEditing ? "保存更改" : "添加主机")) {
                    submit()
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .accessibilityIdentifier("portico-host-form-save")
                .disabled(!canSubmit)
                .opacity(canSubmit ? 1 : 0.45)
            }
        }
        .padding(.horizontal, 22)
        .padding(.vertical, 12)
        .background(PorticoTheme.subBg)
    }

    // MARK: - Shared UI & Helpers
    private func collapsibleCard<Content: View>(
        title: String,
        summary: String,
        isExpanded: Binding<Bool>,
        @ViewBuilder content: () -> Content
    ) -> some View {
        VStack(spacing: 0) {
            Button {
                withAnimation(.easeOut(duration: 0.16)) {
                    isExpanded.wrappedValue.toggle()
                }
            } label: {
                HStack(spacing: 8) {
                    Image(systemName: isExpanded.wrappedValue ? "chevron.down" : "chevron.right")
                        .font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .frame(width: 12)
                    Text(title)
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Spacer()
                    Text(summary)
                        .font(.system(size: 11))
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 9)
                .background(PorticoTheme.subBg.opacity(0.75))
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)

            if isExpanded.wrappedValue {
                Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                content()
                    .padding(12)
            }
        }
        .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))
    }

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
            if !tags.contains(where: { $0.caseInsensitiveCompare(part) == .orderedSame }) {
                tags.append(part)
            }
            store.rememberHostTags([part])
        }
        tagDraft = ""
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
            authDict = ["type": "external_key_file", "path": identityFile.trimmingCharacters(in: .whitespacesAndNewlines)]
        }

        let pw = (authMode == .password && !password.isEmpty) ? password : nil
        let shouldAutoEnroll = (authMode == .password && !password.isEmpty && autoEnrollKey)
        transportValidationError = nil

        var pendingTransportMode: TransportMode?
        if let existing = editingHost {
            let currentMeta = store.hostSecurityMetadata(for: existing.id)
            if transportDraft.hasTransportChanges(comparedTo: currentMeta) {
                let nextMode = transportDraft.toTransportMode()
                if case .bastionShell(let steps, _) = nextMode,
                   case .failure(let err) = HostSecurityPolicyValidator.validateBastionSteps(steps)
                {
                    transportValidationError = err.localizedDescription
                    showAdvancedSection = true
                    submitting = false
                    return
                }
                pendingTransportMode = nextMode
            }
        }

        Task {
            var ok: Bool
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
                if ok, let nextMode = pendingTransportMode {
                    do {
                        _ = try await store.updateHostTransportMode(host: existing.id, transportMode: nextMode)
                    } catch {
                        transportValidationError = error.localizedDescription
                        showAdvancedSection = true
                        ok = false
                    }
                }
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

    private var testHelpText: String {
        switch testState {
        case .success(_, let detail), .failed(_, let detail):
            return detail ?? "测试已填写的 SSH 网络入口"
        case .idle, .testing:
            return validProbeTargets.count > 1
                ? "并发测试全部 \(validProbeTargets.count) 个网络入口的 TCP 与 SSH 连通性"
                : "测试当前 SSH 地址的 TCP 与 SSH 连通性"
        }
    }

    @discardableResult
    private func applyQuickSsh(_ raw: String, toEndpointId endpointId: UUID) -> Bool {
        guard let parsed = QuickSshCommandParser.parse(raw) else { return false }
        if let user = parsed.username {
            username = user
        }
        if let keyFile = parsed.identityFile {
            authMode = .keyFile
            identityFile = keyFile
        }
        if let idx = endpoints.firstIndex(where: { $0.id == endpointId }) {
            if let address = parsed.address {
                endpoints[idx].address = address
            }
            if let port = parsed.port {
                endpoints[idx].port = port
            }
        }
        if let suggested = parsed.suggestedName,
           name.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        {
            name = suggested
        }
        return true
    }

    private func runConnectionTest() {
        let targets = validProbeTargets
        guard !targets.isEmpty else { return }
        testState = .testing
        Task {
            let outcomes = await HostEndpointProbe.probeAll(targets, timeoutMs: 1800)
            self.testState = HostEndpointProbe.summarize(outcomes)
        }
    }
}
