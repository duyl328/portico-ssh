import AppKit
import SwiftUI

/// Secure Vault Key / Secret Inspector:
/// - Public key shown directly with one-click copy.
/// - Private key / password stays masked by default and only decrypts on explicit confirmation,
///   with copy, 0600 `.pem` export, and automatic zero-on-close.
struct KeyDetailSheet: View {
    @ObservedObject var store: AppStore
    let secret: VaultSecretMeta
    @Environment(\.dismiss) private var dismiss

    @State private var revealed: RevealedVaultSecret?
    @State private var loadingReveal = false
    @State private var revealNotice: String?
    @State private var remainingHideSeconds = 0
    @State private var autoHideTask: Task<Void, Never>?
    @State private var showDeleteConfirm = false
    @State private var deleting = false

    private static let autoHideDurationSeconds = 60

    private var biometricIcon: String {
        LocalDeviceKeyStore.biometricDescriptor().icon
    }

    private var boundHosts: [Host] {
        store.hosts.filter { $0.auth.secret_id == secret.id }
    }

    private var isPrivateKey: Bool {
        secret.kind == "ssh_private_key"
    }

    private var displayedPublicKey: String? {
        revealed?.payload.public_key ?? secret.public_key
    }

    var body: some View {
        VStack(spacing: 0) {
            // Header
            HStack {
                VStack(alignment: .leading, spacing: 3) {
                    HStack(spacing: 8) {
                        Text(secret.name)
                            .font(.system(size: 16, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textPrimary)
                        Text(isPrivateKey ? "SSH 私钥" : "登录密码")
                            .font(.system(size: 11))
                            .foregroundStyle(PorticoTheme.textSecondary)
                            .padding(.horizontal, 8)
                            .padding(.vertical, 2)
                            .background(PorticoTheme.subBg, in: Capsule())
                    }
                    Text("创建于 \(formatIsoShort(secret.created_at)) · 加密存储于本地 XChaCha20-Poly1305 密钥库")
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
                VStack(alignment: .leading, spacing: 16) {
                    // Bound hosts
                    VStack(alignment: .leading, spacing: 6) {
                        Text("关联主机（\(boundHosts.count)）")
                            .font(.system(size: 12, weight: .semibold))
                            .foregroundStyle(PorticoTheme.textSecondary)

                        if boundHosts.isEmpty {
                            Text("当前尚未绑定到主机。可在任意主机的「编辑」面板中选择绑定此凭证。")
                                .font(.system(size: 12))
                                .foregroundStyle(PorticoTheme.textTertiary)
                        } else {
                            HStack(spacing: 6) {
                                ForEach(boundHosts) { h in
                                    Text(h.name)
                                        .font(.system(size: 11.5, weight: .medium))
                                        .foregroundStyle(PorticoTheme.textPrimary)
                                        .padding(.horizontal, 9)
                                        .padding(.vertical, 4)
                                        .background(PorticoTheme.subBg, in: Capsule())
                                }
                            }
                        }
                    }

                    // Public key (if SSH key)
                    if isPrivateKey {
                        VStack(alignment: .leading, spacing: 8) {
                            HStack {
                                Text("公钥（Public Key）")
                                    .font(.system(size: 12, weight: .semibold))
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                Spacer()
                                if let pub = displayedPublicKey, !pub.isEmpty {
                                    Button("复制公钥") {
                                        store.copyText(pub, toast: "已复制公钥 \(secret.name)")
                                    }
                                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                }
                            }

                            if let pub = displayedPublicKey, !pub.isEmpty {
                                Text(pub)
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .textSelection(.enabled)
                                    .fixedSize(horizontal: false, vertical: true)
                                    .padding(12)
                                    .frame(maxWidth: .infinity, alignment: .leading)
                                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                                    .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))
                            } else {
                                Text("此导入密钥未附带独立公钥文本，可直接点击下方查看或导出私钥。")
                                    .font(.system(size: 12))
                                    .foregroundStyle(PorticoTheme.textTertiary)
                            }
                        }
                    }

                    // Private Key / Password Material (controlled reveal)
                    VStack(alignment: .leading, spacing: 8) {
                        HStack {
                            Text(isPrivateKey ? "私钥（Private Key）" : "加密密码")
                                .font(.system(size: 12, weight: .semibold))
                                .foregroundStyle(PorticoTheme.textPrimary)
                            Spacer()
                            if let payload = revealed?.payload {
                                HStack(spacing: 6) {
                                    if let text = isPrivateKey ? payload.private_key_pem : payload.password {
                                        Button("复制") {
                                            store.copyText(text, toast: isPrivateKey ? "已复制私钥到剪贴板" : "已复制密码到剪贴板")
                                        }
                                        .buttonStyle(TahoeSecondaryButtonStyle(compact: true))

                                        if isPrivateKey {
                                            Button("导出 .pem") {
                                                exportPemFile(pem: text)
                                            }
                                            .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                        }
                                    }

                                    Button("隐藏") {
                                        hideRevealedSecret()
                                    }
                                    .buttonStyle(TahoeSecondaryButtonStyle(compact: true))
                                }
                            }
                        }

                        if let payload = revealed?.payload,
                           let secretText = isPrivateKey ? payload.private_key_pem : payload.password {
                            ScrollView {
                                Text(secretText)
                                    .font(PorticoTheme.monoSmall)
                                    .foregroundStyle(PorticoTheme.textPrimary)
                                    .textSelection(.enabled)
                                    .frame(maxWidth: .infinity, alignment: .leading)
                            }
                            .frame(maxHeight: isPrivateKey ? 180 : 48)
                            .padding(12)
                            .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.warn.opacity(0.35), lineWidth: 1))

                            HStack(spacing: 8) {
                                Text("提示：明文仅在当前窗口临时展示，关闭窗口自动清除；导出文件以 0600 权限写入。")
                                    .font(.system(size: 11))
                                    .foregroundStyle(PorticoTheme.warn)
                                Spacer()
                                if remainingHideSeconds > 0 {
                                    Text("\(remainingHideSeconds) 秒后自动隐藏")
                                        .font(PorticoTheme.monoSmall)
                                        .foregroundStyle(PorticoTheme.textTertiary)
                                }
                            }
                        } else {
                            VStack(alignment: .leading, spacing: 8) {
                                HStack(spacing: 12) {
                                    Image(systemName: biometricIcon)
                                        .font(.system(size: 15, weight: .medium))
                                        .foregroundStyle(PorticoTheme.gpuRingFill)
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text(isPrivateKey ? "私钥已加密隐藏" : "密码已加密隐藏")
                                            .font(.system(size: 12.5, weight: .medium))
                                            .foregroundStyle(PorticoTheme.textPrimary)
                                        Text("需通过 Touch ID 或 macOS 系统密码验证后才可临时查看、复制或导出")
                                            .font(.system(size: 11))
                                            .foregroundStyle(PorticoTheme.textTertiary)
                                    }
                                    Spacer()
                                    Button {
                                        authenticateAndReveal()
                                    } label: {
                                        HStack(spacing: 5) {
                                            if loadingReveal {
                                                ProgressView().controlSize(.small)
                                            } else {
                                                Image(systemName: biometricIcon).font(.system(size: 11.5))
                                            }
                                            Text(loadingReveal ? "验证中..." : (isPrivateKey ? "验证并查看私钥" : "验证并查看密码"))
                                        }
                                    }
                                    .buttonStyle(TahoePrimaryButtonStyle(compact: true))
                                    .disabled(loadingReveal)
                                }
                                .padding(14)
                                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                                .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))

                                if let notice = revealNotice {
                                    Text(notice)
                                        .font(.system(size: 11))
                                        .foregroundStyle(PorticoTheme.warn)
                                }
                            }
                        }
                    }
                }
                .padding(.horizontal, 22)
                .padding(.vertical, 18)
            }

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            // Footer
            HStack {
                Button {
                    showDeleteConfirm = true
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "trash").font(.system(size: 11))
                        Text("删除凭证")
                    }
                }
                .buttonStyle(TahoeDestructiveButtonStyle(compact: true))
                .disabled(deleting)

                Spacer()

                Button("完成") {
                    dismiss()
                }
                .buttonStyle(TahoePrimaryButtonStyle())
            }
            .padding(.horizontal, 22)
            .padding(.vertical, 13)
            .background(PorticoTheme.subBg)
        }
        .background(PorticoTheme.modalBg)
        .frame(width: 560, height: 500)
        .onDisappear {
            hideRevealedSecret()
        }
        .confirmationDialog(
            "确定从密钥库删除「\(secret.name)」？",
            isPresented: $showDeleteConfirm,
            titleVisibility: .visible
        ) {
            Button("确认删除", role: .destructive) {
                deleting = true
                Task {
                    let ok = await store.deleteVaultSecret(secret)
                    deleting = false
                    if ok { dismiss() }
                }
            }
            Button("取消", role: .cancel) {}
        } message: {
            Text(boundHosts.isEmpty
                ? "删除后无法恢复，请确保已做好备份。"
                : "当前有 \(boundHosts.count) 台主机（\(boundHosts.map(\.name).joined(separator: "、"))）正绑定此凭证，删除后这些主机需重新配置认证方式。")
        }
    }

    private func authenticateAndReveal() {
        guard !loadingReveal else { return }
        loadingReveal = true
        revealNotice = nil
        Task {
            let result = await store.revealVaultSecret(secret)
            loadingReveal = false
            if let result {
                revealed = result
                startAutoHideCountdown()
            } else {
                revealNotice = isPrivateKey
                    ? "未通过系统身份验证，私钥保持加密隐藏"
                    : "未通过系统身份验证，密码保持加密隐藏"
            }
        }
    }

    private func startAutoHideCountdown() {
        autoHideTask?.cancel()
        remainingHideSeconds = Self.autoHideDurationSeconds
        autoHideTask = Task {
            while !Task.isCancelled && remainingHideSeconds > 0 {
                try? await Task.sleep(nanoseconds: 1_000_000_000)
                if Task.isCancelled { return }
                remainingHideSeconds -= 1
            }
            if !Task.isCancelled {
                hideRevealedSecret()
            }
        }
    }

    private func hideRevealedSecret() {
        autoHideTask?.cancel()
        autoHideTask = nil
        remainingHideSeconds = 0
        revealed = nil
    }

    private func exportPemFile(pem: String) {
        let panel = NSSavePanel()
        panel.title = "导出 SSH 私钥"
        panel.nameFieldStringValue = "\(secret.name).pem"
        if panel.runModal() == .OK, let url = panel.url {
            do {
                try pem.write(to: url, atomically: true, encoding: .utf8)
                try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
                store.showToast("已按 0600 权限导出至 \(url.lastPathComponent)")
            } catch {
                store.errorMessage = "导出私钥失败：\(error.localizedDescription)"
            }
        }
    }

    private func formatIsoShort(_ iso: String) -> String {
        if iso.count >= 16 {
            return String(iso.prefix(16)).replacingOccurrences(of: "T", with: " ")
        }
        return iso
    }
}
