import AppKit
import Combine
import SwiftUI

/// Pure focus/window-level policy for floating HUD panels (unit-testable without WindowServer).
struct FloatingHudPanelPolicy: Equatable, Sendable {
    let allowKeyFocus: Bool
    let becomesKeyOnlyIfNeeded: Bool

    static let approvalCard = FloatingHudPanelPolicy(allowKeyFocus: false, becomesKeyOnlyIfNeeded: true)
    static let approvalCardWithInput = FloatingHudPanelPolicy(allowKeyFocus: true, becomesKeyOnlyIfNeeded: true)
    static let kbiChallenge = FloatingHudPanelPolicy(allowKeyFocus: true, becomesKeyOnlyIfNeeded: false)

    var canBecomeKey: Bool { allowKeyFocus }
    var canBecomeMain: Bool { false }
}

/// Borderless floating `NSPanel` that optionally accepts keyboard focus (required for 2FA/OTP input
/// in headless `.accessory` mode) without ever becoming the application's main window.
final class FloatingHudPanel: NSPanel {
    var hudPolicy: FloatingHudPanelPolicy

    init(
        contentRect: NSRect,
        styleMask: NSWindow.StyleMask = [.nonactivatingPanel, .borderless],
        policy: FloatingHudPanelPolicy
    ) {
        self.hudPolicy = policy
        super.init(contentRect: contentRect, styleMask: styleMask, backing: .buffered, defer: false)
    }

    override var canBecomeKey: Bool { hudPolicy.canBecomeKey }
    override var canBecomeMain: Bool { hudPolicy.canBecomeMain }
}

/// In-flight and cooldown deduplication guard preventing unbounded `approval.list` / `host.list`
/// refresh loops when `extendedApprovals` lacks an active record ID or `hostSecurityById` is empty.
struct ApprovalMetadataRefreshGuard: Equatable, Sendable {
    var cooldownSecs: TimeInterval = 5.0
    private(set) var extendedRefreshInFlight: Set<String> = []
    private(set) var lastExtendedRefreshAt: [String: Date] = [:]
    private(set) var hostMetaRefreshInFlight: Bool = false
    private(set) var lastHostMetaRefreshAt: Date?

    mutating func beginExtendedRefreshIfAllowed(for recordId: String, now: Date = Date()) -> Bool {
        if extendedRefreshInFlight.contains(recordId) {
            return false
        }
        if let last = lastExtendedRefreshAt[recordId], now.timeIntervalSince(last) < cooldownSecs {
            return false
        }
        extendedRefreshInFlight.insert(recordId)
        lastExtendedRefreshAt[recordId] = now
        return true
    }

    mutating func finishExtendedRefresh(for recordId: String) {
        extendedRefreshInFlight.remove(recordId)
    }

    mutating func beginHostMetaRefreshIfAllowed(now: Date = Date()) -> Bool {
        if hostMetaRefreshInFlight {
            return false
        }
        if let last = lastHostMetaRefreshAt, now.timeIntervalSince(last) < cooldownSecs {
            return false
        }
        hostMetaRefreshInFlight = true
        lastHostMetaRefreshAt = now
        return true
    }

    mutating func finishHostMetaRefresh() {
        hostMetaRefreshInFlight = false
    }
}

/// Pure, unit-testable scheduling state for the dual floating HUD panels (Approval + 2FA/OTP KBI).
struct ApprovalHudPresentationState: Equatable, Sendable {
    var activeApprovalId: String?
    var activeKbiChallengeId: String?
    var dismissedKbiIds: Set<String> = []
    var kbiForceFrontCount: Int = 0
    var kbiViewRebuildCount: Int = 0
    var lastKbiForceFrontChallengeId: String?

    /// Selects the first non-expired, non-dismissed KBI challenge while pruning resolved IDs.
    mutating func resolveNextKbiChallenge(
        from challenges: [KbiChallengeModel],
        now: Date = Date()
    ) -> KbiChallengeModel? {
        let activeList = challenges.filter { !$0.isExpired(at: now) }
        let liveIds = Set(activeList.map(\.challenge_id))
        dismissedKbiIds = dismissedKbiIds.intersection(liveIds)

        if let currentId = activeKbiChallengeId,
           let current = activeList.first(where: { $0.challenge_id == currentId }),
           !dismissedKbiIds.contains(currentId)
        {
            return current
        }

        let next = activeList.first { !dismissedKbiIds.contains($0.challenge_id) }
        activeKbiChallengeId = next?.challenge_id
        return next
    }
}

/// Compact, non-activating floating macOS HUD controller (`NSPanel`) for AI approvals and 2FA/OTP KBI challenges.
/// Floats quietly in the upper-right corner above the user's current IDE without activating
/// Portico or pulling the main Portico window into the foreground (works in `.accessory` headless mode).
@MainActor
final class AiApprovalWindowController: NSObject, NSWindowDelegate {
    static let shared = AiApprovalWindowController()

    private var panel: FloatingHudPanel?
    private var hostingController: NSHostingController<AnyView>?
    private var renderedApprovalId: String?
    private var renderedApprovalHadInput: Bool = false
    private var renderedPendingCount: Int = 0

    private var kbiPanel: FloatingHudPanel?
    private var kbiHostingController: NSHostingController<AnyView>?

    private weak var boundStore: AppStore?
    private var boundStoreIdentifier: ObjectIdentifier?
    private var cancellables: Set<AnyCancellable> = []

    private(set) var presentationState = ApprovalHudPresentationState()
    private(set) var metadataRefreshGuard = ApprovalMetadataRefreshGuard()
    private(set) var activeKbiChallenge: KbiChallengeModel?

    private override init() {
        super.init()
    }

    private var isRunningTests: Bool {
        ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
            || NSClassFromString("XCTestCase") != nil
            || NSApp == nil
    }

    /// Subscribes to `AppStore.securityPolicyState` so incoming KBI 2FA/OTP challenges and enriched
    /// policy records automatically surface and refresh the floating HUD panels.
    func bind(store: AppStore) {
        let storeId = ObjectIdentifier(store)
        if boundStoreIdentifier == storeId && boundStore === store {
            return
        }
        boundStore = store
        boundStoreIdentifier = storeId
        cancellables.removeAll()

        store.securityPolicyState.$pendingKbiChallenges
            .receive(on: RunLoop.main)
            .sink { [weak self, weak store] _ in
                guard let self, let store else { return }
                // Pass `forceFront: false` so periodic heartbeat refreshes of the same challenge_id
                // never steal keyboard focus or reset an in-progress OTP form; `syncKbiQueue` still
                // sets `forceFront: true` whenever a genuinely new challenge_id arrives.
                self.syncKbiQueue(store: store, forceFront: false)
            }
            .store(in: &cancellables)

        Publishers.Merge3(
            store.securityPolicyState.$extendedApprovals.map { _ in () },
            store.securityPolicyState.$hostSecurityById.map { _ in () },
            store.$pendingApprovals.map { _ in () }
        )
        .receive(on: RunLoop.main)
        .sink { [weak self, weak store] in
            guard let self, let store, let active = store.activeApproval else { return }
            self.sync(store: store, record: active, forceFront: false, allowMetadataRefresh: false)
        }
        .store(in: &cancellables)

        syncKbiQueue(store: store, forceFront: false)
    }

    func sync(
        store: AppStore,
        record: AiApprovalRecord?,
        forceFront: Bool = false,
        allowMetadataRefresh: Bool = true
    ) {
        bind(store: store)
        presentationState.activeApprovalId = record?.id

        if let record, allowMetadataRefresh, !isRunningTests {
            Task { @MainActor [weak self, weak store] in
                guard let self, let store else { return }
                await self.refreshMissingMetadataIfNeeded(for: record, store: store)
            }
        }

        guard !isRunningTests else { return }

        guard let record else {
            renderedApprovalId = nil
            renderedApprovalHadInput = false
            renderedPendingCount = 0
            panel?.orderOut(nil)
            repositionKbiPanelIfVisible()
            return
        }

        let pendingCount = max(1, store.pendingApprovals.count)
        let matchedHost = store.hostMatchingApproval(record)
        let hostSec = matchedHost.flatMap { store.securityPolicyState.hostSecurityById[$0.id] }
        let ext = ApprovalHudResolver.resolveExtendedRecord(
            from: record,
            extendedApprovals: store.securityPolicyState.extendedApprovals,
            hostSecurity: hostSec
        )
        let actionSpec = ApprovalHudActionSpec.resolve(
            record: ext,
            hostTouchIdSudoEnabled: hostSec?.security_policy.touch_id_sudo_enabled,
            hasMatchedHost: matchedHost != nil,
            globalBiometricRequired: store.aiApprovalBiometricPolicy.requiresBiometric(forRisk: record.risk)
        )
        let needsInput = pendingCount == 1 && actionSpec.showInlineSudoPasswordBox
        let desiredPolicy: FloatingHudPanelPolicy = needsInput ? .approvalCardWithInput : .approvalCard

        let wasVisible = panel?.isVisible == true
        let isSameRenderedCard = wasVisible
            && renderedApprovalId == record.id
            && renderedPendingCount == pendingCount
            && renderedApprovalHadInput == needsInput

        let targetPanel: FloatingHudPanel
        if isSameRenderedCard, let existing = panel {
            // Preserve in-progress SecureField password input and batch selection state across refreshes.
            targetPanel = existing
        } else {
            let contentView = AnyView(
                AiApprovalSheet(store: store, record: record)
                    .environment(\.colorScheme, resolvedColorScheme(for: store.appearanceMode))
            )
            targetPanel = ensureApprovalPanel(with: contentView, policy: desiredPolicy)
            hostingController?.rootView = contentView
            renderedApprovalId = record.id
            renderedApprovalHadInput = needsInput
            renderedPendingCount = pendingCount
            resizePanel(targetPanel, hostingController: hostingController, minWidth: pendingCount >= 2 ? 460 : 440, minHeight: 184)
        }
        targetPanel.hudPolicy = desiredPolicy
        targetPanel.becomesKeyOnlyIfNeeded = desiredPolicy.becomesKeyOnlyIfNeeded

        if !wasVisible {
            positionTopRightOnActiveScreen(targetPanel, verticalOffset: 0)
        }

        if forceFront || !wasVisible {
            // Non-activating orderFrontRegardless floats ONLY this small HUD card
            // and NEVER activates or raises the Portico main window.
            targetPanel.orderFrontRegardless()
        }
        repositionKbiPanelIfVisible()
    }

    /// Deduplicated, cooldown-bounded metadata enrichment for a newly surfaced approval record.
    /// Prevents unbounded `approval.list` / `host.list` loops when the daemon returns an empty list
    /// or omits a recently resolved record ID.
    func refreshMissingMetadataIfNeeded(
        for record: AiApprovalRecord,
        store: AppStore,
        now: Date = Date()
    ) async {
        let missingExtended = !store.securityPolicyState.extendedApprovals.contains(where: { $0.id == record.id })
        let missingHostMeta = store.securityPolicyState.hostSecurityById.isEmpty

        let shouldFetchExtended = missingExtended
            && metadataRefreshGuard.beginExtendedRefreshIfAllowed(for: record.id, now: now)
        let shouldFetchHostMeta = missingHostMeta
            && metadataRefreshGuard.beginHostMetaRefreshIfAllowed(now: now)

        if shouldFetchExtended {
            defer { metadataRefreshGuard.finishExtendedRefresh(for: record.id) }
            await store.refreshExtendedApprovals(onlyPending: true)
        }
        if shouldFetchHostMeta {
            defer { metadataRefreshGuard.finishHostMetaRefresh() }
            await store.refreshHostSecurityMetadata()
        }
    }

    /// Evaluates `store.securityPolicyState.pendingKbiChallenges` and presents the next active 2FA/OTP prompt.
    func syncKbiQueue(store: AppStore, forceFront: Bool = false, now: Date = Date()) {
        bind(store: store)
        let previousId = activeKbiChallenge?.challenge_id
        let next = presentationState.resolveNextKbiChallenge(
            from: store.securityPolicyState.pendingKbiChallenges,
            now: now
        )
        let isNewChallenge = next?.challenge_id != nil && next?.challenge_id != previousId
        syncKbi(store: store, challenge: next, forceFront: forceFront || isNewChallenge)
    }

    /// Presents or hides the standalone floating 2FA/OTP challenge panel (works without any main window).
    func syncKbi(store: AppStore, challenge: KbiChallengeModel?, forceFront: Bool = false) {
        bind(store: store)
        let previousId = activeKbiChallenge?.challenge_id
        activeKbiChallenge = challenge
        presentationState.activeKbiChallengeId = challenge?.challenge_id

        guard let challenge else {
            guard !isRunningTests else { return }
            kbiPanel?.orderOut(nil)
            return
        }

        let isSameChallenge = previousId == challenge.challenge_id
        let wasVisible = isRunningTests ? isSameChallenge : (kbiPanel?.isVisible == true)
        let shouldRebuildView = !wasVisible || !isSameChallenge
        let shouldFocusPanel = forceFront || !wasVisible

        if shouldRebuildView {
            presentationState.kbiViewRebuildCount += 1
        }
        if shouldFocusPanel {
            presentationState.kbiForceFrontCount += 1
            presentationState.lastKbiForceFrontChallengeId = challenge.challenge_id
        }

        guard !isRunningTests else { return }

        // Preserve user focus and in-progress OTP input when the same challenge is already visible.
        if wasVisible && isSameChallenge && !forceFront {
            return
        }

        let targetPanel: FloatingHudPanel
        if shouldRebuildView {
            let contentView = AnyView(
                KbiChallengeSheet(store: store, challenge: challenge) { [weak self, weak store] in
                    guard let self, let store else { return }
                    self.syncKbiQueue(store: store, forceFront: false)
                }
                .environment(\.colorScheme, resolvedColorScheme(for: store.appearanceMode))
            )
            targetPanel = ensureKbiPanel(with: contentView)
            kbiHostingController?.rootView = contentView
            resizePanel(targetPanel, hostingController: kbiHostingController, minWidth: 404, minHeight: 180)
        } else if let existing = kbiPanel {
            targetPanel = existing
        } else {
            return
        }

        if !wasVisible {
            positionKbiPanel(targetPanel)
        }

        if shouldFocusPanel {
            targetPanel.orderFrontRegardless()
            targetPanel.makeKey()
        }
    }

    func dismissActiveKbiTemporarily(challengeId: String? = nil) {
        if let id = challengeId ?? activeKbiChallenge?.challenge_id {
            presentationState.dismissedKbiIds.insert(id)
        }
        activeKbiChallenge = nil
        presentationState.activeKbiChallengeId = nil
        guard !isRunningTests else { return }
        kbiPanel?.orderOut(nil)
    }

    func resetForTesting() {
        cancellables.removeAll()
        boundStore = nil
        boundStoreIdentifier = nil
        activeKbiChallenge = nil
        presentationState = ApprovalHudPresentationState()
        metadataRefreshGuard = ApprovalMetadataRefreshGuard()
    }

    // MARK: - Panel Construction & Geometry

    private func ensureApprovalPanel(
        with rootView: AnyView,
        policy: FloatingHudPanelPolicy = .approvalCard
    ) -> FloatingHudPanel {
        if let existing = panel {
            return existing
        }

        let hc = NSHostingController(rootView: rootView)
        let p = FloatingHudPanel(
            contentRect: NSRect(x: 0, y: 0, width: 440, height: 240),
            styleMask: [.nonactivatingPanel, .borderless],
            policy: policy
        )
        p.title = "Portico 操作确认"
        p.isMovableByWindowBackground = true
        p.isFloatingPanel = true
        p.becomesKeyOnlyIfNeeded = policy.becomesKeyOnlyIfNeeded
        p.hidesOnDeactivate = false
        p.isReleasedWhenClosed = false
        p.level = .floating
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = true
        p.contentViewController = hc
        p.delegate = self

        hostingController = hc
        panel = p
        return p
    }

    private func ensureKbiPanel(with rootView: AnyView) -> FloatingHudPanel {
        if let existing = kbiPanel {
            return existing
        }

        let hc = NSHostingController(rootView: rootView)
        let policy = FloatingHudPanelPolicy.kbiChallenge
        let p = FloatingHudPanel(
            contentRect: NSRect(x: 0, y: 0, width: 404, height: 220),
            styleMask: [.nonactivatingPanel, .borderless],
            policy: policy
        )
        p.title = "Portico 2FA / OTP 验证"
        p.isMovableByWindowBackground = true
        p.isFloatingPanel = true
        p.becomesKeyOnlyIfNeeded = policy.becomesKeyOnlyIfNeeded
        p.hidesOnDeactivate = false
        p.isReleasedWhenClosed = false
        p.level = .floating
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = true
        p.contentViewController = hc
        p.delegate = self

        kbiHostingController = hc
        kbiPanel = p
        return p
    }

    private func resizePanel(
        _ targetPanel: NSWindow,
        hostingController: NSHostingController<AnyView>?,
        minWidth: CGFloat,
        minHeight: CGFloat
    ) {
        guard let hc = hostingController else { return }
        hc.view.layoutSubtreeIfNeeded()
        let fit = hc.view.fittingSize
        let width = max(minWidth, fit.width)
        let height = max(minHeight, fit.height)
        var frame = targetPanel.frame
        if abs(frame.width - width) > 2 || abs(frame.height - height) > 2 {
            let topY = frame.maxY
            let rightX = frame.maxX
            frame.size = NSSize(width: width, height: height)
            frame.origin.y = topY - height
            frame.origin.x = rightX - width
            targetPanel.setFrame(frame, display: true)
        }
    }

    /// Re-measures the floating approval HUD smoothly when switching between batch list,
    /// focused single sudo card, or toggling the fatigue banner.
    func refreshApprovalPanelLayout(needsKeyInput: Bool? = nil) {
        guard !isRunningTests, let targetPanel = panel, targetPanel.isVisible else { return }
        if let needsKeyInput {
            let policy: FloatingHudPanelPolicy = needsKeyInput ? .approvalCardWithInput : .approvalCard
            targetPanel.hudPolicy = policy
            targetPanel.becomesKeyOnlyIfNeeded = policy.becomesKeyOnlyIfNeeded
        }
        DispatchQueue.main.async { [weak self, weak targetPanel] in
            guard let self, let targetPanel, targetPanel.isVisible else { return }
            self.resizePanel(targetPanel, hostingController: self.hostingController, minWidth: 440, minHeight: 184)
            self.repositionKbiPanelIfVisible()
        }
    }

    private func positionTopRightOnActiveScreen(_ window: NSWindow, verticalOffset: CGFloat) {
        let mouseLoc = NSEvent.mouseLocation
        let screen = NSScreen.screens.first(where: { NSMouseInRect(mouseLoc, $0.frame, false) })
            ?? NSScreen.main
            ?? NSScreen.screens.first
        guard let visible = screen?.visibleFrame else {
            window.center()
            return
        }
        let size = window.frame.size
        let margin: CGFloat = 20
        let x = visible.maxX - size.width - margin
        let y = max(visible.minY + margin, visible.maxY - size.height - margin - verticalOffset)
        window.setFrameOrigin(NSPoint(x: x, y: y))
    }

    private func positionKbiPanel(_ targetPanel: NSWindow) {
        let offset: CGFloat
        if let approvalPanel = panel, approvalPanel.isVisible {
            offset = approvalPanel.frame.height + 12
        } else {
            offset = 0
        }
        positionTopRightOnActiveScreen(targetPanel, verticalOffset: offset)
    }

    private func repositionKbiPanelIfVisible() {
        guard let kbiPanel, kbiPanel.isVisible else { return }
        positionKbiPanel(kbiPanel)
    }

    private func resolvedColorScheme(for mode: AppAppearanceMode) -> ColorScheme {
        switch mode {
        case .light:
            return .light
        case .dark:
            return .dark
        case .system:
            guard let app = NSApp else { return .light }
            let best = app.effectiveAppearance.bestMatch(from: [.darkAqua, .aqua])
            return best == .darkAqua ? .dark : .light
        }
    }

    func windowWillClose(_ notification: Notification) {
        guard let closed = notification.object as? NSWindow else { return }
        if closed === kbiPanel {
            dismissActiveKbiTemporarily()
            return
        }
        guard let store = boundStore, store.activeApproval != nil else { return }
        store.dismissActiveApprovalTemporarily()
    }
}
