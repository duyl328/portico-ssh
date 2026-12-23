import AppKit
import SwiftUI
import XCTest
@testable import PorticoApp

@MainActor
final class HostsAndDetailCoverageTests: XCTestCase {

    // MARK: - Local Fixtures & Helpers

    private func assertRendersBothSchemes<V: View>(
        _ view: V,
        size: NSSize,
        settleDuration: TimeInterval = 0.02,
        file: StaticString = #filePath,
        line: UInt = #line
    ) throws {
        let both = try OffscreenViewRenderer.renderBothSchemes(
            view,
            size: size,
            settleDuration: settleDuration,
            file: file,
            line: line
        )
        XCTAssertGreaterThan(both.light.pngData.count, 500, file: file, line: line)
        XCTAssertGreaterThan(both.dark.pngData.count, 500, file: file, line: line)
    }

    private func makeMockRouterWithSftpAndServices(hosts: [PorticoHost]) -> MockDaemonRouter {
        let router = MockDaemonRouter()
        router.hosts = hosts
        router.daemonStatus = TestFixtures.modernDaemonStatus(hostCount: hosts.count)
        router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 2)
        router.vaultSecrets = [
            TestFixtures.dedicatedPorticoKeySecret(id: "sec-portico-1", hostName: "lab-gpu"),
            TestFixtures.sshKeySecret(id: "sec-ssh-1", name: "id_ed25519_work")
        ]
        router.registerEncodable("host.services") { params in
            TestFixtures.hostServicesReport(hostId: params["host"] as? String ?? "host-lab-gpu")
        }
        router.registerEncodable("sftp.list") { params in
            let hid = params["host"] as? String ?? "host-lab-gpu"
            let path = params["path"] as? String ?? "/home/dev"
            return WireSftpListResult(
                host_id: hid, path: path, canonical_path: path,
                entries: [
                    WireRemoteFileEntry(
                        name: "src", path: "\(path)/src", is_dir: true, is_symlink: false,
                        symlink_target: nil, permissions: "drwxr-xr-x", mode: 0o755,
                        size_bytes: 4096, modified_at: TestFixtures.defaultTimestamp, owner: "dev", group: "dev"
                    ),
                    WireRemoteFileEntry(
                        name: "README.md", path: "\(path)/README.md", is_dir: false, is_symlink: false,
                        symlink_target: nil, permissions: "-rw-r--r--", mode: 0o644,
                        size_bytes: 1842, modified_at: TestFixtures.defaultTimestamp, owner: "dev", group: "dev"
                    )
                ],
                fetched_at: TestFixtures.defaultTimestamp, transport_mode: "sftp"
            )
        }
        router.registerEncodable("sftp.helper_status") { params in
            WireSftpHelperStatus(
                host_id: params["host"] as? String ?? "host-lab-gpu",
                transport_mode: "sftp", remote_os: "linux", remote_arch: "x86_64",
                helper_installed: true, bundled_available: true, bundled_size_bytes: 2_097_152,
                remote_path: "/home/dev/.portico/helper"
            )
        }
        router.registerEncodable("host.listening_ports") { _ in
            [
                ListeningPortModel(port: 22, bind_address: "0.0.0.0", local_only: false, process_name: "sshd", pid: 512, container_name: nil, service_hint: "SSH"),
                ListeningPortModel(port: 8000, bind_address: "127.0.0.1", local_only: true, process_name: "docker-proxy", pid: 4100, container_name: "vllm-server", service_hint: "HTTP"),
                ListeningPortModel(port: 3000, bind_address: "0.0.0.0", local_only: false, process_name: "node", pid: 5221, container_name: nil, service_hint: "Grafana / Web")
            ]
        }
        return router
    }

    private func makeRichFleet() -> (
        online: PorticoHost, offline: PorticoHost, authHost: PorticoHost,
        disabledProbe: PorticoHost, siblingMerge: PorticoHost
    ) {
        let online = TestFixtures.host(
            id: "host-lab-gpu", name: "lab-gpu", alias: "5090", group: "实验室",
            tags: ["gpu", "linux", "build"],
            auth: AuthRef(type: "vault_secret", secret_id: "sec-portico-1", path: nil)
        )
        let offline = TestFixtures.host(
            id: "host-offline", name: "edge-jetson", alias: "orin", group: "家里",
            tags: ["arm64", "edge"],
            profile: TestFixtures.hostProfile(purpose: "Edge camera node", hardware: "Jetson Orin"),
            endpoints: [TestFixtures.endpoint(id: "ep-off", label: "LAN", address: "192.168.8.42", port: 22)],
            fingerprint: "SHA256:edgeJetsonFp01"
        )
        let authHost = TestFixtures.host(
            id: "host-auth", name: "staging-api", alias: "stg", group: "公司内网",
            tags: ["api"],
            profile: TestFixtures.hostProfile(purpose: "Staging API server", hardware: "16C · 64 GB"),
            endpoints: [TestFixtures.endpoint(id: "ep-auth", label: "VPN", address: "10.20.0.15", port: 2222)],
            auth: AuthRef(type: "agent_or_default", secret_id: nil, path: nil),
            fingerprint: "SHA256:stagingApiFp01"
        )
        let disabledProbe = TestFixtures.host(
            id: "host-off-probe", name: "cold-archive", alias: nil, group: "个人 VPS",
            tags: ["backup"],
            profile: TestFixtures.hostProfile(purpose: "Cold backup storage", hardware: "Xeon E-2388G · 32 TB"),
            endpoints: [TestFixtures.endpoint(id: "ep-arc", label: "公网", address: "archive.example.com", port: 22)],
            fingerprint: "SHA256:archiveFp01",
            probePolicy: ProbePolicy(mode: "off", interval_secs: 0, collect_docker: false, collect_gpu: false)
        )
        let siblingMerge = TestFixtures.host(
            id: "host-lab-gpu-ts", name: "lab-gpu-tailscale", alias: nil, group: "实验室",
            tags: ["gpu"],
            endpoints: [TestFixtures.endpoint(id: "ep-ts-only", label: "Tailscale", address: "100.64.0.50", port: 22)],
            fingerprint: "SHA256:porticoLabGpuFingerprint01"
        )
        return (online, offline, authHost, disabledProbe, siblingMerge)
    }

    // MARK: - 1. MainView & WindowNavigationState

    func testPorticoWindowRequestCodableAndWindowNavigationStateTransitions() throws {
        let req = PorticoWindowRequest(section: .containers, hostId: "host-lab-gpu", hostTab: .files, initialFilePath: "/srv/models")
        let decoded = try JSONDecoder().decode(PorticoWindowRequest.self, from: JSONEncoder().encode(req))
        XCTAssertEqual(decoded, req)
        XCTAssertEqual(decoded.section, SidebarSection.containers.rawValue)
        XCTAssertEqual(decoded.hostId, "host-lab-gpu")
        XCTAssertEqual(decoded.hostTab, .files)
        XCTAssertEqual(decoded.initialFilePath, "/srv/models")

        let defaultReq = PorticoWindowRequest()
        XCTAssertNil(defaultReq.section)
        XCTAssertNil(defaultReq.hostId)
        XCTAssertNil(defaultReq.hostTab)
        XCTAssertNil(defaultReq.initialFilePath)

        // Primary vs secondary WindowNavigationState initialization
        let primary = WindowNavigationState()
        XCTAssertTrue(primary.isPrimaryWindow)
        XCTAssertEqual(primary.activeSection, .status)
        XCTAssertNil(primary.inspectingHostId)
        XCTAssertEqual(primary.hostDetailTab, .overview)
        XCTAssertFalse(primary.isServicesInspectorOpen)
        XCTAssertEqual(primary.servicesSubTab, .hostServices)

        let secondary = WindowNavigationState(isPrimaryWindow: false, request: decoded)
        XCTAssertFalse(secondary.isPrimaryWindow)
        XCTAssertEqual(secondary.activeSection, .containers)
        XCTAssertEqual(secondary.inspectingHostId, "host-lab-gpu")
        XCTAssertEqual(secondary.hostDetailTab, .files)
        XCTAssertEqual(secondary.initialFilePath, "/srv/models")

        var badReq = PorticoWindowRequest()
        badReq.section = "nonexistent_section"
        XCTAssertEqual(WindowNavigationState(isPrimaryWindow: false, request: badReq).activeSection, .status)

        // openInspector / closeInspector + services inspector state
        let host = TestFixtures.host()
        secondary.fullScreenTerminalSessionId = UUID()
        secondary.openInspector(for: host, tab: .files, initialPath: "/var/log")
        XCTAssertNil(secondary.fullScreenTerminalSessionId)
        XCTAssertEqual(secondary.activeSection, .status)
        XCTAssertEqual(secondary.inspectingHostId, host.id)
        XCTAssertEqual(secondary.hostDetailTab, .files)
        XCTAssertEqual(secondary.initialFilePath, "/var/log")

        secondary.isServicesInspectorOpen = true
        secondary.servicesSubTab = .containers
        XCTAssertTrue(secondary.isServicesInspectorOpen)
        XCTAssertEqual(secondary.servicesSubTab, .containers)

        secondary.closeInspector()
        XCTAssertNil(secondary.inspectingHostId)
    }

    func testStoreSearchFilteringOnlineHostCountAndStatusVisibleHosts() {
        UserDefaultsSnapshot.withIsolatedDefaults {
            let fleet = makeRichFleet()
            let router = makeMockRouterWithSftpAndServices(hosts: [fleet.online, fleet.offline, fleet.authHost, fleet.disabledProbe])
            let store = makeIsolatedStore(router: router)
            store.hosts = [fleet.online, fleet.offline, fleet.authHost, fleet.disabledProbe]
            store.snapshots[fleet.online.id] = TestFixtures.onlineSnapshot(hostId: fleet.online.id)
            store.snapshots[fleet.offline.id] = TestFixtures.offlineSnapshot(hostId: fleet.offline.id)
            store.snapshots[fleet.authHost.id] = TestFixtures.authGuidanceSnapshot(hostId: fleet.authHost.id)

            XCTAssertEqual(store.onlineHostCount, 1)
            XCTAssertEqual(store.filteredHosts.count, 4)
            XCTAssertEqual(store.statusVisibleHosts.map(\.id), [fleet.online.id, fleet.offline.id, fleet.authHost.id])

            store.searchQuery = "  LAB-GPU  "
            XCTAssertEqual(store.filteredHosts.map(\.id), [fleet.online.id])
            store.searchQuery = "orin"
            XCTAssertEqual(store.filteredHosts.map(\.id), [fleet.offline.id])
            store.searchQuery = "公司内网"
            XCTAssertEqual(store.filteredHosts.map(\.id), [fleet.authHost.id])
            store.searchQuery = "arm64"
            XCTAssertEqual(store.filteredHosts.map(\.id), [fleet.offline.id])
            store.searchQuery = "10.20.0.15"
            XCTAssertEqual(store.filteredHosts.map(\.id), [fleet.authHost.id])
            store.searchQuery = "RTX 5090"
            XCTAssertEqual(store.filteredHosts.map(\.id), [fleet.online.id])
            store.searchQuery = "Edge camera"
            XCTAssertEqual(store.filteredHosts.map(\.id), [fleet.offline.id])
            store.searchQuery = "no-such-host-xyz"
            XCTAssertTrue(store.filteredHosts.isEmpty)
        }
    }

    func testMainViewRendersAllSectionsMasterDetailAndOverlaysInLightAndDarkModes() throws {
        try UserDefaultsSnapshot.withIsolatedDefaults {
            let fleet = makeRichFleet()
            let router = makeMockRouterWithSftpAndServices(hosts: [fleet.online, fleet.offline, fleet.authHost])
            let store = makeIsolatedStore(router: router)
            store.daemonStatus = TestFixtures.modernDaemonStatus(hostCount: 3)
            store.hosts = [fleet.online, fleet.offline, fleet.authHost]
            store.snapshots[fleet.online.id] = TestFixtures.onlineSnapshot(hostId: fleet.online.id)
            store.snapshots[fleet.offline.id] = TestFixtures.offlineSnapshot(hostId: fleet.offline.id)
            store.snapshots[fleet.authHost.id] = TestFixtures.authGuidanceSnapshot(hostId: fleet.authHost.id)
            store.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 2)
            store.vaultSecrets = router.vaultSecrets
            store.atomicCommands = [TestFixtures.atomicCommand()]
            store.playbooks = [TestFixtures.playbook()]
            store.policyRules = [TestFixtures.policyRule()]
            store.aiActivity = TestFixtures.aiActivitySnapshot()
            store.hostServices[fleet.online.id] = TestFixtures.hostServicesReport(hostId: fleet.online.id)

            // All 6 SidebarSections in Light & Dark modes
            for section in SidebarSection.allCases {
                let nav = WindowNavigationState(isPrimaryWindow: false, request: PorticoWindowRequest(section: section))
                try assertRendersBothSchemes(MainView(store: store, nav: nav), size: NSSize(width: 1120, height: 700))
            }

            // Master-Detail HostDetailPaneView + toast & pending-approval badge overlay state
            store.toastMessage = "已完成 3 台主机实时状态刷新"
            store.pendingApprovals = [TestFixtures.aiApprovalRecord()]
            store.activeApproval = nil

            let detailNav = WindowNavigationState(
                isPrimaryWindow: false,
                request: PorticoWindowRequest(section: .status, hostId: fleet.online.id, hostTab: .overview)
            )
            try assertRendersBothSchemes(MainView(store: store, nav: detailNav), size: NSSize(width: 1180, height: 740))
        }
    }

    // MARK: - 2. StatusGridView & Fleet Store Actions

    func testStatusGridViewRendersEmptyAndPopulatedCardAndListModes() throws {
        try UserDefaultsSnapshot.withIsolatedDefaults {
            let fleet = makeRichFleet()
            let router = makeMockRouterWithSftpAndServices(hosts: [])
            let store = makeIsolatedStore(router: router)
            let nav = WindowNavigationState(isPrimaryWindow: false)

            // Empty onboarding state with discovery cards
            store.discovery = LocalDiscoveryReport(
                sshConfigPath: "/Users/dev/.ssh/config", sshConfigExists: true, sshConfigHostCount: 4,
                onePasswordAppInstalled: true, onePasswordCliPath: "/opt/homebrew/bin/op", homebrewPath: "/opt/homebrew/bin/brew"
            )
            try assertRendersBothSchemes(StatusGridView(store: store, nav: nav), size: NSSize(width: 980, height: 640))

            // Populated fleet (online + offline + auth-guidance + disabled-probe + merge banner)
            store.hosts = [fleet.online, fleet.offline, fleet.authHost, fleet.disabledProbe, fleet.siblingMerge]
            store.snapshots[fleet.online.id] = TestFixtures.onlineSnapshot(hostId: fleet.online.id)
            store.snapshots[fleet.offline.id] = TestFixtures.offlineSnapshot(hostId: fleet.offline.id)
            store.snapshots[fleet.authHost.id] = TestFixtures.authGuidanceSnapshot(hostId: fleet.authHost.id)
            store.probingHostIds = [fleet.siblingMerge.id]
            XCTAssertFalse(store.mergeSuggestions.isEmpty)

            store.hostsDisplayMode = .card
            try assertRendersBothSchemes(StatusGridView(store: store, nav: nav), size: NSSize(width: 1020, height: 720))

            store.hostsDisplayMode = .list
            try assertRendersBothSchemes(StatusGridView(store: store, nav: nav), size: NSSize(width: 1020, height: 720))

            // Empty filtered search result state
            store.searchQuery = "unmatched-filter-query"
            try assertRendersBothSchemes(StatusGridView(store: store, nav: nav), size: NSSize(width: 900, height: 520))
        }
    }

    func testStoreReloadProbeRemoveAndMergeHostRpcActions() async {
        await UserDefaultsSnapshot.withIsolatedDefaults {
            let fleet = makeRichFleet()
            let router = makeMockRouterWithSftpAndServices(hosts: [fleet.online, fleet.offline, fleet.disabledProbe, fleet.siblingMerge])
            router.snapshots = [
                TestFixtures.onlineSnapshot(hostId: fleet.online.id),
                TestFixtures.offlineSnapshot(hostId: fleet.offline.id)
            ]
            let store = makeIsolatedStore(router: router)

            // 1. reloadAll()
            await store.reloadAll()
            XCTAssertEqual(store.hosts.count, 4)
            XCTAssertEqual(store.snapshots[fleet.online.id]?.reachable, true)
            XCTAssertEqual(store.snapshots[fleet.offline.id]?.reachable, false)
            XCTAssertNil(store.errorMessage)
            XCTAssertEqual(router.callCount(for: "daemon.status"), 1)
            XCTAssertEqual(router.callCount(for: "host.list"), 1)
            XCTAssertEqual(router.callCount(for: "host.snapshots"), 1)

            // 2. probeAllHosts() skips probe_policy.mode == "off"
            router.resetCalls()
            var probedIds: [String] = []
            router.registerEncodable("host.snapshot") { params in
                let hid = params["host"] as? String ?? ""
                probedIds.append(hid)
                return TestFixtures.onlineSnapshot(hostId: hid, cpuPercent: 51.0)
            }
            await store.probeAllHosts()
            for _ in 0..<40 where store.isProbingAll {
                try? await Task.sleep(nanoseconds: 25_000_000)
            }
            XCTAssertFalse(store.isProbingAll)
            XCTAssertEqual(Set(probedIds), Set([fleet.online.id, fleet.offline.id, fleet.siblingMerge.id]))
            XCTAssertFalse(probedIds.contains(fleet.disabledProbe.id))
            XCTAssertEqual(store.snapshots[fleet.offline.id]?.cpu_percent, 51.0)

            // 3. probeHost(_:) success + error handling
            router.resetCalls()
            let lanProbe = EndpointProbeResult(
                endpoint_id: "ep-lan", label: "LAN", address: "10.0.0.50", port: 22,
                priority: 0, locked: false, reachable: true, rtt_ms: 2, ssh_banner: "SSH-2.0-OpenSSH", error: nil
            )
            let expectedSelection = EndpointSelection(host_id: fleet.online.id, host_name: fleet.online.name, selected: lanProbe, candidates: [lanProbe])
            router.registerEncodable("host.probe_endpoints", value: expectedSelection)
            await store.probeHost(fleet.online)
            XCTAssertEqual(router.lastParams(for: "host.probe_endpoints")?["host"] as? String, fleet.online.id)
            XCTAssertEqual(store.endpointSelections[fleet.online.id]?.selected?.rtt_ms, 2)

            router.registerError("host.probe_endpoints", message: "probe failed")
            await store.probeHost(fleet.online)
            XCTAssertTrue(store.errorMessage?.contains("probe failed") == true)
            store.errorMessage = nil
            router.registerEncodable("host.probe_endpoints", value: expectedSelection)

            // 4. mergeHosts(target:source:) + error handling
            router.resetCalls()
            store.inspectingHostId = fleet.siblingMerge.id
            var mergedHost = fleet.online
            mergedHost.endpoints.append(TestFixtures.endpoint(id: "ep-merged-ts", label: "EasyTier", address: "10.144.0.9", port: 22, priority: 3))
            router.registerEncodable("host.merge") { params in
                XCTAssertEqual(params["target"] as? String, fleet.online.id)
                XCTAssertEqual(params["source"] as? String, fleet.siblingMerge.id)
                router.hosts.removeAll { $0.id == fleet.siblingMerge.id }
                router.snapshots.removeAll { $0.host_id == fleet.siblingMerge.id }
                if let idx = router.hosts.firstIndex(where: { $0.id == fleet.online.id }) { router.hosts[idx] = mergedHost }
                return mergedHost
            }
            await store.mergeHosts(target: fleet.online, source: fleet.siblingMerge)
            XCTAssertEqual(router.callCount(for: "host.merge"), 1)
            XCTAssertNil(store.snapshots[fleet.siblingMerge.id])
            XCTAssertEqual(store.inspectingHostId, fleet.online.id)
            XCTAssertFalse(store.hosts.contains(where: { $0.id == fleet.siblingMerge.id }))

            router.registerError("host.merge", message: "cannot merge same host")
            await store.mergeHosts(target: fleet.online, source: fleet.offline)
            XCTAssertTrue(store.errorMessage?.contains("cannot merge same host") == true)
            store.errorMessage = nil

            // 5. removeHost(_:) + lockEndpoint + error paths
            router.resetCalls()
            store.inspectingHostId = fleet.offline.id
            router.registerEncodable("host.remove") { params in
                XCTAssertEqual(params["query"] as? String, fleet.offline.id)
                router.hosts.removeAll { $0.id == fleet.offline.id }
                router.snapshots.removeAll { $0.host_id == fleet.offline.id }
                return fleet.offline
            }
            await store.removeHost(fleet.offline)
            XCTAssertEqual(router.callCount(for: "host.remove"), 1)
            XCTAssertNil(store.snapshots[fleet.offline.id])
            XCTAssertNil(store.inspectingHostId)
            XCTAssertFalse(store.hosts.contains(where: { $0.id == fleet.offline.id }))

            router.registerEncodable("host.lock_endpoint") { params in
                XCTAssertEqual(params["host"] as? String, fleet.online.id)
                XCTAssertEqual(params["endpoint_label"] as? String, "LAN")
                return mergedHost
            }
            await store.lockEndpoint(host: fleet.online, label: "LAN")
            XCTAssertEqual(router.callCount(for: "host.lock_endpoint"), 1)

            router.registerError("host.remove", message: "host removal denied")
            await store.removeHost(fleet.disabledProbe)
            XCTAssertTrue(store.errorMessage?.contains("host removal denied") == true)
            store.errorMessage = nil

            router.registerError("host.list", message: "daemon offline")
            await store.reloadAll()
            XCTAssertTrue(store.errorMessage?.contains("daemon offline") == true)
        }
    }

    // MARK: - 3. HostDetailPaneView, Overview Sections & Telemetry Views

    func testHostDetailPaneOverviewFilesSplitInspectorAndTelemetryRendering() throws {
        try UserDefaultsSnapshot.withIsolatedDefaults {
            let fleet = makeRichFleet()
            let router = makeMockRouterWithSftpAndServices(hosts: [fleet.online, fleet.offline])
            let store = makeIsolatedStore(router: router)
            store.hosts = [fleet.online, fleet.offline]
            store.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 2)
            store.vaultSecrets = router.vaultSecrets

            let multiGpuSnap = TestFixtures.onlineSnapshot(
                hostId: fleet.online.id, cpuPercent: 72.5,
                disks: [
                    DiskUsage(mount_point: "/", used_bytes: 210_000_000_000, total_bytes: 500_000_000_000),
                    DiskUsage(mount_point: "/data", used_bytes: 3_500_000_000_000, total_bytes: 4_000_000_000_000),
                    DiskUsage(mount_point: "/mnt/nvme", used_bytes: 900_000_000_000, total_bytes: 2_000_000_000_000)
                ],
                gpus: [
                    GpuUsage(name: "NVIDIA GeForce RTX 5090", utilization_percent: 82.0, memory_used_mb: 24_576, memory_total_mb: 32_768, temperature_celsius: 78.0),
                    GpuUsage(name: "NVIDIA GeForce RTX 5090 #2", utilization_percent: 45.0, memory_used_mb: 12_288, memory_total_mb: 32_768, temperature_celsius: 61.0)
                ]
            )
            store.snapshots[fleet.online.id] = multiGpuSnap
            store.snapshots[fleet.offline.id] = TestFixtures.offlineSnapshot(
                hostId: fleet.offline.id, error: "Local network access unreachable for 192.168.8.42"
            )
            store.hostServices[fleet.online.id] = TestFixtures.hostServicesReport(hostId: fleet.online.id)
            let lanCand = EndpointProbeResult(endpoint_id: "ep-lan", label: "LAN", address: "10.0.0.50", port: 22, priority: 0, locked: false, reachable: true, rtt_ms: 3, ssh_banner: "SSH-2.0", error: nil)
            let tsCand = EndpointProbeResult(endpoint_id: "ep-ts", label: "Tailscale", address: "100.64.0.50", port: 22, priority: 1, locked: false, reachable: true, rtt_ms: 28, ssh_banner: "SSH-2.0", error: nil)
            let wanCand = EndpointProbeResult(endpoint_id: "ep-wan", label: "公网", address: "gpu.example.com", port: 2222, priority: 2, locked: false, reachable: false, rtt_ms: nil, ssh_banner: nil, error: "timeout")
            store.endpointSelections[fleet.online.id] = EndpointSelection(host_id: fleet.online.id, host_name: fleet.online.name, selected: lanCand, candidates: [lanCand, tsCand, wanCand])

            // 1. Online host full-width .overview tab
            let navOverview = WindowNavigationState(isPrimaryWindow: false)
            navOverview.openInspector(for: fleet.online, tab: .overview)
            try assertRendersBothSchemes(HostDetailPaneView(store: store, nav: navOverview, host: fleet.online), size: NSSize(width: 1040, height: 780))

            // 2. Online host split-pane services inspector (.hostServices & .containers)
            navOverview.isServicesInspectorOpen = true
            navOverview.servicesSubTab = .hostServices
            try assertRendersBothSchemes(HostDetailPaneView(store: store, nav: navOverview, host: fleet.online), size: NSSize(width: 1120, height: 740))

            navOverview.servicesSubTab = .containers
            try assertRendersBothSchemes(HostDetailPaneView(store: store, nav: navOverview, host: fleet.online), size: NSSize(width: 1120, height: 740))

            // 3. Online host .files tab
            let navFiles = WindowNavigationState(isPrimaryWindow: false)
            navFiles.openInspector(for: fleet.online, tab: .files, initialPath: "/home/dev")
            try assertRendersBothSchemes(HostDetailPaneView(store: store, nav: navFiles, host: fleet.online), size: NSSize(width: 1040, height: 740), settleDuration: 0.04)

            // 4. Offline host with error banner & diagnostic card
            let navOffline = WindowNavigationState(isPrimaryWindow: false)
            navOffline.openInspector(for: fleet.offline, tab: .overview)
            try assertRendersBothSchemes(HostDetailPaneView(store: store, nav: navOffline, host: fleet.offline), size: NSSize(width: 980, height: 680))

            // 5. Diagnostic report card + Docker diagnostic card + compact telemetry column
            let diagReport = HostDiagnosticReport(
                target: "192.168.8.42:22",
                steps: [
                    DiagnosticStepResult(stage: "1. ICMP Ping", status: .pass, detail: "2.1ms"),
                    DiagnosticStepResult(stage: "2. TCP 端口 22", status: .warn, detail: "Local network blocked"),
                    DiagnosticStepResult(stage: "3. SSH 握手", status: .fail, detail: "EHOSTUNREACH")
                ],
                likelyLocalNetworkBlocked: true,
                summary: "请在系统设置授予 Portico 本地网络权限"
            )
            let auxCards = VStack(spacing: 12) {
                HostConnectionDiagnosticCard(
                    store: store, host: fleet.offline, primaryAddress: "192.168.8.42", primaryPort: 22,
                    errorMessage: "Local network unreachable",
                    runningDiagnostic: .constant(false), diagnosticReport: .constant(diagReport)
                )
                HostDockerDiagnosticCard(username: "dev", rawError: "permission denied accessing /var/run/docker.sock")
                HostTelemetrySection(snapshot: multiGpuSnap, compactColumn: true)
            }
            .padding(16)
            try assertRendersBothSchemes(auxCards, size: NSSize(width: 460, height: 760))
        }
    }

    // MARK: - 4. HostServicesSectionView & HostServiceDetailDrawer

    func testHostServicesLoadInspectAndActionRpcsIncludingPrivilegePrompt() async {
        await UserDefaultsSnapshot.withIsolatedDefaults {
            let host = TestFixtures.host()
            let nginx = TestFixtures.hostServiceEntry(name: "nginx.service", state: "running", autoStart: true)
            let report = TestFixtures.hostServicesReport(hostId: host.id, services: [nginx])
            let inspectInfo = TestFixtures.serviceInspectInfo(
                name: nginx.name,
                recentErrors: ["upstream timed out (110: Connection timed out)"],
                listeningPorts: [80, 443]
            )

            let router = MockDaemonRouter()
            router.hosts = [host]
            router.registerEncodable("host.services", value: report)
            router.registerEncodable("host.service_inspect", value: inspectInfo)
            let store = makeIsolatedStore(router: router)

            // 1. fetchHostServices success + error
            await store.fetchHostServices(for: host)
            XCTAssertEqual(router.callCount(for: "host.services"), 1)
            XCTAssertEqual(router.lastParams(for: "host.services")?["host"] as? String, host.id)
            XCTAssertEqual(router.lastParams(for: "host.services")?["mode"] as? String, "all")
            XCTAssertEqual(router.lastParams(for: "host.services")?["include_system"] as? Bool, true)
            XCTAssertEqual(store.hostServices[host.id]?.services.count, 1)
            XCTAssertFalse(store.loadingServicesHostIds.contains(host.id))
            XCTAssertNil(store.hostServicesErrors[host.id])

            router.registerError("host.services", message: "systemctl unavailable")
            await store.fetchHostServices(for: host)
            XCTAssertTrue(store.hostServicesErrors[host.id]?.contains("systemctl unavailable") == true)
            router.registerEncodable("host.services", value: report)

            // 2. inspectHostService cache & force refresh
            let key = store.serviceStateKey(hostId: host.id, service: nginx)
            await store.inspectHostService(host: host, service: nginx)
            XCTAssertEqual(router.callCount(for: "host.service_inspect"), 1)
            XCTAssertEqual(router.lastParams(for: "host.service_inspect")?["service"] as? String, nginx.name)
            XCTAssertEqual(store.serviceInspects[key]?.listening_ports, [80, 443])

            await store.inspectHostService(host: host, service: nginx, force: false)
            XCTAssertEqual(router.callCount(for: "host.service_inspect"), 1)

            await store.inspectHostService(host: host, service: nginx, force: true)
            XCTAssertEqual(router.callCount(for: "host.service_inspect"), 2)

            // 3. runHostServiceAction success triggers services + inspect refresh
            router.resetCalls()
            router.registerEncodable(
                "host.service_action",
                value: TestFixtures.serviceActionResult(ok: true, service: nginx.name, action: "restart", requiresPrivilege: false)
            )
            await store.runHostServiceAction(host: host, service: nginx, action: .restart)
            XCTAssertEqual(router.callCount(for: "host.service_action"), 1)
            XCTAssertEqual(router.lastParams(for: "host.service_action")?["action"] as? String, "restart")
            XCTAssertEqual(router.callCount(for: "host.services"), 1)
            XCTAssertEqual(router.callCount(for: "host.service_inspect"), 1)
            XCTAssertNil(store.servicePrivilegePrompts[key])
            XCTAssertFalse(store.busyServiceKeys.contains(key))

            // 4. runHostServiceAction with requires_privilege == true populates privilege prompt state
            router.resetCalls()
            let privResult = TestFixtures.serviceActionResult(
                ok: false, service: nginx.name, action: "stop", requiresPrivilege: true,
                suggestedTerminalCommand: "sudo systemctl stop 'nginx.service'",
                message: "Interactive authentication required"
            )
            router.registerEncodable("host.service_action", value: privResult)
            await store.runHostServiceAction(host: host, service: nginx, action: .stop)
            XCTAssertEqual(store.servicePrivilegePrompts[key], privResult)
            XCTAssertEqual(store.servicePrivilegePrompts[key]?.suggested_terminal_command, "sudo systemctl stop 'nginx.service'")
            XCTAssertEqual(router.callCount(for: "host.services"), 0)
            XCTAssertFalse(store.busyServiceKeys.contains(key))

            // 5. runHostServiceAction RPC error clears busy state
            router.registerError("host.service_action", message: "ssh pipe broken")
            await store.runHostServiceAction(host: host, service: nginx, action: .reload)
            XCTAssertFalse(store.busyServiceKeys.contains(key))
            XCTAssertTrue(store.toastMessage?.contains("ssh pipe broken") == true)
        }
    }

    func testHostServicesViewsAndDetailDrawerRenderAllStatesInLightAndDarkModes() throws {
        try UserDefaultsSnapshot.withIsolatedDefaults {
            let host = TestFixtures.host()
            let router = makeMockRouterWithSftpAndServices(hosts: [host])
            let store = makeIsolatedStore(router: router)
            store.hosts = [host]

            // 1. Empty offline state
            try assertRendersBothSchemes(
                HostServicesPaneView(store: store, host: host, isReachable: false, needsAuth: false),
                size: NSSize(width: 640, height: 320)
            )

            // 2. Loading state
            store.loadingServicesHostIds = [host.id]
            try assertRendersBothSchemes(
                HostServicesPaneView(store: store, host: host, isReachable: false),
                size: NSSize(width: 640, height: 220)
            )
            store.loadingServicesHostIds = []

            // 3. Error state
            store.hostServicesErrors[host.id] = "failed to query systemd over SSH"
            try assertRendersBothSchemes(
                HostServicesPaneView(store: store, host: host, isReachable: false),
                size: NSSize(width: 640, height: 220)
            )
            store.hostServicesErrors[host.id] = nil

            // 4. Populated state (running, starting, failed, autostart-inactive)
            let runningSvc = TestFixtures.hostServiceEntry(name: "nginx.service", description: "Nginx Web Server", state: "running", autoStart: true, startupDurationMs: 420)
            let startingSvc = TestFixtures.hostServiceEntry(name: "vllm.service", description: "vLLM Inference Server", state: "starting", rawState: "activating/start", autoStart: true, pid: 3320, startupDurationMs: 4200)
            let failedSvc = TestFixtures.hostServiceEntry(name: "redis-worker.service", description: "Redis Queue Worker", state: "failed", rawState: "failed/result", autoStart: true, pid: nil, startupDurationMs: nil)
            let inactiveAutostartSvc = TestFixtures.hostServiceEntry(name: "caddy.service", description: "Caddy Proxy", state: "stopped", rawState: "inactive/dead", autoStart: true, pid: nil)
            store.hostServices[host.id] = TestFixtures.hostServicesReport(
                hostId: host.id,
                services: [runningSvc, startingSvc, failedSvc, inactiveAutostartSvc],
                warnings: ["user systemd bus unavailable"]
            )
            try assertRendersBothSchemes(
                HostServicesPaneView(store: store, host: host, isReachable: true),
                size: NSSize(width: 680, height: 540)
            )

            // 5. HostOverviewServicesPreviewSection (no containers -> dual service preview cards)
            let noCtrSnap = TestFixtures.onlineSnapshot(hostId: host.id, containers: [])
            try assertRendersBothSchemes(
                HostOverviewServicesPreviewSection(store: store, host: host, snapshot: noCtrSnap, isWide: true, onOpenServices: { _ in }),
                size: NSSize(width: 900, height: 340)
            )

            // 6. HostServiceDetailDrawer (inspect info + ports + errors + sudo privilege prompt)
            let failedKey = store.serviceStateKey(hostId: host.id, service: failedSvc)
            store.serviceInspects[failedKey] = TestFixtures.serviceInspectInfo(
                name: failedSvc.name, activeState: "failed", subState: "failed",
                exitCode: "status=1/FAILURE", startupDurationMs: 3600,
                recentErrors: ["bind: address already in use", "Main process exited, code=exited, status=1"],
                listeningPorts: [6379, 16379]
            )
            store.servicePrivilegePrompts[failedKey] = TestFixtures.serviceActionResult(
                ok: false, service: failedSvc.name, action: "restart", requiresPrivilege: true,
                suggestedTerminalCommand: "sudo systemctl restart 'redis-worker.service'",
                message: "需要 sudo 权限以重启系统级服务"
            )
            try assertRendersBothSchemes(
                HostServiceDetailDrawer(store: store, host: host, service: failedSvc, onOpenDirectory: { _ in }).padding(12),
                size: NSSize(width: 640, height: 420)
            )
        }
    }

    // MARK: - 5. AuthGuidanceView & FingerprintConflictCard

    func testAuthGuidanceAndFingerprintRpcsAndParsing() async {
        await UserDefaultsSnapshot.withIsolatedDefaults {
            // FingerprintMismatchInfo.parse
            let parsed = FingerprintMismatchInfo.parse(
                from: "host fingerprint mismatch for 'router': expected SHA256:expected123, got SHA256:actual456"
            )
            XCTAssertEqual(parsed, FingerprintMismatchInfo(expected: "SHA256:expected123", actual: "SHA256:actual456"))
            XCTAssertNil(FingerprintMismatchInfo.parse(from: "connection refused"))
            XCTAssertNil(FingerprintMismatchInfo.parse(from: "host fingerprint mismatch: expected , got SHA256:abc"))

            let host = TestFixtures.host(
                id: "host-auth-rpc", name: "router-home",
                auth: AuthRef(type: "external_key_file", secret_id: nil, path: "~/.ssh/id_rsa")
            )
            let router = MockDaemonRouter()
            router.hosts = [host]
            router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 3)
            router.vaultSecrets = [
                TestFixtures.passwordSecret(id: "sec-pwd-1", name: "router-pw"),
                TestFixtures.sshKeySecret(id: "sec-shared-1", name: "shared-work-key"),
                TestFixtures.dedicatedPorticoKeySecret(id: "sec-ded-1", hostName: "router-home")
            ]
            let store = makeIsolatedStore(router: router)
            store.hosts = [host]
            store.vaultStatus = router.vaultStatus
            store.vaultSecrets = router.vaultSecrets

            // nonDedicatedAuthReason across all auth modes + dismiss state
            XCTAssertEqual(store.nonDedicatedAuthReason(for: host), .externalKeyFile(path: "~/.ssh/id_rsa"))
            var agentHost = host; agentHost.auth = AuthRef(type: "agent_or_default", secret_id: nil, path: nil)
            XCTAssertEqual(store.nonDedicatedAuthReason(for: agentHost), .externalAgent)
            var pwdHost = host; pwdHost.auth = AuthRef(type: "vault_secret", secret_id: "sec-pwd-1", path: nil)
            XCTAssertEqual(store.nonDedicatedAuthReason(for: pwdHost), .vaultPassword(secretName: "router-pw"))
            var sharedHost = host; sharedHost.auth = AuthRef(type: "vault_secret", secret_id: "sec-shared-1", path: nil)
            XCTAssertEqual(store.nonDedicatedAuthReason(for: sharedHost), .importedOrSharedKey(secretName: "shared-work-key"))
            var dedicatedHost = host; dedicatedHost.auth = AuthRef(type: "vault_secret", secret_id: "sec-ded-1", path: nil)
            XCTAssertNil(store.nonDedicatedAuthReason(for: dedicatedHost))

            XCTAssertFalse(store.isUpgradeBannerDismissed(for: host))
            store.dismissUpgradeBanner(for: host)
            XCTAssertTrue(store.isUpgradeBannerDismissed(for: host))

            // authorizeHostWithAgent (success & unmatched)
            router.registerEncodable("host.probe_endpoints", value: EndpointSelection(host_id: host.id, host_name: host.name, selected: nil, candidates: []))
            router.registerEncodable("host.snapshot", value: TestFixtures.onlineSnapshot(hostId: host.id))
            router.registerEncodable("host.auto_auth", value: AutoAuthResult(
                host_id: host.id, host_name: host.name, authenticated: true,
                matched_source: "1password", matched_label: "Work Key", bound_auth: nil,
                enrolled_secret_id: "sec-ded-1", enrolled_secret_name: "portico-router-home-ed25519",
                host_fingerprint: "SHA256:fp1", guidance: nil, error: nil
            ))
            let agentRes = await store.authorizeHostWithAgent(host: host, enrollDedicatedKey: true)
            XCTAssertTrue(agentRes.ok)
            XCTAssertEqual(router.lastParams(for: "host.auto_auth")?["allow_interactive_agent"] as? Bool, true)
            XCTAssertEqual(router.lastParams(for: "host.auto_auth")?["enroll_dedicated_key"] as? Bool, true)

            let unmatchedGuidance = TestFixtures.authFailureGuidance(summary: "1Password rejected authorization")
            store.authGuideContext = AuthGuideContext(host: host, guidance: TestFixtures.authFailureGuidance())
            router.registerEncodable("host.auto_auth", value: AutoAuthResult(
                host_id: host.id, host_name: host.name, authenticated: false,
                matched_source: nil, matched_label: nil, bound_auth: nil,
                enrolled_secret_id: nil, enrolled_secret_name: nil, host_fingerprint: nil,
                guidance: unmatchedGuidance, error: nil
            ))
            let agentFail = await store.authorizeHostWithAgent(host: host, enrollDedicatedKey: false)
            XCTAssertFalse(agentFail.ok)
            XCTAssertEqual(agentFail.error, "1Password rejected authorization")
            XCTAssertEqual(store.authGuideContext?.guidance.summary, "1Password rejected authorization")

            // connectHostWithPassword (empty guard, enroll_key, save_password)
            let emptyPw = await store.connectHostWithPassword(host: host, password: "", enrollKey: true)
            XCTAssertFalse(emptyPw.ok)
            router.registerEncodable("host.connect_with_password") { params in
                ConnectWithPasswordResult(
                    host_id: host.id, host_name: host.name,
                    save_mode: params["save_mode"] as? String ?? "enroll_key",
                    secret_id: "sec-new", secret_name: "portico-router-home",
                    public_key: "ssh-ed25519 AAAATEST", host_fingerprint: "SHA256:fp2", verified: true
                )
            }
            let pwEnroll = await store.connectHostWithPassword(host: host, password: "secret-pass", enrollKey: true)
            XCTAssertTrue(pwEnroll.ok)
            XCTAssertEqual(router.lastParams(for: "host.connect_with_password")?["save_mode"] as? String, "enroll_key")
            let pwSave = await store.connectHostWithPassword(host: host, password: "secret-pass", enrollKey: false)
            XCTAssertTrue(pwSave.ok)
            XCTAssertEqual(router.lastParams(for: "host.connect_with_password")?["save_mode"] as? String, "save_password")

            // trustHostFingerprint & cloneHostForFingerprint RPCs
            var trustedHost = host; trustedHost.fingerprint = "SHA256:newFp999"
            router.registerEncodable("host.trust_fingerprint") { params in
                XCTAssertEqual(params["host"] as? String, host.id)
                XCTAssertEqual(params["fingerprint"] as? String, "SHA256:newFp999")
                return trustedHost
            }
            await store.trustHostFingerprint(host: host, fingerprint: "SHA256:newFp999")
            XCTAssertEqual(router.callCount(for: "host.trust_fingerprint"), 1)
            XCTAssertNil(store.errorMessage)

            let clonedHost = TestFixtures.host(id: "host-router-office", name: "router-office", fingerprint: "SHA256:officeFp777")
            router.registerEncodable("host.clone_for_fingerprint") { params in
                XCTAssertEqual(params["source_host"] as? String, host.id)
                XCTAssertEqual(params["new_name"] as? String, "router-office")
                XCTAssertEqual(params["fingerprint"] as? String, "SHA256:officeFp777")
                router.hosts.append(clonedHost)
                return clonedHost
            }
            let created = await store.cloneHostForFingerprint(sourceHost: host, newName: "router-office", fingerprint: "SHA256:officeFp777")
            XCTAssertEqual(created?.id, clonedHost.id)
            XCTAssertEqual(router.callCount(for: "host.clone_for_fingerprint"), 1)
        }
    }

    func testAuthGuidanceScenariosAndFingerprintConflictCardsRenderInLightAndDarkModes() throws {
        try UserDefaultsSnapshot.withIsolatedDefaults {
            let router = MockDaemonRouter()
            let host = TestFixtures.host(
                id: "host-router-home", name: "router-home",
                endpoints: [TestFixtures.endpoint(id: "ep-r1", label: "LAN", address: "192.168.8.1", port: 22)],
                fingerprint: "SHA256:homeRouterFp"
            )
            let sibling = TestFixtures.host(
                id: "host-router-office", name: "router-office",
                endpoints: [TestFixtures.endpoint(id: "ep-r2", label: "LAN", address: "192.168.8.1", port: 22)],
                fingerprint: "SHA256:officeRouterFp"
            )
            let store = makeIsolatedStore(router: router)
            store.hosts = [host, sibling]
            let nav = WindowNavigationState(isPrimaryWindow: false)

            // All 4 AuthGuidance scenarios: 1Password matched, password allowed, vault locked, no keys matched
            let scenarios: [AuthFailureGuidance] = [
                TestFixtures.authFailureGuidance(
                    onePasswordAgentAvailable: true, onePasswordKeyMatched: true,
                    remoteAllowsPassword: true, recommendedAction: "authorize_1password",
                    summary: "1Password SSH Agent 已匹配到可用密钥"
                ),
                TestFixtures.authFailureGuidance(
                    onePasswordAgentAvailable: false, onePasswordKeyMatched: false,
                    remoteAllowsPassword: true, recommendedAction: "password_connect",
                    summary: "远端允许密码登录"
                ),
                TestFixtures.authFailureGuidance(
                    vaultLocked: true, onePasswordAgentAvailable: false, onePasswordKeyMatched: false,
                    remoteAllowsPassword: true, recommendedAction: "unlock_vault",
                    summary: "密钥库已锁定"
                ),
                TestFixtures.authFailureGuidance(
                    triedSources: ["已绑定凭证 (id_ed25519_work)"], vaultLocked: false,
                    vaultKeyCount: 0, localKeyCount: 0, systemAgentAvailable: false,
                    onePasswordAgentAvailable: false, onePasswordKeyMatched: false,
                    remoteAllowsPassword: false, recommendedAction: "import_key",
                    summary: "未匹配到任何可用私钥"
                )
            ]

            for guidance in scenarios {
                try assertRendersBothSchemes(
                    AuthGuidanceCard(store: store, host: host, guidance: guidance).padding(12),
                    size: NSSize(width: 620, height: 280)
                )
            }

            try assertRendersBothSchemes(
                SmartAuthGuideSheet(store: store, context: AuthGuideContext(host: host, guidance: scenarios[0])),
                size: NSSize(width: 580, height: 420)
            )
            try assertRendersBothSchemes(
                DedicatedKeyUpgradeBanner(store: store, host: host, reason: .externalKeyFile(path: "~/.ssh/id_ed25519")).padding(12),
                size: NSSize(width: 720, height: 140)
            )

            // FingerprintConflictCard: unregistered device & known sibling branches
            let unknownMismatch = FingerprintMismatchInfo(expected: "SHA256:homeRouterFp", actual: "SHA256:brandNewDeviceFp")
            try assertRendersBothSchemes(
                FingerprintConflictCard(store: store, nav: nav, host: host, primaryAddress: "192.168.8.1", mismatch: unknownMismatch).padding(12),
                size: NSSize(width: 720, height: 220)
            )

            let knownSiblingMismatch = FingerprintMismatchInfo(expected: "SHA256:homeRouterFp", actual: "SHA256:officeRouterFp")
            try assertRendersBothSchemes(
                FingerprintConflictCard(store: store, nav: nav, host: host, primaryAddress: "192.168.8.1", mismatch: knownSiblingMismatch).padding(12),
                size: NSSize(width: 720, height: 150)
            )
        }
    }

    // MARK: - 6. PortForwardSheet & PortForwardSavedRulesView

    func testPortForwardModelsAndSavedRuleCrudRpcs() async throws {
        await UserDefaultsSnapshot.withIsolatedDefaults {
            let host = TestFixtures.host()
            let target = TestFixtures.host(id: "host-relay", name: "relay-box")

            let localRule = TestFixtures.portForwardRuleStatus(
                id: "pf-local", hostId: host.id, hostName: host.name, kind: "local",
                label: "vLLM API", bindAddress: "127.0.0.1", localPort: 8000,
                remoteHost: "127.0.0.1", remotePort: 8000, autoStart: true, active: true
            )
            let remoteRule = TestFixtures.portForwardRuleStatus(
                id: "pf-remote", hostId: host.id, hostName: host.name, kind: "remote",
                label: "Webhook Relay", bindAddress: "0.0.0.0", localPort: 9000,
                remoteHost: "127.0.0.1", remotePort: 9000, autoStart: false, active: false,
                lastError: "remote port 9000 already bound"
            )
            let socksRule = TestFixtures.portForwardRuleStatus(
                id: "pf-socks", hostId: host.id, hostName: host.name, kind: "dynamic_socks5",
                label: "Lab SOCKS5", bindAddress: "127.0.0.1", localPort: 1080,
                remoteHost: "127.0.0.1", remotePort: 0, autoStart: true, active: true
            )

            XCTAssertEqual(localRule.rule.kindFlag, "-L")
            XCTAssertEqual(remoteRule.rule.kindFlag, "-R")
            XCTAssertEqual(socksRule.rule.kindFlag, "-D")
            XCTAssertTrue(localRule.rule.routeDescription.contains("127.0.0.1:8000"))
            XCTAssertTrue(remoteRule.rule.routeDescription.contains("←"))
            XCTAssertTrue(socksRule.rule.routeDescription.contains("SOCKS5"))

            let managedLocal = ManagedPortForward(sourceHost: host, targetHost: nil, mode: .localOnly, serviceLabel: "API", remoteTargetHost: "127.0.0.1", remotePort: 8000, exposedPort: 8000, bindAllInterfaces: false, accessHost: "127.0.0.1")
            let managedRelay = ManagedPortForward(sourceHost: host, targetHost: target, mode: .targetHost, serviceLabel: "Relay", remoteTargetHost: "127.0.0.1", remotePort: 8080, exposedPort: 18080, bindAllInterfaces: true, accessHost: "10.0.0.99")
            let managedSocks = ManagedPortForward(sourceHost: host, targetHost: nil, mode: .dynamicSocks5, serviceLabel: "SOCKS5", remoteTargetHost: "127.0.0.1", remotePort: 0, exposedPort: 1080, bindAllInterfaces: false, accessHost: "127.0.0.1")
            XCTAssertEqual(managedLocal.accessUrl, "http://127.0.0.1:8000")
            XCTAssertEqual(managedRelay.accessUrl, "http://10.0.0.99:18080")
            XCTAssertEqual(managedSocks.accessUrl, "socks5h://127.0.0.1:1080")
            XCTAssertTrue(managedRelay.routeSummary.contains(target.name))
            XCTAssertTrue(managedSocks.routeSummary.contains("SOCKS5"))

            let router = makeMockRouterWithSftpAndServices(hosts: [host, target])
            router.portForwardRules = [localRule, remoteRule]
            let store = makeIsolatedStore(router: router)

            // 1. refreshSavedPortForwardRules
            await store.refreshSavedPortForwardRules()
            XCTAssertEqual(router.callCount(for: "tunnel.rule_list"), 1)
            XCTAssertEqual(store.savedPortForwardRules.count, 2)

            // 2. saveAndStartPortForwardRule (-D SOCKS5)
            router.registerEncodable("tunnel.rule_add") { params in
                XCTAssertEqual(params["host"] as? String, host.id)
                XCTAssertEqual(params["kind"] as? String, "dynamic_socks5")
                XCTAssertEqual(params["local_port"] as? Int, 1080)
                XCTAssertEqual(params["auto_start"] as? Bool, true)
                router.portForwardRules.append(socksRule)
                return socksRule
            }
            let addErr = await store.saveAndStartPortForwardRule(
                host: host, kind: "dynamic_socks5", label: "Lab SOCKS5",
                bindAddress: "127.0.0.1", localPort: 1080, autoStart: true, startNow: true
            )
            XCTAssertNil(addErr)
            XCTAssertEqual(store.savedPortForwardRules.count, 3)

            // 3. stopSavedPortForwardRule & startSavedPortForwardRule
            router.registerEncodable("tunnel.rule_stop") { params in
                XCTAssertEqual(params["id"] as? String, "pf-local")
                let stopped = TestFixtures.portForwardRuleStatus(id: "pf-local", active: false)
                router.portForwardRules[0] = stopped
                return stopped
            }
            await store.stopSavedPortForwardRule("pf-local")
            XCTAssertEqual(store.savedPortForwardRules.first(where: { $0.id == "pf-local" })?.active, false)

            router.registerEncodable("tunnel.rule_start") { params in
                XCTAssertEqual(params["id"] as? String, "pf-local")
                let started = TestFixtures.portForwardRuleStatus(id: "pf-local", active: true)
                router.portForwardRules[0] = started
                return started
            }
            await store.startSavedPortForwardRule("pf-local")
            XCTAssertEqual(store.savedPortForwardRules.first(where: { $0.id == "pf-local" })?.active, true)

            // 4. toggleSavedRuleAutoStart
            router.registerEncodable("tunnel.rule_update_auto_start") { params in
                XCTAssertEqual(params["id"] as? String, "pf-remote")
                XCTAssertEqual(params["auto_start"] as? Bool, true)
                let updated = TestFixtures.portForwardRuleStatus(id: "pf-remote", kind: "remote", autoStart: true, active: false)
                if let idx = router.portForwardRules.firstIndex(where: { $0.id == "pf-remote" }) { router.portForwardRules[idx] = updated }
                return updated
            }
            await store.toggleSavedRuleAutoStart("pf-remote", autoStart: true)
            XCTAssertEqual(store.savedPortForwardRules.first(where: { $0.id == "pf-remote" })?.rule.auto_start, true)

            // 5. removeSavedPortForwardRule & reconnectSavedPortForwardRules
            router.registerEncodable("tunnel.rule_remove") { params in
                XCTAssertEqual(params["id"] as? String, "pf-remote")
                router.portForwardRules.removeAll { $0.id == "pf-remote" }
                return remoteRule.rule
            }
            await store.removeSavedPortForwardRule("pf-remote")
            XCTAssertFalse(store.savedPortForwardRules.contains(where: { $0.id == "pf-remote" }))

            struct ReconnectPayload: Encodable { let reconnected: Int; let failed: [String] }
            router.registerEncodable("tunnel.reconnect_all", value: ReconnectPayload(reconnected: 2, failed: []))
            await store.reconnectSavedPortForwardRules(silent: false)
            XCTAssertEqual(router.callCount(for: "tunnel.reconnect_all"), 1)

            // 6. fetchListeningPorts & error paths
            let ports = try? await store.fetchListeningPorts(for: host)
            XCTAssertEqual(ports?.count, 3)
            XCTAssertEqual(ports?.first(where: { $0.port == 22 })?.isSystemPort, true)
            XCTAssertEqual(ports?.first(where: { $0.port == 8000 })?.primaryLabel, "vllm-server")

            router.registerError("tunnel.rule_add", message: "local port already in use")
            let conflictErr = await store.saveAndStartPortForwardRule(
                host: host, kind: "local", label: "dup", bindAddress: "127.0.0.1", localPort: 8000, remotePort: 8000
            )
            XCTAssertTrue(conflictErr?.contains("local port already in use") == true)

            router.registerError("tunnel.rule_start", message: "host offline")
            await store.startSavedPortForwardRule("pf-local")
            XCTAssertTrue(store.errorMessage?.contains("host offline") == true)
        }
    }

    func testPortForwardSheetAndSavedRulesViewsRenderLocalRemoteAndSocks5InLightAndDarkModes() throws {
        try UserDefaultsSnapshot.withIsolatedDefaults {
            let host = TestFixtures.host()
            let relay = TestFixtures.host(id: "host-relay", name: "relay-box")
            let router = makeMockRouterWithSftpAndServices(hosts: [host, relay])
            router.portForwardRules = [
                TestFixtures.portForwardRuleStatus(
                    id: "pf-1", hostId: host.id, hostName: host.name, kind: "local",
                    label: "vLLM API", bindAddress: "127.0.0.1", localPort: 8000,
                    remoteHost: "127.0.0.1", remotePort: 8000, autoStart: true, active: true
                ),
                TestFixtures.portForwardRuleStatus(
                    id: "pf-2", hostId: host.id, hostName: host.name, kind: "remote",
                    label: "Webhook Expose", bindAddress: "0.0.0.0", localPort: 9000,
                    remoteHost: "127.0.0.1", remotePort: 9000, autoStart: false, active: false,
                    lastError: "port 9000 denied by sshd GatewayPorts"
                ),
                TestFixtures.portForwardRuleStatus(
                    id: "pf-3", hostId: host.id, hostName: host.name, kind: "dynamic_socks5",
                    label: "Lab SOCKS5", bindAddress: "127.0.0.1", localPort: 1080,
                    remoteHost: "127.0.0.1", remotePort: 0, autoStart: true, active: true
                )
            ]

            let store = makeIsolatedStore(router: router)
            store.hosts = [host, relay]
            store.savedPortForwardRules = router.portForwardRules

            let runningFwd = ManagedPortForward(sourceHost: host, targetHost: nil, mode: .lanShared, serviceLabel: "vLLM", remoteTargetHost: "127.0.0.1", remotePort: 8000, exposedPort: 8000, bindAllInterfaces: true, accessHost: "10.0.0.12")
            runningFwd.state = .running
            let failedFwd = ManagedPortForward(sourceHost: host, targetHost: relay, mode: .targetHost, serviceLabel: "TensorBoard", remoteTargetHost: "127.0.0.1", remotePort: 6006, exposedPort: 16006, bindAllInterfaces: false, accessHost: "127.0.0.1")
            failedFwd.state = .failed("ExitOnForwardFailure: bind failed")
            store.portForwards = [runningFwd, failedFwd]

            // 1. PortForwardSheet with scanner draft + active forwards + saved rules
            let scannerDraft = PortForwardDraft(sourceHost: host, remoteTargetHost: "127.0.0.1", remotePort: nil, serviceLabel: host.name)
            try assertRendersBothSchemes(PortForwardSheet(store: store, draft: scannerDraft), size: NSSize(width: 700, height: 640), settleDuration: 0.05)

            // 2. PortForwardSheet with container bridge IP draft (pre-populated custom rule)
            let bridgeDraft = PortForwardDraft(sourceHost: host, remoteTargetHost: "172.18.0.4", remotePort: 8080, serviceLabel: "vllm-internal")
            try assertRendersBothSchemes(PortForwardSheet(store: store, draft: bridgeDraft), size: NSSize(width: 700, height: 640), settleDuration: 0.04)

            // 3. Socks5DynamicConfigCard (-D), SavedPortForwardRulesSection (-L/-R/-D active+inactive), & ActivePortForwardsStrip
            let socksAndRulesView = VStack(alignment: .leading, spacing: 14) {
                Socks5DynamicConfigCard(
                    hostName: host.name, lanIp: "10.0.0.12",
                    localPortText: .constant("1080"), bindLan: .constant(true),
                    labelText: .constant("Lab Proxy"), savePersistent: .constant(true), autoStart: .constant(true)
                )
                SavedPortForwardRulesSection(store: store, filterHostId: host.id)
                ActivePortForwardsStrip(store: store, filterHostId: host.id)
            }
            .padding(16)
            try assertRendersBothSchemes(socksAndRulesView, size: NSSize(width: 680, height: 680))
        }
    }
}
