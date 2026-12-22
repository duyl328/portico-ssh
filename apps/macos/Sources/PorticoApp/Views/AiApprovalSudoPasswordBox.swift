import SwiftUI

/// Compact inline sudo password input box embedded inside the floating approval HUD
/// when a command invokes `sudo` on a host that has not yet configured Touch ID sudo.
struct AiApprovalSudoPasswordBox: View {
    let hostName: String
    let biometricDescriptor: TouchIdDescriptor
    @Binding var password: String
    @Binding var saveForTouchId: Bool
    let isBusy: Bool
    let onSubmit: () -> Void
    let onRunWithoutPassword: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 6) {
                Image(systemName: "key.fill")
                    .font(.system(size: 10.5, weight: .semibold))
                    .foregroundStyle(PorticoTheme.warn)
                Text("输入「\(hostName)」的 sudo 密码（仅内存提权，不经过 AI）")
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .lineLimit(1)
                Spacer(minLength: 4)
                Button("免密直接执行") {
                    onRunWithoutPassword()
                }
                .buttonStyle(.plain)
                .font(.system(size: 10.5))
                .foregroundStyle(PorticoTheme.textTertiary)
                .help("若该主机已配置 sudoers NOPASSWD，可跳过密码直接执行")
                .disabled(isBusy)
            }

            SecureField("输入 sudo 密码后回车执行…", text: $password)
                .textFieldStyle(.plain)
                .font(.system(size: 12, design: .monospaced))
                .foregroundStyle(PorticoTheme.textPrimary)
                .padding(.horizontal, 9)
                .padding(.vertical, 6)
                .background(PorticoTheme.inputBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                        .strokeBorder(PorticoTheme.inputBorder, lineWidth: 1)
                )
                .disabled(isBusy)
                .onSubmit {
                    if !password.isEmpty && !isBusy {
                        onSubmit()
                    }
                }

            Toggle(isOn: $saveForTouchId) {
                HStack(spacing: 4) {
                    Image(systemName: biometricDescriptor.icon)
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.healthy)
                    Text("加密存入本机 Vault，下次按 \(biometricDescriptor.methodLabel) 一键放行")
                        .font(.system(size: 10.5))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
            }
            .toggleStyle(.checkbox)
            .controlSize(.small)
            .disabled(isBusy)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 8)
        .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(PorticoTheme.inputBorder, lineWidth: 0.75)
        )
    }
}
