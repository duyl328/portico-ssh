import AppKit
import SwiftUI
import UniformTypeIdentifiers

// MARK: - 1Password SSH Key Discovery & Zero-Disk Migration Sheet
struct OnePasswordImportSheet: View {
    @ObservedObject var store: AppStore
    var autoScanOnAppear: Bool = true
    @Environment(\.dismiss) private var dismiss

    @State private var loading = false
    @State private var importing = false
    @State private var items: [OnePasswordSshItem] = []
    @State private var selectedIds: Set<String> = []
    @State private var scanError: String?
    @State private var hasScanned = false
    @State private var showInstallCommandPage = false
    @State private var installCommand = "brew install --cask 1password-cli"
    @StateObject private var shellRunner = InlineShellRunner()

    var body: some View {
        VStack(spacing: 0) {
            // Header
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("从 1Password 识别并导入 SSH 密钥")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("直接通过官方 1Password CLI 读入内存并加密写入 Portico Vault，全程零明文落盘")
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

            // Body
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    if store.vaultStatus?.unlocked != true {
                        HStack(spacing: 10) {
                            Image(systemName: "lock")
                                .foregroundStyle(PorticoTheme.warn)
                            Text("导入密钥前需要先解锁（或初始化）Portico 本地加密密钥库。")
                                .font(.system(size: 12))
                                .foregroundStyle(PorticoTheme.warn)
                            Spacer()
                            Button((store.vaultStatus?.initialized ?? false) ? "解锁密钥库" : "初始化") {
                                store.showVaultSheet = true
                            }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                        }
                        .padding(12)
                        .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                    }

                    if store.discovery.onePasswordCliPath == nil {
                        if showInstallCommandPage {
                            cliInstallCommandPage
                        } else {
                            cliMissingGuide
                        }
                    } else if loading {
                        VStack(spacing: 12) {
                            ProgressView()
                            Text("正在通过 1Password CLI 识别 SSH 密钥（可能需要 Touch ID 确认）...")
                                .font(.system(size: 12.5))
                                .foregroundStyle(PorticoTheme.textSecondary)
                        }
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 44)
                    } else if let err = scanError {
                        failureGuide(err)
                    } else if hasScanned && items.isEmpty {
                        emptyGuide
                    } else if !items.isEmpty {
                        keyListSection
                    }
                }
                .padding(22)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            // Footer
            HStack {
                Button("改用粘贴 / 文件导入") {
                    dismiss()
                    store.showImportKeySheet = true
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                Spacer()

                HStack(spacing: 8) {
                    if store.discovery.onePasswordCliPath != nil {
                        Button("重新识别") {
                            Task { await scanOnePassword() }
                        }
                        .buttonStyle(TahoeSecondaryButtonStyle())
                        .disabled(loading || importing)
                    }

                    Button(importing ? "导入中..." : "导入选中密钥（\(selectedIds.count)）") {
                        Task { await importSelectedKeys() }
                    }
                    .buttonStyle(TahoePrimaryButtonStyle())
                    .disabled(importing || selectedIds.isEmpty || store.vaultStatus?.unlocked != true)
                    .opacity((importing || selectedIds.isEmpty || store.vaultStatus?.unlocked != true) ? 0.45 : 1)
                }
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 13)
            .background(PorticoTheme.subBg)
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 560, height: 500)
        .task {
            guard autoScanOnAppear else { return }
            await rescanDiscovery()
            if store.discovery.onePasswordCliPath != nil {
                await scanOnePassword()
            }
        }
        .onDisappear {
            shellRunner.cancel()
        }
    }

    private var keyListSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("在 1Password 中识别到 \(items.count) 把 SSH 密钥")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Spacer()
                Button(selectedIds.count == items.count ? "取消全选" : "全选") {
                    if selectedIds.count == items.count {
                        selectedIds.removeAll()
                    } else {
                        selectedIds = Set(items.map(\.id))
                    }
                }
                .buttonStyle(.plain)
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textSecondary)
            }

            VStack(spacing: 0) {
                ForEach(Array(items.enumerated()), id: \.element.id) { idx, item in
                    if idx > 0 {
                        Rectangle().fill(PorticoTheme.divider).frame(height: 1)
                    }
                    let checked = selectedIds.contains(item.id)
                    Button {
                        if checked { selectedIds.remove(item.id) } else { selectedIds.insert(item.id) }
                    } label: {
                        HStack(spacing: 12) {
                            Image(systemName: checked ? "checkmark.circle.fill" : "circle")
                                .font(.system(size: 16))
                                .foregroundStyle(checked ? PorticoTheme.textPrimary : PorticoTheme.textTertiary)
                            VStack(alignment: .leading, spacing: 2) {
                                Text(item.title)
                                    .font(.system(size: 13, weight: .medium))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                if let vaultName = item.vault?.name {
                                    Text("Vault：\(vaultName)")
                                        .font(.system(size: 11))
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                }
                            }
                            Spacer()
                        }
                        .padding(.horizontal, 14)
                        .padding(.vertical, 11)
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                }
            }
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))
        }
    }

    private var cliMissingGuide: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("尚未检测到 1Password CLI（op）")
                .font(.system(size: 14, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)
            Text("如果你想一键自动识别 1Password 里的 SSH 密钥，只需两步：")
                .font(.system(size: 12.5))
                .foregroundStyle(PorticoTheme.textSecondary)

            guideStep("1", "安装 1Password CLI", "点击下方按钮在当前窗口确认并执行官方安装指令，或复制后手动安装。")

            HStack(spacing: 8) {
                Text(installCommand)
                    .font(PorticoTheme.monoSmall)
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .textSelection(.enabled)
                Spacer(minLength: 6)
                Button("复制") {
                    copyToClipboard(installCommand)
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                Button("运行安装指令") {
                    showInstallCommandPage = true
                }
                .buttonStyle(TahoePrimaryButtonStyle(compact: true))
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 9)
            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))

            guideStep("2", "开启桌面端集成", "打开 1Password → 设置 → 开发者 → 勾选“与 1Password CLI 集成”")

            HStack {
                Text("如果不想安装 CLI，也可以点击左下角“改用粘贴 / 文件导入”。")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textTertiary)
                Spacer()
                Button("重新检测") {
                    Task { await recheckCliAndScan() }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
            }
            .padding(.top, 2)
        }
    }

    private var cliInstallCommandPage: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 8) {
                Button {
                    if !shellRunner.isRunning {
                        showInstallCommandPage = false
                    }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "chevron.left")
                            .font(.system(size: 10.5, weight: .semibold))
                        Text("返回引导")
                            .font(.system(size: 12, weight: .medium))
                    }
                    .foregroundStyle(shellRunner.isRunning ? PorticoTheme.textTertiary : PorticoTheme.textSecondary)
                }
                .buttonStyle(.plain)
                .disabled(shellRunner.isRunning)

                Spacer()

                installStatusBadge
            }

            VStack(alignment: .leading, spacing: 6) {
                Text("待执行指令（确认后在当前页面运行）")
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)

                HStack(spacing: 8) {
                    Text("$")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                    TextField("brew install --cask 1password-cli", text: $installCommand)
                        .textFieldStyle(.plain)
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textPrimary)
                        .disabled(shellRunner.isRunning)
                    Button("复制") {
                        copyToClipboard(installCommand)
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 8)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
            }

            if store.discovery.homebrewPath == nil {
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.warn)
                    Text("未检测到 Homebrew，可修改上方指令或直接下载官方安装包。")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.warn)
                    Spacer()
                    Button("官网下载") {
                        if let url = URL(string: "https://developer.1password.com/docs/cli/get-started/") {
                            NSWorkspace.shared.open(url)
                        }
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
                .padding(10)
                .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            }

            HStack(spacing: 8) {
                if shellRunner.isRunning {
                    Button("停止运行") {
                        shellRunner.cancel()
                    }
                    .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                } else {
                    Button(shellRunner.exitCode == nil ? "确认运行" : "重新运行") {
                        runInstallCommand()
                    }
                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                    .disabled(installCommand.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                }

                Button("检测 op 并继续") {
                    Task { await recheckCliAndScan() }
                }
                .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                .disabled(shellRunner.isRunning)

                Spacer()
            }

            ScrollViewReader { proxy in
                ScrollView {
                    Text(shellRunner.output.isEmpty ? "点击“确认运行”后，命令输出将实时显示在此处..." : shellRunner.output)
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(shellRunner.output.isEmpty ? PorticoTheme.textTertiary : PorticoTheme.textPrimary)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .textSelection(.enabled)
                        .padding(10)
                        .id("install-output-bottom")
                }
                .frame(height: 155)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))
                .onChange(of: shellRunner.output) { _, _ in
                    proxy.scrollTo("install-output-bottom", anchor: .bottom)
                }
            }
        }
    }

    @ViewBuilder
    private var installStatusBadge: some View {
        if shellRunner.isRunning {
            HStack(spacing: 5) {
                ProgressView().controlSize(.mini)
                Text("执行中...")
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(PorticoTheme.textSecondary)
            }
        } else if let code = shellRunner.exitCode {
            Text(code == 0 ? "执行完成 (exit 0)" : "执行失败 (exit \(code))")
                .font(.system(size: 11, weight: .medium))
                .foregroundStyle(code == 0 ? PorticoTheme.healthy : PorticoTheme.warn)
        } else {
            Text("等待确认")
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textTertiary)
        }
    }

    private func runInstallCommand() {
        shellRunner.run(command: installCommand) { status in
            Task {
                if status == 0 {
                    await recheckCliAndScan(autoToast: true)
                }
            }
        }
    }

    private func rescanDiscovery() async {
        let report = await Task.detached(priority: .utility) {
            EnvironmentDiscovery.scan()
        }.value
        store.discovery = report
    }

    private func recheckCliAndScan(autoToast: Bool = false) async {
        await rescanDiscovery()
        if store.discovery.onePasswordCliPath != nil {
            showInstallCommandPage = false
            if autoToast {
                store.showToast("已检测到 1Password CLI（op），正在识别密钥")
            }
            await scanOnePassword()
        } else if !autoToast {
            store.showToast("仍未检测到 op，请确认安装成功后再试")
        }
    }

    private func copyToClipboard(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
        store.showToast("已复制安装指令")
    }

    private func failureGuide(_ message: String) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            VStack(alignment: .leading, spacing: 4) {
                Text("未能自动读取 1Password 密钥")
                    .font(.system(size: 13, weight: .semibold))
                Text(message)
                    .font(.system(size: 12))
            }
            .foregroundStyle(PorticoTheme.warn)
            .padding(12)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 10, style: .continuous))

            Text("排查引导")
                .font(.system(size: 12.5, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)

            guideStep("1", "确认 1Password 桌面端已解锁并开启 CLI 集成", "1Password → 设置 → 开发者 → 勾选“与 1Password CLI 集成”")
            guideStep("2", "或直接手动迁移", "点击左下角“改用粘贴 / 文件导入”，在 1Password 条目中点击导出/复制私钥即可")
        }
    }

    private var emptyGuide: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("1Password 已连通，但未识别到“SSH Key”类别条目")
                .font(.system(size: 13.5, weight: .semibold))
                .foregroundStyle(PorticoTheme.textPrimary)
            Text("如果你的密钥是以“登录 / 安全笔记 / 附件”形式保存在 1Password 中的，可以点击左下角“改用粘贴 / 文件导入”直接粘贴入库；如果是纯密码登录的服务器，也可以添加主机后点击“首次自动建钥”直接升级为 Portico 专属 Ed25519 密钥。")
                .font(.system(size: 12))
                .foregroundStyle(PorticoTheme.textSecondary)
                .lineSpacing(3)
        }
        .padding(14)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
    }

    private func guideStep(_ num: String, _ title: String, _ detail: String) -> some View {
        HStack(alignment: .top, spacing: 10) {
            Text(num)
                .font(.system(size: 11, weight: .semibold, design: .monospaced))
                .foregroundStyle(PorticoTheme.textPrimary)
                .frame(width: 22, height: 22)
                .background(PorticoTheme.subBg, in: Circle())
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.system(size: 12.5, weight: .medium))
                    .foregroundStyle(PorticoTheme.textPrimary)
                Text(detail)
                    .font(.system(size: 11.5))
                    .foregroundStyle(PorticoTheme.textSecondary)
            }
        }
    }

    private func scanOnePassword() async {
        guard let cli = store.discovery.onePasswordCliPath else { return }
        loading = true
        scanError = nil
        do {
            let found = try await EnvironmentDiscovery.listOnePasswordSshKeys(cliPath: cli)
            items = found
            selectedIds = Set(found.map(\.id))
            hasScanned = true
        } catch {
            scanError = error.localizedDescription
            hasScanned = true
        }
        loading = false
    }

    private func importSelectedKeys() async {
        guard let cli = store.discovery.onePasswordCliPath else { return }
        importing = true
        let targets = items.filter { selectedIds.contains($0.id) }
        var importedCount = 0
        for item in targets {
            do {
                let exported = try await EnvironmentDiscovery.exportOnePasswordSshKey(cliPath: cli, item: item)
                let ok = await store.importPrivateKeyToVault(
                    name: exported.title,
                    privateKeyPem: exported.privateKeyPem,
                    publicKey: exported.publicKey
                )
                if ok { importedCount += 1 }
            } catch {
                scanError = "导入「\(item.title)」失败：\(error.localizedDescription)"
            }
        }
        importing = false
        if importedCount > 0 {
            store.showToast("已从 1Password 加密导入 \(importedCount) 把 SSH 密钥到 Portico Vault")
            if scanError == nil { dismiss() }
        }
    }
}

// MARK: - Manual Paste / File Private Key Import Sheet (Fallback)
struct ImportPrivateKeySheet: View {
    @ObservedObject var store: AppStore
    @Environment(\.dismiss) private var dismiss

    @State private var name = ""
    @State private var privateKeyPem = ""
    @State private var publicKey = ""
    @State private var busy = false

    private var canSave: Bool {
        !busy
            && store.vaultStatus?.unlocked == true
            && !name.trimmingCharacters(in: .whitespaces).isEmpty
            && privateKeyPem.contains("PRIVATE KEY")
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("导入 / 粘贴 SSH 私钥")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("支持从 1Password 复制私钥或选择本地 ~/.ssh 私钥文件，直接加密存入本地 Vault")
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
                if store.vaultStatus?.unlocked != true {
                    HStack {
                        Text("请先解锁本地加密密钥库")
                            .font(.system(size: 12))
                            .foregroundStyle(PorticoTheme.warn)
                        Spacer()
                        Button("解锁密钥库") { store.showVaultSheet = true }
                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                    }
                    .padding(10)
                    .background(PorticoTheme.warnSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                }

                HStack(alignment: .bottom, spacing: 10) {
                    VStack(alignment: .leading, spacing: 6) {
                        Text("密钥名称")
                            .font(.system(size: 12, weight: .medium))
                            .foregroundStyle(PorticoTheme.textSecondary)
                        TextField("如 1password-vps-main", text: $name)
                            .porticoInputField()
                    }

                    Button("从文件读取...") {
                        pickKeyFile()
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                }

                VStack(alignment: .leading, spacing: 6) {
                    Text("私钥内容（OpenSSH / PEM）")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextEditor(text: $privateKeyPem)
                        .font(PorticoTheme.monoSmall)
                        .scrollContentBackground(.hidden)
                        .padding(8)
                        .frame(height: 130)
                        .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(PorticoTheme.inputBorder, lineWidth: 1))
                }

                VStack(alignment: .leading, spacing: 6) {
                    Text("公钥（可选）")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextField("ssh-ed25519 AAAA...", text: $publicKey)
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
                Button(busy ? "加密写入中..." : "加密存入 Vault") {
                    busy = true
                    Task {
                        let ok = await store.importPrivateKeyToVault(
                            name: name,
                            privateKeyPem: privateKeyPem,
                            publicKey: publicKey.isEmpty ? nil : publicKey
                        )
                        busy = false
                        if ok {
                            store.showToast("已加密导入私钥「\(name)」")
                            dismiss()
                        }
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(!canSave)
                .opacity(canSave ? 1 : 0.45)
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 13)
            .background(PorticoTheme.subBg)
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 520)
    }

    private func pickKeyFile() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        panel.showsHiddenFiles = true
        panel.directoryURL = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".ssh")
        if panel.runModal() == .OK, let url = panel.url {
            if let content = try? String(contentsOf: url, encoding: .utf8) {
                privateKeyPem = content
                if name.isEmpty {
                    name = url.deletingPathExtension().lastPathComponent
                }
                let pubUrl = URL(fileURLWithPath: url.path + ".pub")
                if let pub = try? String(contentsOf: pubUrl, encoding: .utf8) {
                    publicKey = pub.trimmingCharacters(in: .whitespacesAndNewlines)
                }
            }
        }
    }
}
