import AppKit
import SwiftUI

/// Declarative entry model for authentic macOS AppKit `NSMenu` right-click menus supporting
/// native `sectionHeader` grouping, semantic SF Symbol icons, and true red destructive styling.
enum NativeMenuEntry {
    case section(String)
    case divider
    case action(
        title: String,
        symbol: String,
        color: NSColor? = nil,
        isDestructive: Bool = false,
        isChecked: Bool = false,
        isEnabled: Bool = true,
        customImage: NSImage? = nil,
        handler: () -> Void
    )
    case submenu(
        title: String,
        symbol: String,
        color: NSColor? = nil,
        children: [NativeMenuEntry]
    )
}

/// Reusable builder producing consistent grouped right-click menus across host cards, list rows,
/// and sidebar quick-device rows.
enum HostContextMenuBuilder {
    static func entries(
        onConnect: @escaping () -> Void,
        onExternalConnect: @escaping () -> Void,
        onSelect: @escaping () -> Void,
        onOpenFiles: (() -> Void)? = nil,
        onOpenFilesNewWindow: (() -> Void)? = nil,
        onEdit: (() -> Void)? = nil,
        onCopyAddress: (() -> Void)? = nil,
        onCopySshCommand: (() -> Void)? = nil,
        onProbe: (() -> Void)? = nil,
        onEnrollKey: (() -> Void)? = nil,
        mergeTargets: [Host] = [],
        onMergeInto: ((Host) -> Void)? = nil,
        onRemove: (() -> Void)? = nil
    ) -> [NativeMenuEntry] {
        var items: [NativeMenuEntry] = [
            .section("连接与管理"),
            .action(title: "在内嵌终端连接", symbol: "apple.terminal", handler: onConnect),
            .action(
                title: "在外部终端中打开",
                symbol: "arrow.up.forward.square",
                color: .systemTeal,
                handler: onExternalConnect
            ),
            .action(title: "查看详情与设备画像", symbol: "info.circle", handler: onSelect),
        ]

        if let onOpenFiles {
            items.append(.action(title: "浏览远程文件", symbol: "folder", handler: onOpenFiles))
        }
        if let onOpenFilesNewWindow {
            items.append(.action(title: "在新窗口中打开文件", symbol: "macwindow.badge.plus", handler: onOpenFilesNewWindow))
        }

        if let onEdit {
            items.append(.action(title: "编辑主机配置", symbol: "slider.horizontal.3", handler: onEdit))
        }

        if onCopyAddress != nil || onCopySshCommand != nil {
            items.append(.divider)
            items.append(.section("复制"))
            if let onCopyAddress {
                items.append(.action(title: "复制 IP / 地址", symbol: "doc.on.doc", handler: onCopyAddress))
            }
            if let onCopySshCommand {
                items.append(.action(title: "复制 SSH 连接命令", symbol: "terminal", handler: onCopySshCommand))
            }
        }

        let hasMaintenance = onProbe != nil || onEnrollKey != nil || (onMergeInto != nil && !mergeTargets.isEmpty)
        if hasMaintenance {
            items.append(.divider)
            items.append(.section("运维与路由"))
            if let onProbe {
                items.append(.action(title: "刷新状态", symbol: "arrow.clockwise", color: .systemGreen, handler: onProbe))
            }
            if let onEnrollKey {
                items.append(.action(title: "首次密码自动建钥", symbol: "key.fill", color: .systemOrange, handler: onEnrollKey))
            }
            if let onMergeInto, !mergeTargets.isEmpty {
                let targetEntries = mergeTargets.map { target in
                    NativeMenuEntry.action(title: target.name, symbol: "server.rack") {
                        onMergeInto(target)
                    }
                }
                items.append(.submenu(
                    title: "合并入口到…",
                    symbol: "arrow.triangle.merge",
                    color: .systemIndigo,
                    children: targetEntries
                ))
            }
        }

        if let onRemove {
            items.append(.divider)
            items.append(.action(
                title: "删除主机",
                symbol: "trash",
                color: .systemRed,
                isDestructive: true,
                handler: onRemove
            ))
        }

        return items
    }
}

extension View {
    /// Attaches an authentic macOS AppKit right-click context menu without interfering with
    /// SwiftUI left-clicks, buttons, hover states, or scroll gestures.
    func nativeContextMenu(_ buildEntries: @escaping () -> [NativeMenuEntry]) -> some View {
        overlay(NativeContextMenuOverlay(buildEntries: buildEntries))
    }
}

private struct NativeContextMenuOverlay: NSViewRepresentable {
    let buildEntries: () -> [NativeMenuEntry]

    func makeNSView(context: Context) -> RightClickCatcherView {
        let view = RightClickCatcherView()
        view.buildEntries = buildEntries
        return view
    }

    func updateNSView(_ nsView: RightClickCatcherView, context: Context) {
        nsView.buildEntries = buildEntries
    }
}

private final class MenuActionTrampoline: NSObject {
    let handler: () -> Void
    init(_ handler: @escaping () -> Void) {
        self.handler = handler
    }

    @objc func invoke(_ sender: Any?) {
        handler()
    }
}

private final class RightClickCatcherView: NSView {
    var buildEntries: (() -> [NativeMenuEntry])?
    private var retainedTargets: [MenuActionTrampoline] = []

    override var mouseDownCanMoveWindow: Bool { false }

    /// Pass ALL events except right-click / Control+click straight through to underlying SwiftUI views.
    override func hitTest(_ point: NSPoint) -> NSView? {
        guard bounds.contains(convert(point, from: superview)) else { return nil }
        if let event = NSApp.currentEvent,
           event.type == .rightMouseDown
            || (event.type == .leftMouseDown && event.modifierFlags.contains(.control))
        {
            return self
        }
        return nil
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        guard let buildEntries else { return nil }
        retainedTargets.removeAll()
        let entries = buildEntries()
        guard !entries.isEmpty else { return nil }
        return buildNSMenu(from: entries)
    }

    private func buildNSMenu(from entries: [NativeMenuEntry]) -> NSMenu {
        let menu = NSMenu()
        menu.autoenablesItems = false

        for entry in entries {
            switch entry {
            case .section(let title):
                menu.addItem(NSMenuItem.sectionHeader(title: title))

            case .divider:
                menu.addItem(NSMenuItem.separator())

            case .action(let title, let symbol, let color, let isDestructive, let isChecked, let isEnabled, let customImage, let handler):
                let trampoline = MenuActionTrampoline(handler)
                retainedTargets.append(trampoline)
                let item = NSMenuItem(
                    title: title,
                    action: isEnabled ? #selector(MenuActionTrampoline.invoke(_:)) : nil,
                    keyEquivalent: ""
                )
                item.target = isEnabled ? trampoline : nil
                item.isEnabled = isEnabled
                item.state = isChecked ? .on : .off
                if let customImage {
                    let resized = (customImage.copy() as? NSImage) ?? customImage
                    resized.size = NSSize(width: 16, height: 16)
                    item.image = resized
                } else if !symbol.isEmpty {
                    item.image = symbolImage(named: symbol, color: isDestructive ? .systemRed : color)
                }
                if isDestructive && isEnabled {
                    item.attributedTitle = NSAttributedString(
                        string: title,
                        attributes: [
                            .foregroundColor: NSColor.systemRed,
                            .font: NSFont.menuFont(ofSize: 0)
                        ]
                    )
                }
                menu.addItem(item)

            case .submenu(let title, let symbol, let color, let children):
                let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
                item.image = symbolImage(named: symbol, color: color)
                item.submenu = buildNSMenu(from: children)
                menu.addItem(item)
            }
        }
        return menu
    }

    private func symbolImage(named symbol: String, color: NSColor?) -> NSImage? {
        guard let base = NSImage(systemSymbolName: symbol, accessibilityDescription: nil) else {
            return nil
        }
        let sizeConfig = NSImage.SymbolConfiguration(pointSize: 13, weight: .regular)
        if let color {
            let colorConfig = NSImage.SymbolConfiguration(paletteColors: [color])
            let img = base.withSymbolConfiguration(sizeConfig.applying(colorConfig)) ?? base
            img.isTemplate = false
            return img
        } else {
            let img = base.withSymbolConfiguration(sizeConfig) ?? base
            img.isTemplate = true
            return img
        }
    }
}
