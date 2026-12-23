import AppKit
import SwiftUI

/// Pure, unit-testable layout math for List View column sizing.
/// Every column divider sits on the RIGHT edge of the column it resizes (`direction: +1`),
/// matching native macOS Finder (`NSTableView`): dragging the divider between `名称` and `权限`
/// resizes `名称`; dragging between `权限` and `大小` resizes `权限` while `名称` stays still.
enum RemoteFilesListLayout {
    static let horizontalInset: CGFloat = 18
    static let handleWidth: CGFloat = 7
    static let cellHorizontalPadding: CGFloat = 16 // 8pt leading + 8pt trailing
    static let minNameWidth: CGFloat = 160
    static let maxNameWidth: CGFloat = 960
    static let defaultFallbackNameWidth: CGFloat = 280

    static func otherColumnsTotalWidth(
        visibleColumns: Set<RemoteFilesListColumn>,
        widths: [RemoteFilesListColumn: CGFloat]
    ) -> CGFloat {
        RemoteFilesListColumn.allCases
            .filter { visibleColumns.contains($0) }
            .reduce(CGFloat(0)) { acc, col in
                let colW = widths[col] ?? CGFloat(col.defaultWidth)
                return acc + colW + cellHorizontalPadding + handleWidth
            }
    }

    static func effectiveNameWidth(
        storedNameWidth: CGFloat,
        viewportWidth: CGFloat,
        visibleColumns: Set<RemoteFilesListColumn>,
        widths: [RemoteFilesListColumn: CGFloat]
    ) -> CGFloat {
        if storedNameWidth >= minNameWidth {
            return min(max(storedNameWidth, minNameWidth), maxNameWidth)
        }
        let others = otherColumnsTotalWidth(visibleColumns: visibleColumns, widths: widths)
        // Reserve leading/trailing inset (36) + Name trailing padding (8) + Name right handle (7)
        let autoFit = viewportWidth - horizontalInset * 2 - 8 - handleWidth - others
        return min(max(autoFit, 220), maxNameWidth)
    }

    static func totalContentWidth(
        nameWidth: CGFloat,
        viewportWidth: CGFloat,
        visibleColumns: Set<RemoteFilesListColumn>,
        widths: [RemoteFilesListColumn: CGFloat]
    ) -> CGFloat {
        let others = otherColumnsTotalWidth(visibleColumns: visibleColumns, widths: widths)
        let columnsSum = horizontalInset * 2 + nameWidth + 8 + handleWidth + others
        return max(viewportWidth, columnsSum)
    }
}

// MARK: - Resizable, Customizable macOS Finder-Style Detailed List View (⌘2)
struct RemoteFilesListModeView: View {
    let entries: [RemoteFileEntry]
    let currentDir: String
    let primarySelectedPath: String?
    var showRelativePathHint: Bool = false
    var highlightQuery: String = ""
    var highlightUseRegex: Bool = false
    @Binding var sortField: RemoteFileSortField
    @Binding var sortAscending: Bool
    let callbacks: RemoteFileRowCallbacks

    @AppStorage("portico.files.visibleListColumns") private var visibleColumnsRaw: String = RemoteFilesListColumn.defaultStorageValue
    @AppStorage("portico.listCol.name") private var storedNameWidth: Double = 0
    @AppStorage("portico.listCol.perm") private var permWidth: Double = RemoteFilesListColumn.permissions.defaultWidth
    @AppStorage("portico.listCol.owner") private var ownerWidth: Double = RemoteFilesListColumn.owner.defaultWidth
    @AppStorage("portico.listCol.size") private var sizeWidth: Double = RemoteFilesListColumn.size.defaultWidth
    @AppStorage("portico.listCol.mod") private var modWidth: Double = RemoteFilesListColumn.modified.defaultWidth
    @AppStorage("portico.listCol.kind") private var kindWidth: Double = RemoteFilesListColumn.kind.defaultWidth

    private var visibleColumns: Set<RemoteFilesListColumn> {
        RemoteFilesListColumn.decodeVisible(visibleColumnsRaw)
    }

    private var orderedVisibleColumns: [RemoteFilesListColumn] {
        RemoteFilesListColumn.allCases.filter { visibleColumns.contains($0) }
    }

    private var columnWidthMap: [RemoteFilesListColumn: CGFloat] {
        [
            .permissions: CGFloat(permWidth),
            .owner: CGFloat(ownerWidth),
            .size: CGFloat(sizeWidth),
            .modified: CGFloat(modWidth),
            .kind: CGFloat(kindWidth)
        ]
    }

    private func toggleColumn(_ col: RemoteFilesListColumn) {
        var next = visibleColumns
        if next.contains(col) {
            next.remove(col)
        } else {
            next.insert(col)
        }
        visibleColumnsRaw = RemoteFilesListColumn.encodeVisible(next)
    }

    private func resetColumnsAndWidths() {
        withAnimation(.spring(response: 0.22, dampingFraction: 0.88)) {
            visibleColumnsRaw = RemoteFilesListColumn.defaultStorageValue
            storedNameWidth = 0
            permWidth = RemoteFilesListColumn.permissions.defaultWidth
            ownerWidth = RemoteFilesListColumn.owner.defaultWidth
            sizeWidth = RemoteFilesListColumn.size.defaultWidth
            modWidth = RemoteFilesListColumn.modified.defaultWidth
            kindWidth = RemoteFilesListColumn.kind.defaultWidth
        }
    }

    private func widthBinding(for col: RemoteFilesListColumn) -> Binding<CGFloat> {
        switch col {
        case .permissions:
            return Binding(get: { CGFloat(permWidth) }, set: { permWidth = Double($0) })
        case .owner:
            return Binding(get: { CGFloat(ownerWidth) }, set: { ownerWidth = Double($0) })
        case .size:
            return Binding(get: { CGFloat(sizeWidth) }, set: { sizeWidth = Double($0) })
        case .modified:
            return Binding(get: { CGFloat(modWidth) }, set: { modWidth = Double($0) })
        case .kind:
            return Binding(get: { CGFloat(kindWidth) }, set: { kindWidth = Double($0) })
        }
    }

    private func nameWidthBinding(viewportWidth: CGFloat) -> Binding<CGFloat> {
        Binding(
            get: {
                RemoteFilesListLayout.effectiveNameWidth(
                    storedNameWidth: CGFloat(storedNameWidth),
                    viewportWidth: viewportWidth,
                    visibleColumns: visibleColumns,
                    widths: columnWidthMap
                )
            },
            set: { newWidth in
                storedNameWidth = Double(newWidth)
            }
        )
    }

    private func headerContextMenu() -> [NativeMenuEntry] {
        var items: [NativeMenuEntry] = [
            .action(title: "名称（必显）", symbol: "textformat", isChecked: true, isEnabled: false) {}
        ]
        for col in RemoteFilesListColumn.allCases {
            let isOn = visibleColumns.contains(col)
            items.append(
                .action(
                    title: col.title,
                    symbol: "tablecells",
                    isChecked: isOn
                ) {
                    toggleColumn(col)
                }
            )
        }
        items.append(.divider)
        items.append(
            .action(title: "重置默认列与列宽", symbol: "arrow.counterclockwise") {
                resetColumnsAndWidths()
            }
        )
        return items
    }

    var body: some View {
        GeometryReader { geo in
            let cols = orderedVisibleColumns
            let currentNameW = RemoteFilesListLayout.effectiveNameWidth(
                storedNameWidth: CGFloat(storedNameWidth),
                viewportWidth: geo.size.width,
                visibleColumns: visibleColumns,
                widths: columnWidthMap
            )
            let defaultAutoNameW = RemoteFilesListLayout.effectiveNameWidth(
                storedNameWidth: 0,
                viewportWidth: geo.size.width,
                visibleColumns: visibleColumns,
                widths: columnWidthMap
            )
            let contentWidth = RemoteFilesListLayout.totalContentWidth(
                nameWidth: currentNameW,
                viewportWidth: geo.size.width,
                visibleColumns: visibleColumns,
                widths: columnWidthMap
            )

            ScrollView(.horizontal, showsIndicators: contentWidth > geo.size.width + 2) {
                VStack(spacing: 0) {
                    // Sortable & Resizable Column Headers (every divider resizes the column on its LEFT)
                    HStack(spacing: 0) {
                        sortHeader(.name, alignment: .leading)
                            .frame(width: currentNameW, alignment: .leading)
                            .padding(.trailing, 8)

                        ColumnResizeHandle(
                            width: nameWidthBinding(viewportWidth: geo.size.width),
                            minWidth: RemoteFilesListLayout.minNameWidth,
                            maxWidth: RemoteFilesListLayout.maxNameWidth,
                            defaultWidth: defaultAutoNameW,
                            direction: 1,
                            visibleHeight: 16
                        )

                        ForEach(cols) { col in
                            let colAlignment: Alignment = (col == .permissions || col == .owner) ? .leading : .trailing
                            let colW = columnWidthMap[col] ?? CGFloat(col.defaultWidth)

                            sortHeader(col.sortField, alignment: colAlignment)
                                .frame(width: colW, alignment: colAlignment)
                                .padding(.horizontal, 8)

                            ColumnResizeHandle(
                                width: widthBinding(for: col),
                                minWidth: col.minWidth,
                                maxWidth: col.maxWidth,
                                defaultWidth: CGFloat(col.defaultWidth),
                                direction: 1,
                                visibleHeight: 16
                            )
                        }

                        Spacer(minLength: 0)
                    }
                    .padding(.horizontal, RemoteFilesListLayout.horizontalInset)
                    .frame(width: contentWidth, height: 30, alignment: .leading)
                    .background(PorticoTheme.subBg.opacity(0.55))
                    .nativeContextMenu { headerContextMenu() }

                    Rectangle()
                        .fill(PorticoTheme.divider)
                        .frame(width: contentWidth, height: 1)

                    ScrollViewReader { proxy in
                        ScrollView(.vertical) {
                            LazyVStack(spacing: 0) {
                                ForEach(Array(entries.enumerated()), id: \.element.id) { idx, entry in
                                    GuideLineListRow(
                                        entry: entry,
                                        currentDir: currentDir,
                                        showRelativePathHint: showRelativePathHint,
                                        highlightQuery: highlightQuery,
                                        highlightUseRegex: highlightUseRegex,
                                        nameWidth: currentNameW,
                                        visibleColumns: cols,
                                        columnWidths: columnWidthMap,
                                        contentWidth: contentWidth,
                                        isStriped: idx % 2 == 1,
                                        isSelected: callbacks.isSelected(entry),
                                        isCut: callbacks.isCut(entry),
                                        isCopied: callbacks.isCopied(entry),
                                        isEditing: callbacks.isEditing(entry),
                                        computedSize: callbacks.computedDirSize(entry),
                                        isComputingSize: callbacks.isComputingDirSize(entry),
                                        onSelect: { mods in callbacks.onSelect(entry, mods) },
                                        onOpen: { callbacks.onOpen(entry) },
                                        onDragProvider: { callbacks.onDragProvider(entry, parentRemotePath(entry.path)) },
                                        onContextMenu: { callbacks.onContextMenu(entry, parentRemotePath(entry.path)) }
                                    )
                                    .id(entry.path)

                                    Rectangle()
                                        .fill(PorticoTheme.divider.opacity(0.85))
                                        .frame(width: contentWidth, height: 1)
                                }
                            }
                            .frame(minWidth: contentWidth, maxWidth: contentWidth, minHeight: max(120, geo.size.height - 31), alignment: .topLeading)
                            .contentShape(Rectangle())
                            .onTapGesture { callbacks.onClearSelection() }
                        }
                        .nativeContextMenu { callbacks.onDirectoryContextMenu(currentDir) }
                        .onChange(of: primarySelectedPath) { _, newPath in
                            if let newPath {
                                withAnimation(.easeOut(duration: 0.14)) {
                                    proxy.scrollTo(newPath, anchor: .center)
                                }
                            }
                        }
                    }
                }
                .frame(width: contentWidth, height: geo.size.height, alignment: .topLeading)
            }
        }
    }

    private func sortHeader(_ field: RemoteFileSortField, alignment: Alignment) -> some View {
        let active = sortField == field
        return Button {
            withAnimation(.easeOut(duration: 0.16)) {
                if sortField == field {
                    sortAscending.toggle()
                } else {
                    sortField = field
                    sortAscending = true
                }
            }
        } label: {
            HStack(spacing: 3) {
                if alignment == .trailing { Spacer(minLength: 0) }
                Text(field.title)
                    .font(.system(size: 11, weight: active ? .semibold : .medium))
                    .foregroundStyle(active ? PorticoTheme.textPrimary : PorticoTheme.textTertiary)
                    .lineLimit(1)
                if active {
                    Image(systemName: sortAscending ? "chevron.up" : "chevron.down")
                        .font(.system(size: 8.5, weight: .semibold))
                        .foregroundStyle(PorticoTheme.textSecondary)
                }
                if alignment == .leading { Spacer(minLength: 0) }
            }
            .frame(maxHeight: .infinity)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .focusEffectDisabled()
        .help("点击按\(field.title)排序 · 右键表头自定义显示列")
    }
}

private struct GuideLineListRow: View {
    let entry: RemoteFileEntry
    let currentDir: String
    let showRelativePathHint: Bool
    let highlightQuery: String
    let highlightUseRegex: Bool
    let nameWidth: CGFloat
    let visibleColumns: [RemoteFilesListColumn]
    let columnWidths: [RemoteFilesListColumn: CGFloat]
    let contentWidth: CGFloat
    let isStriped: Bool
    let isSelected: Bool
    let isCut: Bool
    let isCopied: Bool
    let isEditing: Bool
    let computedSize: ComputedDirSize?
    let isComputingSize: Bool
    let onSelect: (NSEvent.ModifierFlags) -> Void
    let onOpen: () -> Void
    let onDragProvider: () -> NSItemProvider
    let onContextMenu: () -> [NativeMenuEntry]

    @State private var isHovered = false

    private var rowBackground: Color {
        if isSelected { return PorticoTheme.navActive }
        if isHovered { return PorticoTheme.navHover }
        return isStriped ? PorticoTheme.subBg.opacity(0.42) : Color.clear
    }

    private var sizeLabel: String {
        if entry.isDirectory {
            if isComputingSize { return "计算中…" }
            if let computed = computedSize { return formatFileSize(computed.totalBytes) }
            return "—"
        }
        return formatFileSize(entry.sizeBytes)
    }

    private var ownerLabel: String {
        let u = entry.owner.isEmpty ? "—" : entry.owner
        let g = entry.group.isEmpty ? "" : ":\(entry.group)"
        return u + g
    }

    private var parentHint: String? {
        guard showRelativePathHint else { return nil }
        let parent = parentRemotePath(entry.path)
        if parent == currentDir { return nil }
        if currentDir != "/", parent.hasPrefix(currentDir + "/") {
            return String(parent.dropFirst(currentDir.count + 1))
        }
        return parent
    }

    var body: some View {
        HStack(spacing: 0) {
            HStack(spacing: 8) {
                FileTypeIconView(entry: entry, size: 13.5)

                highlightedFilenameText(
                    entry.name,
                    query: highlightQuery,
                    useRegex: highlightUseRegex,
                    baseColor: entry.isHidden
                        ? PorticoTheme.textTertiary
                        : (isSelected ? PorticoTheme.textPrimary : PorticoTheme.textSecondary)
                )
                .font(.system(size: 12.5, weight: isSelected ? .medium : .regular))
                .lineLimit(1)
                .truncationMode(.middle)

                if let hint = parentHint {
                    Text(hint)
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                        .truncationMode(.head)
                }

                if let target = entry.symlinkTarget {
                    Text("→ \(target)")
                        .font(PorticoTheme.monoSmall)
                        .foregroundStyle(PorticoTheme.textTertiary)
                        .lineLimit(1)
                }

                if isEditing {
                    badgePill("编辑中", color: PorticoTheme.healthy, bg: PorticoTheme.subBg)
                } else if isCut {
                    badgePill("待移动", color: PorticoTheme.warn, bg: PorticoTheme.warnSoft)
                } else if isCopied {
                    badgePill("已复制", color: PorticoTheme.textSecondary, bg: PorticoTheme.subBg)
                }

                Spacer(minLength: 4)
            }
            .frame(width: nameWidth, alignment: .leading)
            .padding(.trailing, 8)
            .clipped()

            subtleColGuide

            ForEach(visibleColumns) { col in
                let colW = columnWidths[col] ?? CGFloat(col.defaultWidth)
                columnCell(col, width: colW)
                subtleColGuide
            }

            Spacer(minLength: 0)
        }
        .padding(.horizontal, RemoteFilesListLayout.horizontalInset)
        .frame(width: contentWidth, height: 32, alignment: .leading)
        .background(rowBackground)
        .opacity(isCut ? 0.45 : 1.0)
        .contentShape(Rectangle())
        .onHover { isHovered = $0 }
        .onTapGesture {
            let ev = NSApp.currentEvent
            let mods = ev?.modifierFlags ?? []
            onSelect(mods)
            if (ev?.clickCount ?? 1) >= 2 && mods.intersection([.command, .shift]).isEmpty {
                onOpen()
            }
        }
        .onDrag(onDragProvider)
        .nativeContextMenu(onContextMenu)
    }

    @ViewBuilder
    private func columnCell(_ col: RemoteFilesListColumn, width: CGFloat) -> some View {
        switch col {
        case .permissions:
            Text(entry.permissions)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textTertiary)
                .lineLimit(1)
                .frame(width: width, alignment: .leading)
                .padding(.horizontal, 8)
                .clipped()
        case .owner:
            Text(ownerLabel)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textTertiary)
                .lineLimit(1)
                .truncationMode(.tail)
                .frame(width: width, alignment: .leading)
                .padding(.horizontal, 8)
                .clipped()
        case .size:
            Text(sizeLabel)
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(entry.isDirectory && computedSize == nil ? PorticoTheme.textTertiary : PorticoTheme.textSecondary)
                .lineLimit(1)
                .frame(width: width, alignment: .trailing)
                .padding(.horizontal, 8)
                .clipped()
        case .modified:
            Text(formatRelativeFileDate(entry.modifiedAt))
                .font(PorticoTheme.monoSmall)
                .foregroundStyle(PorticoTheme.textTertiary)
                .lineLimit(1)
                .frame(width: width, alignment: .trailing)
                .padding(.horizontal, 8)
                .clipped()
        case .kind:
            Text(entry.kindLabel)
                .font(.system(size: 11))
                .foregroundStyle(PorticoTheme.textTertiary)
                .lineLimit(1)
                .frame(width: width, alignment: .trailing)
                .padding(.horizontal, 8)
                .clipped()
        }
    }

    private var subtleColGuide: some View {
        Rectangle()
            .fill(PorticoTheme.divider.opacity(0.85))
            .frame(width: 1, height: 18)
            .padding(.horizontal, 3)
    }

    private func badgePill(_ text: String, color: Color, bg: Color) -> some View {
        Text(text)
            .font(.system(size: 10, weight: .medium))
            .foregroundStyle(color)
            .padding(.horizontal, 5.5)
            .padding(.vertical, 1)
            .background(bg, in: Capsule())
            .fixedSize()
    }
}
