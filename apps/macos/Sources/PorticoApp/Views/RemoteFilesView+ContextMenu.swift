import AppKit
import SwiftUI

/// Pure, unit-testable shell/SCP command formatters used by Remote Files context menus.
enum RemotePathCommandFormatter {
    static func shellSingleQuote(_ raw: String) -> String {
        "'\(raw.replacingOccurrences(of: "'", with: "'\"'\"'"))'"
    }

    static func sshTargetSpec(user: String, address: String, port: UInt16?) -> (spec: String, portFlag: String) {
        let userPrefix = user.isEmpty ? "" : "\(user)@"
        let pFlag: String
        if let port, port != 22 {
            pFlag = "-P \(port) "
        } else {
            pFlag = ""
        }
        return ("\(userPrefix)\(address)", pFlag)
    }

    static func scpDownloadCommand(
        user: String,
        address: String,
        port: UInt16?,
        remotePath: String,
        isDirectory: Bool
    ) -> String {
        let (spec, portFlag) = sshTargetSpec(user: user, address: address, port: port)
        let recFlag = isDirectory ? "-r " : ""
        return "scp \(portFlag)\(recFlag)\(spec):\(shellSingleQuote(remotePath)) ."
    }

    static func sshRemotePath(user: String, address: String, remotePath: String) -> String {
        let userPrefix = user.isEmpty ? "" : "\(user)@"
        return "\(userPrefix)\(address):\(remotePath)"
    }

    static func shellCdCommand(dir: String) -> String {
        "cd \(shellSingleQuote(dir))"
    }
}

extension RemoteFilesView {
    private var activeSshAddressAndPort: (address: String, port: UInt16?) {
        if let active = store.snapshots[host.id]?.active_endpoint {
            return (active.address, active.port)
        }
        if let ep = host.endpoints.first {
            return (ep.address, ep.port)
        }
        return (host.name, nil)
    }

    private func buildOpenWithSubmenu(for entry: RemoteFileEntry) -> NativeMenuEntry {
        let preferredURL = LocalOpenWithRegistry.shared.preferredAppURL(forFileName: entry.name)
        let candidates = LocalOpenWithRegistry.shared.candidateApps(forFileName: entry.name, limit: 8)
        let extLabel = entry.fileExtension.isEmpty ? "此类文件" : ".\(entry.fileExtension)"

        var children: [NativeMenuEntry] = [
            .action(
                title: "系统默认软件",
                symbol: "macwindow",
                isChecked: preferredURL == nil
            ) {
                openFileInDefaultApp(entry, applicationURL: nil)
            }
        ]

        if !candidates.isEmpty {
            children.append(.divider)
            for app in candidates {
                let isDefault = preferredURL?.standardizedFileURL == app.url.standardizedFileURL
                let icon = NSWorkspace.shared.icon(forFile: app.url.path)
                children.append(
                    .action(
                        title: isDefault ? "\(app.name)（默认）" : app.name,
                        symbol: "app",
                        isChecked: isDefault,
                        customImage: icon
                    ) {
                        openFileInDefaultApp(entry, applicationURL: app.url)
                    }
                )
            }
        }

        children.append(.divider)
        children.append(
            .action(title: "选择其他本机应用打开…", symbol: "app.badge.plus") {
                pickCustomAppAndOpen(entry)
            }
        )

        if preferredURL != nil {
            children.append(
                .action(title: "重置 \(extLabel) 为系统默认", symbol: "arrow.counterclockwise") {
                    LocalOpenWithRegistry.shared.setPreferredApp(nil, forFileName: entry.name)
                    store.showToast("已恢复 \(extLabel) 使用系统默认软件打开")
                }
            )
        }

        return .submenu(title: "打开方式", symbol: "arrow.up.forward.app", children: children)
    }

    private func buildViewModeSubmenu() -> NativeMenuEntry {
        var children: [NativeMenuEntry] = RemoteFilesViewMode.allCases.map { mode in
            .action(
                title: "\(mode.title)视图 (\(mode.shortcutHint))",
                symbol: mode.symbol,
                isChecked: viewMode == mode
            ) {
                withAnimation(.spring(response: 0.24, dampingFraction: 0.88)) {
                    viewMode = mode
                    coordinator.preferredViewMode = mode
                }
            }
        }
        children.append(.divider)
        children.append(
            .action(
                title: "显示隐藏文件 (⌘⇧.)",
                symbol: showHidden ? "eye" : "eye.slash",
                isChecked: showHidden
            ) {
                withAnimation(.easeOut(duration: 0.14)) { showHidden.toggle() }
            }
        )
        if viewMode != .columns {
            children.append(
                .action(
                    title: "显示右侧信息面板 (⌘I)",
                    symbol: "sidebar.right",
                    isChecked: showQuickInspector
                ) {
                    withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                        showQuickInspector.toggle()
                    }
                }
            )
        }
        return .submenu(title: "查看方式", symbol: viewMode.symbol, children: children)
    }

    private func buildSortSubmenu() -> NativeMenuEntry {
        var children: [NativeMenuEntry] = RemoteFileSortField.allCases.map { field in
            .action(
                title: "按\(field.title)",
                symbol: sortField == field ? (sortAscending ? "arrow.up" : "arrow.down") : "line.3.horizontal.decrease",
                isChecked: sortField == field
            ) {
                toggleSort(field)
            }
        }
        children.append(.divider)
        children.append(
            .action(title: "升序排列 (A → Z)", symbol: "arrow.up", isChecked: sortAscending) {
                withAnimation(.easeOut(duration: 0.16)) { sortAscending = true }
            }
        )
        children.append(
            .action(title: "降序排列 (Z → A)", symbol: "arrow.down", isChecked: !sortAscending) {
                withAnimation(.easeOut(duration: 0.16)) { sortAscending = false }
            }
        )
        return .submenu(title: "排序方式", symbol: "arrow.up.arrow.down", children: children)
    }

    private func buildListColumnsSubmenu() -> NativeMenuEntry {
        let visibleCols = RemoteFilesListColumn.decodeVisible(visibleListColumnsRaw)
        var children: [NativeMenuEntry] = [
            .action(title: "名称（必显）", symbol: "textformat", isChecked: true, isEnabled: false) {}
        ]
        for col in RemoteFilesListColumn.allCases {
            let isShown = visibleCols.contains(col)
            children.append(
                .action(title: col.title, symbol: "tablecells", isChecked: isShown) {
                    var next = visibleCols
                    if isShown { next.remove(col) } else { next.insert(col) }
                    visibleListColumnsRaw = RemoteFilesListColumn.encodeVisible(next)
                }
            )
        }
        children.append(.divider)
        children.append(
            .action(title: "重置默认列与列宽", symbol: "arrow.counterclockwise") {
                visibleListColumnsRaw = RemoteFilesListColumn.defaultStorageValue
                storedListNameWidth = 0
            }
        )
        return .submenu(title: "列表显示列", symbol: "tablecells", children: children)
    }

    private func buildCopyInfoSubmenu(
        remotePath: String,
        fileName: String?,
        isDirectory: Bool
    ) -> NativeMenuEntry {
        let (addr, port) = activeSshAddressAndPort
        let scpCmd = RemotePathCommandFormatter.scpDownloadCommand(
            user: host.username,
            address: addr,
            port: port,
            remotePath: remotePath,
            isDirectory: isDirectory
        )
        let sshPath = RemotePathCommandFormatter.sshRemotePath(
            user: host.username,
            address: addr,
            remotePath: remotePath
        )

        var children: [NativeMenuEntry] = [
            .action(title: isDirectory ? "复制目录绝对路径" : "复制文件绝对路径", symbol: "link") {
                store.copyText(remotePath, toast: "已复制路径 \(remotePath)")
            }
        ]
        if let fileName {
            children.append(
                .action(title: "复制名称（\(fileName)）", symbol: "textformat") {
                    store.copyText(fileName, toast: "已复制名称 \(fileName)")
                }
            )
            let parent = parentRemotePath(remotePath)
            children.append(
                .action(title: "复制所在目录路径", symbol: "folder") {
                    store.copyText(parent, toast: "已复制目录 \(parent)")
                }
            )
        }
        children.append(.divider)
        children.append(
            .action(title: "复制 SCP 下载命令", symbol: "terminal") {
                store.copyText(scpCmd, toast: "已复制 SCP 下载命令")
            }
        )
        children.append(
            .action(title: "复制 SSH 路径（user@host:path）", symbol: "network") {
                store.copyText(sshPath, toast: "已复制 \(sshPath)")
            }
        )
        if isDirectory {
            let cdCmd = RemotePathCommandFormatter.shellCdCommand(dir: remotePath)
            children.append(
                .action(title: "复制终端 cd 命令", symbol: "chevron.right.square") {
                    store.copyText(cdCmd, toast: "已复制 \(cdCmd)")
                }
            )
        }
        return .submenu(title: "复制路径与命令", symbol: "doc.on.doc", children: children)
    }

    private func pasteActionTitle(targetLabel: String) -> (title: String, enabled: Bool) {
        if let clip = coordinator.clipboard {
            return ("粘贴「\(clip.summaryName)」\(targetLabel) (⌘V)", true)
        }
        return ("粘贴\(targetLabel) (⌘V)", false)
    }

    // MARK: - 1. Blank Directory Space Right-Click Menu
    func buildDirectoryContextMenu(for dir: String) -> [NativeMenuEntry] {
        let normDir = normalizeRemotePath(dir)
        let pasteSpec = pasteActionTitle(targetLabel: "到此目录")
        let hasEntries = !displayedEntries.isEmpty

        var items: [NativeMenuEntry] = [
            .action(title: "新建文件夹… (⌘⇧N)", symbol: "folder.badge.plus") {
                createTargetDir = normDir
                newFolderName = ""
                showNewFolderSheet = true
            },
            .action(title: "新建空文件…", symbol: "doc.badge.plus") {
                createTargetDir = normDir
                newFileName = ""
                showNewFileSheet = true
            },
            .action(title: "新建软链接 (ln -s)…", symbol: "link.badge.plus") {
                createTargetDir = normDir
                symlinkTargetDraft = ""
                symlinkLinkNameDraft = ""
                showSymlinkSheet = true
            },
            .action(title: "上传本地文件到此目录…", symbol: "square.and.arrow.up") {
                pickLocalFilesToUpload(into: normDir)
            },
            .divider,
            .action(title: pasteSpec.title, symbol: "doc.on.clipboard", isEnabled: pasteSpec.enabled) {
                Task {
                    if let msg = await coordinator.paste(into: host, targetDir: normDir, allHosts: store.hosts, client: store.client) {
                        store.showToast(msg)
                    } else {
                        store.showToast("剪贴板暂无可粘贴的远程或本机文件")
                    }
                }
            },
            .action(title: "全选当前目录 (⌘A)", symbol: "checkmark.circle", isEnabled: hasEntries) {
                selectedPaths = Set(displayedEntries.map(\.path))
                primarySelectedPath = displayedEntries.first?.path
            },
            .action(title: "在当前目录查找 / 递归搜索 (⌘F)", symbol: "magnifyingglass") {
                isSearchFocused = true
            },
            .divider,
            buildViewModeSubmenu(),
            buildSortSubmenu(),
            buildListColumnsSubmenu(),
            .divider
        ]

        if normDir != "/" {
            items.append(
                .action(title: "返回上级目录 (⌘↑)", symbol: "chevron.up") {
                    navigate(to: parentRemotePath(normDir), recordHistory: true)
                }
            )
        }
        items.append(
            .action(title: "刷新此目录 (⌘R)", symbol: "arrow.clockwise") {
                Task { _ = await coordinator.loadDirectory(host: host, path: normDir, client: store.client, force: true) }
            }
        )
        items.append(
            .action(title: "编辑路径 (⌘L)", symbol: "pencil.line") {
                beginEditingPath()
            }
        )
        if let onOpenNewWindow {
            items.append(
                .action(title: "在新窗口中打开此目录", symbol: "macwindow.badge.plus") {
                    onOpenNewWindow(host.id, normDir)
                }
            )
        }
        items.append(
            .action(title: "统计当前目录大小 (du)", symbol: "internaldrive") {
                Task {
                    do {
                        let res = try await coordinator.calculateDirSize(host: host, path: normDir, client: store.client)
                        store.showToast("目录 \(normDir) 占用 \(formatFileSize(res.totalBytes))")
                    } catch {
                        store.showToast("统计目录大小失败：\(error.localizedDescription)")
                    }
                }
            }
        )

        items.append(.divider)
        items.append(buildCopyInfoSubmenu(remotePath: normDir, fileName: nil, isDirectory: true))
        items.append(
            .action(title: "在此目录打开内嵌终端", symbol: "apple.terminal") {
                Task { await store.launchTerminal(for: host, workingDir: normDir, docked: true) }
            }
        )
        items.append(
            .action(title: "在此目录打开外部终端", symbol: "arrow.up.forward.square", color: .systemTeal) {
                Task { await store.launchExternalTerminal(for: host, workingDir: normDir) }
            }
        )
        return items
    }

    // MARK: - 2. File & Folder Right-Click Menu
    func buildContextMenu(for entry: RemoteFileEntry, in dir: String) -> [NativeMenuEntry] {
        let targets = selectedPaths.contains(entry.path) && selectedEntries.count > 1 ? selectedEntries : [entry]
        let multiSuffix = targets.count > 1 ? "（\(targets.count) 项）" : ""
        let newTargetDir = (targets.count == 1 && entry.isDirectory) ? entry.path : dir
        let pasteSpec = pasteActionTitle(targetLabel: targets.count == 1 && entry.isDirectory ? "到此文件夹" : "到当前目录")
        var items: [NativeMenuEntry] = []

        if targets.count == 1 {
            if entry.isDirectory {
                items.append(.action(title: "打开目录", symbol: "folder") {
                    navigate(to: entry.path, recordHistory: true)
                })
                if let onOpenNewWindow {
                    items.append(.action(title: "在新窗口中打开此目录", symbol: "macwindow.badge.plus") {
                        onOpenNewWindow(host.id, entry.path)
                    })
                }
            } else {
                let preferredName = LocalOpenWithRegistry.shared.preferredAppName(forFileName: entry.name)
                items.append(.action(
                    title: preferredName.map { "用 \($0) 打开编辑" } ?? "用系统默认软件打开编辑",
                    symbol: "square.and.pencil"
                ) {
                    openFileInDefaultApp(entry)
                })
                items.append(buildOpenWithSubmenu(for: entry))
            }
            if entry.isSymlink {
                items.append(.action(title: "跳转到软链接目标", symbol: "arrow.right.circle") {
                    followSymlink(entry)
                })
            }
        }

        items.append(.action(title: "下载到 ~/Downloads\(multiSuffix)", symbol: "arrow.down.circle") {
            Task {
                let msg = await coordinator.enqueueDownloads(from: host, entries: targets, client: store.client)
                store.showToast(msg)
            }
        })

        items.append(.divider)
        items.append(.submenu(
            title: targets.count == 1 && entry.isDirectory ? "在此文件夹中新建" : "新建",
            symbol: "plus.circle",
            children: [
                .action(title: "新建文件夹… (⌘⇧N)", symbol: "folder.badge.plus") {
                    createTargetDir = newTargetDir
                    newFolderName = ""
                    showNewFolderSheet = true
                },
                .action(title: "新建空文件…", symbol: "doc.badge.plus") {
                    createTargetDir = newTargetDir
                    newFileName = ""
                    showNewFileSheet = true
                },
                .action(title: "新建软链接 (ln -s)…", symbol: "link.badge.plus") {
                    createTargetDir = newTargetDir
                    symlinkTargetDraft = entry.path
                    symlinkLinkNameDraft = "\(entry.name)_link"
                    showSymlinkSheet = true
                },
                .action(title: "上传本地文件到此目录…", symbol: "square.and.arrow.up") {
                    pickLocalFilesToUpload(into: newTargetDir)
                }
            ]
        ))

        items.append(.action(title: "复制\(multiSuffix) (⌘C)", symbol: "doc.on.doc") { copyEntries(targets) })
        items.append(.action(title: "剪切 / 移动\(multiSuffix) (⌘X)", symbol: "scissors") { cutEntries(targets) })
        items.append(.action(title: pasteSpec.title, symbol: "doc.on.clipboard", isEnabled: pasteSpec.enabled) {
            Task {
                if let msg = await coordinator.paste(into: host, targetDir: newTargetDir, allHosts: store.hosts, client: store.client) {
                    store.showToast(msg)
                } else {
                    store.showToast("剪贴板暂无可粘贴的远程或本机文件")
                }
            }
        })

        if targets.count == 1 {
            items.append(.action(title: "重命名… (F2)", symbol: "pencil") {
                renameDraft = entry.name
                renamingEntry = entry
            })
        }

        items.append(.action(title: "压缩归档\(multiSuffix)…", symbol: "archivebox") {
            archiveNameDraft = ""
            archiveFormat = "tar_gz"
            archiveTargets = targets
        })
        if targets.count == 1 && entry.isExtractableArchive {
            items.append(.action(title: "解压到当前目录", symbol: "arrow.up.bin") {
                extractArchive(entry)
            })
        }

        items.append(.divider)
        if targets.count == 1 {
            items.append(.action(title: "显示简介 (⌘I)", symbol: "info.circle") {
                selectSingle(entry)
                withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
                    showQuickInspector = true
                }
            })
            items.append(.action(title: "修改权限 (chmod)…", symbol: "lock.shield") {
                chmodEntry = entry
            })
            if entry.isDirectory {
                items.append(.action(title: "计算文件夹大小 (du)", symbol: "internaldrive") {
                    computeDirSize(entry)
                })
            }
            items.append(.action(title: "创建指向此项的软链接…", symbol: "link.badge.plus") {
                createTargetDir = dir
                symlinkTargetDraft = entry.path
                symlinkLinkNameDraft = "\(entry.name)_link"
                showSymlinkSheet = true
            })
            items.append(buildCopyInfoSubmenu(remotePath: entry.path, fileName: entry.name, isDirectory: entry.isDirectory))
        }

        let termDir = entry.isDirectory ? entry.path : dir
        items.append(.action(title: "在此目录打开内嵌终端", symbol: "apple.terminal") {
            Task { await store.launchTerminal(for: host, workingDir: termDir, docked: true) }
        })
        items.append(.action(title: "在此目录打开外部终端", symbol: "arrow.up.forward.square", color: .systemTeal) {
            Task { await store.launchExternalTerminal(for: host, workingDir: termDir) }
        })

        items.append(.divider)
        items.append(.action(title: "删除\(multiSuffix)… (⌘⌫)", symbol: "trash", color: .systemRed, isDestructive: true) {
            deletingEntries = targets
        })
        return items
    }
}
