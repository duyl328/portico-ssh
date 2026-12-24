import AppKit
import Foundation
import SwiftUI

struct EndpointDraft: Identifiable, Equatable {
    let id: UUID
    var existingId: String?
    var label: String
    var address: String
    var port: String
    var locked: Bool

    init(
        id: UUID = UUID(),
        existingId: String? = nil,
        label: String,
        address: String,
        port: String,
        locked: Bool = false
    ) {
        self.id = id
        self.existingId = existingId
        self.label = label
        self.address = address
        self.port = port
        self.locked = locked
    }
}

struct HostMergeSuggestion: Identifiable, Equatable {
    let id: String
    let target: Host
    let source: Host
    let reason: String
}

@MainActor
final class AppStore: ObservableObject {
    @Published var hosts: [Host] = []
    @Published var snapshots: [String: HostSnapshot] = [:]
    @Published var hostServices: [String: HostServicesReportModel] = [:]
    @Published var loadingServicesHostIds: Set<String> = []
    @Published var hostServicesErrors: [String: String] = [:]
    @Published var serviceInspects: [String: ServiceInspectInfoModel] = [:]
    @Published var inspectingServiceKeys: Set<String> = []
    @Published var busyServiceKeys: Set<String> = []
    @Published var servicePrivilegePrompts: [String: ServiceActionResultModel] = [:]
    @Published var endpointSelections: [String: EndpointSelection] = [:]
    @Published var vaultSecrets: [VaultSecretMeta] = []
    @Published var activeSection: SidebarSection = .status
    @Published var selectedHostId: String?
    @Published var inspectingHostId: String?
    @Published var hostDetailTab: HostDetailTab = .overview
    @Published var searchQuery: String = ""
    @Published var vaultStatus: VaultStatus?
    @Published var vaultAutoManaged: Bool = false
    @Published var daemonStatus: DaemonStatus?
    @Published var terminalPreference: TerminalPreference = .auto
    /// Default OFF so Portico never silently modifies remote `~/.ssh/authorized_keys` unless opted in.
    @Published var autoEnrollOnPassword: Bool = UserDefaults.standard.bool(forKey: "portico.autoEnrollOnPassword") {
        didSet {
            UserDefaults.standard.set(autoEnrollOnPassword, forKey: "portico.autoEnrollOnPassword")
        }
    }
    @Published var autoRefreshEnabled: Bool = {
        UserDefaults.standard.object(forKey: "portico.autoRefreshEnabled") as? Bool ?? true
    }() {
        didSet { UserDefaults.standard.set(autoRefreshEnabled, forKey: "portico.autoRefreshEnabled") }
    }
    @Published var detailRefreshSeconds: Int = {
        UserDefaults.standard.object(forKey: "portico.detailRefreshSeconds") as? Int ?? 4
    }() {
        didSet { UserDefaults.standard.set(detailRefreshSeconds, forKey: "portico.detailRefreshSeconds") }
    }
    @Published var overviewRefreshSeconds: Int = {
        UserDefaults.standard.object(forKey: "portico.overviewRefreshSeconds") as? Int ?? 15
    }() {
        didSet { UserDefaults.standard.set(overviewRefreshSeconds, forKey: "portico.overviewRefreshSeconds") }
    }
    @Published var containerRefreshSeconds: Int = {
        UserDefaults.standard.object(forKey: "portico.containerRefreshSeconds") as? Int ?? 12
    }() {
        didSet { UserDefaults.standard.set(containerRefreshSeconds, forKey: "portico.containerRefreshSeconds") }
    }
    @Published var offlineBackoffSeconds: Int = {
        UserDefaults.standard.object(forKey: "portico.offlineBackoffSeconds") as? Int ?? 60
    }() {
        didSet { UserDefaults.standard.set(offlineBackoffSeconds, forKey: "portico.offlineBackoffSeconds") }
    }
    @Published var terminalFontSize: Int = {
        UserDefaults.standard.object(forKey: "portico.terminalFontSize") as? Int ?? 12
    }() {
        didSet {
            UserDefaults.standard.set(terminalFontSize, forKey: "portico.terminalFontSize")
            applyAppearanceAndTerminalTheme()
        }
    }
    @Published var appearanceMode: AppAppearanceMode = {
        AppAppearanceMode(rawValue: UserDefaults.standard.string(forKey: "portico.appearanceMode") ?? "") ?? .system
    }() {
        didSet {
            UserDefaults.standard.set(appearanceMode.rawValue, forKey: "portico.appearanceMode")
            applyAppearanceAndTerminalTheme()
        }
    }
    @Published var terminalColorTheme: TerminalColorTheme = {
        TerminalColorTheme.currentFromDefaults()
    }() {
        didSet {
            UserDefaults.standard.set(terminalColorTheme.rawValue, forKey: "portico.terminalColorTheme")
            applyAppearanceAndTerminalTheme()
        }
    }
    @Published var terminalScrollbackLines: Int = {
        TerminalColorTheme.currentScrollbackFromDefaults()
    }() {
        didSet {
            UserDefaults.standard.set(terminalScrollbackLines, forKey: "portico.terminalScrollbackLines")
            applyAppearanceAndTerminalTheme()
        }
    }
    @Published var globalHotkeyEnabled: Bool = {
        UserDefaults.standard.object(forKey: "portico.globalHotkeyEnabled") as? Bool ?? true
    }() {
        didSet {
            UserDefaults.standard.set(globalHotkeyEnabled, forKey: "portico.globalHotkeyEnabled")
            syncGlobalHotkey()
        }
    }
    @Published var globalHotkeySpec: GlobalHotkeySpec = {
        if let data = UserDefaults.standard.data(forKey: "portico.globalHotkeySpec"),
           let decoded = try? JSONDecoder().decode(GlobalHotkeySpec.self, from: data)
        {
            return decoded
        }
        return .optionSpace
    }() {
        didSet {
            if let data = try? JSONEncoder().encode(globalHotkeySpec) {
                UserDefaults.standard.set(data, forKey: "portico.globalHotkeySpec")
            }
            syncGlobalHotkey()
        }
    }
    @Published var globalHotkeyRegistered: Bool = true
    @Published var networkPolicy: NetworkPolicyModel = .default
    @Published var autoReconnectPortForwardsOnWake: Bool = {
        UserDefaults.standard.object(forKey: "portico.autoReconnectPortForwardsOnWake") as? Bool ?? true
    }() {
        didSet {
            UserDefaults.standard.set(autoReconnectPortForwardsOnWake, forKey: "portico.autoReconnectPortForwardsOnWake")
        }
    }
    @Published var requireBiometricForSensitiveActions: Bool = {
        UserDefaults.standard.object(forKey: "portico.requireBiometricForSensitiveActions") as? Bool ?? true
    }() {
        didSet {
            UserDefaults.standard.set(requireBiometricForSensitiveActions, forKey: "portico.requireBiometricForSensitiveActions")
        }
    }
    @Published var aiApprovalMode: AiApprovalModeModel = .guardHighRisk
    @Published var aiApprovalPopupEnabled: Bool = {
        UserDefaults.standard.object(forKey: "portico.aiApprovalPopupEnabled") as? Bool ?? true
    }() {
        didSet {
            UserDefaults.standard.set(aiApprovalPopupEnabled, forKey: "portico.aiApprovalPopupEnabled")
        }
    }
    @Published var aiApprovalBiometricPolicy: AiApprovalBiometricPolicy = {
        AiApprovalBiometricPolicy(
            rawValue: UserDefaults.standard.string(forKey: "portico.aiApprovalBiometricPolicy.v2") ?? ""
        ) ?? .off
    }() {
        didSet {
            UserDefaults.standard.set(aiApprovalBiometricPolicy.rawValue, forKey: "portico.aiApprovalBiometricPolicy.v2")
        }
    }
    @Published var pendingApprovals: [AiApprovalRecord] = []
    @Published var activeApproval: AiApprovalRecord? {
        didSet {
            AiApprovalWindowController.shared.sync(store: self, record: activeApproval)
        }
    }
    @Published var isDecidingApproval = false
    @Published var aiActivity: AiActivitySnapshotModel = .empty
    @Published var detectedAgents: [DetectedAgentModel] = []
    @Published var atomicCommands: [AtomicCommandModel] = []
    @Published var commandSuggestions: [CommandSuggestionModel] = []
    @Published var playbooks: [PlaybookModel] = []
    @Published var policyRules: [PolicyRuleModel] = []
    @Published var busyAgentIds: Set<String> = []
    @Published var showAiActivitySheet = false
    @Published var deviceKeyStorageKind: DeviceKeyStorageKind = .uninitialized
    @Published var hideWindowOnClose: Bool = {
        UserDefaults.standard.object(forKey: "portico.hideWindowOnClose") as? Bool ?? true
    }() {
        didSet { UserDefaults.standard.set(hideWindowOnClose, forKey: "portico.hideWindowOnClose") }
    }
    @Published var confirmCloseRunningTerminal: Bool = {
        UserDefaults.standard.object(forKey: "portico.confirmCloseRunningTerminal") as? Bool ?? true
    }() {
        didSet { UserDefaults.standard.set(confirmCloseRunningTerminal, forKey: "portico.confirmCloseRunningTerminal") }
    }
    @Published var diskWarnThresholdPercent: Int = {
        UserDefaults.standard.object(forKey: "portico.diskWarnThreshold") as? Int ?? 80
    }() {
        didSet { UserDefaults.standard.set(diskWarnThresholdPercent, forKey: "portico.diskWarnThreshold") }
    }
    @Published var loadWarnThresholdPercent: Int = {
        UserDefaults.standard.object(forKey: "portico.loadWarnThreshold") as? Int ?? 70
    }() {
        didSet { UserDefaults.standard.set(loadWarnThresholdPercent, forKey: "portico.loadWarnThreshold") }
    }
    @Published var hostsDisplayMode: HostsDisplayMode = HostsDisplayMode(
        rawValue: UserDefaults.standard.string(forKey: "portico.hostsDisplayMode") ?? "card"
    ) ?? .card {
        didSet {
            UserDefaults.standard.set(hostsDisplayMode.rawValue, forKey: "portico.hostsDisplayMode")
        }
    }

    @Published var isProbingAll = false
    @Published var probingHostIds: Set<String> = []
    @Published var toastMessage: String?
    @Published var errorMessage: String? {
        didSet {
            if let msg = errorMessage, !msg.isEmpty {
                trackUiEvent(kind: "ui_error", name: "app.error_alert", detail: msg)
            }
        }
    }

    // Internal dogfooding diagnostics & verbose telemetry state
    @Published var verboseLoggingEnabled: Bool = true
    @Published var recentDiagnosticLogs: [TelemetryLogEntryModel] = []
    @Published var isExportingDiagnostics: Bool = false
    @Published var lastDiagExportPath: String?

    // Embedded terminal sessions (supports both bottom-docked inside Host Detail and full-workspace view)
    @Published var terminalSessions: [TerminalSession] = []
    @Published var fullScreenTerminalSessionId: UUID?
    @Published var dockedTerminalByHost: [String: UUID] = [:]
    @Published var containerDrawerSessionIds: [UUID] = []
    @Published var activeContainerDrawerSessionId: UUID?
    @Published var pendingCloseTerminalSession: TerminalSession?

    // On-demand Docker container inspect cache & busy action state (keyed by "\(hostId):\(containerId)")
    @Published var containerInspects: [String: ContainerInspectInfo] = [:]
    @Published var inspectingContainerKeys: Set<String> = []
    @Published var busyContainerKeys: Set<String> = []

    // Active managed SSH port forwards (local loopback, LAN 0.0.0.0 share, target-host relay, SOCKS5 -D)
    @Published var portForwards: [ManagedPortForward] = []
    @Published var savedPortForwardRules: [PortForwardRuleStatusModel] = []
    @Published var portForwardDraft: PortForwardDraft?

    @Published var discovery: LocalDiscoveryReport = .empty
    @Published var dismissedDiscoveryBanner = false
    @Published var dismissedMergeBanner = false
    @Published var rememberedGroupPresets: [String] = {
        let defaults = ["实验室", "个人 VPS", "公司内网", "家里"]
        let saved = UserDefaults.standard.stringArray(forKey: "portico.groupPresets") ?? []
        var merged = defaults
        for g in saved where !merged.contains(where: { $0.caseInsensitiveCompare(g) == .orderedSame }) {
            merged.append(g)
        }
        return merged
    }()
    @Published var rememberedHostTags: [String] = {
        UserDefaults.standard.stringArray(forKey: "portico.hostTags") ?? []
    }()
    @Published var dismissedUpgradeKeys: Set<String> = {
        Set(UserDefaults.standard.stringArray(forKey: "portico.dismissedUpgradeKeys") ?? [])
    }()
    @Published var rememberedEndpointLabels: [String] = {
        let defaults = ["LAN", "EasyTier", "Tailscale", "VPN", "公网", "Wi-Fi"]
        let saved = UserDefaults.standard.stringArray(forKey: "portico.endpointLabels") ?? []
        var merged = defaults
        for lbl in saved where !merged.contains(where: { $0.caseInsensitiveCompare(lbl) == .orderedSame }) {
            merged.append(lbl)
        }
        return merged
    }()

    @Published var showAddHostSheet = false
    @Published var editingHost: Host?
    @Published var inspectingSecret: VaultSecretMeta?
    @Published var showVaultSheet = false
    @Published var showEnrollKeySheet = false
    @Published var showProfileSheet = false
    @Published var showApprovalDemoSheet = false
    @Published var showOnePasswordSheet = false
    @Published var showImportKeySheet = false
    @Published var showExportBackupSheet = false
    @Published var showImportBackupSheet = false
    @Published var authGuideContext: AuthGuideContext?

    let client: DaemonClient
    var mainWindowProvider: (() -> NSWindow?)?
    var systemObserversInstalled = false
    var seenApprovalIds: Set<String> = []
    var approvalPollTask: Task<Void, Never>?
    private var probeAllTask: Task<Void, Never>?
    private var autoRefreshTask: Task<Void, Never>?

    init(client: DaemonClient = DaemonClient()) {
        self.client = client
    }

    var filteredHosts: [Host] {
        let q = searchQuery.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !q.isEmpty else { return hosts }
        return hosts.filter { h in
            h.name.lowercased().contains(q)
                || (h.alias?.lowercased().contains(q) ?? false)
                || (h.group?.lowercased().contains(q) ?? false)
                || (h.profile.hardware?.lowercased().contains(q) ?? false)
                || (h.profile.purpose?.lowercased().contains(q) ?? false)
                || h.tags.contains(where: { $0.lowercased().contains(q) })
                || h.endpoints.contains(where: { $0.address.lowercased().contains(q) })
        }
    }

    var statusVisibleHosts: [Host] {
        filteredHosts.filter { $0.probe_policy.mode != "off" }
    }

    /// Detects sibling hosts that represent different network routes of the same physical machine
    /// (e.g. `lab-box` + `lab-box-lan`, `workstation` + `workstation-tailscale`, or matching SSH fingerprint).
    var mergeSuggestions: [HostMergeSuggestion] {
        var usedIds = Set<String>()
        var results: [HostMergeSuggestion] = []
        let suffixes = ["-easytier", "_easytier", "-tailscale", "_tailscale", "-zerotier", "_zerotier",
                        "-public", "_public", "-local", "_local", "-wifi", "_wifi",
                        "-lan", "_lan", "-vpn", "_vpn", "-wan", "_wan", "-pub", "_pub", "-ts", "_ts", "-et", "_et"]

        func stripSuffix(_ raw: String) -> (base: String, hadSuffix: Bool) {
            let lower = raw.lowercased()
            for suf in suffixes where lower.hasSuffix(suf) && raw.count > suf.count {
                return (String(raw.dropLast(suf.count)), true)
            }
            return (raw, false)
        }

        for i in 0..<hosts.count {
            let a = hosts[i]
            if usedIds.contains(a.id) { continue }
            let infoA = stripSuffix(a.name)

            for j in (i + 1)..<hosts.count {
                let b = hosts[j]
                if usedIds.contains(b.id) { continue }
                let infoB = stripSuffix(b.name)

                let sameFp = (a.fingerprint != nil && a.fingerprint == b.fingerprint && !(a.fingerprint ?? "").isEmpty)
                let sameBaseAndUser = infoA.base.lowercased() == infoB.base.lowercased()
                    && a.username.lowercased() == b.username.lowercased()
                    && (infoA.hadSuffix || infoB.hadSuffix)

                guard sameFp || sameBaseAndUser else { continue }

                // Prefer the cleaner unsuffixed host name as the target
                let (target, source): (Host, Host) = (!infoA.hadSuffix && infoB.hadSuffix)
                    ? (a, b)
                    : ((infoA.hadSuffix && !infoB.hadSuffix) ? (b, a) : (a.name.count <= b.name.count ? (a, b) : (b, a)))

                usedIds.insert(a.id)
                usedIds.insert(b.id)
                results.append(HostMergeSuggestion(
                    id: "\(target.id)->\(source.id)",
                    target: target,
                    source: source,
                    reason: sameFp ? "相同主机 SSH 指纹" : "同设备多网络入口"
                ))
                break
            }
        }
        return results
    }

    func rememberEndpointLabels(_ labels: [String]) {
        var changed = false
        for raw in labels {
            let cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !cleaned.isEmpty, cleaned.lowercased() != "default" else { continue }
            if !rememberedEndpointLabels.contains(where: { $0.caseInsensitiveCompare(cleaned) == .orderedSame }) {
                rememberedEndpointLabels.append(cleaned)
                changed = true
            }
        }
        if changed {
            UserDefaults.standard.set(rememberedEndpointLabels, forKey: "portico.endpointLabels")
        }
    }

    func mergeHosts(target: Host, source: Host) async {
        do {
            let merged: Host = try await client.call(
                "host.merge",
                params: ["target": target.id, "source": source.id]
            )
            snapshots.removeValue(forKey: source.id)
            endpointSelections.removeValue(forKey: source.id)
            endpointSelections.removeValue(forKey: merged.id)
            if inspectingHostId == source.id {
                inspectingHostId = merged.id
            }
            await reloadAll()
            rememberEndpointLabels(merged.endpoints.map(\.label))
            showToast("已将「\(source.name)」合并为「\(merged.name)」的备用入口")
            Task { await probeHost(merged) }
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func mergeAllSuggestedHosts() async {
        let pairs = mergeSuggestions
        guard !pairs.isEmpty else { return }
        var mergedCount = 0
        for pair in pairs {
            if let merged: Host = try? await client.call(
                "host.merge",
                params: ["target": pair.target.id, "source": pair.source.id]
            ) {
                snapshots.removeValue(forKey: pair.source.id)
                endpointSelections.removeValue(forKey: pair.source.id)
                endpointSelections.removeValue(forKey: merged.id)
                if inspectingHostId == pair.source.id {
                    inspectingHostId = merged.id
                }
                rememberEndpointLabels(merged.endpoints.map(\.label))
                mergedCount += 1
            }
        }
        await reloadAll()
        if mergedCount > 0 {
            showToast("已自动合并 \(mergedCount) 组多入口主机")
            startProgressiveProbeAll(showCompletionToast: false)
        }
    }

    var selectedHost: Host? {
        guard let id = selectedHostId else { return filteredHosts.first }
        return hosts.first(where: { $0.id == id }) ?? filteredHosts.first
    }

    var inspectingHost: Host? {
        guard let id = inspectingHostId else { return nil }
        return hosts.first(where: { $0.id == id })
    }

    var fullScreenTerminalSession: TerminalSession? {
        guard let id = fullScreenTerminalSessionId else { return nil }
        return terminalSessions.first(where: { $0.id == id })
    }

    var runningTerminalCount: Int {
        terminalSessions.filter { $0.state == .running }.count
    }

    var activeFocusedTerminalSession: TerminalSession? {
        if let fs = fullScreenTerminalSession {
            return fs
        }
        if activeSection == .containers, let ct = activeContainerDrawerSession {
            return ct
        }
        if let host = inspectingHost, let docked = activeDockedTerminal(for: host.id) {
            return docked
        }
        return nil
    }

    var containerDrawerSessions: [TerminalSession] {
        containerDrawerSessionIds.compactMap { sid in
            terminalSessions.first(where: { $0.id == sid })
        }
    }

    var activeContainerDrawerSession: TerminalSession? {
        guard let activeId = activeContainerDrawerSessionId else { return nil }
        return terminalSessions.first(where: { $0.id == activeId })
    }

    func dockedSessions(for hostId: String) -> [TerminalSession] {
        terminalSessions.filter { $0.host.id == hostId }
    }

    func activeDockedTerminal(for hostId: String) -> TerminalSession? {
        let hostSessions = dockedSessions(for: hostId)
        guard !hostSessions.isEmpty else { return nil }
        if let activeId = dockedTerminalByHost[hostId],
           let found = hostSessions.first(where: { $0.id == activeId }) {
            return found
        }
        return nil
    }

    var totalContainerCount: Int {
        snapshots.values.reduce(0) { $0 + $1.containers.count }
    }

    var onlineHostCount: Int {
        hosts.filter { h in
            guard let snap = snapshots[h.id] else { return false }
            return snap.reachable && snap.error == nil
        }.count
    }

    func sshCommand(for host: Host, endpoint: Endpoint? = nil) -> String {
        let address = endpoint?.address ?? snapshots[host.id]?.active_endpoint?.address ?? host.endpoints.first?.address ?? ""
        let port = endpoint?.port ?? snapshots[host.id]?.active_endpoint?.port ?? host.endpoints.first?.port ?? 22
        let sharesEndpoint = !address.isEmpty && hosts.contains { other in
            other.id != host.id && other.endpoints.contains { ep in
                ep.address.caseInsensitiveCompare(address) == .orderedSame && ep.port == port
            }
        }
        var opts: [String] = []
        if host.endpoints.count > 1 || sharesEndpoint {
            opts.append("-o HostKeyAlias=portico-\(host.id)")
            opts.append("-o CheckHostIP=no")
        }
        if port != 22 {
            opts.append("-p \(String(port))")
        }
        let prefix = opts.isEmpty ? "ssh" : "ssh " + opts.joined(separator: " ")
        return "\(prefix) \(host.username)@\(address)"
    }

    func copyText(_ text: String, toast: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
        showToast(toast)
    }

    /// Instant, non-blocking startup:
    /// 1. Local file discovery runs off the main thread.
    /// 2. Connects to warm background `porticod` and renders cached hosts/snapshots immediately.
    /// 3. Silently auto-initializes/unlocks the local encrypted vault with a 0600 device key.
    /// 4. Streams per-host live probes concurrently in the background (online hosts light up in milliseconds).
    func bootstrap() async {
        let bootStart = Date()
        Task {
            let report = await Task.detached(priority: .utility) {
                EnvironmentDiscovery.scan()
            }.value
            self.discovery = report
        }

        do {
            try await client.ensureRunning()
            await reloadAll()

            // Silently unlock/initialize the local encrypted vault BEFORE starting background probes
            // so vault-backed hosts never race ahead of `vault.unlock` and cache a stale `vault_locked` card.
            await ensureVaultAutoReady()

            Task { [weak self] in
                guard let self else { return }
                RemoteFilesCoordinator.shared.preloadHosts(self.hosts, snapshots: self.snapshots, client: self.client)
                await RemoteFilesCoordinator.shared.syncTransfers(client: self.client, hostsHint: self.hosts)
            }

            // Gently request macOS Local Network privacy access from the GUI process if any LAN hosts exist
            if let lanEp = hosts.flatMap(\.endpoints).first(where: { ConnectionDiagnostics.isPrivateLanHost($0.address) }) {
                ConnectionDiagnostics.triggerLocalNetworkPermissionPrompt(address: lanEp.address, port: lanEp.port)
            }

            // Stream progressive background probes without blocking the UI
            if !hosts.isEmpty {
                startProgressiveProbeAll(showCompletionToast: false)
            }
            await loadNetworkPolicy()
            await loadAiApprovalMode()
            await loadTelemetryConfig()
            await refreshDetectedAgents()
            await refreshSavedPortForwardRules()
            if autoReconnectPortForwardsOnWake {
                Task { await self.reconnectSavedPortForwardRules(silent: true) }
            }
            refreshDeviceKeyStorageKind()
            applyAppearanceAndTerminalTheme()
            syncGlobalHotkey()
            installSystemObserversIfNeeded()
            startFocusAwareAutoRefresh()
            startApprovalPolling()
            let bootMs = UInt64(max(0, Date().timeIntervalSince(bootStart) * 1000))
            trackUiEvent(
                kind: "cold_start",
                name: "app.bootstrap",
                detail: "hosts=\(hosts.count)",
                durationMs: bootMs
            )
        } catch {
            ClientLogger.shared.error(
                "lifecycle",
                "app.bootstrap_failed",
                detail: error.localizedDescription,
                errorCode: "bootstrap_failed"
            )
            errorMessage = error.localizedDescription
        }
    }

    func refreshDiscovery() {
        Task {
            let report = await Task.detached(priority: .utility) {
                EnvironmentDiscovery.scan()
            }.value
            self.discovery = report
        }
    }

    /// Eliminates the first-run vault initialization friction:
    /// - If vault isn't initialized yet, auto-generates a 0600 device key and initializes silently.
    /// - If vault is initialized & locked AND we have a managed device key, unlocks silently.
    /// - If vault was manually initialized with a user passphrase (no device key), leaves it locked for passphrase unlock.
    func ensureVaultAutoReady() async {
        guard let st = vaultStatus else { return }
        if st.unlocked {
            vaultAutoManaged = LocalDeviceKeyStore.loadExistingKey(dataDir: client.dataDir) != nil
            return
        }

        if !st.initialized {
            guard let deviceKey = LocalDeviceKeyStore.loadOrCreateKey(dataDir: client.dataDir) else {
                ClientLogger.shared.warn("auth", "vault.device_key_unavailable", detail: "phase=init")
                return
            }
            do {
                let newStatus: VaultStatus = try await client.call("vault.init", params: ["passphrase": deviceKey])
                self.vaultStatus = newStatus
                self.vaultAutoManaged = true
                self.vaultSecrets = (try? await client.call("vault.list")) ?? []
                ClientLogger.shared.info("auth", "vault.auto_init_ok", detail: "secrets=\(self.vaultSecrets.count)")
            } catch {
                ClientLogger.shared.error("auth", "vault.auto_init_failed", detail: error.localizedDescription)
            }
        } else if let deviceKey = LocalDeviceKeyStore.loadExistingKey(dataDir: client.dataDir) {
            do {
                let newStatus: VaultStatus = try await client.call("vault.unlock", params: ["passphrase": deviceKey])
                self.vaultStatus = newStatus
                self.vaultAutoManaged = true
                self.vaultSecrets = (try? await client.call("vault.list")) ?? []
                ClientLogger.shared.info("auth", "vault.auto_unlock_ok", detail: "secrets=\(self.vaultSecrets.count)")
            } catch {
                ClientLogger.shared.error("auth", "vault.auto_unlock_failed", detail: error.localizedDescription)
            }
        }

        // If any hosts previously cached a `vault_locked` auth card (e.g. from daemon warm cache),
        // immediately re-probe them once the vault unlocks so their live telemetry recovers automatically.
        if self.vaultStatus?.unlocked == true {
            let staleLockedHosts = self.hosts.filter { self.snapshots[$0.id]?.auth_guidance?.vault_locked == true }
            for host in staleLockedHosts {
                Task { [weak self] in
                    await self?.probeHost(host)
                }
            }
        }
    }

    func importPrivateKeyToVault(name: String, privateKeyPem: String, publicKey: String?) async -> Bool {
        if vaultStatus?.unlocked != true {
            await ensureVaultAutoReady()
        }
        var payload: [String: Any] = [
            "kind": "ssh_private_key",
            "private_key_pem": privateKeyPem
        ]
        if let pub = publicKey?.trimmingCharacters(in: .whitespacesAndNewlines), !pub.isEmpty {
            payload["public_key"] = pub
        }
        do {
            let _: VaultSecretMeta = try await client.call(
                "vault.put_secret",
                params: [
                    "name": name,
                    "payload": payload
                ]
            )
            await reloadAll()
            return true
        } catch {
            errorMessage = error.localizedDescription
            return false
        }
    }

    func reloadAll() async {
        do {
            async let statusReq: DaemonStatus = client.call("daemon.status")
            async let hostsReq: [Host] = client.call("host.list")
            async let vaultReq: VaultStatus = client.call("vault.status")
            async let snapsReq: [HostSnapshot] = client.call("host.snapshots")

            self.daemonStatus = try await statusReq
            self.hosts = try await hostsReq
            self.syncRememberedLabelsFromHosts()
            self.vaultStatus = try await vaultReq
            self.vaultAutoManaged = LocalDeviceKeyStore.loadExistingKey(dataDir: client.dataDir) != nil
            self.refreshDeviceKeyStorageKind()
            if self.vaultStatus?.unlocked == true {
                self.vaultSecrets = (try? await client.call("vault.list")) ?? []
            } else {
                self.vaultSecrets = []
            }
            let cached = try await snapsReq
            for snap in cached {
                self.snapshots[snap.host_id] = snap
            }
            if selectedHostId == nil || !hosts.contains(where: { $0.id == selectedHostId }) {
                selectedHostId = hosts.first?.id
            }
            if let id = inspectingHostId, !hosts.contains(where: { $0.id == id }) {
                inspectingHostId = nil
            }
            errorMessage = nil
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func probeAllHosts() async {
        startProgressiveProbeAll(
            showCompletionToast: true,
            includeDockerStats: activeSection == .containers
        )
    }

    /// Streams per-host live probes concurrently in the background with bounded concurrency (6).
    /// Each host card updates the exact millisecond its probe finishes — fast LAN/VPS hosts
    /// never wait on unreachable hosts timing out.
    func startProgressiveProbeAll(
        showCompletionToast: Bool,
        includeDockerStats: Bool = false,
        onlyOnline: Bool = false,
        silent: Bool = false
    ) {
        guard !isProbingAll else { return }
        let targetHosts = hosts.filter { h in
            guard h.probe_policy.mode != "off" else { return false }
            if onlyOnline {
                guard let snap = snapshots[h.id] else { return false }
                return snap.reachable && snap.error == nil
            }
            return true
        }
        guard !targetHosts.isEmpty else { return }

        probeAllTask?.cancel()
        if !silent {
            isProbingAll = true
            probingHostIds = Set(targetHosts.map(\.id))
        }

        let daemonClient = self.client
        probeAllTask = Task { [weak self] in
            var completedCount = 0
            var autoBoundMatches: [(hostName: String, label: String)] = []
            let maxConcurrent = 6

            await withTaskGroup(of: (String, HostSnapshot?).self) { group in
                var iterator = targetHosts.makeIterator()

                for _ in 0..<min(maxConcurrent, targetHosts.count) {
                    if let host = iterator.next() {
                        group.addTask {
                            let snap: HostSnapshot? = try? await daemonClient.call(
                                "host.snapshot",
                                params: [
                                    "host": host.id,
                                    "include_docker_stats": includeDockerStats
                                ]
                            )
                            return (host.id, snap)
                        }
                    }
                }

                for await (hostId, maybeSnap) in group {
                    completedCount += 1
                    let boundHostName: String? = await MainActor.run { [weak self] in
                        guard let self else { return nil }
                        self.probingHostIds.remove(hostId)
                        if let snap = maybeSnap {
                            self.snapshots[hostId] = snap
                            if let label = snap.auto_bound_label, !label.isEmpty {
                                let name = self.hosts.first(where: { $0.id == hostId })?.name ?? hostId
                                return "\(name)\u{001F}\(label)"
                            }
                        }
                        return nil
                    }
                    if let packed = boundHostName {
                        let parts = packed.split(separator: "\u{001F}", maxSplits: 1).map(String.init)
                        if parts.count == 2 {
                            autoBoundMatches.append((hostName: parts[0], label: parts[1]))
                        }
                    }

                    if !Task.isCancelled, let nextHost = iterator.next() {
                        group.addTask {
                            let snap: HostSnapshot? = try? await daemonClient.call(
                                "host.snapshot",
                                params: [
                                    "host": nextHost.id,
                                    "include_docker_stats": includeDockerStats
                                ]
                            )
                            return (nextHost.id, snap)
                        }
                    }
                }
            }

            await MainActor.run { [weak self] in
                guard let self else { return }
                if !silent {
                    self.isProbingAll = false
                    self.probingHostIds.removeAll()
                }
            }

            if !autoBoundMatches.isEmpty, let self {
                await self.reloadAll()
                await MainActor.run {
                    if autoBoundMatches.count == 1, let first = autoBoundMatches.first {
                        self.showToast("已自动为「\(first.hostName)」匹配并绑定密钥「\(first.label)」")
                    } else {
                        self.showToast("已自动为 \(autoBoundMatches.count) 台主机匹配并绑定密钥")
                    }
                }
            } else if showCompletionToast, let self {
                await MainActor.run {
                    self.showToast("已完成 \(completedCount) 台主机实时状态刷新")
                }
                RemoteFilesCoordinator.shared.preloadHosts(self.hosts, snapshots: self.snapshots, client: self.client)
            }
        }
    }

    func probeHost(
        _ host: Host,
        includeDockerStats: Bool = false,
        silent: Bool = false,
        promptAuthIfNeeded: Bool = false
    ) async {
        if !silent {
            probingHostIds.insert(host.id)
        }
        defer {
            if !silent {
                probingHostIds.remove(host.id)
            }
        }
        do {
            let snapParams: [String: Any] = [
                "host": host.id,
                "include_docker_stats": includeDockerStats
            ]
            let snap: HostSnapshot
            if silent {
                snap = try await client.call("host.snapshot", params: snapParams)
                snapshots[host.id] = snap
            } else {
                async let epReq: EndpointSelection = client.call(
                    "host.probe_endpoints",
                    params: ["host": host.id]
                )
                async let snapReq: HostSnapshot = client.call("host.snapshot", params: snapParams)
                async let hostsReq: [Host] = client.call("host.list")
                endpointSelections[host.id] = try await epReq
                snap = try await snapReq
                snapshots[host.id] = snap
                if let refreshedHosts = try? await hostsReq {
                    hosts = refreshedHosts
                }
            }
            await handlePostProbeAuthEffects(
                host: host,
                snapshot: snap,
                promptIfNeeded: promptAuthIfNeeded
            )
        } catch {
            ClientLogger.shared.warn(
                "ipc",
                "host.probe_failed",
                detail: "silent=\(silent) error=\(error.localizedDescription)",
                host: host.name
            )
            if !silent {
                errorMessage = error.localizedDescription
            }
        }
    }

    /// Fetches full `docker stats --no-stream` (CPU, RAM%, Net/Block I/O) ONLY for online hosts
    /// that have Docker containers — keeping normal host status refreshes sub-second.
    func probeContainerHosts(silent: Bool = false) async {
        let targets = hosts.filter { h in
            guard h.probe_policy.mode != "off" && h.probe_policy.collect_docker else { return false }
            guard let snap = snapshots[h.id], snap.reachable && snap.error == nil else { return false }
            return !snap.containers.isEmpty
        }
        guard !targets.isEmpty else { return }
        let daemonClient = self.client
        await withTaskGroup(of: (String, HostSnapshot?).self) { group in
            for host in targets {
                group.addTask {
                    let snap: HostSnapshot? = try? await daemonClient.call(
                        "host.snapshot",
                        params: [
                            "host": host.id,
                            "include_docker_stats": true
                        ]
                    )
                    return (host.id, snap)
                }
            }
            for await (hostId, maybeSnap) in group {
                if let snap = maybeSnap {
                    self.snapshots[hostId] = snap
                }
            }
        }
        if !silent {
            showToast("已刷新 \(targets.count) 台主机容器资源统计")
        }
    }

    /// Restrained focus-aware auto-refresh loop (0 background / hidden-window polling):
    /// - Single Host Detail: refreshes ONLY the inspected host every 4s on fast path (~100–350ms).
    /// - Hosts Overview: refreshes online hosts every 15s; offline hosts back off to every 60s.
    /// - Containers View: refreshes online Docker hosts with full stats every 12s.
    /// - Background / hidden window (`Shift+Esc`) / modal open: paused completely.
    func startFocusAwareAutoRefresh() {
        guard autoRefreshTask == nil else { return }
        autoRefreshTask = Task { [weak self] in
            var detailSeconds = 0
            var detailEffectiveInterval = 0
            var overviewSeconds = 0
            var offlineElapsed = 0
            var containerSeconds = 0
            var lastDetailHostId: String?

            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 1_000_000_000)
                guard let self else { break }
                guard self.autoRefreshEnabled else { continue }

                let isWindowFocused = NSApp.isActive
                    && NSApp.windows.contains(where: { $0.isVisible && !$0.isMiniaturized })
                let hasModal = self.showAddHostSheet
                    || self.editingHost != nil
                    || self.inspectingSecret != nil
                    || self.portForwardDraft != nil
                    || self.showVaultSheet
                    || self.showProfileSheet
                    || self.showEnrollKeySheet
                    || self.showOnePasswordSheet
                    || self.showImportKeySheet
                    || self.authGuideContext != nil

                guard isWindowFocused, !hasModal, self.fullScreenTerminalSessionId == nil else {
                    continue
                }

                if self.activeSection == .status, let inspected = self.inspectingHost {
                    if lastDetailHostId != inspected.id {
                        lastDetailHostId = inspected.id
                        detailSeconds = 0
                        detailEffectiveInterval = 0
                    }
                    overviewSeconds = 0
                    containerSeconds = 0
                    guard inspected.probe_policy.mode == "focus_auto" else { continue }
                    // Pause automatic polling while waiting for user credentials (password / 1Password)
                    // or fingerprint conflict resolution so we neither wipe user input nor hammer sshd MaxStartups.
                    if let snap = self.snapshots[inspected.id] {
                        if snap.auth_guidance != nil {
                            detailSeconds = 0
                            continue
                        }
                        if let err = snap.error, err.lowercased().contains("fingerprint mismatch") {
                            detailSeconds = 0
                            continue
                        }
                    }
                    let baseInterval = self.detailRefreshSeconds
                    guard baseInterval > 0 else { continue }
                    let interval = max(baseInterval, detailEffectiveInterval)
                    detailSeconds += 1
                    if detailSeconds >= interval {
                        detailSeconds = 0
                        let probeStart = Date()
                        await self.probeHost(inspected, includeDockerStats: false, silent: true)
                        let probeDuration = Date().timeIntervalSince(probeStart)
                        // Adaptive backoff for slow hosts (e.g. Windows PowerShell probes taking 6-7s):
                        // prevent a 4s refresh timer from continuously saturating a 6.5s probe cycle.
                        detailEffectiveInterval = probeDuration >= 2.0
                            ? min(30, Int(ceil(probeDuration * 2.0)))
                            : 0
                    }
                } else if self.activeSection == .status {
                    lastDetailHostId = nil
                    detailSeconds = 0
                    detailEffectiveInterval = 0
                    containerSeconds = 0
                    let interval = self.overviewRefreshSeconds
                    guard interval > 0 else { continue }
                    overviewSeconds += 1
                    offlineElapsed += 1
                    if overviewSeconds >= interval {
                        overviewSeconds = 0
                        let backoff = self.offlineBackoffSeconds
                        let retryOffline = backoff > 0 && offlineElapsed >= backoff
                        if retryOffline {
                            offlineElapsed = 0
                        }
                        self.startProgressiveProbeAll(
                            showCompletionToast: false,
                            includeDockerStats: false,
                            onlyOnline: !retryOffline,
                            silent: true
                        )
                    }
                } else if self.activeSection == .containers {
                    lastDetailHostId = nil
                    detailSeconds = 0
                    overviewSeconds = 0
                    let interval = self.containerRefreshSeconds
                    guard interval > 0 else { continue }
                    containerSeconds += 1
                    if containerSeconds >= interval {
                        containerSeconds = 0
                        await self.probeContainerHosts(silent: true)
                    }
                }
            }
        }
    }

    func openInspector(for host: Host, tab: HostDetailTab = .overview) {
        selectedHostId = host.id
        fullScreenTerminalSessionId = nil
        hostDetailTab = tab
        withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
            inspectingHostId = host.id
        }
        if endpointSelections[host.id] == nil {
            Task { await probeHost(host) }
        }
    }

    func closeInspector() {
        withAnimation(.spring(response: 0.26, dampingFraction: 0.88)) {
            inspectingHostId = nil
        }
    }

    /// Default embedded native SwiftTerm connection flow:
    /// - `docked == true`: opens right at the bottom of `HostDetailPaneView` (resizable, expandable).
    /// - `docked == false`: opens in the full-workspace `TerminalWorkspaceView` (can dock back anytime).
    func launchTerminal(
        for host: Host,
        workingDir: String? = nil,
        remoteCommand: String? = nil,
        titleOverride: String? = nil,
        docked: Bool = false,
        forceNew: Bool = false
    ) async {
        if !forceNew && remoteCommand == nil,
           let existing = terminalSessions.first(where: { $0.host.id == host.id && $0.remoteCommand == nil && $0.state == .running }) {
            if docked {
                selectDockedTerminal(existing, for: host.id)
            } else {
                selectFullScreenTerminalSession(existing.id)
            }
            return
        }

        var params: [String: Any] = ["host": host.id]
        if let workingDir, !workingDir.isEmpty {
            params["working_dir"] = workingDir
        }
        if let remoteCommand, !remoteCommand.isEmpty {
            params["remote_command"] = remoteCommand
        }

        do {
            let plan: ConnectPlan = try await client.call("host.connect_plan", params: params)
            let porticoBin = Bundle.main.executableURL?
                .deletingLastPathComponent()
                .appendingPathComponent("portico").path ?? "portico"

            let session = TerminalSession(
                host: host,
                plan: plan,
                title: titleOverride ?? host.name,
                workingDir: workingDir,
                remoteCommand: remoteCommand,
                porticoBin: porticoBin,
                dataDir: client.dataDir,
                socketPath: client.socketPath,
                onProcessExit: { [weak self] sessionId, exitCode in
                    guard let self else { return }
                    if exitCode == nil || exitCode == 0 {
                        withAnimation(.easeOut(duration: 0.18)) {
                            self.closeTerminalSession(sessionId)
                        }
                    } else if exitCode == 255,
                              let target = self.terminalSessions.first(where: { $0.id == sessionId }),
                              target.tmuxSession != nil,
                              target.autoReconnectAttempts < 3 {
                        self.scheduleAutoReattach(for: target)
                    }
                }
            )
            terminalSessions.append(session)
            if docked {
                withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                    dockedTerminalByHost[host.id] = session.id
                    fullScreenTerminalSessionId = nil
                }
                session.focus()
            } else {
                withAnimation(.easeOut(duration: 0.16)) {
                    fullScreenTerminalSessionId = session.id
                }
                session.focus()
            }
            showToast("已连接 \(plan.host_name)（\(plan.endpoint.label) · \(plan.endpoint.rtt_ms ?? 0)ms）")
            ClientLogger.shared.info(
                "terminal",
                "terminal.launch",
                detail: "endpoint=\(plan.endpoint.label) docked=\(docked) hasCmd=\(remoteCommand != nil)",
                host: host.name,
                durationMs: UInt64(plan.endpoint.rtt_ms ?? 0)
            )
        } catch {
            ClientLogger.shared.error(
                "terminal",
                "terminal.launch_failed",
                detail: error.localizedDescription,
                host: host.name
            )
            errorMessage = error.localizedDescription
        }
    }

    func selectDockedTerminal(_ session: TerminalSession, for hostId: String) {
        withAnimation(.easeOut(duration: 0.16)) {
            dockedTerminalByHost[hostId] = session.id
            fullScreenTerminalSessionId = nil
        }
        session.focus()
    }

    func expandTerminalToFullWorkspace(_ session: TerminalSession) {
        withAnimation(.spring(response: 0.34, dampingFraction: 0.86)) {
            fullScreenTerminalSessionId = session.id
        }
        session.focus()
    }

    func dockTerminalToDetail(_ session: TerminalSession) {
        withAnimation(.spring(response: 0.34, dampingFraction: 0.86)) {
            fullScreenTerminalSessionId = nil
            activeSection = .status
            selectedHostId = session.host.id
            inspectingHostId = session.host.id
            dockedTerminalByHost[session.host.id] = session.id
        }
        session.focus()
    }

    /// Hides the bottom docked terminal drawer for a host WITHOUT terminating its SSH sessions.
    func hideDockedTerminal(for hostId: String) {
        withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
            dockedTerminalByHost[hostId] = nil
        }
    }

    /// Hides the full-screen terminal workspace and returns to the main panel WITHOUT terminating sessions.
    func hideFullScreenTerminal() {
        withAnimation(.spring(response: 0.30, dampingFraction: 0.88)) {
            fullScreenTerminalSessionId = nil
        }
    }

    /// Hides the macOS window while preserving all active SSH sessions running in the background.
    func hideMainWindow() {
        if let win = NSApp.keyWindow ?? NSApp.windows.first(where: { $0.canBecomeKey }) {
            win.orderOut(nil)
        } else {
            NSApp.hide(nil)
        }
    }

    /// Guarded terminal close used by `⌘W`: prompts confirmation if the session is still running.
    func requestCloseTerminalSession(_ session: TerminalSession, confirmIfRunning: Bool = true) {
        if confirmIfRunning && confirmCloseRunningTerminal && session.state == .running {
            pendingCloseTerminalSession = session
        } else {
            closeTerminalSession(session.id)
        }
    }

    // MARK: - Managed Port Forwarding (Local / LAN 0.0.0.0 / Target Host Relay)
    func startPortForward(
        sourceHost: Host,
        targetHost: Host?,
        mode: PortForwardMode,
        serviceLabel: String,
        remoteTargetHost: String,
        remotePort: UInt16,
        exposedPort: UInt16,
        bindAllInterfaces: Bool
    ) async -> String? {
        let porticoBin = Bundle.main.executableURL?
            .deletingLastPathComponent()
            .appendingPathComponent("portico").path ?? "portico"
        let lanIp = LocalNetworkHelper.primaryLanIPv4() ?? "127.0.0.1"

        let accessHost: String
        switch mode {
        case .localOnly:
            accessHost = "127.0.0.1"
        case .lanShared:
            accessHost = lanIp
        case .targetHost:
            let tgt = targetHost ?? sourceHost
            accessHost = bindAllInterfaces
                ? (snapshots[tgt.id]?.active_endpoint?.address ?? tgt.endpoints.first?.address ?? "127.0.0.1")
                : "127.0.0.1"
        case .dynamicSocks5:
            accessHost = bindAllInterfaces ? lanIp : "127.0.0.1"
        }

        let managed = ManagedPortForward(
            sourceHost: sourceHost,
            targetHost: targetHost,
            mode: mode,
            serviceLabel: serviceLabel,
            remoteTargetHost: remoteTargetHost,
            remotePort: remotePort,
            exposedPort: exposedPort,
            bindAllInterfaces: bindAllInterfaces,
            accessHost: accessHost
        )

        do {
            var spawned: [Process] = []
            let bindAddr = bindAllInterfaces ? "0.0.0.0" : "127.0.0.1"

            if mode == .targetHost {
                let tgt = targetHost ?? sourceHost
                if tgt.id == sourceHost.id {
                    // Direct same-host exposure (e.g., bind container internal IP onto host port)
                    let plan: ConnectPlan = try await client.call("host.connect_plan", params: ["host": tgt.id])
                    let spec = "\(bindAddr):\(exposedPort):\(remoteTargetHost):\(remotePort)"
                    let proc = try LocalNetworkHelper.spawnSshTunnel(
                        plan: plan,
                        forwardFlag: "-R",
                        forwardSpec: spec,
                        porticoBin: porticoBin,
                        dataDir: client.dataDir,
                        socketPath: client.socketPath
                    ) { [weak managed] code, errText in
                        Task { @MainActor in
                            if let managed, code != 0 {
                                managed.state = .failed(errText.isEmpty ? "退出码 \(code)" : errText)
                            }
                        }
                    }
                    spawned.append(proc)
                } else {
                    // 2-hop relay: sourceHost -> local ephemeral loopback -> targetHost (-R)
                    guard let bridgePort = LocalNetworkHelper.findFreeLocalPort() else {
                        return "无法分配本机中转端口"
                    }
                    let srcPlan: ConnectPlan = try await client.call("host.connect_plan", params: ["host": sourceHost.id])
                    let tgtPlan: ConnectPlan = try await client.call("host.connect_plan", params: ["host": tgt.id])

                    let pullSpec = "127.0.0.1:\(bridgePort):\(remoteTargetHost):\(remotePort)"
                    let pushSpec = "\(bindAddr):\(exposedPort):127.0.0.1:\(bridgePort)"

                    let p1 = try LocalNetworkHelper.spawnSshTunnel(
                        plan: srcPlan,
                        forwardFlag: "-L",
                        forwardSpec: pullSpec,
                        porticoBin: porticoBin,
                        dataDir: client.dataDir,
                        socketPath: client.socketPath
                    ) { [weak managed] code, errText in
                        Task { @MainActor in
                            if let managed, code != 0 {
                                managed.state = .failed(errText.isEmpty ? "源主机隧道退出（\(code)）" : errText)
                            }
                        }
                    }
                    let p2 = try LocalNetworkHelper.spawnSshTunnel(
                        plan: tgtPlan,
                        forwardFlag: "-R",
                        forwardSpec: pushSpec,
                        porticoBin: porticoBin,
                        dataDir: client.dataDir,
                        socketPath: client.socketPath
                    ) { [weak managed] code, errText in
                        Task { @MainActor in
                            if let managed, code != 0 {
                                managed.state = .failed(errText.isEmpty ? "目标主机隧道退出（\(code)）" : errText)
                            }
                        }
                    }
                    spawned.append(contentsOf: [p1, p2])
                }
            } else if mode == .dynamicSocks5 {
                // Dynamic SOCKS5 proxy (`-D bindAddr:exposedPort`)
                let plan: ConnectPlan = try await client.call("host.connect_plan", params: ["host": sourceHost.id])
                let spec = "\(bindAddr):\(exposedPort)"
                let proc = try LocalNetworkHelper.spawnSshTunnel(
                    plan: plan,
                    forwardFlag: "-D",
                    forwardSpec: spec,
                    porticoBin: porticoBin,
                    dataDir: client.dataDir,
                    socketPath: client.socketPath
                ) { [weak managed] code, errText in
                    Task { @MainActor in
                        if let managed, code != 0 {
                            managed.state = .failed(errText.isEmpty ? "退出码 \(code)" : errText)
                        }
                    }
                }
                spawned.append(proc)
            } else {
                // Local-only (`127.0.0.1`) or direct LAN-shared (`0.0.0.0`) forward
                let plan: ConnectPlan = try await client.call("host.connect_plan", params: ["host": sourceHost.id])
                let spec = "\(bindAddr):\(exposedPort):\(remoteTargetHost):\(remotePort)"
                let proc = try LocalNetworkHelper.spawnSshTunnel(
                    plan: plan,
                    forwardFlag: "-L",
                    forwardSpec: spec,
                    porticoBin: porticoBin,
                    dataDir: client.dataDir,
                    socketPath: client.socketPath
                ) { [weak managed] code, errText in
                    Task { @MainActor in
                        if let managed, code != 0 {
                            managed.state = .failed(errText.isEmpty ? "退出码 \(code)" : errText)
                        }
                    }
                }
                spawned.append(proc)
            }

            managed.attach(processes: spawned)
            portForwards.append(managed)

            // Briefly wait 350ms to catch immediate port-in-use or ExitOnForwardFailure errors
            try? await Task.sleep(nanoseconds: 350_000_000)
            if case .failed(let msg) = managed.state {
                ClientLogger.shared.error(
                    "tunnel",
                    "tunnel.start_failed",
                    detail: "mode=\(mode.rawValue) route=\(managed.routeSummary) error=\(msg)",
                    host: sourceHost.name
                )
                stopPortForward(managed.id)
                return msg
            }
            managed.state = .running
            ClientLogger.shared.info(
                "tunnel",
                "tunnel.started",
                detail: "mode=\(mode.rawValue) route=\(managed.routeSummary)",
                host: sourceHost.name
            )
            showToast("端口映射已启动：\(managed.accessUrl)")
            return nil
        } catch {
            ClientLogger.shared.error(
                "tunnel",
                "tunnel.start_failed",
                detail: "mode=\(mode.rawValue) error=\(error.localizedDescription)",
                host: sourceHost.name
            )
            return error.localizedDescription
        }
    }

    func stopPortForward(_ id: UUID) {
        guard let idx = portForwards.firstIndex(where: { $0.id == id }) else { return }
        let removed = portForwards.remove(at: idx)
        removed.terminate()
        ClientLogger.shared.info(
            "tunnel",
            "tunnel.stopped",
            detail: "route=\(removed.routeSummary)",
            host: removed.sourceHost.name
        )
        showToast("已停止端口映射 \(removed.routeSummary)")
    }

    func terminateAllPortForwards() {
        for fwd in portForwards {
            fwd.terminate()
        }
        portForwards.removeAll()
    }

    func selectFullScreenTerminalSession(_ id: UUID) {
        withAnimation(.easeOut(duration: 0.14)) {
            fullScreenTerminalSessionId = id
        }
        if let session = terminalSessions.first(where: { $0.id == id }) {
            session.focus()
        }
    }

    func closeTerminalSession(_ id: UUID) {
        guard let idx = terminalSessions.firstIndex(where: { $0.id == id }) else { return }
        let removed = terminalSessions[idx]
        removed.terminate()
        terminalSessions.remove(at: idx)

        if fullScreenTerminalSessionId == id {
            fullScreenTerminalSessionId = terminalSessions.last?.id
        }
        if dockedTerminalByHost[removed.host.id] == id {
            dockedTerminalByHost[removed.host.id] = terminalSessions.last(where: { $0.host.id == removed.host.id })?.id
        }
        containerDrawerSessionIds.removeAll { $0 == id }
        if activeContainerDrawerSessionId == id {
            activeContainerDrawerSessionId = containerDrawerSessions.last?.id
        }
    }

    /// Launches a container real-time log or interactive shell stream inside the Containers bottom drawer.
    func launchContainerDrawerSession(
        for host: Host,
        remoteCommand: String,
        title: String
    ) async {
        // Reuse an already-open running tab with the exact same title & host if present
        if let existing = containerDrawerSessions.first(where: {
            $0.host.id == host.id && $0.title == title && $0.state == .running
        }) {
            withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                activeContainerDrawerSessionId = existing.id
                fullScreenTerminalSessionId = nil
            }
            existing.focus()
            return
        }

        let params: [String: Any] = [
            "host": host.id,
            "remote_command": remoteCommand
        ]

        do {
            let plan: ConnectPlan = try await client.call("host.connect_plan", params: params)
            let porticoBin = Bundle.main.executableURL?
                .deletingLastPathComponent()
                .appendingPathComponent("portico").path ?? "portico"

            let session = TerminalSession(
                host: host,
                plan: plan,
                title: title,
                workingDir: nil,
                remoteCommand: remoteCommand,
                porticoBin: porticoBin,
                dataDir: client.dataDir,
                socketPath: client.socketPath,
                onProcessExit: { [weak self] sessionId, exitCode in
                    guard let self else { return }
                    if exitCode == nil || exitCode == 0 {
                        withAnimation(.easeOut(duration: 0.18)) {
                            self.closeTerminalSession(sessionId)
                        }
                    }
                }
            )
            terminalSessions.append(session)
            containerDrawerSessionIds.append(session.id)
            withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
                activeContainerDrawerSessionId = session.id
                fullScreenTerminalSessionId = nil
            }
            session.focus()
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func selectContainerDrawerSession(_ id: UUID) {
        withAnimation(.easeOut(duration: 0.14)) {
            activeContainerDrawerSessionId = id
            fullScreenTerminalSessionId = nil
        }
        if let s = terminalSessions.first(where: { $0.id == id }) {
            s.focus()
        }
    }

    func hideContainerDrawer() {
        withAnimation(.spring(response: 0.28, dampingFraction: 0.88)) {
            activeContainerDrawerSessionId = nil
        }
    }

    func inspectContainer(host: Host, containerId: String, force: Bool = false) async {
        let key = "\(host.id):\(containerId)"
        if !force && containerInspects[key] != nil { return }
        if inspectingContainerKeys.contains(key) { return }
        inspectingContainerKeys.insert(key)
        defer { inspectingContainerKeys.remove(key) }
        do {
            let info: ContainerInspectInfo = try await client.call(
                "docker.inspect",
                params: ["host": host.id, "container_id": containerId]
            )
            containerInspects[key] = info
        } catch {
            showToast("获取容器详情失败：\(error.localizedDescription)")
        }
    }

    func performDockerAction(host: Host, container: ContainerSummary, action: String) async {
        let key = "\(host.id):\(container.id)"
        guard !busyContainerKeys.contains(key) else { return }
        busyContainerKeys.insert(key)
        defer { busyContainerKeys.remove(key) }

        let labelMap = ["start": "启动", "stop": "停止", "restart": "重启"]
        let verbLabel = labelMap[action] ?? action
        do {
            let _: DockerActionResult = try await client.call(
                "docker.action",
                params: [
                    "host": host.id,
                    "container_id": container.id,
                    "action": action
                ]
            )
            showToast("已\(verbLabel)容器「\(container.name)」")
            await probeHost(host)
            containerInspects.removeValue(forKey: key)
            await inspectContainer(host: host, containerId: container.id, force: true)
        } catch {
            errorMessage = "\(verbLabel)容器「\(container.name)」失败：\(error.localizedDescription)"
        }
    }

    func scheduleAutoReattach(for session: TerminalSession) {
        session.autoReconnectAttempts += 1
        let attempt = session.autoReconnectAttempts
        let delaySecs = UInt64(min(2 * attempt, 8))
        ClientLogger.shared.info(
            "terminal",
            "tmux.auto_reattach_scheduled",
            detail: "session=\(session.tmuxSession ?? "-") attempt=\(attempt) delay_s=\(delaySecs)",
            host: session.host.name
        )
        showToast("「\(session.host.name)」网络断开，\(delaySecs) 秒后自动重连恢复 tmux 会话（第 \(attempt)/3 次）…")
        Task { @MainActor [weak self, weak session] in
            try? await Task.sleep(nanoseconds: delaySecs * 1_000_000_000)
            guard let self, let session else { return }
            guard self.terminalSessions.contains(where: { $0.id == session.id }) else { return }
            guard session.state != .running else { return }
            await self.reconnectTerminalSession(session)
        }
    }

    func reconnectTerminalSession(_ session: TerminalSession) async {
        var params: [String: Any] = ["host": session.host.id]
        if let dir = session.workingDir, !dir.isEmpty { params["working_dir"] = dir }
        if let cmd = session.remoteCommand, !cmd.isEmpty { params["remote_command"] = cmd }
        if let tmux = session.tmuxSession, !tmux.isEmpty { params["tmux_session"] = tmux }
        do {
            let plan: ConnectPlan = try await client.call("host.connect_plan", params: params)
            let porticoBin = Bundle.main.executableURL?
                .deletingLastPathComponent()
                .appendingPathComponent("portico").path ?? "portico"
            session.terminate()
            session.autoReconnectAttempts = 0
            session.onProcessExit = { [weak self] sessionId, exitCode in
                guard let self else { return }
                if exitCode == nil || exitCode == 0 {
                    withAnimation(.easeOut(duration: 0.18)) {
                        self.closeTerminalSession(sessionId)
                    }
                } else if exitCode == 255,
                          let target = self.terminalSessions.first(where: { $0.id == sessionId }),
                          target.tmuxSession != nil,
                          target.autoReconnectAttempts < 3 {
                    self.scheduleAutoReattach(for: target)
                }
            }
            session.startSshProcess(
                plan: plan,
                porticoBin: porticoBin,
                dataDir: client.dataDir,
                socketPath: client.socketPath
            )
            session.focus()
            ClientLogger.shared.info("terminal", "terminal.reconnect", host: session.host.name)
            showToast("已重新连接 \(session.host.name)")
        } catch {
            ClientLogger.shared.error(
                "terminal",
                "terminal.reconnect_failed",
                detail: error.localizedDescription,
                host: session.host.name
            )
            errorMessage = error.localizedDescription
        }
    }

    func terminateAllTerminalSessions() {
        for s in terminalSessions {
            s.terminate()
        }
        terminalSessions.removeAll()
        fullScreenTerminalSessionId = nil
        dockedTerminalByHost.removeAll()
    }

    /// Optional fallback: open in an external native terminal app (Terminal.app / Ghostty / iTerm2).
    func launchExternalTerminal(for host: Host, workingDir: String? = nil, remoteCommand: String? = nil) async {
        var params: [String: Any] = [
            "host": host.id,
            "terminal": terminalPreference.rawValue
        ]
        if let workingDir, !workingDir.isEmpty {
            params["working_dir"] = workingDir
        }
        if let remoteCommand, !remoteCommand.isEmpty {
            params["remote_command"] = remoteCommand
        }

        do {
            let res: LaunchTerminalResult = try await client.call("host.launch_terminal", params: params)
            showToast("已在外部 \(res.terminal_used) 打开 \(res.host_name)（\(res.endpoint_label) · \(res.rtt_ms)ms）")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func addHost(
        name: String,
        group: String,
        tags: [String] = [],
        username: String,
        endpoints: [EndpointDraft],
        authDict initialAuthDict: [String: Any],
        proxyJump: String = "",
        hardware: String,
        purpose: String,
        workDir: String,
        caution: String,
        showInStatus: Bool = true,
        enrollPassword: String?,
        autoEnrollKey: Bool = false
    ) async -> Bool {
        let validEndpoints = endpoints
            .filter { !$0.address.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
            .enumerated()
            .map { idx, draft -> [String: Any] in
                [
                    "id": draft.existingId ?? UUID().uuidString.lowercased(),
                    "label": draft.label.isEmpty ? "LAN" : draft.label,
                    "address": draft.address.trimmingCharacters(in: .whitespacesAndNewlines),
                    "port": UInt16(draft.port.trimmingCharacters(in: .whitespacesAndNewlines)) ?? 22,
                    "priority": idx,
                    "locked": draft.locked
                ]
            }

        guard !validEndpoints.isEmpty else {
            errorMessage = "请至少填写一个有效的主机地址"
            return false
        }

        var profileDict: [String: Any] = [
            "key_services": [] as [String],
            "cautions": caution.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                ? [] as [String]
                : [caution.trimmingCharacters(in: .whitespacesAndNewlines)]
        ]
        if !hardware.trimmingCharacters(in: .whitespaces).isEmpty { profileDict["hardware"] = hardware.trimmingCharacters(in: .whitespaces) }
        if !purpose.trimmingCharacters(in: .whitespaces).isEmpty { profileDict["purpose"] = purpose.trimmingCharacters(in: .whitespaces) }
        if !workDir.trimmingCharacters(in: .whitespaces).isEmpty { profileDict["work_dir"] = workDir.trimmingCharacters(in: .whitespaces) }

        var authDict = initialAuthDict

        // If user entered a password and chose NOT to auto-enroll a remote key, store the password
        // securely in the local encrypted vault and bind the host to it without touching remote authorized_keys.
        if let pw = enrollPassword, !pw.isEmpty, !autoEnrollKey {
            await ensureVaultAutoReady()
            if vaultStatus?.unlocked == true {
                let secretName = "pw-\(name.trimmingCharacters(in: .whitespacesAndNewlines).lowercased().replacingOccurrences(of: " ", with: "-"))"
                if let meta: VaultSecretMeta = try? await client.call(
                    "vault.put_secret",
                    params: [
                        "name": secretName,
                        "payload": ["kind": "password", "password": pw]
                    ]
                ) {
                    authDict = ["type": "vault_secret", "secret_id": meta.id]
                }
            }
        }

        let probePolicyDict: [String: Any] = [
            "mode": showInStatus ? "focus_auto" : "off",
            "interval_secs": 5,
            "collect_docker": true,
            "collect_gpu": true
        ]

        var params: [String: Any] = [
            "name": name.trimmingCharacters(in: .whitespacesAndNewlines),
            "username": username.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? "root" : username.trimmingCharacters(in: .whitespacesAndNewlines),
            "endpoints": validEndpoints,
            "auth": authDict,
            "tags": tags,
            "profile": profileDict,
            "probe_policy": probePolicyDict
        ]
        if !group.trimmingCharacters(in: .whitespaces).isEmpty {
            params["group"] = group.trimmingCharacters(in: .whitespaces)
        }
        if !proxyJump.trimmingCharacters(in: .whitespaces).isEmpty {
            params["proxy_jump"] = proxyJump.trimmingCharacters(in: .whitespaces)
        }

        do {
            let created: Host = try await client.call("host.add", params: params)
            rememberGroup(created.displayGroup ?? "")
            rememberHostTags(created.tags)
            rememberEndpointLabels(created.endpoints.map(\.label))
            await reloadAll()
            selectedHostId = created.id

            if let pw = enrollPassword, !pw.isEmpty, autoEnrollKey {
                await ensureVaultAutoReady()
                if vaultStatus?.unlocked == true {
                    let enrolled = await enrollKey(host: created, password: pw, keyName: "")
                    if enrolled { return true }
                }
            }

            showToast("已添加主机「\(created.name)」")
            if showInStatus {
                let shouldGuide = created.auth.type == "agent_or_default"
                Task { await probeHost(created, promptAuthIfNeeded: shouldGuide) }
            }
            return true
        } catch {
            errorMessage = error.localizedDescription
            return false
        }
    }

    func updateHost(
        host: Host,
        name: String,
        group: String,
        tags: [String] = [],
        username: String,
        endpoints: [EndpointDraft],
        authDict initialAuthDict: [String: Any],
        proxyJump: String,
        workDir: String = "",
        hardware: String = "",
        showInStatus: Bool = true,
        password: String? = nil,
        autoEnrollKey: Bool = false
    ) async -> Bool {
        let validEndpoints = endpoints
            .filter { !$0.address.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
            .enumerated()
            .map { idx, draft -> [String: Any] in
                [
                    "id": draft.existingId ?? UUID().uuidString.lowercased(),
                    "label": draft.label.isEmpty ? "LAN" : draft.label,
                    "address": draft.address.trimmingCharacters(in: .whitespacesAndNewlines),
                    "port": UInt16(draft.port.trimmingCharacters(in: .whitespacesAndNewlines)) ?? 22,
                    "priority": idx,
                    "locked": draft.locked
                ]
            }

        guard !validEndpoints.isEmpty else {
            errorMessage = "请至少保留一个有效的主机入口地址"
            return false
        }

        var authDict = initialAuthDict
        if let pw = password, !pw.isEmpty, !autoEnrollKey {
            await ensureVaultAutoReady()
            if vaultStatus?.unlocked == true {
                let secretName = "pw-\(name.trimmingCharacters(in: .whitespacesAndNewlines).lowercased().replacingOccurrences(of: " ", with: "-"))"
                if let meta: VaultSecretMeta = try? await client.call(
                    "vault.put_secret",
                    params: [
                        "name": secretName,
                        "payload": ["kind": "password", "password": pw]
                    ]
                ) {
                    authDict = ["type": "vault_secret", "secret_id": meta.id]
                }
            }
        }

        let probePolicyDict: [String: Any] = [
            "mode": showInStatus ? "focus_auto" : "off",
            "interval_secs": host.probe_policy.interval_secs,
            "collect_docker": host.probe_policy.collect_docker,
            "collect_gpu": host.probe_policy.collect_gpu
        ]

        let params: [String: Any] = [
            "host": host.id,
            "name": name.trimmingCharacters(in: .whitespacesAndNewlines),
            "group": group.trimmingCharacters(in: .whitespacesAndNewlines),
            "tags": tags,
            "username": username.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? "root" : username.trimmingCharacters(in: .whitespacesAndNewlines),
            "endpoints": validEndpoints,
            "auth": authDict,
            "proxy_jump": proxyJump.trimmingCharacters(in: .whitespacesAndNewlines),
            "work_dir": workDir.trimmingCharacters(in: .whitespacesAndNewlines),
            "probe_policy": probePolicyDict
        ]

        do {
            let updated: Host = try await client.call("host.update", params: params)
            rememberGroup(updated.displayGroup ?? "")
            rememberHostTags(updated.tags)
            rememberEndpointLabels(updated.endpoints.map(\.label))
            if hardware.trimmingCharacters(in: .whitespacesAndNewlines) != (host.profile.hardware ?? "") {
                let _: Host? = try? await client.call(
                    "host.update_profile",
                    params: ["host": updated.id, "hardware": hardware]
                )
            }
            await reloadAll()
            endpointSelections.removeValue(forKey: updated.id)

            if let pw = password, !pw.isEmpty, autoEnrollKey {
                await ensureVaultAutoReady()
                if vaultStatus?.unlocked == true {
                    let enrolled = await enrollKey(host: updated, password: pw, keyName: "")
                    if enrolled { return true }
                }
            }

            showToast("已更新主机「\(updated.name)」配置")
            if showInStatus {
                Task { await probeHost(updated) }
            }
            return true
        } catch {
            errorMessage = error.localizedDescription
            return false
        }
    }

    func revealVaultSecret(
        _ secret: VaultSecretMeta,
        ownerAuthenticator: ((String) async -> Bool)? = nil
    ) async -> RevealedVaultSecret? {
        let authReason = secret.kind == "ssh_private_key"
            ? "验证本机身份（Touch ID 或系统密码）以查看「\(secret.name)」的明文私钥"
            : "验证本机身份（Touch ID 或系统密码）以查看「\(secret.name)」的明文密码"
        let authenticate = ownerAuthenticator ?? { reason in
            await LocalDeviceKeyStore.authenticateOwner(reason: reason)
        }
        let ok = await authenticate(authReason)
        if !ok {
            showToast("未通过系统身份验证，已取消查看")
            return nil
        }
        if vaultStatus?.unlocked != true {
            await ensureVaultAutoReady()
        }
        do {
            let revealed: RevealedVaultSecret = try await client.call(
                "vault.reveal_secret",
                params: ["query": secret.id]
            )
            return revealed
        } catch {
            errorMessage = error.localizedDescription
            return nil
        }
    }

    func deleteVaultSecret(_ secret: VaultSecretMeta) async -> Bool {
        do {
            let _: VaultSecretMeta = try await client.call(
                "vault.delete_secret",
                params: ["query": secret.id]
            )
            await reloadAll()
            showToast("已删除凭证「\(secret.name)」")
            return true
        } catch {
            errorMessage = error.localizedDescription
            return false
        }
    }

    func removeHost(_ host: Host) async {
        do {
            // Terminate any open terminal sessions belonging to this host first
            let hostSessionIds = terminalSessions.filter { $0.host.id == host.id }.map(\.id)
            for sid in hostSessionIds {
                closeTerminalSession(sid)
            }
            let _: Host = try await client.call("host.remove", params: ["query": host.id])
            snapshots.removeValue(forKey: host.id)
            endpointSelections.removeValue(forKey: host.id)
            if inspectingHostId == host.id {
                withAnimation(.spring(response: 0.30, dampingFraction: 0.88)) {
                    inspectingHostId = nil
                }
            }
            await reloadAll()
            showToast("已移除主机「\(host.name)」")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func lockEndpoint(host: Host, label: String?) async {
        var params: [String: Any] = ["host": host.id]
        if let label { params["endpoint_label"] = label }
        do {
            let _: Host = try await client.call("host.lock_endpoint", params: params)
            await reloadAll()
            await probeHost(host)
            showToast(label.map { "已锁定入口「\($0)」" } ?? "已恢复多入口自动择优")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func updateProfile(
        host: Host,
        purpose: String,
        architecture: String? = nil,
        hardware: String,
        workDir: String,
        servicesRaw: String,
        notes: String,
        cautionsRaw: String
    ) async -> Bool {
        let services = servicesRaw
            .split(separator: ",")
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        let cautions = cautionsRaw
            .split(separator: "\n")
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }

        var params: [String: Any] = [
            "host": host.id,
            "purpose": purpose,
            "hardware": hardware,
            "work_dir": workDir,
            "key_services": services,
            "notes": notes,
            "cautions": cautions
        ]
        if let architecture {
            params["architecture"] = architecture
        }

        do {
            let _: Host = try await client.call("host.update_profile", params: params)
            await reloadAll()
            showToast("已更新「\(host.name)」设备画像")
            return true
        } catch {
            errorMessage = error.localizedDescription
            return false
        }
    }

    func importDefaultSshConfig() async {
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        let path = "\(home)/.ssh/config"
        do {
            let res: ImportSshConfigResult = try await client.call(
                "host.import_ssh_config",
                params: ["path": path]
            )
            await reloadAll()
            showToast("已从 ~/.ssh/config 导入 \(res.imported) 台主机（跳过 \(res.skipped) 台重复项）")
            if res.imported > 0 {
                startProgressiveProbeAll(showCompletionToast: false)
            }
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func initOrUnlockVault(passphrase: String) async -> Bool {
        let method = (vaultStatus?.initialized ?? false) ? "vault.unlock" : "vault.init"
        do {
            let status: VaultStatus = try await client.call(method, params: ["passphrase": passphrase])
            vaultStatus = status
            vaultSecrets = (try? await client.call("vault.list")) ?? []
            showToast(method == "vault.init" ? "加密密钥库已创建并解锁" : "密钥库已解锁")
            return true
        } catch {
            errorMessage = error.localizedDescription
            return false
        }
    }

    func unlockVaultAutomatically() async {
        await ensureVaultAutoReady()
        if vaultStatus?.unlocked == true {
            showToast("已通过本机设备密钥自动解锁")
        } else {
            showVaultSheet = true
        }
    }

    func lockVault() async {
        do {
            vaultStatus = try await client.call("vault.lock")
            vaultSecrets = []
            showToast("密钥库已锁定，内存私钥已清零")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func enrollKey(host: Host, password: String, keyName: String) async -> Bool {
        if vaultStatus?.unlocked != true {
            await ensureVaultAutoReady()
        }
        var params: [String: Any] = [
            "host": host.id,
            "password": password,
            "trust_new_fingerprint": true
        ]
        if !keyName.trimmingCharacters(in: .whitespaces).isEmpty {
            params["key_name"] = keyName
        }
        do {
            let res: EnrollKeyResult = try await client.call("host.enroll_key", params: params)
            await reloadAll()
            showToast("已部署并实测通过专属 Ed25519 密钥「\(res.secret_name)」")
            Task { await probeHost(host) }
            return true
        } catch {
            errorMessage = error.localizedDescription
            return false
        }
    }

    func showToast(_ message: String) {
        toastMessage = message
        Task {
            try? await Task.sleep(nanoseconds: 3_000_000_000)
            if toastMessage == message {
                toastMessage = nil
            }
        }
    }
}
