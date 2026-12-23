import AppKit
import Foundation
import SwiftUI
import XCTest
@testable import PorticoApp

private final class CoverageMockTouchIdAuth: TouchIdAuthenticating {
    var stubDescriptor = TouchIdDescriptor(icon: "touchid", shortLabel: "Touch ID 批准", methodLabel: "Touch ID", isBiometricAvailable: true)
    var nextResult: TouchIdAuthResult = .authenticated(method: .biometrics)
    func descriptor() -> TouchIdDescriptor { stubDescriptor }
    func authenticate(reason: String, allowDeviceOwnerFallback: Bool) async -> TouchIdAuthResult { nextResult }
}

@MainActor
final class ContainersSnippetsAiCoverageTests: XCTestCase {
    private var defaultsSnapshot: UserDefaultsSnapshot!

    override func setUp() {
        super.setUp()
        defaultsSnapshot = UserDefaultsSnapshot(clearDuringTest: true)
        AiApprovalWindowController.shared.resetForTesting()
    }

    override func tearDown() {
        AiApprovalWindowController.shared.resetForTesting()
        defaultsSnapshot?.restore()
        defaultsSnapshot = nil
        super.tearDown()
    }

    // MARK: - Helpers

    private func assertRendersBothSchemes<V: View>(
        _ view: V,
        size: NSSize,
        file: StaticString = #filePath,
        line: UInt = #line
    ) throws {
        let both = try OffscreenViewRenderer.renderBothSchemes(view, size: size, file: file, line: line)
        XCTAssertGreaterThan(both.light.pngData.count, 100, file: file, line: line)
        XCTAssertGreaterThan(both.dark.pngData.count, 100, file: file, line: line)
    }

    /// Offline-only `ConnectPlan`: `/usr/bin/ssh -V` prints OpenSSH version locally and exits immediately
    /// without opening any network socket or touching real SSH hosts.
    private func makeOfflineConnectPlan(host: PorticoHost) -> ConnectPlan {
        let ep = host.endpoints.first ?? TestFixtures.endpoint()
        return ConnectPlan(
            host_id: host.id, host_name: host.name, username: host.username,
            endpoint: EndpointProbeResult(
                endpoint_id: ep.id, label: ep.label, address: ep.address, port: ep.port,
                priority: ep.priority, locked: ep.locked, reachable: true, rtt_ms: 2,
                ssh_banner: "SSH-2.0-OpenSSH_9.6", error: nil
            ),
            host_key_alias: "portico-\(host.id)", agent_socket: nil, askpass_token: nil,
            identity_file: nil, proxy_jump: nil, ssh_args: ["-V"], tmux_session: nil
        )
    }

    private func makeOfflineTerminalSession(
        store: AppStore, host: PorticoHost, title: String, remoteCommand: String, state: TerminalSessionState
    ) -> TerminalSession {
        let session = TerminalSession(
            host: host, plan: makeOfflineConnectPlan(host: host), title: title,
            workingDir: nil, remoteCommand: remoteCommand, porticoBin: "/usr/bin/true",
            dataDir: store.client.dataDir, socketPath: store.client.socketPath, onProcessExit: nil
        )
        session.state = state
        return session
    }

    // MARK: - 1. Containers & Container Drawer

    func testCrossHostContainerAggregationAndProbeContainerHostsFiltering() async {
        let router = MockDaemonRouter()
        let store = makeIsolatedStore(router: router)

        // Empty state
        XCTAssertEqual(store.totalContainerCount, 0)
        await store.probeContainerHosts(silent: false)
        XCTAssertEqual(router.callCount(for: "host.snapshot"), 0)

        let gpu1 = TestFixtures.host(id: "host-gpu-1", name: "gpu-node-1", probePolicy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: true, collect_gpu: true))
        let gpu2 = TestFixtures.host(id: "host-gpu-2", name: "gpu-node-2", probePolicy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: true, collect_gpu: true))
        let dockerErrHost = TestFixtures.host(id: "host-docker-err", name: "docker-broken", probePolicy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: true, collect_gpu: false))
        let noDockerHost = TestFixtures.host(id: "host-no-docker", name: "no-docker", probePolicy: ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: false, collect_gpu: false))
        let probeOffHost = TestFixtures.host(id: "host-probe-off", name: "probe-off", probePolicy: ProbePolicy(mode: "off", interval_secs: 5, collect_docker: true, collect_gpu: false))
        let offlineHost = TestFixtures.host(id: "host-offline", name: "offline-box")

        store.hosts = [gpu1, gpu2, dockerErrHost, noDockerHost, probeOffHost, offlineHost]
        store.snapshots = [
            gpu1.id: TestFixtures.onlineSnapshot(hostId: gpu1.id, containers: [
                TestFixtures.runningContainer(id: "c1", name: "vllm-api"),
                TestFixtures.runningContainer(id: "c2", name: "redis-cache", image: "redis:7-alpine"),
                TestFixtures.exitedContainer(id: "c3", name: "batch-job")
            ]),
            gpu2.id: TestFixtures.onlineSnapshot(hostId: gpu2.id, containers: [
                TestFixtures.runningContainer(id: "c4", name: "grafana", image: "grafana/grafana:11")
            ]),
            dockerErrHost.id: TestFixtures.onlineSnapshot(hostId: dockerErrHost.id, containers: [], dockerError: "permission denied while trying to connect to Docker daemon socket"),
            noDockerHost.id: TestFixtures.onlineSnapshot(hostId: noDockerHost.id, containers: [TestFixtures.runningContainer(id: "c5", name: "ignored-ctr")]),
            probeOffHost.id: TestFixtures.onlineSnapshot(hostId: probeOffHost.id, containers: [TestFixtures.runningContainer(id: "c6", name: "off-ctr")]),
            offlineHost.id: TestFixtures.offlineSnapshot(hostId: offlineHost.id)
        ]

        // Cross-host container aggregation (3 + 1 + 0 + 1 + 1 + 0 = 6)
        XCTAssertEqual(store.totalContainerCount, 6)
        let allContainers = store.snapshots.values.flatMap(\.containers)
        XCTAssertEqual(allContainers.filter { $0.state == "running" }.count, 5)
        XCTAssertEqual(allContainers.filter { $0.state != "running" }.count, 1)
        XCTAssertNotNil(store.snapshots[dockerErrHost.id]?.docker_error)

        // Probe container hosts: only gpu1 and gpu2 qualify (online, collect_docker=true, mode!=off, non-empty containers)
        router.snapshots = [
            TestFixtures.onlineSnapshot(hostId: gpu1.id, containers: [
                TestFixtures.container(id: "c1", name: "vllm-api", cpuPercent: 88.2),
                TestFixtures.exitedContainer(id: "c3", name: "batch-job")
            ]),
            TestFixtures.onlineSnapshot(hostId: gpu2.id, containers: [
                TestFixtures.container(id: "c4", name: "grafana", cpuPercent: 12.1)
            ])
        ]

        await store.probeContainerHosts(silent: false)

        let snapCalls = router.calls(for: "host.snapshot")
        XCTAssertEqual(snapCalls.count, 2)
        XCTAssertEqual(Set(snapCalls.compactMap { $0.params["host"] as? String }), [gpu1.id, gpu2.id])
        XCTAssertTrue(snapCalls.allSatisfy { ($0.params["include_docker_stats"] as? Bool) == true })
        XCTAssertEqual(store.snapshots[gpu1.id]?.containers.first?.cpu_percent, 88.2)
        XCTAssertEqual(store.totalContainerCount, 5)
        XCTAssertEqual(store.toastMessage, "已刷新 2 台主机容器资源统计")
    }

    func testContainerInspectAndDockerLifecycleActionsAndErrorHandling() async {
        let router = MockDaemonRouter()
        let host = TestFixtures.host(id: "host-dock", name: "dock-1")
        let running = TestFixtures.runningContainer(id: "ctr-run", name: "api-svc")
        let exited = TestFixtures.exitedContainer(id: "ctr-exit", name: "worker-job")

        router.hosts = [host]
        router.snapshots = [TestFixtures.onlineSnapshot(hostId: host.id, containers: [running, exited])]
        router.registerEncodable("docker.inspect") { params -> ContainerInspectInfo in
            let cid = params["container_id"] as? String ?? ""
            return TestFixtures.containerInspect(containerId: cid, gpuMemoryMb: cid == running.id ? 12_288 : nil)
        }
        router.registerEncodable("docker.action") { params -> DockerActionResult in
            DockerActionResult(ok: true, action: params["action"] as? String ?? "", container_id: params["container_id"] as? String ?? "")
        }

        let store = makeIsolatedStore(router: router)
        store.hosts = [host]
        store.snapshots = [host.id: router.snapshots[0]]

        // Inspect caching & force refresh
        await store.inspectContainer(host: host, containerId: running.id)
        XCTAssertEqual(router.callCount(for: "docker.inspect"), 1)
        XCTAssertEqual(router.lastParams(for: "docker.inspect")?["host"] as? String, host.id)
        XCTAssertEqual(router.lastParams(for: "docker.inspect")?["container_id"] as? String, running.id)
        XCTAssertEqual(store.containerInspects["\(host.id):\(running.id)"]?.gpu_memory_mb, 12_288)
        XCTAssertTrue(store.inspectingContainerKeys.isEmpty)

        await store.inspectContainer(host: host, containerId: running.id, force: false)
        XCTAssertEqual(router.callCount(for: "docker.inspect"), 1, "Cached inspect must skip duplicate RPC")
        await store.inspectContainer(host: host, containerId: running.id, force: true)
        XCTAssertEqual(router.callCount(for: "docker.inspect"), 2, "force=true must bypass inspect cache")

        // Inspect RPC error path
        router.registerError("docker.inspect", code: "docker_error", message: "no such container")
        await store.inspectContainer(host: host, containerId: "ctr-missing")
        XCTAssertTrue(store.toastMessage?.contains("获取容器详情失败") == true)
        XCTAssertTrue(store.inspectingContainerKeys.isEmpty)

        router.registerEncodable("docker.inspect") { params -> ContainerInspectInfo in
            TestFixtures.containerInspect(containerId: params["container_id"] as? String ?? "")
        }

        // Lifecycle actions: start, restart, stop
        for (ctr, action, verb) in [(exited, "start", "启动"), (running, "restart", "重启"), (running, "stop", "停止")] {
            router.resetCalls()
            await store.performDockerAction(host: host, container: ctr, action: action)
            XCTAssertEqual(router.callCount(for: "docker.action"), 1)
            XCTAssertEqual(router.lastParams(for: "docker.action")?["host"] as? String, host.id)
            XCTAssertEqual(router.lastParams(for: "docker.action")?["container_id"] as? String, ctr.id)
            XCTAssertEqual(router.lastParams(for: "docker.action")?["action"] as? String, action)
            XCTAssertGreaterThanOrEqual(router.callCount(for: "host.snapshot"), 1)
            XCTAssertEqual(router.callCount(for: "docker.inspect"), 1)
            XCTAssertEqual(store.toastMessage, "已\(verb)容器「\(ctr.name)」")
            XCTAssertTrue(store.busyContainerKeys.isEmpty)
        }

        // Lifecycle RPC error path
        router.registerError("docker.action", code: "docker_failed", message: "container daemon busy")
        await store.performDockerAction(host: host, container: running, action: "restart")
        XCTAssertTrue(store.errorMessage?.contains("重启容器「\(running.name)」失败") == true)
        XCTAssertTrue(store.busyContainerKeys.isEmpty)
    }

    func testContainerDrawerSessionLifecycleDeduplicationAndErrorHandling() async {
        let router = MockDaemonRouter()
        let host = TestFixtures.host(id: "host-drawer", name: "drawer-node")
        let store = makeIsolatedStore(router: router)
        store.hosts = [host]
        defer {
            for s in store.terminalSessions { s.terminate() }
            store.terminalSessions.removeAll()
        }

        // Error path when host.connect_plan fails
        router.registerError("host.connect_plan", code: "unreachable", message: "host offline")
        await store.launchContainerDrawerSession(for: host, remoteCommand: "docker logs --tail 100 -f ctr-1", title: "vllm · 日志")
        XCTAssertTrue(store.containerDrawerSessions.isEmpty)
        XCTAssertNotNil(store.errorMessage)

        // Success path with offline `ssh -V` plan
        store.errorMessage = nil
        router.resetCalls()
        router.registerEncodable("host.connect_plan", value: makeOfflineConnectPlan(host: host))

        let logsCmd = "docker logs --tail 100 -f ctr-running-01"
        await store.launchContainerDrawerSession(for: host, remoteCommand: logsCmd, title: "vllm · 日志")
        XCTAssertEqual(router.callCount(for: "host.connect_plan"), 1)
        XCTAssertEqual(router.lastParams(for: "host.connect_plan")?["host"] as? String, host.id)
        XCTAssertEqual(router.lastParams(for: "host.connect_plan")?["remote_command"] as? String, logsCmd)
        guard let logsSession = store.containerDrawerSessions.first else {
            return XCTFail("Expected logs session in containerDrawerSessions")
        }
        logsSession.onProcessExit = nil
        logsSession.state = .running
        XCTAssertEqual(store.activeContainerDrawerSession?.id, logsSession.id)

        // Deduplication for same running host + title
        await store.launchContainerDrawerSession(for: host, remoteCommand: logsCmd, title: "vllm · 日志")
        XCTAssertEqual(router.callCount(for: "host.connect_plan"), 1)
        XCTAssertEqual(store.containerDrawerSessions.count, 1)

        // Second tab (Shell)
        await store.launchContainerDrawerSession(for: host, remoteCommand: "docker exec -it ctr-running-01 sh", title: "vllm · Shell")
        XCTAssertEqual(router.callCount(for: "host.connect_plan"), 2)
        XCTAssertEqual(store.containerDrawerSessions.count, 2)
        guard let shellSession = store.containerDrawerSessions.last else {
            return XCTFail("Expected shell session in containerDrawerSessions")
        }
        shellSession.onProcessExit = nil
        shellSession.state = .running
        XCTAssertEqual(store.activeContainerDrawerSession?.id, shellSession.id)

        // Tab switch, hide drawer (keeps sessions alive), and close tabs
        store.selectContainerDrawerSession(logsSession.id)
        XCTAssertEqual(store.activeContainerDrawerSession?.id, logsSession.id)
        store.hideContainerDrawer()
        XCTAssertNil(store.activeContainerDrawerSession)
        XCTAssertEqual(store.containerDrawerSessions.count, 2)

        store.closeTerminalSession(logsSession.id)
        store.closeTerminalSession(shellSession.id)
        XCTAssertTrue(store.containerDrawerSessions.isEmpty)
        XCTAssertNil(store.activeContainerDrawerSession)
    }

    func testContainersViewAndExpandableRowRenderLightAndDarkAcrossAllStates() throws {
        // 1. Empty state
        let emptyStore = makeIsolatedStore(router: MockDaemonRouter())
        try assertRendersBothSchemes(ContainersView(store: emptyStore), size: NSSize(width: 980, height: 640))

        // 2. Docker error state
        let errRouter = MockDaemonRouter()
        let errHost = TestFixtures.host(id: "host-err", name: "docker-err-node")
        errRouter.hosts = [errHost]
        errRouter.snapshots = [TestFixtures.onlineSnapshot(hostId: errHost.id, containers: [], dockerError: "Cannot connect to Docker daemon")]
        let errStore = makeIsolatedStore(router: errRouter)
        errStore.hosts = errRouter.hosts
        errStore.snapshots = [errHost.id: errRouter.snapshots[0]]
        try assertRendersBothSchemes(ContainersView(store: errStore), size: NSSize(width: 980, height: 640))

        // 3. Multi-host populated state (running + exited + inspect metadata)
        let popRouter = MockDaemonRouter()
        let hostA = TestFixtures.host(id: "host-a", name: "lab-5090")
        let hostB = TestFixtures.host(id: "host-b", name: "edge-orin", endpoints: [TestFixtures.endpoint(id: "ep-b", label: "LAN", address: "10.0.0.88")])
        let ctrRun = TestFixtures.runningContainer(id: "ctr-run-a", name: "vllm-server")
        let ctrStop = TestFixtures.exitedContainer(id: "ctr-stop-a", name: "batch-trainer")
        let ctrEdge = TestFixtures.runningContainer(id: "ctr-run-b", name: "ros2-bridge", image: "ros:humble")
        popRouter.hosts = [hostA, hostB]
        popRouter.snapshots = [
            TestFixtures.onlineSnapshot(hostId: hostA.id, containers: [ctrRun, ctrStop]),
            TestFixtures.onlineSnapshot(hostId: hostB.id, endpointAddress: "10.0.0.88", containers: [ctrEdge])
        ]
        let popStore = makeIsolatedStore(router: popRouter)
        popStore.hosts = popRouter.hosts
        popStore.snapshots = [hostA.id: popRouter.snapshots[0], hostB.id: popRouter.snapshots[1]]
        let richInspect = ContainerInspectInfo(
            container_id: ctrRun.id, full_id: "ctr-run-a-0123456789abcdef", image: ctrRun.image,
            working_dir: "/workspace", command: "python3 -m vllm.entrypoints.openai.api_server --port 8000",
            compose_project: "inference-stack", compose_dir: "/srv/inference-stack", size_display: "14.2 GB",
            restart_policy: "unless-stopped", started_at: TestFixtures.defaultTimestamp, networks: ["inference_net"],
            network_endpoints: [ContainerNetworkEndpoint(network: "inference_net", ip_address: "172.18.0.4", gateway: "172.18.0.1")],
            mounts: [
                ContainerMount(mount_type: "bind", source: "/data/models", destination: "/models", read_write: false),
                ContainerMount(mount_type: "volume", source: "/var/lib/vllm-cache", destination: "/cache", read_write: true)
            ],
            port_bindings: [
                ContainerPortBinding(host_ip: "0.0.0.0", host_port: 8000, container_port: "8000/tcp"),
                ContainerPortBinding(host_ip: "127.0.0.1", host_port: 9090, container_port: "9090/tcp")
            ],
            gpu_memory_mb: 18_432
        )
        popStore.containerInspects["\(hostA.id):\(ctrRun.id)"] = richInspect

        try assertRendersBothSchemes(ContainersView(store: popStore), size: NSSize(width: 1020, height: 700))

        // 4. Expanded ContainerExpandableRow (running + highlight + inspect, and exited + inspecting)
        let expandedRunning = ContainerExpandableRow(
            store: popStore, host: hostA, hostAddress: "10.0.0.50", container: ctrRun,
            highlightQuery: "vllm", isExpanded: true, inspectInfo: richInspect,
            isInspecting: false, isBusy: false, onToggleExpand: {}
        ).padding()
        try assertRendersBothSchemes(expandedRunning, size: NSSize(width: 920, height: 540))

        let expandedExited = ContainerExpandableRow(
            store: popStore, host: hostA, hostAddress: "10.0.0.50", container: ctrStop,
            highlightQuery: "", isExpanded: true, inspectInfo: nil,
            isInspecting: true, isBusy: false, onToggleExpand: {}
        ).padding()
        try assertRendersBothSchemes(expandedExited, size: NSSize(width: 920, height: 340))
    }

    func testContainerDrawerViewAndHighlightedMatchTextRenderLightAndDark() throws {
        let router = MockDaemonRouter()
        let host = TestFixtures.host(id: "host-drw", name: "lab-gpu")
        router.hosts = [host]
        router.snapshots = [TestFixtures.onlineSnapshot(hostId: host.id)]
        let store = makeIsolatedStore(router: router)
        store.hosts = router.hosts
        store.snapshots = [host.id: router.snapshots[0]]

        let runningTab = makeOfflineTerminalSession(store: store, host: host, title: "vllm-server · 日志", remoteCommand: "docker logs -f ctr-running-01", state: .running)
        let exitedTab = makeOfflineTerminalSession(store: store, host: host, title: "vllm-server · Shell", remoteCommand: "docker exec -it ctr-running-01 sh", state: .exited(137))
        defer {
            runningTab.terminate()
            exitedTab.terminate()
            store.terminalSessions.removeAll()
        }

        store.terminalSessions = [runningTab, exitedTab]
        store.containerDrawerSessionIds = [runningTab.id, exitedTab.id]
        store.activeContainerDrawerSessionId = runningTab.id

        // Docked drawer in running state & exited state (with reconnect/close warning strip)
        try assertRendersBothSchemes(
            DockedContainerTerminalView(store: store, sessions: store.containerDrawerSessions, activeSession: runningTab, height: .constant(300)),
            size: NSSize(width: 920, height: 320)
        )
        try assertRendersBothSchemes(
            DockedContainerTerminalView(store: store, sessions: store.containerDrawerSessions, activeSession: exitedTab, height: .constant(300)),
            size: NSSize(width: 920, height: 320)
        )

        // ContainersView with active bottom drawer mounted
        try assertRendersBothSchemes(ContainersView(store: store), size: NSSize(width: 1000, height: 740))

        // HighlightedMatchText
        let hl = VStack(alignment: .leading, spacing: 6) {
            HighlightedMatchText(text: "vllm-server · 10.0.0.50", query: "", font: .body, baseColor: PorticoTheme.textPrimary)
            HighlightedMatchText(text: "vLLM-Server / vllm-worker", query: "vllm", font: .body, baseColor: PorticoTheme.textPrimary)
        }.padding()
        try assertRendersBothSchemes(hl, size: NSSize(width: 360, height: 100))
    }

    // MARK: - 2. Commands, Playbooks & Policy Rules Registry

    func testAtomicCommandCrudAndExecutionViaMockDaemonRouter() async {
        let router = MockDaemonRouter()
        let host = TestFixtures.host(id: "host-cmd", name: "lab-gpu")
        let initialCmd = TestFixtures.atomicCommand(id: "cmd-1", name: "gpu-health")
        router.hosts = [host]
        router.atomicCommands = [initialCmd]

        let addedCmd = TestFixtures.atomicCommand(
            id: "cmd-2", name: "docker-tail", description: "Tail container logs", riskLevel: "controlled",
            commandTemplate: "docker logs --tail {{lines}} {{container}}",
            params: [
                AtomicParamSpecModel(name: "lines", description: "Line count", required: false, default_value: "100"),
                AtomicParamSpecModel(name: "container", description: "Container name", required: true, default_value: nil)
            ],
            targetTags: ["docker", "linux"]
        )
        let updatedCmd = TestFixtures.atomicCommand(
            id: "cmd-2", name: "docker-tail-v2", description: "Tail logs w/ timestamps", riskLevel: "read_only",
            commandTemplate: "docker logs -t --tail {{lines}} {{container}}", params: addedCmd.params, targetTags: ["docker"]
        )

        router.registerEncodable("cmd.add") { [weak router] _ -> AtomicCommandModel in router?.atomicCommands.append(addedCmd); return addedCmd }
        router.registerEncodable("cmd.update") { [weak router] _ -> AtomicCommandModel in router?.atomicCommands = [initialCmd, updatedCmd]; return updatedCmd }
        router.registerEncodable("cmd.remove") { [weak router] _ -> AtomicCommandModel in router?.atomicCommands.removeAll { $0.id == updatedCmd.id }; return updatedCmd }
        router.register("ai.run_atomic") { _ in
            try JSONSerialization.data(withJSONObject: ["status": "ok", "summary": "exit=0 (100 lines)", "lines": ["INFO server ready"]])
        }

        let store = makeIsolatedStore(router: router)
        store.hosts = [host]
        store.aiApprovalPopupEnabled = false

        // List / refresh
        await store.refreshCommandsAndPolicies()
        XCTAssertEqual(store.atomicCommands, [initialCmd])
        XCTAssertEqual(router.callCount(for: "cmd.list"), 1)
        XCTAssertEqual(router.callCount(for: "cmd.playbook_list"), 1)
        XCTAssertEqual(router.callCount(for: "cmd.policy_list"), 1)

        // Add
        let addErr = await store.saveAtomicCommand(
            name: addedCmd.name, description: addedCmd.description, riskLevel: addedCmd.risk_level,
            template: addedCmd.command_template, params: addedCmd.params ?? [], tags: addedCmd.target_tags ?? []
        )
        XCTAssertNil(addErr)
        let addParams = router.lastParams(for: "cmd.add")
        XCTAssertEqual(addParams?["name"] as? String, "docker-tail")
        XCTAssertEqual(addParams?["risk_level"] as? String, "controlled")
        XCTAssertEqual((addParams?["params"] as? [[String: Any]])?.count, 2)
        XCTAssertEqual(addParams?["target_tags"] as? [String], ["docker", "linux"])
        XCTAssertEqual(store.atomicCommands.count, 2)

        // Update
        let updErr = await store.saveAtomicCommand(
            editingQuery: addedCmd.id, name: updatedCmd.name, description: updatedCmd.description,
            riskLevel: updatedCmd.risk_level, template: updatedCmd.command_template,
            params: updatedCmd.params ?? [], tags: updatedCmd.target_tags ?? []
        )
        XCTAssertNil(updErr)
        XCTAssertEqual(router.lastParams(for: "cmd.update")?["query"] as? String, addedCmd.id)
        XCTAssertEqual(store.atomicCommands.last?.name, "docker-tail-v2")

        // Execute atomic command
        await store.runAtomicCommand(updatedCmd, on: host, params: ["lines": "50", "container": "vllm-server"])
        let runParams = router.lastParams(for: "ai.run_atomic")
        XCTAssertEqual(runParams?["host"] as? String, host.id)
        XCTAssertEqual(runParams?["command"] as? String, "docker-tail-v2")
        XCTAssertEqual(runParams?["source"] as? String, "macos-app")
        XCTAssertEqual((runParams?["params"] as? [String: String])?["lines"], "50")
        XCTAssertTrue(store.toastMessage?.contains("docker-tail-v2 @ lab-gpu") == true)

        // Remove & error paths
        await store.removeAtomicCommand(updatedCmd.id)
        XCTAssertEqual(router.lastParams(for: "cmd.remove")?["query"] as? String, updatedCmd.id)
        XCTAssertEqual(store.atomicCommands, [initialCmd])

        router.registerError("cmd.add", code: "duplicate_name", message: "command already exists")
        let dupErr = await store.saveAtomicCommand(name: "gpu-health", description: "dup", riskLevel: "read_only", template: "nvidia-smi", params: [], tags: [])
        XCTAssertNotNil(dupErr)

        router.registerError("cmd.remove", code: "not_found", message: "command missing")
        await store.removeAtomicCommand("cmd-nonexistent")
        XCTAssertNotNil(store.errorMessage)
    }

    func testPlaybookAndPolicyRuleCrudViaMockDaemonRouter() async throws {
        let router = MockDaemonRouter()
        let addedPb = TestFixtures.playbook(
            id: "pb-1", name: "gpu-daily-check", description: "GPU + Docker health sweep",
            steps: [PlaybookStepModel(command_id: "cmd-gpu", stop_on_error: true), PlaybookStepModel(command_id: "cmd-docker", stop_on_error: true)],
            targetTags: ["gpu"]
        )
        let updatedPb = TestFixtures.playbook(
            id: "pb-1", name: "gpu-daily-check-v2", description: "Updated sweep",
            steps: [PlaybookStepModel(command_id: "cmd-gpu", stop_on_error: true)], targetTags: ["gpu", "prod"]
        )
        let basicRule = TestFixtures.extendedPolicyRule(id: "rule-motor", pattern: "reset_motor_bus", riskLevel: "high_risk", reason: "Hardware safety guard", scope: .global, effect: .ask)
        let scopedRule = TestFixtures.extendedPolicyRule(id: "rule-scoped", pattern: "docker compose restart", riskLevel: "controlled", reason: "Allow restart on lab-gpu", scope: .host("lab-gpu"), effect: .allow)

        router.registerEncodable("cmd.playbook_add") { [weak router] _ -> PlaybookModel in router?.playbooks.append(addedPb); return addedPb }
        router.registerEncodable("cmd.playbook_update") { [weak router] _ -> PlaybookModel in router?.playbooks = [updatedPb]; return updatedPb }
        router.registerEncodable("cmd.playbook_remove") { [weak router] _ -> PlaybookModel in router?.playbooks.removeAll { $0.id == updatedPb.id }; return updatedPb }
        router.registerEncodable("cmd.policy_add") { [weak router] params -> ExtendedPolicyRuleModel in
            let rule = params["scope"] != nil ? scopedRule : basicRule
            router?.extendedPolicyRules.append(rule)
            return rule
        }
        router.registerEncodable("cmd.policy_remove") { [weak router] params -> PolicyRuleModel in
            let id = params["id"] as? String ?? ""
            router?.extendedPolicyRules.removeAll { $0.id == id }
            return PolicyRuleModel(id: id, pattern: "reset_motor_bus", risk_level: "high_risk", reason: "Hardware safety guard")
        }

        let store = makeIsolatedStore(router: router)

        // Playbook CRUD
        let pbAddErr = await store.savePlaybook(name: addedPb.name, description: addedPb.description, steps: ["cmd-gpu", "cmd-docker"], tags: ["gpu"])
        XCTAssertNil(pbAddErr)
        XCTAssertEqual(router.lastParams(for: "cmd.playbook_add")?["steps"] as? [String], ["cmd-gpu", "cmd-docker"])
        XCTAssertEqual(store.playbooks, [addedPb])

        let pbUpdErr = await store.savePlaybook(editingQuery: addedPb.id, name: updatedPb.name, description: updatedPb.description, steps: ["cmd-gpu"], tags: ["gpu", "prod"])
        XCTAssertNil(pbUpdErr)
        XCTAssertEqual(router.lastParams(for: "cmd.playbook_update")?["query"] as? String, addedPb.id)
        XCTAssertEqual(store.playbooks, [updatedPb])

        await store.removePlaybook(updatedPb.id)
        XCTAssertEqual(router.lastParams(for: "cmd.playbook_remove")?["query"] as? String, updatedPb.id)
        XCTAssertTrue(store.playbooks.isEmpty)

        // Policy rules CRUD: blank pattern ignored
        await store.addAiPolicyRule(pattern: "   ", riskLevel: "high_risk", reason: "ignored")
        XCTAssertEqual(router.callCount(for: "cmd.policy_add"), 0)

        await store.addAiPolicyRule(pattern: "  reset_motor_bus ", riskLevel: "high_risk", reason: " Hardware safety guard ")
        XCTAssertEqual(router.lastParams(for: "cmd.policy_add")?["pattern"] as? String, "reset_motor_bus")
        XCTAssertEqual(router.lastParams(for: "cmd.policy_add")?["risk_level"] as? String, "high_risk")
        XCTAssertEqual(router.lastParams(for: "cmd.policy_add")?["reason"] as? String, "Hardware safety guard")
        XCTAssertEqual(store.policyRules.count, 1)

        // Scoped policy rule
        let createdScoped = try await store.addScopedPolicyRule(pattern: scopedRule.pattern, riskLevel: scopedRule.risk_level, reason: scopedRule.reason, scope: .host("lab-gpu"), effect: .allow)
        XCTAssertEqual(createdScoped.id, scopedRule.id)
        XCTAssertEqual(router.lastParams(for: "cmd.policy_add")?["effect"] as? String, "allow")
        XCTAssertEqual(store.securityPolicyState.extendedPolicyRules.count, 2)
        XCTAssertEqual(store.policyRules.count, 2)

        // Remove policy rule + error handling
        await store.removePolicyRule(basicRule.id)
        XCTAssertEqual(router.lastParams(for: "cmd.policy_remove")?["id"] as? String, basicRule.id)
        XCTAssertEqual(store.policyRules.count, 1)

        router.registerError("cmd.playbook_add", code: "invalid_step", message: "step command not found")
        let badPbErr = await store.savePlaybook(name: "bad", description: "", steps: ["missing"], tags: [])
        XCTAssertNotNil(badPbErr)
        router.registerError("cmd.policy_remove", code: "not_found", message: "rule missing")
        await store.removePolicyRule("missing-rule")
        XCTAssertNotNil(store.errorMessage)
    }

    func testAiCommandsRegistryViewRendersEmptyAndPopulatedStatesLightAndDark() throws {
        // 1. Empty state (starter presets CTA)
        let emptyStore = makeIsolatedStore(router: MockDaemonRouter())
        try assertRendersBothSchemes(AiCommandsRegistryView(store: emptyStore), size: NSSize(width: 980, height: 640))

        // 2. Populated state (read_only / controlled / high_risk commands, multi-step playbook, scoped rules, recent AI exec events)
        let popRouter = MockDaemonRouter()
        let cmdRead = TestFixtures.atomicCommand(id: "cmd-ro", name: "gpu-health", riskLevel: "read_only", commandTemplate: "nvidia-smi --query-gpu=name,utilization.gpu --format=csv", params: [], targetTags: ["gpu"])
        let cmdCtrl = TestFixtures.atomicCommand(
            id: "cmd-ctrl", name: "compose-restart", description: "Restart a Docker Compose service", riskLevel: "controlled",
            commandTemplate: "docker compose -f {{file}} restart {{service}}",
            params: [
                AtomicParamSpecModel(name: "file", description: "Compose file", required: true, default_value: "docker-compose.yml"),
                AtomicParamSpecModel(name: "service", description: "Service name", required: true, default_value: "api")
            ],
            targetTags: ["docker", "staging"]
        )
        let cmdHigh = TestFixtures.atomicCommand(id: "cmd-hr", name: "motor-reset", description: "Emergency motor bus reset", riskLevel: "high_risk", commandTemplate: "sudo /opt/dog_ws/scripts/reset_motor_bus.sh --force", params: [], targetTags: ["hardware"])
        let multiStepPb = TestFixtures.playbook(
            id: "pb-multi", name: "full-node-diag", description: "GPU check + service restart",
            steps: [PlaybookStepModel(command_id: cmdRead.id, stop_on_error: true), PlaybookStepModel(command_id: cmdCtrl.id, stop_on_error: false)],
            targetTags: ["gpu", "docker"]
        )
        let rules = [
            TestFixtures.extendedPolicyRule(id: "r-1", pattern: "reset_motor_bus", riskLevel: "high_risk", scope: .tier(.hardware), effect: .handoverOnly),
            TestFixtures.extendedPolicyRule(id: "r-2", pattern: "docker compose restart", riskLevel: "controlled", scope: .host("lab-gpu"), effect: .allow),
            TestFixtures.extendedPolicyRule(id: "r-3", pattern: "nvidia-smi", riskLevel: "read_only", scope: .global, effect: .allow)
        ]

        popRouter.hosts = [TestFixtures.host(id: "host-1", name: "lab-gpu"), TestFixtures.host(id: "host-2", name: "edge-orin")]
        popRouter.atomicCommands = [cmdRead, cmdCtrl, cmdHigh]
        popRouter.playbooks = [multiStepPb]
        popRouter.extendedPolicyRules = rules
        popRouter.aiActivity = TestFixtures.aiActivitySnapshot(
            recentEvents: [TestFixtures.aiActivityEntry(id: "ev-rec-1", source: "claude-code", host: "lab-gpu", action: "exec", command: "journalctl -u nginx -n 40 --no-pager", risk: "read_only")],
            totalCalls: 5
        )

        let popStore = makeIsolatedStore(router: popRouter)
        popStore.hosts = popRouter.hosts
        popStore.atomicCommands = popRouter.atomicCommands
        popStore.playbooks = popRouter.playbooks
        popStore.policyRules = rules.map(\.asLegacyRule)
        popStore.securityPolicyState.extendedPolicyRules = rules
        popStore.aiActivity = popRouter.aiActivity

        try assertRendersBothSchemes(AiCommandsRegistryView(store: popStore), size: NSSize(width: 980, height: 680))
        try assertRendersBothSchemes(AiCommandsRegistryView(store: popStore, prefillTemplate: .constant(nil)), size: NSSize(width: 980, height: 680))
    }

    // MARK: - 3. AI Activity Sheet

    func testAiActivityPollingClearApprovalModeAndReadOutputPresentation() async throws {
        let router = MockDaemonRouter()
        let host = TestFixtures.host(id: "host-ai", name: "lab-gpu")
        let readOutputEvent = TestFixtures.aiActivityEntry(
            id: "ev-out", source: "antigravity", host: "lab-gpu", action: "ai.read_output",
            command: "read_output out_99887766 [0..4096]", risk: "read_only", status: "ok", durationMs: 24,
            resultSummary: "42 lines (truncated)", resultPreview: ["Compiling portico-daemon v0.2.0", "test result: ok. 64 passed"], outputRef: "out_99887766"
        )
        let cmdAddEvent = TestFixtures.aiActivityEntry(id: "ev-cmd", source: "codex", host: "lab-gpu", action: "cmd.save_command", command: "save gpu-health", risk: "controlled", status: "ok", durationMs: 38)

        router.hosts = [host]
        router.atomicCommands = [TestFixtures.atomicCommand()]
        router.aiActivity = TestFixtures.aiActivitySnapshot(
            activeSessions: [
                TestFixtures.aiClientSession(sessionId: "sess-mcp", clientName: "antigravity-mcp-client", clientVersion: "1.2.0", transport: "mcp", lastHost: "lab-gpu", callCount: 14),
                TestFixtures.aiClientSession(sessionId: "sess-cli", clientName: "codex", clientVersion: nil, transport: "cli", lastHost: "lab-gpu", callCount: 4)
            ],
            recentEvents: [readOutputEvent, cmdAddEvent],
            totalCalls: 18
        )
        router.extendedApprovals = [TestFixtures.extendedApprovalRecord(id: "appr-poll-1", hostName: "lab-gpu")]
        router.kbiChallenges = [TestFixtures.kbiChallenge(challengeId: "kbi-poll-1", hostName: "lab-gpu")]
        router.registerEncodable("ai.activity_clear", value: SimpleOkResult(ok: true))
        router.registerEncodable("config.ai_approval.set") { params -> AiApprovalPolicyConfigModel in
            AiApprovalPolicyConfigModel(mode: AiApprovalModeModel(rawValue: params["mode"] as? String ?? "guard_high_risk") ?? .guardHighRisk)
        }
        struct ReadOutputChunk: Codable, Equatable { let output_ref: String; let content: String; let has_more: Bool }
        router.registerEncodable("ai.read_output") { params -> ReadOutputChunk in
            ReadOutputChunk(output_ref: params["output_ref"] as? String ?? "", content: "test result: ok. 64 passed", has_more: false)
        }

        let store = makeIsolatedStore(router: router)
        store.hosts = [host]
        store.aiApprovalPopupEnabled = false

        await store.pollPendingApprovals(includeActivity: true)

        XCTAssertEqual(router.lastParams(for: "ai.activity")?["limit"] as? Int, 60)
        XCTAssertEqual(router.lastParams(for: "approval.list")?["only_pending"] as? Bool, true)
        XCTAssertGreaterThanOrEqual(router.callCount(for: "kbi.list"), 1)
        XCTAssertGreaterThanOrEqual(router.callCount(for: "cmd.list"), 1)
        XCTAssertEqual(store.aiActivity.active_sessions.count, 2)
        XCTAssertEqual(store.aiActivity.recent_events.count, 2)
        XCTAssertEqual(store.pendingApprovals.count, 1)
        XCTAssertEqual(store.securityPolicyState.pendingKbiChallenges.count, 1)
        XCTAssertTrue(store.hasActiveAiConnection)
        XCTAssertEqual(store.aiSidebarTitle, "AI · antigravity")
        XCTAssertEqual(store.aiSidebarBadge, "1")
        XCTAssertEqual(readOutputEvent.actionDisplayLabel, "读取输出")

        // Verify ai.read_output RPC round-trip
        let chunk: ReadOutputChunk = try await store.client.call("ai.read_output", params: ["output_ref": "out_99887766", "offset": 0, "limit": 4096])
        XCTAssertEqual(chunk.output_ref, "out_99887766")
        XCTAssertFalse(chunk.has_more)

        // Approval mode switching & clear log
        await store.updateAiApprovalMode(.strict)
        XCTAssertEqual(store.aiApprovalMode, .strict)
        XCTAssertEqual(router.lastParams(for: "config.ai_approval.set")?["mode"] as? String, "strict")

        await store.clearAiActivityLog()
        XCTAssertEqual(router.callCount(for: "ai.activity_clear"), 1)
        XCTAssertTrue(store.aiActivity.recent_events.isEmpty)
        XCTAssertEqual(store.aiActivity.active_sessions.count, 2)
        XCTAssertEqual(store.aiActivity.total_calls, 18)

        // Snippet auto-naming helper
        XCTAssertTrue(AiActivitySheet.deriveSnippetName(from: "  docker compose ps --all  ").hasPrefix("docker-compose-"))
        XCTAssertTrue(AiActivitySheet.deriveSnippetName(from: "   ").hasPrefix("cmd-"))
    }

    func testDetectedAgentsRefreshInstallAndUninstallViaMockDaemonRouter() async {
        let router = MockDaemonRouter()
        let codexBefore = TestFixtures.detectedAgent(id: "codex", displayName: "Codex", detected: true, skillInstalled: false, mcpInstalled: false)
        let codexAfter = TestFixtures.detectedAgent(id: "codex", displayName: "Codex", detected: true, skillInstalled: true, mcpInstalled: true)
        let claude = TestFixtures.detectedAgent(id: "claude-code", displayName: "Claude Code", detected: false, skillInstalled: false, mcpInstalled: false)
        router.detectedAgents = [codexBefore, claude]

        router.registerEncodable("agent.install") { [weak router] _ -> AgentInstallReportModel in
            router?.detectedAgents = [codexAfter, claude]
            return AgentInstallReportModel(action: "install", portico_bin: "/usr/local/bin/portico", results: [AgentInstallItemModel(agent_id: "codex", display_name: "Codex", skill_updated: true, mcp_updated: true, note: nil)])
        }
        router.registerEncodable("agent.uninstall") { [weak router] _ -> AgentInstallReportModel in
            router?.detectedAgents = [codexBefore, claude]
            return AgentInstallReportModel(action: "uninstall", portico_bin: "/usr/local/bin/portico", results: [AgentInstallItemModel(agent_id: "codex", display_name: "Codex", skill_updated: true, mcp_updated: true, note: nil)])
        }

        let store = makeIsolatedStore(router: router)
        await store.refreshDetectedAgents()
        XCTAssertEqual(store.detectedAgents.count, 2)
        XCTAssertFalse(store.detectedAgents[0].skill_installed)

        await store.installAgentIntegration("codex")
        XCTAssertEqual(router.lastParams(for: "agent.install")?["targets"] as? [String], ["codex"])
        XCTAssertEqual(router.lastParams(for: "agent.install")?["include_mcp"] as? Bool, true)
        XCTAssertTrue(store.detectedAgents[0].skill_installed)
        XCTAssertTrue(store.busyAgentIds.isEmpty)

        await store.uninstallAgentIntegration("codex")
        XCTAssertEqual(router.lastParams(for: "agent.uninstall")?["targets"] as? [String], ["codex"])
        XCTAssertFalse(store.detectedAgents[0].skill_installed)

        router.registerError("agent.install", code: "io_error", message: "permission denied")
        await store.installAgentIntegration("codex")
        XCTAssertNotNil(store.errorMessage)
        XCTAssertTrue(store.busyAgentIds.isEmpty)
    }

    func testAiActivitySheetRendersEmbeddedAndModalEmptyAndPopulatedLightAndDark() throws {
        // 1. Empty state in embedded page mode and sheet mode
        let emptyStore = makeIsolatedStore(router: MockDaemonRouter())
        emptyStore.aiApprovalPopupEnabled = false
        try assertRendersBothSchemes(AiActivitySheet(store: emptyStore, isEmbeddedPage: true), size: NSSize(width: 960, height: 640))
        try assertRendersBothSchemes(AiActivitySheet(store: emptyStore, isEmbeddedPage: false), size: NSSize(width: 840, height: 580))

        // 2. Populated state (MCP + CLI sessions, events w/ output preview, pending approvals, active JIT grants, detected agents)
        let popRouter = MockDaemonRouter()
        let host = TestFixtures.host(id: "host-ai-view", name: "lab-gpu")
        let pendingExt = TestFixtures.extendedApprovalRecord(id: "appr-view-1", hostName: "lab-gpu")
        let activeJit = TestFixtures.jitGrant(id: "jit-view-1", scope: .host("lab-gpu"))
        popRouter.hosts = [host]
        popRouter.extendedApprovals = [pendingExt]
        popRouter.jitGrants = [activeJit]
        popRouter.detectedAgents = [
            TestFixtures.detectedAgent(id: "codex", displayName: "Codex", detected: true, skillInstalled: true, mcpInstalled: true),
            TestFixtures.detectedAgent(id: "claude-code", displayName: "Claude Code", detected: true, skillInstalled: false, mcpInstalled: false)
        ]
        popRouter.aiActivity = TestFixtures.aiActivitySnapshot(
            activeSessions: [
                TestFixtures.aiClientSession(sessionId: "s-mcp", clientName: "antigravity", clientVersion: "1.0", transport: "mcp", lastHost: "lab-gpu", callCount: 12),
                TestFixtures.aiClientSession(sessionId: "s-cli", clientName: "codex", clientVersion: nil, transport: "cli", lastHost: "lab-gpu", callCount: 3)
            ],
            recentEvents: [
                TestFixtures.aiActivityEntry(id: "ev-1", source: "antigravity", host: "lab-gpu", action: "exec", command: "nvidia-smi --query-gpu=name,utilization.gpu --format=csv", risk: "read_only", status: "ok", durationMs: 112, resultSummary: "exit=0", resultPreview: ["name, utilization.gpu [%]", "NVIDIA GeForce RTX 5090, 64 %"]),
                TestFixtures.aiActivityEntry(id: "ev-2", source: "codex", host: "lab-gpu", action: "ai.read_output", command: "read_output out_build_42", risk: "controlled", status: "pending_approval", durationMs: 420, resultSummary: "awaiting approval", resultPreview: ["cargo test --workspace", "running 64 tests..."], outputRef: "out_build_42"),
                TestFixtures.aiActivityEntry(id: "ev-3", source: "claude-code", host: "lab-gpu", action: "ai.exec", command: "sudo systemctl restart nginx", risk: "high_risk", status: "handed_over", durationMs: 85, resultSummary: "handed over to Terminal.app", resultPreview: [])
            ],
            totalCalls: 15
        )

        let popStore = makeIsolatedStore(router: popRouter)
        popStore.hosts = popRouter.hosts
        popStore.aiActivity = popRouter.aiActivity
        popStore.pendingApprovals = [pendingExt.asLegacyRecord]
        popStore.seenApprovalIds = [pendingExt.id]
        popStore.aiApprovalPopupEnabled = false
        popStore.securityPolicyState.extendedApprovals = [pendingExt]
        popStore.securityPolicyState.activeJitGrants = [activeJit]
        popStore.detectedAgents = popRouter.detectedAgents

        try assertRendersBothSchemes(AiActivitySheet(store: popStore, isEmbeddedPage: true), size: NSSize(width: 960, height: 640))
        try assertRendersBothSchemes(AiActivitySheet(store: popStore, isEmbeddedPage: false), size: NSSize(width: 840, height: 580))
    }

    // MARK: - 4. AI Approval Sheets, Sudo Password Box & KBI 2FA Challenge Sheet

    func testApprovalDecisionsHandoverAndSudoPasswordRpcsViaMockDaemonRouter() async {
        let router = MockDaemonRouter()
        let host = TestFixtures.host(id: "host-appr", name: "lab-gpu")
        let recApprove = TestFixtures.aiApprovalRecord(id: "appr-ok", hostName: "lab-gpu", command: "docker compose restart api", risk: "controlled")
        let recReject = TestFixtures.aiApprovalRecord(id: "appr-no", hostName: "lab-gpu", command: "rm -rf /tmp/build", risk: "high_risk")
        let recHandover = TestFixtures.aiApprovalRecord(id: "appr-ho", hostName: "lab-gpu", command: "sudo apt update", risk: "high_risk")
        let recLegacyHo = TestFixtures.aiApprovalRecord(id: "appr-ho-legacy", hostName: "unknown-host", command: "sudo reboot", risk: "high_risk")

        router.hosts = [host]
        router.hostSecurityById[host.id] = TestFixtures.hostSecurityMetadata(id: host.id, tier: .prod, touchIdSudoEnabled: true)
        router.registerEncodable("approval.decide") { params -> AiApprovalRecord in
            TestFixtures.aiApprovalRecord(id: params["id"] as? String ?? "", hostName: "lab-gpu", state: (params["approve"] as? Bool ?? false) ? "approved" : "rejected")
        }
        router.registerEncodable("approval.handover") { _ -> ApprovalHandoverResultModel in
            ApprovalHandoverResultModel(
                approval: TestFixtures.aiApprovalRecord(id: recHandover.id, hostName: "lab-gpu", state: "handed_over"),
                launched: true, terminal_used: "Terminal.app", host_name: "lab-gpu", endpoint_label: "LAN", endpoint_address: "10.0.0.50"
            )
        }
        router.registerEncodable("approval.approve_sudo_password") { params -> SudoPasswordApprovalResponse in
            let save = params["save_for_touch_id"] as? Bool ?? false
            return SudoPasswordApprovalResponse(
                approval: TestFixtures.extendedApprovalRecord(id: params["id"] as? String ?? "", hostName: "lab-gpu", command: "sudo systemctl restart nginx", risk: "high_risk", state: "approved"),
                saved_for_touch_id: save, touch_id_sudo_enabled: save
            )
        }
        router.registerEncodable("host.sudo_credential.status") { _ -> SudoCredentialStatusModel in
            SudoCredentialStatusModel(host_id: host.id, host_name: host.name, touch_id_sudo_enabled: true, has_stored_password: true)
        }

        let store = makeIsolatedStore(router: router)
        store.hosts = [host]
        store.aiApprovalBiometricPolicy = .off
        store.pendingApprovals = [recApprove, recReject, recHandover, recLegacyHo]
        store.activeApproval = recApprove

        // Approve, reject, modern handover, legacy handover fallback
        await store.decideApproval(recApprove, approve: true)
        XCTAssertEqual(router.lastParams(for: "approval.decide")?["approve"] as? Bool, true)
        XCTAssertFalse(store.pendingApprovals.contains(where: { $0.id == recApprove.id }))

        await store.decideApproval(recReject, approve: false)
        XCTAssertEqual(router.lastParams(for: "approval.decide")?["approve"] as? Bool, false)
        XCTAssertFalse(store.pendingApprovals.contains(where: { $0.id == recReject.id }))

        await store.takeOverApprovalInTerminal(recHandover)
        XCTAssertEqual(router.lastParams(for: "approval.handover")?["id"] as? String, recHandover.id)
        XCTAssertFalse(store.pendingApprovals.contains(where: { $0.id == recHandover.id }))

        router.registerError("approval.handover", code: "method_not_found", message: "unsupported")
        await store.takeOverApprovalInTerminal(recLegacyHo)
        XCTAssertEqual(router.lastParams(for: "approval.decide")?["id"] as? String, recLegacyHo.id)
        XCTAssertEqual(router.lastParams(for: "approval.decide")?["approve"] as? Bool, false)

        // Inline sudo password approval guards & RPCs
        let sudoExt = TestFixtures.extendedApprovalRecord(id: "appr-sudo-1", hostName: "lab-gpu", command: "sudo systemctl restart nginx", risk: "high_risk", hostTier: .prod, effect: .ask, countdownSecs: nil)
        let roSudoExt = TestFixtures.extendedApprovalRecord(id: "appr-sudo-ro", hostName: "lab-gpu", command: "sudo systemctl restart nginx", risk: "high_risk", hostTier: .readOnly, effect: .ask, countdownSecs: nil)
        let nonSudoExt = TestFixtures.extendedApprovalRecord(id: "appr-non-sudo", hostName: "lab-gpu", command: "docker ps", risk: "controlled", hostTier: .prod, effect: .ask, countdownSecs: nil)

        let emptyOut = await store.approveSudoWithPassword(sudoExt, password: "", saveForTouchId: false)
        XCTAssertEqual(emptyOut, .emptyPassword)
        let roOut = await store.approveSudoWithPassword(roSudoExt, password: "secret", saveForTouchId: false)
        XCTAssertEqual(roOut, .deniedReadOnly)
        let nonSudoOut = await store.approveSudoWithPassword(nonSudoExt, password: "secret", saveForTouchId: false)
        XCTAssertEqual(nonSudoOut, .notSudoCommand)
        XCTAssertEqual(router.callCount(for: "approval.approve_sudo_password"), 0)

        let oneShotOut = await store.approveSudoWithPassword(sudoExt, password: "temp-pass", saveForTouchId: false)
        guard case .approved(let oneShotRes) = oneShotOut else { return XCTFail("Expected .approved, got \(oneShotOut)") }
        XCTAssertFalse(oneShotRes.saved_for_touch_id)

        let saveOut = await store.approveSudoWithPassword(sudoExt, password: "vault-pass", saveForTouchId: true)
        guard case .approved(let saveRes) = saveOut else { return XCTFail("Expected .approved, got \(saveOut)") }
        XCTAssertTrue(saveRes.saved_for_touch_id)
        XCTAssertEqual(router.callCount(for: "host.sudo_credential.status"), 1)
        XCTAssertEqual(store.securityPolicyState.sudoCredentialStatuses[host.id]?.has_stored_password, true)

        router.registerError("approval.approve_sudo_password", code: "wrong_password", message: "sudo authentication failed")
        let failOut = await store.approveSudoWithPassword(sudoExt, password: "bad", saveForTouchId: false)
        guard case .rpcFailed(let errMsg) = failOut else { return XCTFail("Expected .rpcFailed, got \(failOut)") }
        XCTAssertTrue(errMsg.contains("sudo authentication failed"))
    }

    func testKbiFormValidationAndStoreChallengeRpcs() async throws {
        let multi = TestFixtures.kbiChallenge(
            challengeId: "kbi-multi", hostName: "bastion-prod", username: "ops", name: "Duo Two-Factor",
            instructions: "Choose auth method and enter OTP",
            prompts: [KbiPromptModel(prompt: "Method (1=Push, 2=OTP):", echo: true), KbiPromptModel(prompt: "Passcode：", echo: false), KbiPromptModel(prompt: "   ", echo: false)]
        )
        var form = KbiChallengeFormState(challenge: multi)
        XCTAssertFalse(form.canSubmit())
        XCTAssertEqual(form.validate(), .missingAnswer(promptIndex: 0, promptLabel: "Method (1=Push, 2=OTP)"))

        form.answers = ["2\n", "849201\r\n", "ok"]
        XCTAssertTrue(form.canSubmit())
        XCTAssertFalse(form.description.contains("849201"))

        let reply = form.buildReply(cancelled: false)
        XCTAssertEqual(reply.responses, ["2", "849201", "ok"])
        XCTAssertFalse(reply.description.contains("849201"))
        XCTAssertTrue(form.buildReply(cancelled: true).responses.isEmpty)

        form.wipeSecrets()
        XCTAssertEqual(form.answers, ["", "", ""])
        XCTAssertEqual(KbiChallengeFormState.cleanPromptLabel("  ", index: 2), "验证项 3")

        let infoOnly = TestFixtures.kbiChallenge(challengeId: "kbi-info", prompts: [])
        XCTAssertTrue(KbiChallengeFormState(challenge: infoOnly).canSubmit())

        let expired = TestFixtures.kbiChallenge(challengeId: "kbi-exp", createdAt: TestFixtures.iso8601(offsetSeconds: -300), expiresAt: TestFixtures.iso8601(offsetSeconds: -30))
        XCTAssertEqual(KbiChallengeFormState(challenge: expired, answers: ["123456"]).validate(), .expired)

        // Store KBI RPCs
        let router = MockDaemonRouter()
        router.kbiChallenges = [multi, infoOnly, expired]
        router.registerEncodable("kbi.respond") { params -> KbiRespondResponse in
            KbiRespondResponse(ok: true, accepted: true, cancelled: params["cancelled"] as? Bool ?? false, challenge_id: params["challenge_id"] as? String ?? "")
        }
        router.registerEncodable("kbi.cancel") { params -> KbiRespondResponse in
            KbiRespondResponse(ok: true, accepted: false, cancelled: true, challenge_id: params["challenge_id"] as? String ?? "")
        }

        let store = makeIsolatedStore(router: router)
        await store.refreshKbiChallenges()
        XCTAssertEqual(store.securityPolicyState.pendingKbiChallenges.map(\.challenge_id), ["kbi-multi", "kbi-info"])

        let resp = try await store.respondToKbiChallenge(challengeId: "kbi-multi", responses: ["2", "849201", "ok"])
        XCTAssertTrue(resp.ok)
        XCTAssertEqual(router.lastParams(for: "kbi.respond")?["responses"] as? [String], ["2", "849201", "ok"])
        XCTAssertEqual(store.securityPolicyState.pendingKbiChallenges.map(\.challenge_id), ["kbi-info"])

        try await store.cancelKbiChallenge(challengeId: "kbi-info")
        XCTAssertEqual(router.lastParams(for: "kbi.cancel")?["challenge_id"] as? String, "kbi-info")
        XCTAssertTrue(store.securityPolicyState.pendingKbiChallenges.isEmpty)
    }

    func testKbiChallengeSheetRendersMultiPromptInfoOnlyAndExpiredLightAndDark() throws {
        let store = makeIsolatedStore(router: MockDaemonRouter())

        // 1. Multi-prompt (echo + secret fields)
        let multi = TestFixtures.kbiChallenge(
            challengeId: "kbi-ui-multi", hostName: "bastion-prod", username: "ops",
            name: "Duo Two-Factor Authentication", instructions: "Select factor and enter 6-digit OTP.",
            prompts: [KbiPromptModel(prompt: "Factor choice:", echo: true), KbiPromptModel(prompt: "OTP Passcode:", echo: false)]
        )
        try assertRendersBothSchemes(KbiChallengeSheet(store: store, challenge: multi), size: NSSize(width: 440, height: 340))

        // 2. Info-only 0-prompt challenge
        let infoOnly = TestFixtures.kbiChallenge(
            challengeId: "kbi-ui-info", hostName: "corp-jump", username: "dev",
            name: "Security Notice", instructions: "Authorized access only. All sessions are audited.", prompts: []
        )
        try assertRendersBothSchemes(KbiChallengeSheet(store: store, challenge: infoOnly), size: NSSize(width: 440, height: 260))

        // 3. Expired challenge
        let expired = TestFixtures.kbiChallenge(
            challengeId: "kbi-ui-expired", hostName: "bastion-prod", username: "ops",
            createdAt: TestFixtures.iso8601(offsetSeconds: -300), expiresAt: TestFixtures.iso8601(offsetSeconds: -60)
        )
        try assertRendersBothSchemes(KbiChallengeSheet(store: store, challenge: expired), size: NSSize(width: 440, height: 310))
    }

    func testAiApprovalSheetRendersSingleCardsAndBatchQueueLightAndDark() throws {
        let host = TestFixtures.host(id: "host-hud", name: "lab-gpu")
        let hostEdge = TestFixtures.host(id: "host-edge", name: "edge-orin")
        let store = makeIsolatedStore(router: MockDaemonRouter())
        store.hosts = [host, hostEdge]
        store.securityPolicyState.touchIdAuthenticator = CoverageMockTouchIdAuth()

        // 1. Single L2 CountdownAuto card (staging)
        let stagingExt = TestFixtures.extendedApprovalRecord(
            id: "appr-cd", hostName: "lab-gpu", command: "docker compose restart api", risk: "controlled",
            hostCautions: ["Shared GPU node — check active training jobs"], source: "antigravity",
            task: "Reload inference API", hostTier: .staging, effect: .countdownAuto, countdownSecs: 5, matchedRule: "staging_l2_countdown"
        )
        store.securityPolicyState.hostSecurityById[host.id] = TestFixtures.hostSecurityMetadata(id: host.id, tier: .staging)
        try assertRendersBothSchemes(AiApprovalSheet(store: store, record: stagingExt.asLegacyRecord, extendedRecord: stagingExt), size: NSSize(width: 470, height: 420))

        // 2. Single L2 Ask card + fatigue banner triggered
        let prodL2 = TestFixtures.extendedApprovalRecord(id: "appr-l2-ask", hostName: "lab-gpu", command: "systemctl reload nginx", risk: "controlled", source: "claude-code", task: "Apply TLS config", hostTier: .prod, effect: .ask, countdownSecs: nil)
        for i in 1...3 {
            store.securityPolicyState.approvalFatigueTracker.recordIfEligible(TestFixtures.extendedApprovalRecord(id: "fat-\(i)", hostName: "lab-gpu", hostTier: .prod, effect: .ask))
        }
        store.securityPolicyState.hostSecurityById[host.id] = TestFixtures.hostSecurityMetadata(id: host.id, tier: .prod)
        try assertRendersBothSchemes(AiApprovalSheet(store: store, record: prodL2.asLegacyRecord, extendedRecord: prodL2), size: NSSize(width: 470, height: 460))

        // 3. Single L3 sudo card WITH inline AiApprovalSudoPasswordBox
        let sudoInline = TestFixtures.extendedApprovalRecord(id: "appr-sudo-pw", hostName: "lab-gpu", command: "sudo systemctl restart vllm", risk: "high_risk", source: "codex", task: "Restart vLLM", hostTier: .prod, effect: .ask, countdownSecs: nil, requiresTouchId: false)
        store.securityPolicyState.hostSecurityById[host.id] = TestFixtures.hostSecurityMetadata(id: host.id, tier: .prod, touchIdSudoEnabled: false)
        try assertRendersBothSchemes(AiApprovalSheet(store: store, record: sudoInline.asLegacyRecord, extendedRecord: sudoInline), size: NSSize(width: 470, height: 470))

        // 4. Single L3 sudo card WITH Touch ID enabled & hardware handoverOnly card
        let sudoTouch = TestFixtures.extendedApprovalRecord(id: "appr-sudo-tid", hostName: "lab-gpu", command: "sudo systemctl restart vllm", risk: "high_risk", source: "antigravity", task: "Restart vLLM", hostTier: .prod, effect: .ask, countdownSecs: nil, requiresTouchId: true)
        store.securityPolicyState.hostSecurityById[host.id] = TestFixtures.hostSecurityMetadata(id: host.id, tier: .prod, touchIdSudoEnabled: true)
        try assertRendersBothSchemes(AiApprovalSheet(store: store, record: sudoTouch.asLegacyRecord, extendedRecord: sudoTouch), size: NSSize(width: 470, height: 420))

        let hwHandover = TestFixtures.extendedApprovalRecord(id: "appr-hw", hostName: "lab-gpu", command: "sudo /opt/dog_ws/scripts/reset_motor_bus.sh", risk: "high_risk", hostTier: .hardware, effect: .handoverOnly, countdownSecs: nil)
        try assertRendersBothSchemes(AiApprovalSheet(store: store, record: hwHandover.asLegacyRecord, extendedRecord: hwHandover), size: NSSize(width: 470, height: 420))

        // 5. Batch queue mode (mixed L2 + locked L3 sudo across hosts)
        let batchA = TestFixtures.extendedApprovalRecord(id: "batch-1", hostName: "lab-gpu", command: "docker compose restart api", risk: "controlled", source: "antigravity", task: "Restart API", hostTier: .prod, effect: .ask, countdownSecs: nil)
        let batchB = TestFixtures.extendedApprovalRecord(id: "batch-2", hostName: "edge-orin", command: "systemctl reload caddy", risk: "controlled", source: "codex", task: "Reload Caddy", hostTier: .staging, effect: .ask, countdownSecs: nil)
        store.securityPolicyState.extendedApprovals = [batchA, batchB, hwHandover]
        store.pendingApprovals = [batchA.asLegacyRecord, batchB.asLegacyRecord, hwHandover.asLegacyRecord]
        try assertRendersBothSchemes(AiApprovalSheet(store: store, record: batchA.asLegacyRecord), size: NSSize(width: 490, height: 500))
    }

    func testAiApprovalDemoSheetRendersWithAndWithoutSelectedHostLightAndDark() throws {
        let store = makeIsolatedStore(router: MockDaemonRouter())
        try assertRendersBothSchemes(AiApprovalDemoSheet(store: store), size: NSSize(width: 560, height: 420))

        let host = TestFixtures.host(id: "host-demo", name: "Go2-Pro-Lab")
        store.hosts = [host]
        store.selectedHostId = host.id
        try assertRendersBothSchemes(AiApprovalDemoSheet(store: store), size: NSSize(width: 560, height: 420))
    }

    func testAiApprovalSudoPasswordBoxAndErrorBannerRenderLightAndDark() throws {
        let bio = TouchIdDescriptor(icon: "touchid", shortLabel: "Touch ID 批准", methodLabel: "Touch ID", isBiometricAvailable: true)

        // Standalone AiApprovalSudoPasswordBox: empty + Touch ID save ON, filled + save OFF + busy
        let emptyBox = AiApprovalSudoPasswordBox(
            hostName: "lab-gpu", biometricDescriptor: bio, password: .constant(""),
            saveForTouchId: .constant(true), isBusy: false, onSubmit: {}, onRunWithoutPassword: {}
        ).padding()
        try assertRendersBothSchemes(emptyBox, size: NSSize(width: 440, height: 140))

        let filledBox = AiApprovalSudoPasswordBox(
            hostName: "prod-web-01", biometricDescriptor: bio, password: .constant("mock-sudo-secret"),
            saveForTouchId: .constant(false), isBusy: true, onSubmit: {}, onRunWithoutPassword: {}
        ).padding()
        try assertRendersBothSchemes(filledBox, size: NSSize(width: 440, height: 140))

        // Inline sudo password box + Touch ID save toggle + error banner inside AiApprovalCountdownCard
        let sudoRecord = TestFixtures.extendedApprovalRecord(
            id: "appr-sudo-err", hostName: "lab-gpu", command: "sudo systemctl restart nginx", risk: "high_risk",
            reason: "Privilege escalation via sudo", hostCautions: ["Production edge reverse proxy"],
            source: "antigravity", task: "Restart nginx after config reload",
            hostTier: .prod, effect: .ask, countdownSecs: nil, requiresTouchId: false
        )
        let spec = ApprovalHudActionSpec.resolve(record: sudoRecord, hostTouchIdSudoEnabled: false, hasMatchedHost: true, globalBiometricRequired: false)
        XCTAssertTrue(spec.showInlineSudoPasswordBox)
        XCTAssertEqual(spec.primaryAction, .inlineSudoPassword)

        let cardWithError = AiApprovalCountdownCard(
            record: sudoRecord, hostAddress: "10.0.0.50", queuePositionText: "1/2",
            actionSpec: spec, biometricDescriptor: bio, isBusy: false,
            inlineError: "sudo 密码验证失败，请重新输入密码或点击「终端接管」亲自执行",
            onDismiss: {}, onReject: {}, onApprove: {}, onApproveWithJit15m: {},
            onApproveSudoWithTouchId: {}, onApproveSudoWithPassword: {}, onHandoverTerminal: {},
            sudoPassword: .constant("wrong-password"), saveSudoForTouchId: .constant(true)
        )
        try assertRendersBothSchemes(cardWithError, size: NSSize(width: 470, height: 500))
    }
}
