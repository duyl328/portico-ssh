import AppKit
import SwiftUI

/// Native AppKit vertical splitter handle for resizing the bottom-docked terminal drawer.
/// Explicitly opts out of window dragging (`mouseDownCanMoveWindow = false`) and tracks global
/// screen Y coordinates (`NSEvent.mouseLocation.y`) for 100% jitter-free resizing.
struct TerminalResizeHandle: NSViewRepresentable {
    @Binding var height: CGFloat
    let minHeight: CGFloat
    let maxHeight: CGFloat
    var onCommit: ((CGFloat) -> Void)? = nil

    func makeCoordinator() -> Coordinator {
        Coordinator(height: $height, minHeight: minHeight, maxHeight: maxHeight, onCommit: onCommit)
    }

    func makeNSView(context: Context) -> ResizeHandleNSView {
        let view = ResizeHandleNSView()
        view.coordinator = context.coordinator
        return view
    }

    func updateNSView(_ nsView: ResizeHandleNSView, context: Context) {
        context.coordinator.height = $height
        context.coordinator.minHeight = minHeight
        context.coordinator.maxHeight = maxHeight
        context.coordinator.onCommit = onCommit
    }

    final class Coordinator {
        var height: Binding<CGFloat>
        var minHeight: CGFloat
        var maxHeight: CGFloat
        var onCommit: ((CGFloat) -> Void)?
        var dragStartScreenY: CGFloat = 0
        var dragStartHeight: CGFloat = 0
        var lastClampedHeight: CGFloat = 0

        init(height: Binding<CGFloat>, minHeight: CGFloat, maxHeight: CGFloat, onCommit: ((CGFloat) -> Void)?) {
            self.height = height
            self.minHeight = minHeight
            self.maxHeight = maxHeight
            self.onCommit = onCommit
        }
    }

    final class ResizeHandleNSView: NSView {
        weak var coordinator: Coordinator?

        override var mouseDownCanMoveWindow: Bool { false }

        override func resetCursorRects() {
            super.resetCursorRects()
            addCursorRect(bounds, cursor: .resizeUpDown)
        }

        override func mouseDown(with event: NSEvent) {
            guard let coordinator else { return }
            coordinator.dragStartScreenY = NSEvent.mouseLocation.y
            coordinator.dragStartHeight = coordinator.height.wrappedValue
            coordinator.lastClampedHeight = coordinator.dragStartHeight
        }

        override func mouseDragged(with event: NSEvent) {
            guard let coordinator else { return }
            // macOS screen Y increases upward: dragging up increases terminal height.
            let deltaY = NSEvent.mouseLocation.y - coordinator.dragStartScreenY
            let clamped = min(coordinator.maxHeight, max(coordinator.minHeight, (coordinator.dragStartHeight + deltaY).rounded()))
            guard clamped != coordinator.lastClampedHeight else { return }
            coordinator.lastClampedHeight = clamped
            var tx = Transaction()
            tx.disablesAnimations = true
            withTransaction(tx) {
                coordinator.height.wrappedValue = clamped
            }
        }

        override func mouseUp(with event: NSEvent) {
            guard let coordinator else { return }
            coordinator.onCommit?(coordinator.lastClampedHeight)
        }
    }
}

/// Native AppKit horizontal splitter handle for 120Hz zero-lag left/right pane resizing.
/// Uses global `NSEvent.mouseLocation.x`, integer-point snapping, `Transaction(animation: nil)`,
/// and native `resetCursorRects()` to eliminate SwiftUI `DragGesture` jitter and resize lag.
struct HorizontalSplitHandle: NSViewRepresentable {
    let currentWidth: CGFloat
    let minWidth: CGFloat
    let maxWidth: CGFloat
    let defaultWidth: CGFloat
    /// When set (> 0), computes `maxWidth` dynamically on `mouseDown` from the live split container width
    /// (`superview.bounds.width - dividerWidth - dynamicMinRightWidth`), avoiding per-pixel `GeometryReader`.
    var dynamicMinRightWidth: CGFloat = 0
    var dividerWidth: CGFloat = 7
    let onDragWidth: (CGFloat) -> Void
    var onCommit: ((CGFloat) -> Void)? = nil
    var onReset: (() -> Void)? = nil
    var onHoverChange: ((Bool) -> Void)? = nil

    func makeCoordinator() -> Coordinator {
        Coordinator(
            currentWidth: currentWidth,
            minWidth: minWidth,
            maxWidth: maxWidth,
            defaultWidth: defaultWidth,
            dynamicMinRightWidth: dynamicMinRightWidth,
            dividerWidth: dividerWidth,
            onDragWidth: onDragWidth,
            onCommit: onCommit,
            onReset: onReset,
            onHoverChange: onHoverChange
        )
    }

    func makeNSView(context: Context) -> SplitHandleNSView {
        let view = SplitHandleNSView()
        view.coordinator = context.coordinator
        return view
    }

    func updateNSView(_ nsView: SplitHandleNSView, context: Context) {
        context.coordinator.currentWidth = currentWidth
        context.coordinator.minWidth = minWidth
        context.coordinator.maxWidth = maxWidth
        context.coordinator.defaultWidth = defaultWidth
        context.coordinator.dynamicMinRightWidth = dynamicMinRightWidth
        context.coordinator.dividerWidth = dividerWidth
        context.coordinator.onDragWidth = onDragWidth
        context.coordinator.onCommit = onCommit
        context.coordinator.onReset = onReset
        context.coordinator.onHoverChange = onHoverChange
    }

    final class Coordinator {
        var currentWidth: CGFloat
        var minWidth: CGFloat
        var maxWidth: CGFloat
        var defaultWidth: CGFloat
        var dynamicMinRightWidth: CGFloat
        var dividerWidth: CGFloat
        var onDragWidth: (CGFloat) -> Void
        var onCommit: ((CGFloat) -> Void)?
        var onReset: (() -> Void)?
        var onHoverChange: ((Bool) -> Void)?
        var dragStartScreenX: CGFloat = 0
        var dragStartWidth: CGFloat = 0
        var activeMaxWidth: CGFloat = 0
        var lastClampedWidth: CGFloat = 0
        var isDragging = false

        init(
            currentWidth: CGFloat,
            minWidth: CGFloat,
            maxWidth: CGFloat,
            defaultWidth: CGFloat,
            dynamicMinRightWidth: CGFloat,
            dividerWidth: CGFloat,
            onDragWidth: @escaping (CGFloat) -> Void,
            onCommit: ((CGFloat) -> Void)?,
            onReset: (() -> Void)?,
            onHoverChange: ((Bool) -> Void)?
        ) {
            self.currentWidth = currentWidth
            self.minWidth = minWidth
            self.maxWidth = maxWidth
            self.defaultWidth = defaultWidth
            self.dynamicMinRightWidth = dynamicMinRightWidth
            self.dividerWidth = dividerWidth
            self.onDragWidth = onDragWidth
            self.onCommit = onCommit
            self.onReset = onReset
            self.onHoverChange = onHoverChange
        }
    }

    final class SplitHandleNSView: NSView {
        weak var coordinator: Coordinator?
        private var trackingArea: NSTrackingArea?

        override var mouseDownCanMoveWindow: Bool { false }

        override func resetCursorRects() {
            super.resetCursorRects()
            addCursorRect(bounds, cursor: .resizeLeftRight)
        }

        override func updateTrackingAreas() {
            super.updateTrackingAreas()
            if let trackingArea {
                removeTrackingArea(trackingArea)
            }
            let area = NSTrackingArea(
                rect: bounds,
                options: [.mouseEnteredAndExited, .activeInKeyWindow, .inVisibleRect],
                owner: self,
                userInfo: nil
            )
            addTrackingArea(area)
            trackingArea = area
        }

        override func mouseEntered(with event: NSEvent) {
            coordinator?.onHoverChange?(true)
        }

        override func mouseExited(with event: NSEvent) {
            if coordinator?.isDragging != true {
                coordinator?.onHoverChange?(false)
            }
        }

        private func resolveContainerWidth() -> CGFloat {
            var ancestor = superview
            while let current = ancestor {
                if current.bounds.width > bounds.width + 120 {
                    return current.bounds.width
                }
                ancestor = current.superview
            }
            return 0
        }

        override func mouseDown(with event: NSEvent) {
            guard let coordinator else { return }
            if event.clickCount == 2 {
                coordinator.onReset?()
                return
            }
            let liveContainerW = coordinator.dynamicMinRightWidth > 0 ? resolveContainerWidth() : 0
            let resolvedMax = liveContainerW > 0
                ? max(coordinator.minWidth, floor(liveContainerW - coordinator.dividerWidth - coordinator.dynamicMinRightWidth))
                : coordinator.maxWidth

            coordinator.isDragging = true
            coordinator.activeMaxWidth = resolvedMax
            coordinator.dragStartScreenX = NSEvent.mouseLocation.x
            coordinator.dragStartWidth = min(resolvedMax, max(coordinator.minWidth, coordinator.currentWidth))
            coordinator.lastClampedWidth = coordinator.dragStartWidth
            coordinator.onHoverChange?(true)
        }

        override func mouseDragged(with event: NSEvent) {
            guard let coordinator, coordinator.isDragging else { return }
            let deltaX = NSEvent.mouseLocation.x - coordinator.dragStartScreenX
            let clamped = min(
                coordinator.activeMaxWidth,
                max(coordinator.minWidth, (coordinator.dragStartWidth + deltaX).rounded())
            )
            guard clamped != coordinator.lastClampedWidth else { return }
            coordinator.lastClampedWidth = clamped
            var tx = Transaction()
            tx.disablesAnimations = true
            withTransaction(tx) {
                coordinator.onDragWidth(clamped)
            }
        }

        override func mouseUp(with event: NSEvent) {
            guard let coordinator, coordinator.isDragging else { return }
            coordinator.isDragging = false
            coordinator.onCommit?(coordinator.lastClampedWidth)
            let localPt = convert(event.locationInWindow, from: nil)
            if !bounds.contains(localPt) {
                coordinator.onHoverChange?(false)
            }
        }
    }
}

/// Pure SwiftUI `Layout` for side-by-side split panes: enforces both left and right minimum widths
/// purely in the layout pass without `GeometryReader` body re-evaluations on every resize pixel.
struct HostDetailSplitPaneLayout: Layout {
    let preferredLeftWidth: CGFloat
    let leftTab: HostDetailTab

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        proposal.replacingUnspecifiedDimensions()
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        guard subviews.count == 3 else { return }
        let dividerW = HostDetailSplitLayoutPolicy.dividerWidth
        let leftW = HostDetailSplitLayoutPolicy.clampedLeftWidth(
            preferredLeftWidth,
            containerWidth: bounds.width,
            leftTab: leftTab
        )
        let rightW = max(HostDetailSplitLayoutPolicy.minRightPaneWidth, floor(bounds.width - dividerW - leftW))

        subviews[0].place(
            at: CGPoint(x: bounds.minX, y: bounds.minY),
            anchor: .topLeading,
            proposal: ProposedViewSize(width: leftW, height: bounds.height)
        )
        subviews[1].place(
            at: CGPoint(x: bounds.minX + leftW, y: bounds.minY),
            anchor: .topLeading,
            proposal: ProposedViewSize(width: dividerW, height: bounds.height)
        )
        subviews[2].place(
            at: CGPoint(x: bounds.minX + leftW + dividerW, y: bounds.minY),
            anchor: .topLeading,
            proposal: ProposedViewSize(width: rightW, height: bounds.height)
        )
    }
}

private enum HostDetailSplitDefaultsKeys {
    static let overviewWidth = "portico.detailLeftTelemetryWidth"
    static let filesWidth = "portico.detailLeftFilesWidth"
}

/// Isolated split-pane state container so dragging the middle divider ONLY updates
/// `HostDetailSplitPaneLayout.placeSubviews` without re-evaluating `HostDetailPaneView.body`.
struct HostDetailSplitContainer<Left: View, Right: View>: View {
    let leftTab: HostDetailTab
    let left: Left
    let right: Right

    @State private var leftOverviewWidth: CGFloat = {
        let saved = UserDefaults.standard.double(forKey: HostDetailSplitDefaultsKeys.overviewWidth)
        return saved >= Double(HostDetailSplitLayoutPolicy.minLeftOverviewWidth)
            ? CGFloat(saved).rounded()
            : HostDetailSplitLayoutPolicy.defaultLeftOverviewWidth
    }()
    @State private var leftFilesWidth: CGFloat = {
        let saved = UserDefaults.standard.double(forKey: HostDetailSplitDefaultsKeys.filesWidth)
        return saved >= Double(HostDetailSplitLayoutPolicy.minLeftFilesWidth)
            ? CGFloat(saved).rounded()
            : HostDetailSplitLayoutPolicy.defaultLeftFilesWidth
    }()
    @State private var dividerHovered = false

    private var preferredLeftWidth: CGFloat {
        leftTab == .files ? leftFilesWidth : leftOverviewWidth
    }

    var body: some View {
        let minLeft = HostDetailSplitLayoutPolicy.minLeftWidth(for: leftTab)
        let defaultLeft = HostDetailSplitLayoutPolicy.defaultLeftWidth(for: leftTab)

        HostDetailSplitPaneLayout(preferredLeftWidth: preferredLeftWidth, leftTab: leftTab) {
            left
                .clipped()

            ZStack {
                Rectangle()
                    .fill(dividerHovered ? PorticoTheme.textTertiary.opacity(0.45) : PorticoTheme.divider)
                    .frame(width: dividerHovered ? 2 : 1)
                HorizontalSplitHandle(
                    currentWidth: preferredLeftWidth,
                    minWidth: minLeft,
                    maxWidth: 1600,
                    defaultWidth: defaultLeft,
                    dynamicMinRightWidth: HostDetailSplitLayoutPolicy.minRightPaneWidth,
                    dividerWidth: HostDetailSplitLayoutPolicy.dividerWidth,
                    onDragWidth: { updated in
                        if leftTab == .files {
                            leftFilesWidth = updated
                        } else {
                            leftOverviewWidth = updated
                        }
                    },
                    onCommit: { committed in
                        if leftTab == .files {
                            UserDefaults.standard.set(Double(committed), forKey: HostDetailSplitDefaultsKeys.filesWidth)
                        } else {
                            UserDefaults.standard.set(Double(committed), forKey: HostDetailSplitDefaultsKeys.overviewWidth)
                        }
                    },
                    onReset: {
                        withAnimation(.easeOut(duration: 0.16)) {
                            if leftTab == .files {
                                leftFilesWidth = defaultLeft
                            } else {
                                leftOverviewWidth = defaultLeft
                            }
                        }
                        if leftTab == .files {
                            UserDefaults.standard.set(Double(defaultLeft), forKey: HostDetailSplitDefaultsKeys.filesWidth)
                        } else {
                            UserDefaults.standard.set(Double(defaultLeft), forKey: HostDetailSplitDefaultsKeys.overviewWidth)
                        }
                    },
                    onHoverChange: { hovering in
                        dividerHovered = hovering
                    }
                )
            }
            .zIndex(2)
            .help("拖动调整左右栏宽度（双击恢复默认）")

            right
                .clipped()
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

/// Pure SwiftUI `Layout` that centers a max-width content column onto an exact integer x-origin
/// (`floor((bounds.width - contentW) / 2)`), eliminating half-pixel CJK blur without `GeometryReader`.
struct IntegerCenteredColumnLayout: Layout {
    let maxWidth: CGFloat
    let minHorizontalPadding: CGFloat

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let availW = floor(proposal.width ?? maxWidth)
        let contentW = max(300, min(maxWidth, availW - minHorizontalPadding * 2))
        let childSize = subviews.first?.sizeThatFits(ProposedViewSize(width: contentW, height: proposal.height)) ?? .zero
        return CGSize(width: availW, height: childSize.height)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        guard let child = subviews.first else { return }
        let availW = floor(bounds.width)
        let contentW = max(300, min(maxWidth, availW - minHorizontalPadding * 2))
        let leading = max(minHorizontalPadding, floor((availW - contentW) / 2))
        child.place(
            at: CGPoint(x: bounds.minX + leading, y: bounds.minY),
            anchor: .topLeading,
            proposal: ProposedViewSize(width: contentW, height: bounds.height)
        )
    }
}
