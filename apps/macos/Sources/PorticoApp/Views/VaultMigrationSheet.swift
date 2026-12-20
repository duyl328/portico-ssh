import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// Portable encrypted migration backup export sheet (Argon2id + XChaCha20-Poly1305 with user passphrase).
struct VaultExportBackupSheet: View {
    @ObservedObject var store: AppStore
    @Environment(\.dismiss) private var dismiss

    @State private var passphrase = ""
    @State private var confirmPassphrase = ""
    @State private var includeHosts = true
    @State private var isExporting = false
    @State private var errorMessage: String?

    private var canSubmit: Bool {
        !isExporting
            && passphrase.count >= 6
            && passphrase == confirmPassphrase
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("导出加密迁移备份")
                        .font(.system(size: 16, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("使用你设置的独立迁移口令重新加密（Argon2id + XChaCha20-Poly1305），换机导入时自动恢复主机与密钥绑定关系。")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Spacer()
                Button { dismiss() } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 26, height: 26)
                        .background(PorticoTheme.subBg, in: Circle())
                }
                .buttonStyle(.plain)
            }

            VStack(alignment: .leading, spacing: 12) {
                VStack(alignment: .leading, spacing: 5) {
                    Text("设置备份加密口令（至少 6 位）")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    SecureField("例如：用于新电脑解密恢复的强口令", text: $passphrase)
                        .textFieldStyle(.plain)
                        .font(.system(size: 13))
                        .padding(.horizontal, 10)
                        .padding(.vertical, 8)
                        .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
                        )
                }

                VStack(alignment: .leading, spacing: 5) {
                    Text("确认备份口令")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    SecureField("再次输入上面的口令", text: $confirmPassphrase)
                        .textFieldStyle(.plain)
                        .font(.system(size: 13))
                        .padding(.horizontal, 10)
                        .padding(.vertical, 8)
                        .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(
                                    !confirmPassphrase.isEmpty && confirmPassphrase != passphrase
                                        ? PorticoTheme.danger
                                        : PorticoTheme.inputBorder,
                                    lineWidth: 1
                                )
                        )
                    if !confirmPassphrase.isEmpty && confirmPassphrase != passphrase {
                        Text("两次输入的口令不一致")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.danger)
                    }
                }

                Toggle(isOn: $includeHosts) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("同时打包全部主机列表与多入口配置（推荐）")
                            .font(.system(size: 12.5, weight: .medium))
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Text("当前包含 \(store.vaultSecrets.count) 项密钥/密码与 \(store.hosts.count) 台主机")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textTertiary)
                    }
                }
                .toggleStyle(.checkbox)
            }

            if let errorMessage {
                HStack(spacing: 6) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .foregroundStyle(PorticoTheme.danger)
                    Text(errorMessage)
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.danger)
                }
                .padding(10)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            }

            HStack {
                Spacer()
                Button("取消") { dismiss() }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Button {
                    Task { await performExport() }
                } label: {
                    HStack(spacing: 6) {
                        if isExporting {
                            ProgressView().controlSize(.small)
                        } else {
                            Image(systemName: "square.and.arrow.up")
                                .font(.system(size: 11.5))
                        }
                        Text(isExporting ? "正在加密导出…" : "选择位置并导出")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(!canSubmit)
            }
        }
        .padding(22)
        .frame(width: 470)
        .background(PorticoTheme.modalBg)
    }

    private func performExport() async {
        errorMessage = nil
        if store.requireBiometricForSensitiveActions {
            let ok = await LocalDeviceKeyStore.authenticateOwner(reason: "验证身份以导出 Portico 加密备份")
            if !ok {
                errorMessage = "身份验证已取消"
                return
            }
        }

        isExporting = true
        defer { isExporting = false }

        do {
            let result = try await store.exportEncryptedBackup(
                passphrase: passphrase,
                includeHosts: includeHosts
            )

            let formatter = DateFormatter()
            formatter.dateFormat = "yyyyMMdd-HHmm"
            let defaultName = "portico-backup-\(formatter.string(from: Date())).portico"

            let panel = NSSavePanel()
            panel.title = "保存 Portico 加密迁移备份"
            panel.nameFieldStringValue = defaultName
            panel.canCreateDirectories = true
            panel.isExtensionHidden = false

            let response = panel.runModal()
            guard response == .OK, let url = panel.url else { return }

            guard let data = result.envelope_json.data(using: .utf8) else {
                errorMessage = "备份数据编码失败"
                return
            }
            try data.write(to: url, options: [.atomic])
            try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)

            store.showToast("已导出加密备份（\(result.secret_count) 项凭证，\(result.host_count) 台主机）")
            dismiss()
        } catch {
            errorMessage = error.localizedDescription
        }
    }
}

/// Portable encrypted backup restore sheet (supports merge & replace modes).
struct VaultImportBackupSheet: View {
    @ObservedObject var store: AppStore
    @Environment(\.dismiss) private var dismiss

    @State private var selectedFileURL: URL?
    @State private var fileContent: String?
    @State private var passphrase = ""
    @State private var mergeMode = true
    @State private var isImporting = false
    @State private var errorMessage: String?

    private var canSubmit: Bool {
        !isImporting && fileContent != nil && !passphrase.isEmpty
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    Text("从加密备份恢复")
                        .font(.system(size: 16, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("选择之前导出的 .portico 加密文件并输入备份口令，解密后自动使用本机钥匙串重新加密入库。")
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Spacer()
                Button { dismiss() } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                        .frame(width: 26, height: 26)
                        .background(PorticoTheme.subBg, in: Circle())
                }
                .buttonStyle(.plain)
            }

            VStack(alignment: .leading, spacing: 12) {
                HStack(spacing: 10) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(selectedFileURL?.lastPathComponent ?? "尚未选择备份文件")
                            .font(.system(size: 12.5, weight: .medium))
                            .foregroundStyle(selectedFileURL == nil ? PorticoTheme.textTertiary : PorticoTheme.textPrimary)
                            .lineLimit(1)
                        if let path = selectedFileURL?.path {
                            Text(path)
                                .font(PorticoTheme.monoSmall)
                                .foregroundStyle(PorticoTheme.textTertiary)
                                .lineLimit(1)
                                .truncationMode(.middle)
                        }
                    }
                    Spacer()
                    Button(selectedFileURL == nil ? "选择备份文件…" : "重新选择") {
                        pickBackupFile()
                    }
                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                }
                .padding(12)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 10, style: .continuous)
                        .strokeBorder(PorticoTheme.cardBorder, lineWidth: 1)
                )

                VStack(alignment: .leading, spacing: 5) {
                    Text("备份解密口令")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    SecureField("输入导出备份时设置的口令", text: $passphrase)
                        .textFieldStyle(.plain)
                        .font(.system(size: 13))
                        .padding(.horizontal, 10)
                        .padding(.vertical, 8)
                        .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                        .overlay(
                            RoundedRectangle(cornerRadius: 8, style: .continuous)
                                .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
                        )
                }

                VStack(alignment: .leading, spacing: 6) {
                    Text("导入方式")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    HStack(spacing: 8) {
                        modeOption(
                            title: "合并导入（推荐）",
                            subtitle: "保留本机已有主机和密钥，跳过同名项",
                            selected: mergeMode
                        ) { mergeMode = true }
                        modeOption(
                            title: "覆盖导入",
                            subtitle: "替换为备份中的完整清单",
                            selected: !mergeMode
                        ) { mergeMode = false }
                    }
                }
            }

            if let errorMessage {
                HStack(spacing: 6) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .foregroundStyle(PorticoTheme.danger)
                    Text(errorMessage)
                        .font(.system(size: 12))
                        .foregroundStyle(PorticoTheme.danger)
                }
                .padding(10)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(PorticoTheme.dangerSoft, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            }

            HStack {
                Spacer()
                Button("取消") { dismiss() }
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Button {
                    Task { await performImport() }
                } label: {
                    HStack(spacing: 6) {
                        if isImporting {
                            ProgressView().controlSize(.small)
                        } else {
                            Image(systemName: "square.and.arrow.down")
                                .font(.system(size: 11.5))
                        }
                        Text(isImporting ? "正在解密恢复…" : "开始恢复")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(!canSubmit)
            }
        }
        .padding(22)
        .frame(width: 480)
        .background(PorticoTheme.modalBg)
    }

    private func modeOption(
        title: String,
        subtitle: String,
        selected: Bool,
        action: @escaping () -> Void
    ) -> some View {
        Button(action: action) {
            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 5) {
                    Image(systemName: selected ? "checkmark.circle.fill" : "circle")
                        .font(.system(size: 11.5))
                        .foregroundStyle(selected ? PorticoTheme.healthy : PorticoTheme.textTertiary)
                    Text(title)
                        .font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                }
                Text(subtitle)
                    .font(.system(size: 10.5))
                    .foregroundStyle(PorticoTheme.textTertiary)
                    .multilineTextAlignment(.leading)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(10)
            .background(
                selected ? PorticoTheme.cardBg : PorticoTheme.subBg,
                in: RoundedRectangle(cornerRadius: 9, style: .continuous)
            )
            .overlay(
                RoundedRectangle(cornerRadius: 9, style: .continuous)
                    .strokeBorder(selected ? PorticoTheme.healthy.opacity(0.65) : PorticoTheme.cardBorder, lineWidth: 1)
            )
        }
        .buttonStyle(.plain)
    }

    private func pickBackupFile() {
        errorMessage = nil
        let panel = NSOpenPanel()
        panel.title = "选择 Portico 加密备份文件"
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        panel.allowedContentTypes = [.json, .data]
        if panel.runModal() == .OK, let url = panel.url {
            do {
                let text = try String(contentsOf: url, encoding: .utf8)
                selectedFileURL = url
                fileContent = text
            } catch {
                errorMessage = "读取备份文件失败：\(error.localizedDescription)"
            }
        }
    }

    private func performImport() async {
        guard let content = fileContent else { return }
        errorMessage = nil
        isImporting = true
        defer { isImporting = false }

        do {
            let res = try await store.importEncryptedBackup(
                envelopeJson: content,
                passphrase: passphrase,
                merge: mergeMode
            )
            var parts: [String] = []
            parts.append("导入 \(res.imported_secrets) 项凭证")
            if res.skipped_secrets > 0 { parts.append("跳过重复 \(res.skipped_secrets) 项") }
            if res.imported_hosts > 0 { parts.append("恢复 \(res.imported_hosts) 台主机") }
            if res.skipped_hosts > 0 { parts.append("跳过已有主机 \(res.skipped_hosts) 台") }
            store.showToast("备份恢复完成：" + parts.joined(separator: "，"))
            dismiss()
        } catch {
            errorMessage = error.localizedDescription
        }
    }
}
