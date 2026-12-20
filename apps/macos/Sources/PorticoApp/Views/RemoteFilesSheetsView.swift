import AppKit
import SwiftUI

// MARK: - Single Text Input Sheet (New Folder / New File / Rename)
struct RemoteSingleInputSheet: View {
    let title: String
    let subtitle: String
    let placeholder: String
    let confirmLabel: String
    @Binding var text: String
    let onCancel: () -> Void
    let onConfirm: () -> Void

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(title)
                        .font(.system(size: 14.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text(subtitle)
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
                Spacer()
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 14)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            TextField(placeholder, text: $text)
                .porticoInputField()
                .padding(20)
                .onSubmit(onConfirm)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Spacer()
                Button("取消", action: onCancel)
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Button(confirmLabel, action: onConfirm)
                    .buttonStyle(TahoePrimaryButtonStyle())
                    .disabled(text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 12)
            .background(PorticoTheme.subBg)
        }
        .frame(width: 400)
        .background(PorticoTheme.modalBg)
    }
}

// MARK: - Create Symbolic Link (`ln -s`) Sheet
struct RemoteSymlinkSheet: View {
    let hostName: String
    let currentDir: String
    @Binding var targetPath: String
    @Binding var linkName: String
    let onCancel: () -> Void
    let onConfirm: () -> Void

    private var canSubmit: Bool {
        !targetPath.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            && !linkName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text("新建软链接 (ln -s)")
                        .font(.system(size: 14.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("\(hostName) : \(currentDir)")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
                Spacer()
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 14)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(alignment: .leading, spacing: 14) {
                VStack(alignment: .leading, spacing: 5) {
                    Text("指向的目标路径（Target）")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextField("例如 /opt/runtime/v2 或 ../shared/config.yaml", text: $targetPath)
                        .porticoInputField()
                }

                VStack(alignment: .leading, spacing: 5) {
                    Text("软链接名称（在当前目录创建，或填绝对路径）")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextField("例如 current", text: $linkName)
                        .porticoInputField()
                        .onSubmit { if canSubmit { onConfirm() } }
                }
            }
            .padding(20)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Spacer()
                Button("取消", action: onCancel)
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Button("创建软链接", action: onConfirm)
                    .buttonStyle(TahoePrimaryButtonStyle())
                    .disabled(!canSubmit)
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 12)
            .background(PorticoTheme.subBg)
        }
        .frame(width: 440)
        .background(PorticoTheme.modalBg)
    }
}

// MARK: - Remote Archive Compression (`.tar.gz` / `.zip`) Sheet
struct RemoteArchiveSheet: View {
    let hostName: String
    let entries: [RemoteFileEntry]
    @Binding var format: String // "tar_gz" | "zip"
    @Binding var archiveName: String
    let onCancel: () -> Void
    let onConfirm: () -> Void

    private var summaryTitle: String {
        if entries.count == 1, let first = entries.first {
            return "「\(first.name)」"
        }
        return "\(entries.count) 个项目"
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text("远端压缩归档")
                        .font(.system(size: 14.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("\(hostName) · 打包 \(summaryTitle)")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }
                Spacer()
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 14)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(alignment: .leading, spacing: 14) {
                VStack(alignment: .leading, spacing: 6) {
                    Text("归档格式")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    HStack(spacing: 8) {
                        formatOption(id: "tar_gz", title: ".tar.gz（推荐 · 保留权限）")
                        formatOption(id: "zip", title: ".zip（通用跨平台）")
                    }
                }

                VStack(alignment: .leading, spacing: 5) {
                    Text("归档文件名（可选，留空自动命名）")
                        .font(.system(size: 11.5, weight: .medium))
                        .foregroundStyle(PorticoTheme.textSecondary)
                    TextField(format == "zip" ? "archive.zip" : "archive.tar.gz", text: $archiveName)
                        .porticoInputField()
                        .onSubmit(onConfirm)
                }
            }
            .padding(20)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Spacer()
                Button("取消", action: onCancel)
                    .buttonStyle(TahoeSecondaryButtonStyle())
                Button("开始压缩", action: onConfirm)
                    .buttonStyle(TahoePrimaryButtonStyle())
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 12)
            .background(PorticoTheme.subBg)
        }
        .frame(width: 430)
        .background(PorticoTheme.modalBg)
    }

    private func formatOption(id: String, title: String) -> some View {
        let active = format == id
        return Button {
            format = id
        } label: {
            Text(title)
                .font(.system(size: 11.5, weight: active ? .semibold : .regular))
                .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .frame(maxWidth: .infinity)
                .background(active ? PorticoTheme.navActive : PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                        .strokeBorder(active ? PorticoTheme.inputBorder : PorticoTheme.cardBorder, lineWidth: 1)
                )
        }
        .buttonStyle(.plain)
    }
}

/// Confirmation modal shown when a remote host lacks native `sftp-server` (e.g. OpenWrt/Dropbear).
struct SftpHelperInjectSheet: View {
    let prompt: PendingSftpInjectPrompt
    let isInjecting: Bool
    let onInject: (_ rememberAutoInject: Bool) -> Void
    let onSkip: () -> Void

    @State private var rememberAutoInject = false

    private var sizeLabel: String {
        if let sz = prompt.status.bundled_size_bytes {
            return formatFileSize(sz)
        }
        return "~450 KB"
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                Image(systemName: "arrow.down.circle")
                    .font(.system(size: 16, weight: .medium))
                    .foregroundStyle(PorticoTheme.textPrimary)
                    .frame(width: 32, height: 32)
                    .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                VStack(alignment: .leading, spacing: 2) {
                    Text("检测到「\(prompt.host.name)」未启用 SFTP 服务")
                        .font(.system(size: 14.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textPrimary)
                    Text("当前已自动启用 Shell 兼容模式，可按需注入内置轻量 SFTP 组件")
                        .font(.system(size: 11.5))
                        .foregroundStyle(PorticoTheme.textTertiary)
                }
                Spacer()
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 14)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            VStack(alignment: .leading, spacing: 14) {
                VStack(spacing: 8) {
                    detailRow("目标系统与架构", "\(prompt.status.remote_os) / \(prompt.status.remote_arch)")
                    detailRow("内置静态组件体积", sizeLabel)
                    detailRow("远端部署路径", prompt.status.remote_path)
                    detailRow("系统侵入性", "不修改 /usr 系统目录 · 无需 root · 随时可卸载")
                }
                .padding(14)
                .background(PorticoTheme.subBg, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(PorticoTheme.divider, lineWidth: 1))

                Text("注入后将启用完整 SFTP v3 二进制协议：支持大文件断点续传、文件夹递归下载、跨机内存流式转发及更低延迟的目录浏览。")
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textSecondary)
                    .lineSpacing(3)

                Toggle("以后遇到缺少 SFTP 的主机自动注入（可在「设置」中修改）", isOn: $rememberAutoInject)
                    .toggleStyle(.checkbox)
                    .font(.system(size: 12))
                    .foregroundStyle(PorticoTheme.textPrimary)
            }
            .padding(20)

            Rectangle().fill(PorticoTheme.divider).frame(height: 1)

            HStack {
                Button("暂不安装（兼容模式）", action: onSkip)
                    .buttonStyle(TahoeSecondaryButtonStyle())
                    .disabled(isInjecting)
                Spacer()
                Button {
                    onInject(rememberAutoInject)
                } label: {
                    HStack(spacing: 6) {
                        if isInjecting {
                            ProgressView().controlSize(.mini)
                        }
                        Text(isInjecting ? "正在注入并校验…" : "立即注入 SFTP 组件")
                    }
                }
                .buttonStyle(TahoePrimaryButtonStyle())
                .disabled(isInjecting)
            }
            .padding(.horizontal, 20)
            .padding(.vertical, 12)
            .background(PorticoTheme.subBg)
        }
        .frame(width: 490)
        .background(PorticoTheme.modalBg)
    }

    private func detailRow(_ label: String, _ value: String) -> some View {
        HStack {
            Text(label)
                .font(.system(size: 11.5))
                .foregroundStyle(PorticoTheme.textTertiary)
            Spacer()
            Text(value)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textPrimary)
                .lineLimit(1)
        }
    }
}

/// Captures the enclosing AppKit `NSWindow` without modifying its chrome, enabling window-scoped shortcuts.
struct WindowAccessorView: NSViewRepresentable {
    let onWindow: (NSWindow?) -> Void

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        DispatchQueue.main.async { [weak view] in
            onWindow(view?.window)
        }
        return view
    }

    func updateNSView(_ nsView: NSView, context: Context) {
        if let w = nsView.window {
            DispatchQueue.main.async {
                onWindow(w)
            }
        }
    }
}
