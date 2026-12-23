import AppKit
import Foundation
import SwiftUI
import XCTest
@testable import PorticoApp

// MARK: - TestFixtures

/// Deterministic model factories shared across macOS view & store coverage tests.
enum TestFixtures {
    static let defaultTimestamp = "2026-12-23T08:00:00Z"

    static func iso8601(offsetSeconds: TimeInterval = 0) -> String {
        let fmt = ISO8601DateFormatter()
        fmt.formatOptions = [.withInternetDateTime]
        return fmt.string(from: Date().addingTimeInterval(offsetSeconds))
    }

    // MARK: Hosts & Profiles

    static func endpoint(
        id: String = "ep-lan", label: String = "LAN", address: String = "10.0.0.50",
        port: UInt16 = 22, priority: UInt16 = 0, locked: Bool = false
    ) -> Endpoint {
        Endpoint(id: id, label: label, address: address, port: port, priority: priority, locked: locked)
    }

    static func workspaceProfile(
        name: String = "portico", root: String = "/home/dev/src/portico",
        envBootstrap: String? = "export PATH=\"$HOME/.cargo/bin:$PATH\"",
        buildCmd: String? = "cargo build --workspace", testCmd: String? = "cargo test --workspace"
    ) -> WorkspaceProfile {
        WorkspaceProfile(name: name, root: root, env_bootstrap: envBootstrap, build_cmd: buildCmd, test_cmd: testCmd)
    }

    static func hostProfile(
        purpose: String? = "GPU training & build box", hardware: String? = "RTX 5090 · 128 GB RAM",
        osHint: String? = "Ubuntu 24.04", workDir: String? = "/home/dev/src/portico",
        keyServices: [String] = ["docker", "nginx"], notes: String? = "Primary lab workstation",
        cautions: [String] = ["Shared GPU node — confirm before reboot"],
        workspaces: [WorkspaceProfile] = [workspaceProfile()]
    ) -> HostProfile {
        HostProfile(
            purpose: purpose, hardware: hardware, os_hint: osHint, work_dir: workDir,
            key_services: keyServices, notes: notes, cautions: cautions, workspaces: workspaces
        )
    }

    static func host(
        id: String = "host-lab-gpu", name: String = "lab-gpu", alias: String? = "5090",
        group: String? = "实验室", tags: [String] = ["gpu", "linux", "build"],
        profile: HostProfile = hostProfile(), endpoints: [Endpoint]? = nil,
        username: String = "dev",
        auth: AuthRef = AuthRef(type: "vault_secret", secret_id: "sec-ssh-1", path: nil),
        proxyJump: String? = nil, fingerprint: String? = "SHA256:porticoLabGpuFingerprint01",
        probePolicy: ProbePolicy = ProbePolicy(mode: "focus_auto", interval_secs: 5, collect_docker: true, collect_gpu: true),
        createdAt: String = defaultTimestamp, updatedAt: String = defaultTimestamp
    ) -> PorticoHost {
        let resolvedEndpoints = endpoints ?? [
            endpoint(id: "ep-lan", label: "LAN", address: "10.0.0.50", port: 22, priority: 0),
            endpoint(id: "ep-ts", label: "Tailscale", address: "100.64.0.50", port: 22, priority: 1),
            endpoint(id: "ep-wan", label: "公网", address: "gpu.example.com", port: 2222, priority: 2)
        ]
        return PorticoHost(
            id: id, name: name, alias: alias, group: group, tags: tags, profile: profile,
            endpoints: resolvedEndpoints, username: username, auth: auth, proxy_jump: proxyJump,
            fingerprint: fingerprint, probe_policy: probePolicy, created_at: createdAt, updated_at: updatedAt
        )
    }

    static func hostSecurityMetadata(
        id: String = "host-lab-gpu", tier: HostTier = .dev, transportMode: TransportMode = .exec,
        allowedWritePaths: [String] = [], denyPaths: [String] = [],
        touchIdSudoEnabled: Bool = false, countdownSecs: UInt64? = nil
    ) -> HostSecurityMetadata {
        HostSecurityMetadata(
            id: id, tier: tier, transport_mode: transportMode,
            security_policy: HostSecurityPolicy(
                allowed_write_paths: allowedWritePaths, deny_paths: denyPaths,
                touch_id_sudo_enabled: touchIdSudoEnabled, countdown_secs: countdownSecs
            )
        )
    }

    // MARK: Containers

    static func container(
        id: String = "ctr-running-01", name: String = "vllm-server", image: String = "vllm/vllm-openai:latest",
        state: String = "running", status: String = "Up 3 days", ports: String? = "0.0.0.0:8000->8000/tcp",
        cpuPercent: Double? = 42.5, memoryUsedBytes: UInt64? = 4_294_967_296,
        memoryLimitBytes: UInt64? = 34_359_738_368, memoryPercent: Double? = 12.5,
        netIo: String? = "1.2GB / 480MB", blockIo: String? = "120MB / 45MB"
    ) -> ContainerSummary {
        ContainerSummary(
            id: id, name: name, image: image, state: state, status: status, ports: ports,
            cpu_percent: cpuPercent, memory_used_bytes: memoryUsedBytes,
            memory_limit_bytes: memoryLimitBytes, memory_percent: memoryPercent,
            net_io: netIo, block_io: blockIo
        )
    }

    static func runningContainer(
        id: String = "ctr-running-01", name: String = "vllm-server",
        image: String = "vllm/vllm-openai:latest", ports: String? = "0.0.0.0:8000->8000/tcp"
    ) -> ContainerSummary {
        container(id: id, name: name, image: image, state: "running", status: "Up 3 days", ports: ports)
    }

    static func exitedContainer(
        id: String = "ctr-exited-01", name: String = "batch-trainer",
        image: String = "pytorch/pytorch:2.5-cuda12.4"
    ) -> ContainerSummary {
        container(
            id: id, name: name, image: image, state: "exited", status: "Exited (0) 2 hours ago",
            ports: nil, cpuPercent: 0, memoryUsedBytes: 0, memoryLimitBytes: 34_359_738_368,
            memoryPercent: 0, netIo: "0B / 0B", blockIo: "0B / 0B"
        )
    }

    static func containerInspect(
        containerId: String = "ctr-running-01", image: String? = "vllm/vllm-openai:latest",
        workingDir: String? = "/workspace", composeProject: String? = "inference-stack",
        gpuMemoryMb: UInt64? = 18_432
    ) -> ContainerInspectInfo {
        ContainerInspectInfo(
            container_id: containerId, full_id: "\(containerId)abcdef0123456789", image: image,
            working_dir: workingDir, command: "python3 -m vllm.entrypoints.openai.api_server --port 8000",
            compose_project: composeProject, compose_dir: "/srv/inference-stack",
            size_display: "12.4 GB", restart_policy: "unless-stopped", started_at: defaultTimestamp,
            networks: ["inference_net"],
            network_endpoints: [ContainerNetworkEndpoint(network: "inference_net", ip_address: "172.18.0.4", gateway: "172.18.0.1")],
            mounts: [ContainerMount(mount_type: "bind", source: "/data/models", destination: "/models", read_write: false)],
            port_bindings: [ContainerPortBinding(host_ip: "127.0.0.1", host_port: 8000, container_port: "8000/tcp")],
            gpu_memory_mb: gpuMemoryMb
        )
    }

    // MARK: Host Snapshots & Auth Guidance

    static func onlineSnapshot(
        hostId: String = "host-lab-gpu", endpointLabel: String = "LAN", endpointAddress: String = "10.0.0.50",
        port: UInt16 = 22, rttMs: UInt32 = 3, cpuPercent: Double = 36.4,
        memoryUsedBytes: UInt64 = 48_318_382_080, memoryTotalBytes: UInt64 = 137_438_953_472,
        disks: [DiskUsage]? = nil, gpus: [GpuUsage]? = nil, containers: [ContainerSummary]? = nil,
        dockerError: String? = nil, sampledAt: String = defaultTimestamp
    ) -> HostSnapshot {
        HostSnapshot(
            host_id: hostId, reachable: true,
            active_endpoint: EndpointHit(endpoint_id: "ep-lan", label: endpointLabel, address: endpointAddress, port: port, rtt_ms: rttMs),
            system_info: SystemInfo(
                os_name: "Ubuntu 24.04.1 LTS", kernel: "6.8.0-49-generic", arch: "x86_64",
                cpu_model: "AMD Ryzen 9 9950X", cpu_cores: 32, memory_spec: "128 GB DDR5",
                board_model: "ASUS ProArt X870E", uptime_secs: 432_100
            ),
            cpu_percent: cpuPercent,
            memory: UsageBytes(used_bytes: memoryUsedBytes, total_bytes: memoryTotalBytes),
            disks: disks ?? [
                DiskUsage(mount_point: "/", used_bytes: 180_000_000_000, total_bytes: 500_000_000_000),
                DiskUsage(mount_point: "/data", used_bytes: 1_200_000_000_000, total_bytes: 4_000_000_000_000)
            ],
            gpus: gpus ?? [
                GpuUsage(name: "NVIDIA GeForce RTX 5090", utilization_percent: 64.0, memory_used_mb: 18_432, memory_total_mb: 32_768, temperature_celsius: 62.0)
            ],
            network: NetworkThroughput(
                rx_bytes_per_sec: 12_582_912, tx_bytes_per_sec: 4_194_304,
                rx_bytes_total: 85_899_345_920, tx_bytes_total: 32_212_254_720
            ),
            containers: containers ?? [runningContainer(), exitedContainer()],
            docker_error: dockerError, error: nil, auth_guidance: nil, auto_bound_label: nil, sampled_at: sampledAt
        )
    }

    static func offlineSnapshot(
        hostId: String = "host-offline", error: String = "connection timed out after 1200ms",
        sampledAt: String = defaultTimestamp
    ) -> HostSnapshot {
        HostSnapshot(
            host_id: hostId, reachable: false, active_endpoint: nil, system_info: nil,
            cpu_percent: nil, memory: nil, disks: [], gpus: [], network: nil, containers: [],
            docker_error: nil, error: error, auth_guidance: nil, auto_bound_label: nil, sampled_at: sampledAt
        )
    }

    static func authFailureGuidance(
        triedSources: [String] = ["vault", "local_ssh_keys", "ssh_agent"], vaultLocked: Bool = false,
        vaultKeyCount: Int = 2, localKeyCount: Int = 1, systemAgentAvailable: Bool = true,
        onePasswordAgentAvailable: Bool = true, onePasswordKeyMatched: Bool = false,
        remoteAllowsPassword: Bool = true, recommendedAction: String = "use_password_or_1password",
        summary: String = "自动尝试已有私钥未通过，可使用密码连接或从 1Password 授权"
    ) -> AuthFailureGuidance {
        AuthFailureGuidance(
            tried_sources: triedSources, vault_locked: vaultLocked, vault_key_count: vaultKeyCount,
            local_key_count: localKeyCount, system_agent_available: systemAgentAvailable,
            one_password_agent_available: onePasswordAgentAvailable,
            one_password_key_matched: onePasswordKeyMatched,
            remote_allows_password: remoteAllowsPassword,
            recommended_action: recommendedAction, summary: summary
        )
    }

    static func authGuidanceSnapshot(
        hostId: String = "host-auth", onePasswordAvailable: Bool = true,
        remoteAllowsPassword: Bool = true, vaultLocked: Bool = false,
        sampledAt: String = defaultTimestamp
    ) -> HostSnapshot {
        let guidance = authFailureGuidance(
            vaultLocked: vaultLocked, onePasswordAgentAvailable: onePasswordAvailable,
            remoteAllowsPassword: remoteAllowsPassword,
            recommendedAction: vaultLocked ? "unlock_vault" : (onePasswordAvailable ? "authorize_1password" : "password_connect"),
            summary: vaultLocked
                ? "密钥库已锁定，解锁后即可自动认证"
                : (onePasswordAvailable ? "检测到 1Password SSH Agent，可一键授权或使用密码连接" : "远端支持密码登录，可输入密码并自动部署专用密钥")
        )
        return HostSnapshot(
            host_id: hostId, reachable: true,
            active_endpoint: EndpointHit(endpoint_id: "ep-1", label: "LAN", address: "10.0.0.60", port: 22, rtt_ms: 4),
            system_info: nil, cpu_percent: nil, memory: nil, disks: [], gpus: [], network: nil,
            containers: [], docker_error: nil, error: "SSH authentication failed",
            auth_guidance: guidance, auto_bound_label: nil, sampled_at: sampledAt
        )
    }

    // MARK: Vault & Daemon Status

    static func vaultStatus(
        initialized: Bool = true, unlocked: Bool = true, secretCount: Int = 3,
        vaultPath: String = "/tmp/portico-test/vault.enc"
    ) -> VaultStatus {
        VaultStatus(initialized: initialized, unlocked: unlocked, secret_count: secretCount, vault_path: vaultPath)
    }

    static func vaultUninitialized(vaultPath: String = "/tmp/portico-test/vault.enc") -> VaultStatus {
        vaultStatus(initialized: false, unlocked: false, secretCount: 0, vaultPath: vaultPath)
    }

    static func vaultLocked(secretCount: Int = 3, vaultPath: String = "/tmp/portico-test/vault.enc") -> VaultStatus {
        vaultStatus(initialized: true, unlocked: false, secretCount: secretCount, vaultPath: vaultPath)
    }

    static func vaultUnlocked(secretCount: Int = 3, vaultPath: String = "/tmp/portico-test/vault.enc") -> VaultStatus {
        vaultStatus(initialized: true, unlocked: true, secretCount: secretCount, vaultPath: vaultPath)
    }

    static func vaultSecret(
        id: String = "sec-ssh-1", name: String = "id_ed25519_work", kind: String = "ssh_private_key",
        publicKey: String? = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAITestWorkKeyMaterial0001 dev@portico",
        createdAt: String = defaultTimestamp, updatedAt: String = defaultTimestamp, expiresAt: String? = nil
    ) -> VaultSecretMeta {
        VaultSecretMeta(
            id: id, name: name, kind: kind, public_key: publicKey,
            created_at: createdAt, updated_at: updatedAt, expires_at: expiresAt
        )
    }

    static func sshKeySecret(id: String = "sec-ssh-1", name: String = "id_ed25519_work") -> VaultSecretMeta {
        vaultSecret(id: id, name: name, kind: "ssh_private_key")
    }

    static func passwordSecret(id: String = "sec-pwd-1", name: String = "lab-router-password") -> VaultSecretMeta {
        vaultSecret(id: id, name: name, kind: "password", publicKey: nil)
    }

    static func dedicatedPorticoKeySecret(id: String = "sec-portico-1", hostName: String = "lab-gpu") -> VaultSecretMeta {
        vaultSecret(
            id: id, name: "portico-\(hostName)-ed25519", kind: "ssh_private_key",
            publicKey: "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIDedicatedPorticoKey0001 portico@\(hostName)"
        )
    }

    static func modernDaemonStatus(
        dataDir: String = "/tmp/portico-test", socketPath: String? = nil, hostCount: Int = 2,
        vaultInitialized: Bool = true, vaultUnlocked: Bool = true,
        activeAsyncJobs: Int = 0, activeTransfers: Int = 0, activeExecCalls: Int = 0
    ) -> DaemonStatus {
        DaemonStatus(
            version: "0.2.0", protocol_version: "0.2", pid: 4242, started_at: defaultTimestamp,
            data_dir: dataDir, socket_path: socketPath ?? "\(dataDir)/porticod.sock",
            host_count: hostCount, vault_initialized: vaultInitialized, vault_unlocked: vaultUnlocked,
            capabilities: ["hosts", "vault", "ai_bridge", "ai_async_exec", "sftp_pipelined", "host_services", "host_services_ops"],
            binary_path: "/usr/local/bin/porticod",
            active_async_jobs: activeAsyncJobs, active_transfers: activeTransfers, active_exec_calls: activeExecCalls
        )
    }

    static func legacyDaemonStatus(dataDir: String = "/tmp/portico-legacy", hostCount: Int = 1) -> DaemonStatus {
        DaemonStatus(
            version: "0.1.0", protocol_version: "0.1", pid: 1111, started_at: defaultTimestamp,
            data_dir: dataDir, socket_path: "\(dataDir)/porticod.sock",
            host_count: hostCount, vault_initialized: false, vault_unlocked: false,
            capabilities: nil, binary_path: nil,
            active_async_jobs: nil, active_transfers: nil, active_exec_calls: nil
        )
    }

    // MARK: Commands, Playbooks, Policies & Port Forwards

    static func atomicCommand(
        id: String = "cmd-gpu-health", name: String = "gpu-health",
        description: String = "Inspect NVIDIA GPU utilization and temperature",
        riskLevel: String = "read_only",
        commandTemplate: String = "nvidia-smi --query-gpu=name,utilization.gpu,temperature.gpu --format=csv",
        params: [AtomicParamSpecModel]? = [AtomicParamSpecModel(name: "device", description: "GPU index", required: false, default_value: "0")],
        targetTags: [String]? = ["gpu", "linux"]
    ) -> AtomicCommandModel {
        AtomicCommandModel(
            id: id, name: name, description: description, risk_level: riskLevel,
            command_template: commandTemplate, params: params, target_tags: targetTags
        )
    }

    static func playbook(
        id: String = "pb-daily-check", name: String = "daily-health-check",
        description: String = "Check GPU health and Docker container status",
        steps: [PlaybookStepModel] = [PlaybookStepModel(command_id: "cmd-gpu-health", stop_on_error: true)],
        targetTags: [String]? = ["gpu"]
    ) -> PlaybookModel {
        PlaybookModel(id: id, name: name, description: description, steps: steps, target_tags: targetTags)
    }

    static func policyRule(
        id: String = "rule-1", pattern: String = "reset_motor_bus",
        riskLevel: String = "high_risk", reason: String? = "Hardware safety guard"
    ) -> PolicyRuleModel {
        PolicyRuleModel(id: id, pattern: pattern, risk_level: riskLevel, reason: reason)
    }

    static func extendedPolicyRule(
        id: String = "ext-rule-1", pattern: String = "docker compose restart",
        riskLevel: String = "controlled", reason: String? = "Allow service restart on lab GPU",
        scope: PolicyScope = .host("lab-gpu"), effect: PolicyEffect? = .allow
    ) -> ExtendedPolicyRuleModel {
        ExtendedPolicyRuleModel(id: id, pattern: pattern, risk_level: riskLevel, reason: reason, scope: scope, effect: effect)
    }

    static func portForwardRuleStatus(
        id: String = "pf-rule-1", hostId: String = "host-lab-gpu", hostName: String = "lab-gpu",
        kind: String = "local", label: String = "vLLM API", bindAddress: String = "127.0.0.1",
        localPort: UInt16 = 8000, remoteHost: String = "127.0.0.1", remotePort: UInt16 = 8000,
        targetHostId: String? = nil, autoStart: Bool = true, active: Bool = true,
        activeConnections: UInt64 = 2, accessUrl: String? = nil, lastError: String? = nil
    ) -> PortForwardRuleStatusModel {
        let rule = PortForwardRuleModel(
            id: id, host_id: hostId, host_name: hostName, kind: kind, label: label,
            bind_address: bindAddress, local_port: localPort, remote_host: remoteHost,
            remote_port: remotePort, target_host_id: targetHostId, auto_start: autoStart, created_at: defaultTimestamp
        )
        let resolvedUrl = accessUrl ?? (kind == "dynamic_socks5" ? "socks5h://\(bindAddress):\(localPort)" : "http://\(bindAddress):\(localPort)")
        return PortForwardRuleStatusModel(
            rule: rule, active: active, active_connections: activeConnections,
            access_url: resolvedUrl, last_error: lastError
        )
    }

    // MARK: Host Services

    static func hostServiceEntry(
        name: String = "nginx.service", description: String? = "Nginx Web Server",
        manager: String = "systemd", scope: String = "system", state: String = "running",
        rawState: String? = "active/running", autoStart: Bool = true, autoStartState: String = "enabled",
        pid: UInt32? = 1234, commandOrPath: String? = "/usr/sbin/nginx -g 'daemon off;'",
        startupDurationMs: UInt64? = 420, isSystem: Bool = false
    ) -> HostServiceEntryModel {
        HostServiceEntryModel(
            name: name, description: description, manager: manager, scope: scope, state: state,
            raw_state: rawState, auto_start: autoStart, auto_start_state: autoStartState, pid: pid,
            command_or_path: commandOrPath, startup_duration_ms: startupDurationMs, is_system: isSystem
        )
    }

    static func hostServicesReport(
        hostId: String = "host-lab-gpu", hostName: String = "lab-gpu", platform: String? = "linux",
        managers: [String] = ["systemd", "systemd_user"], services: [HostServiceEntryModel]? = nil,
        warnings: [String] = [], sampledAt: String = defaultTimestamp
    ) -> HostServicesReportModel {
        let items = services ?? [
            hostServiceEntry(name: "nginx.service", description: "Nginx Web Server", state: "running", autoStart: true),
            hostServiceEntry(name: "ai-worker.service", description: "AI Inference Worker", state: "starting", rawState: "activating/start", autoStart: true, pid: 2201, startupDurationMs: 1850),
            hostServiceEntry(name: "caddy.service", description: "Caddy Proxy", state: "stopped", rawState: "inactive/dead", autoStart: true, pid: nil, startupDurationMs: nil),
            hostServiceEntry(name: "systemd-journald.service", description: "Journal Service", state: "running", autoStart: false, autoStartState: "static", pid: 412, isSystem: true)
        ]
        let summary = HostServicesSummaryModel(
            total: items.count,
            running: items.filter { $0.state == "running" }.count,
            starting: items.filter { $0.state == "starting" }.count,
            failed: items.filter { $0.state == "failed" }.count,
            stopped: items.filter { $0.state == "stopped" }.count,
            auto_start_enabled: items.filter(\.auto_start).count,
            auto_start_inactive: items.filter(\.isAutoStartInactive).count
        )
        return HostServicesReportModel(
            host_id: hostId, host_name: hostName, managers: managers, platform: platform,
            summary: summary, services: items, warnings: warnings, sampled_at: sampledAt
        )
    }

    static func serviceInspectInfo(
        name: String = "nginx.service", manager: String = "systemd", scope: String = "system",
        loadState: String? = "loaded", activeState: String? = "active", subState: String? = "running",
        activeEnterTimestamp: String? = defaultTimestamp, execStart: String? = "/usr/sbin/nginx -g 'daemon off;'",
        workingDir: String? = "/etc/nginx", unitFilePath: String? = "/lib/systemd/system/nginx.service",
        mainPid: UInt32? = 1234, memoryBytes: UInt64? = 52_428_800, tasksCurrent: UInt64? = 8,
        exitCode: String? = nil, startupDurationMs: UInt64? = 420,
        unitFileContent: String? = "[Unit]\nDescription=Nginx\n[Service]\nExecStart=/usr/sbin/nginx",
        recentErrors: [String] = [], listeningPorts: [UInt16] = [80, 443]
    ) -> ServiceInspectInfoModel {
        var payload: [String: Any] = [
            "name": name, "manager": manager, "scope": scope,
            "recent_errors": recentErrors, "listening_ports": listeningPorts.map { Int($0) }
        ]
        if let loadState { payload["load_state"] = loadState }
        if let activeState { payload["active_state"] = activeState }
        if let subState { payload["sub_state"] = subState }
        if let activeEnterTimestamp { payload["active_enter_timestamp"] = activeEnterTimestamp }
        if let execStart { payload["exec_start"] = execStart }
        if let workingDir { payload["working_dir"] = workingDir }
        if let unitFilePath { payload["unit_file_path"] = unitFilePath }
        if let mainPid { payload["main_pid"] = Int(mainPid) }
        if let memoryBytes { payload["memory_bytes"] = memoryBytes }
        if let tasksCurrent { payload["tasks_current"] = tasksCurrent }
        if let exitCode { payload["exit_code"] = exitCode }
        if let startupDurationMs { payload["startup_duration_ms"] = startupDurationMs }
        if let unitFileContent { payload["unit_file_content"] = unitFileContent }
        let data = try! JSONSerialization.data(withJSONObject: payload, options: [])
        return try! JSONDecoder().decode(ServiceInspectInfoModel.self, from: data)
    }

    static func serviceActionResult(
        ok: Bool = true, service: String = "nginx.service", manager: String = "systemd",
        action: String = "restart", requiresPrivilege: Bool = false,
        suggestedTerminalCommand: String? = nil, message: String = "service restarted"
    ) -> ServiceActionResultModel {
        ServiceActionResultModel(
            ok: ok, service: service, manager: manager, action: action,
            requires_privilege: requiresPrivilege,
            suggested_terminal_command: suggestedTerminalCommand, message: message
        )
    }

    // MARK: Remote Files

    static func remoteFileEntry(
        hostId: String = "host-lab-gpu", name: String = "config.yaml", path: String? = nil,
        isDirectory: Bool = false, isSymlink: Bool = false, permissions: String? = nil,
        sizeBytes: UInt64 = 2048, modifiedAt: Date = Date(timeIntervalSince1970: 1_766_476_800),
        owner: String = "dev", group: String = "dev", symlinkTarget: String? = nil
    ) -> RemoteFileEntry {
        let resolvedPath = path ?? "/home/dev/\(name)"
        let resolvedPermissions = permissions ?? (isDirectory ? "drwxr-xr-x" : "-rw-r--r--")
        return RemoteFileEntry(
            id: "\(hostId):\(resolvedPath)", name: name, path: resolvedPath,
            isDirectory: isDirectory, isSymlink: isSymlink, permissions: resolvedPermissions,
            sizeBytes: isDirectory ? 4096 : sizeBytes, modifiedAt: modifiedAt,
            owner: owner, group: group, symlinkTarget: symlinkTarget
        )
    }

    // MARK: AI Activity, Approvals, JIT & KBI

    static func aiClientSession(
        sessionId: String = "sess-antigravity-1", clientName: String = "antigravity",
        clientVersion: String? = "1.0.0", transport: String = "mcp", pid: UInt32? = 8888,
        lastHost: String? = "lab-gpu", callCount: UInt64 = 12
    ) -> AiClientSessionModel {
        AiClientSessionModel(
            session_id: sessionId, client_name: clientName, client_version: clientVersion,
            transport: transport, pid: pid, connected_at: defaultTimestamp,
            last_seen_at: defaultTimestamp, last_host: lastHost, call_count: callCount
        )
    }

    static func aiActivityEntry(
        id: String = "ev-1", timestamp: String = defaultTimestamp, sessionId: String? = "sess-antigravity-1",
        source: String = "antigravity", host: String? = "lab-gpu", action: String = "ai.exec",
        command: String = "nvidia-smi", risk: String = "read_only", status: String = "ok",
        durationMs: UInt64 = 145, resultSummary: String = "exit=0",
        resultPreview: [String]? = ["RTX 5090 64% 62C"], outputRef: String? = nil
    ) -> AiActivityEntryModel {
        AiActivityEntryModel(
            id: id, timestamp: timestamp, session_id: sessionId, source: source, host: host,
            action: action, command: command, risk: risk, status: status, duration_ms: durationMs,
            result_summary: resultSummary, result_preview: resultPreview, output_ref: outputRef
        )
    }

    static func aiActivitySnapshot(
        activeSessions: [AiClientSessionModel]? = nil, recentEvents: [AiActivityEntryModel]? = nil,
        totalCalls: UInt64 = 12
    ) -> AiActivitySnapshotModel {
        AiActivitySnapshotModel(
            active_sessions: activeSessions ?? [aiClientSession()],
            recent_events: recentEvents ?? [aiActivityEntry()],
            total_calls: totalCalls
        )
    }

    static func aiApprovalRecord(
        id: String = "appr-1", hostName: String = "lab-gpu", command: String = "sudo systemctl restart nginx",
        risk: String = "high_risk", reason: String = "privilege escalation via sudo",
        hostCautions: [String] = ["Shared GPU node"], source: String? = "antigravity",
        task: String? = "Restart nginx after config update", state: String = "pending",
        createdAt: String? = nil
    ) -> AiApprovalRecord {
        AiApprovalRecord(
            id: id, host_name: hostName, command: command, risk: risk, reason: reason,
            host_cautions: hostCautions, source: source, task: task, state: state,
            created_at: createdAt ?? iso8601()
        )
    }

    static func extendedApprovalRecord(
        id: String = "appr-ext-1", hostName: String = "lab-gpu", command: String = "docker compose restart api",
        risk: String = "controlled", reason: String = "Controlled service restart",
        hostCautions: [String] = [], source: String? = "antigravity", task: String? = "Reload API container",
        state: String = "pending", createdAt: String? = nil, hostTier: HostTier = .staging,
        effect: PolicyEffect = .countdownAuto, countdownSecs: UInt64? = 5,
        matchedRule: String? = nil, requiresTouchId: Bool = false
    ) -> ExtendedApprovalRecord {
        ExtendedApprovalRecord(
            id: id, host_name: hostName, command: command, risk: risk, reason: reason,
            host_cautions: hostCautions, source: source, task: task, state: state,
            created_at: createdAt ?? iso8601(), host_tier: hostTier, effect: effect,
            countdown_secs: countdownSecs, matched_rule: matchedRule, requires_touch_id: requiresTouchId
        )
    }

    static func kbiChallenge(
        challengeId: String = "kbi-1", hostName: String = "bastion-prod", username: String = "ops",
        name: String = "Duo 2FA", instructions: String = "Enter 6-digit verification code",
        prompts: [KbiPromptModel] = [KbiPromptModel(prompt: "Verification code:", echo: false)],
        createdAt: String? = nil, expiresAt: String? = nil
    ) -> KbiChallengeModel {
        KbiChallengeModel(
            challenge_id: challengeId, host_name: hostName, username: username, name: name,
            instructions: instructions, prompts: prompts,
            created_at: createdAt ?? iso8601(offsetSeconds: -5),
            expires_at: expiresAt ?? iso8601(offsetSeconds: 3600)
        )
    }

    static func jitGrant(
        id: String = "jit-1", scope: PolicyScope = .host("lab-gpu"), maxRisk: String = "controlled",
        allowedPaths: [String] = ["/srv/app"], source: String? = "macos-app",
        reason: String? = "Deployment window", createdAt: String? = nil, expiresAt: String? = nil,
        revokedAt: String? = nil, maxWritesPerMin: UInt32 = JitGrantModel.defaultMaxWritesPerMin
    ) -> JitGrantModel {
        JitGrantModel(
            id: id, scope: scope, max_risk: maxRisk, allowed_paths: allowedPaths, source: source,
            reason: reason, created_at: createdAt ?? iso8601(offsetSeconds: -10),
            expires_at: expiresAt ?? iso8601(offsetSeconds: 3600),
            revoked_at: revokedAt, max_writes_per_min: maxWritesPerMin
        )
    }

    static func detectedAgent(
        id: String = "codex", displayName: String = "Codex", detected: Bool = true,
        baseDir: String = "/tmp/portico-test/.codex", skillInstalled: Bool = true, mcpInstalled: Bool = true
    ) -> DetectedAgentModel {
        DetectedAgentModel(
            id: id, display_name: displayName, detected: detected, base_dir: baseDir,
            skill_path: "\(baseDir)/skills/portico/SKILL.md", skill_installed: skillInstalled,
            mcp_config_path: "\(baseDir)/config.toml", mcp_installed: mcpInstalled
        )
    }

    static func telemetryLogEntry(
        ts: String = defaultTimestamp, level: String = "info", category: String = "ipc",
        event: String = "daemon.ready", durationMs: UInt64? = 12, host: String? = nil,
        source: String? = "porticod", errorCode: String? = nil, detail: String? = "ok"
    ) -> TelemetryLogEntryModel {
        TelemetryLogEntryModel(
            ts: ts, level: level, category: category, event: event, duration_ms: durationMs,
            host: host, source: source, error_code: errorCode, detail: detail
        )
    }
}

// MARK: - MockDaemonRouter

/// In-memory JSON-RPC router for isolated macOS unit & view tests.
/// Records every RPC call and serves defaults for common read methods without touching `porticod`.
@MainActor
final class MockDaemonRouter {
    typealias Handler = @MainActor (_ params: [String: Any]) async throws -> Data

    private(set) var calls: [(method: String, params: [String: Any])] = []
    private var handlers: [String: Handler] = [:]
    private let encoder = JSONEncoder()

    var daemonStatus: DaemonStatus = TestFixtures.modernDaemonStatus()
    var hosts: [PorticoHost] = []
    var hostSecurityById: [String: HostSecurityMetadata] = [:]
    var snapshots: [HostSnapshot] = []
    var vaultStatus: VaultStatus = TestFixtures.vaultUnlocked(secretCount: 0)
    var vaultSecrets: [VaultSecretMeta] = []
    var atomicCommands: [AtomicCommandModel] = []
    var playbooks: [PlaybookModel] = []
    var extendedPolicyRules: [ExtendedPolicyRuleModel] = []
    var aiActivity: AiActivitySnapshotModel = .empty
    var extendedApprovals: [ExtendedApprovalRecord] = []
    var kbiChallenges: [KbiChallengeModel] = []
    var jitGrants: [JitGrantModel] = []
    var portForwardRules: [PortForwardRuleStatusModel] = []
    var telemetryConfig: TelemetryConfigModel = TelemetryConfigModel(verbose_logging: true)
    var telemetryLogs: [TelemetryLogEntryModel] = []
    var networkPolicy: NetworkPolicyModel = .default
    var aiApprovalMode: AiApprovalModeModel = .guardHighRisk
    var detectedAgents: [DetectedAgentModel] = []
    var watcherStatus: WatcherStatusResponse = WatcherStatusResponse(active_watchers: 0, watchers: [])

    init() {}

    func register(_ method: String, handler: @escaping Handler) {
        handlers[method] = handler
    }

    func registerEncodable<T: Encodable>(_ method: String, value: T) {
        handlers[method] = { [encoder] _ in try encoder.encode(value) }
    }

    func registerEncodable<T: Encodable>(
        _ method: String,
        handler: @escaping @MainActor (_ params: [String: Any]) async throws -> T
    ) {
        handlers[method] = { [encoder] params in try encoder.encode(try await handler(params)) }
    }

    func registerError(_ method: String, code: String = "mock_error", message: String) {
        handlers[method] = { _ in throw DaemonError.rpcError(code: code, message: message) }
    }

    func unregister(_ method: String) { handlers.removeValue(forKey: method) }

    var calledMethods: [String] { calls.map(\.method) }
    func callCount(for method: String) -> Int { calls.filter { $0.method == method }.count }
    func calls(for method: String) -> [(method: String, params: [String: Any])] { calls.filter { $0.method == method } }
    func lastParams(for method: String) -> [String: Any]? { calls.last(where: { $0.method == method })?.params }
    func resetCalls() { calls.removeAll() }

    func makeInterceptor() -> DaemonClient.RpcInterceptor {
        { [weak self] method, params in
            guard let self else {
                throw DaemonError.rpcError(code: "router_deallocated", message: "MockDaemonRouter was deallocated")
            }
            return try await self.handle(method: method, params: params)
        }
    }

    func handle(method: String, params: [String: Any]) async throws -> Data {
        calls.append((method: method, params: params))
        if let custom = handlers[method] {
            return try await custom(params)
        }
        switch method {
        case "daemon.status": return try encoder.encode(daemonStatus)
        case "daemon.reset_pool": return try encoder.encode(SimpleOkResult(ok: true))
        case "host.list": return try encodeHostsWithSecurityMetadata()
        case "host.snapshots": return try encoder.encode(snapshots)
        case "host.snapshot":
            let hostId = params["host"] as? String ?? ""
            let snap = snapshots.first(where: { $0.host_id == hostId })
                ?? TestFixtures.offlineSnapshot(hostId: hostId, error: "no mock snapshot")
            return try encoder.encode(snap)
        case "vault.status": return try encoder.encode(vaultStatus)
        case "vault.list": return try encoder.encode(vaultSecrets)
        case "cmd.list": return try encoder.encode(atomicCommands)
        case "cmd.policy_list": return try encoder.encode(extendedPolicyRules)
        case "cmd.playbook_list", "playbook.list": return try encoder.encode(playbooks)
        case "ai.activity": return try encoder.encode(aiActivity)
        case "approval.list":
            let onlyPending = params["only_pending"] as? Bool ?? false
            return try encoder.encode(onlyPending ? extendedApprovals.filter { $0.state == "pending" } : extendedApprovals)
        case "approval.watcher_status": return try encoder.encode(watcherStatus)
        case "kbi.list": return try encoder.encode(kbiChallenges)
        case "jit.list":
            let includeInactive = params["include_inactive"] as? Bool ?? false
            return try encoder.encode(includeInactive ? jitGrants : jitGrants.filter { $0.isActive() })
        case "tunnel.rule_list", "port_forward.rule_list": return try encoder.encode(portForwardRules)
        case "telemetry.config.get", "telemetry.config_get": return try encoder.encode(telemetryConfig)
        case "telemetry.logs": return try encoder.encode(telemetryLogs)
        case "telemetry.event": return try JSONSerialization.data(withJSONObject: ["ok": true])
        case "config.network.get": return try encoder.encode(networkPolicy)
        case "config.ai_approval.get": return try encoder.encode(AiApprovalPolicyConfigModel(mode: aiApprovalMode))
        case "agent.detect": return try encoder.encode(detectedAgents)
        case "transfer.list": return try encoder.encode([WireTransferJob]())
        case "sftp.bundled_helpers": return try encoder.encode([WireBundledHelperInfo]())
        default:
            throw DaemonError.rpcError(code: "unhandled_mock_rpc", message: "No mock handler registered for '\(method)'")
        }
    }

    private func encodeHostsWithSecurityMetadata() throws -> Data {
        guard !hostSecurityById.isEmpty else { return try encoder.encode(hosts) }
        let baseData = try encoder.encode(hosts)
        guard var array = try JSONSerialization.jsonObject(with: baseData) as? [[String: Any]] else { return baseData }
        for idx in array.indices {
            guard let id = array[idx]["id"] as? String, let meta = hostSecurityById[id] else { continue }
            let metaData = try encoder.encode(meta)
            if let metaDict = try JSONSerialization.jsonObject(with: metaData) as? [String: Any] {
                for (key, value) in metaDict where key != "id" { array[idx][key] = value }
            }
        }
        return try JSONSerialization.data(withJSONObject: array, options: [])
    }

    func makeIsolatedStore(dataDir: String? = nil) -> AppStore {
        Self.makeIsolatedStore(router: self, dataDir: dataDir)
    }

    static func makeIsolatedStore(router: MockDaemonRouter? = nil, dataDir: String? = nil) -> AppStore {
        let resolvedRouter = router ?? MockDaemonRouter()
        let isolatedDir = dataDir ?? FileManager.default.temporaryDirectory
            .appendingPathComponent("portico-test-\(UUID().uuidString)", isDirectory: true).path
        let interceptor = resolvedRouter.makeInterceptor()
        let client = DaemonClient(
            dataDir: isolatedDir,
            socketPath: "\(isolatedDir)/porticod.sock",
            rpcInterceptor: interceptor
        )
        let store = AppStore(client: client)
        store.securityPolicyState.rpcInterceptor = interceptor
        return store
    }
}

@MainActor
func makeIsolatedStore(router: MockDaemonRouter? = nil, dataDir: String? = nil) -> AppStore {
    MockDaemonRouter.makeIsolatedStore(router: router, dataDir: dataDir)
}

// MARK: - OffscreenViewRenderer

enum OffscreenRenderError: LocalizedError {
    case bitmapCreationFailed
    case pngEncodingFailed

    var errorDescription: String? {
        switch self {
        case .bitmapCreationFailed: return "Failed to create offscreen NSBitmapImageRep"
        case .pngEncodingFailed: return "Failed to encode offscreen bitmap as PNG"
        }
    }
}

struct RenderedViewSnapshot {
    let pngData: Data
    let fittingSize: NSSize
    let renderSize: NSSize
    let colorScheme: ColorScheme
}

/// Hosts any SwiftUI `View` in an offscreen `NSWindow` + `NSHostingView`, runs layout,
/// captures a Retina PNG bitmap, asserts non-empty bitmap data, and cleanly orders out the window.
@MainActor
enum OffscreenViewRenderer {
    @discardableResult
    static func render<V: View>(
        _ view: V, size: NSSize = NSSize(width: 960, height: 640), colorScheme: ColorScheme = .light,
        scale: CGFloat = 2.0, settleDuration: TimeInterval = 0.05,
        file: StaticString = #filePath, line: UInt = #line
    ) throws -> RenderedViewSnapshot {
        let app = NSApplication.shared
        if app.activationPolicy() != .prohibited { app.setActivationPolicy(.prohibited) }

        let appearance = NSAppearance(named: colorScheme == .dark ? .darkAqua : .aqua)
        let hosting = NSHostingView(
            rootView: view.environment(\.colorScheme, colorScheme).frame(width: size.width, height: size.height)
        )
        hosting.appearance = appearance
        hosting.frame = NSRect(origin: .zero, size: size)

        let window = NSWindow(
            contentRect: NSRect(origin: NSPoint(x: -10_000, y: -10_000), size: size),
            styleMask: [.borderless], backing: .buffered, defer: false
        )
        defer {
            window.orderOut(nil)
            window.contentView = nil
        }

        window.appearance = appearance
        window.backgroundColor = .clear
        window.isOpaque = false
        window.contentView = hosting
        window.displayIfNeeded()

        hosting.layoutSubtreeIfNeeded()
        if settleDuration > 0 {
            RunLoop.current.run(until: Date().addingTimeInterval(settleDuration))
            hosting.layoutSubtreeIfNeeded()
        }

        let fittingSize = hosting.fittingSize
        guard let rep = NSBitmapImageRep(
            bitmapDataPlanes: nil,
            pixelsWide: max(1, Int(size.width * scale)), pixelsHigh: max(1, Int(size.height * scale)),
            bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
            colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0
        ) else {
            throw OffscreenRenderError.bitmapCreationFailed
        }
        rep.size = size
        hosting.cacheDisplay(in: hosting.bounds, to: rep)

        guard let pngData = rep.representation(using: .png, properties: [:]) else {
            throw OffscreenRenderError.pngEncodingFailed
        }
        XCTAssertGreaterThan(pngData.count, 100, "Rendered PNG bitmap must be non-empty", file: file, line: line)
        XCTAssertEqual(Array(pngData.prefix(4)), [0x89, 0x50, 0x4E, 0x47], "Rendered data must be a valid PNG", file: file, line: line)

        return RenderedViewSnapshot(pngData: pngData, fittingSize: fittingSize, renderSize: size, colorScheme: colorScheme)
    }

    @discardableResult
    static func renderPNG<V: View>(
        _ view: V, size: NSSize = NSSize(width: 960, height: 640), colorScheme: ColorScheme = .light,
        scale: CGFloat = 2.0, settleDuration: TimeInterval = 0.05,
        file: StaticString = #filePath, line: UInt = #line
    ) throws -> Data {
        try render(view, size: size, colorScheme: colorScheme, scale: scale, settleDuration: settleDuration, file: file, line: line).pngData
    }

    @discardableResult
    static func renderBothSchemes<V: View>(
        _ view: V, size: NSSize = NSSize(width: 960, height: 640),
        scale: CGFloat = 2.0, settleDuration: TimeInterval = 0.05,
        file: StaticString = #filePath, line: UInt = #line
    ) throws -> (light: RenderedViewSnapshot, dark: RenderedViewSnapshot) {
        let light = try render(view, size: size, colorScheme: .light, scale: scale, settleDuration: settleDuration, file: file, line: line)
        let dark = try render(view, size: size, colorScheme: .dark, scale: scale, settleDuration: settleDuration, file: file, line: line)
        return (light: light, dark: dark)
    }
}

// MARK: - UserDefaultsSnapshot

/// Saves and restores `portico.*` keys in `UserDefaults.standard` so tests never pollute host settings.
final class UserDefaultsSnapshot {
    private let defaults: UserDefaults
    private let prefix: String
    private let savedValues: [String: Any]

    init(defaults: UserDefaults = .standard, prefix: String = "portico.", clearDuringTest: Bool = false) {
        self.defaults = defaults
        self.prefix = prefix
        var captured: [String: Any] = [:]
        for (key, value) in defaults.dictionaryRepresentation() where key.hasPrefix(prefix) {
            captured[key] = value
        }
        self.savedValues = captured
        if clearDuringTest {
            for key in captured.keys { defaults.removeObject(forKey: key) }
        }
    }

    func restore() {
        for key in defaults.dictionaryRepresentation().keys where key.hasPrefix(prefix) && savedValues[key] == nil {
            defaults.removeObject(forKey: key)
        }
        for (key, value) in savedValues {
            defaults.set(value, forKey: key)
        }
    }

    static func withIsolatedDefaults<T>(
        defaults: UserDefaults = .standard, prefix: String = "portico.",
        clearDuringTest: Bool = true, _ body: () throws -> T
    ) rethrows -> T {
        let snapshot = UserDefaultsSnapshot(defaults: defaults, prefix: prefix, clearDuringTest: clearDuringTest)
        defer { snapshot.restore() }
        return try body()
    }

    static func withIsolatedDefaults<T>(
        defaults: UserDefaults = .standard, prefix: String = "portico.",
        clearDuringTest: Bool = true, _ body: () async throws -> T
    ) async rethrows -> T {
        let snapshot = UserDefaultsSnapshot(defaults: defaults, prefix: prefix, clearDuringTest: clearDuringTest)
        defer { snapshot.restore() }
        return try await body()
    }
}

// MARK: - Foundation Self-Tests

@MainActor
final class TestHarnessFoundationTests: XCTestCase {
    func testDaemonClientInterceptorSkipsSpawnDecodesResultAndRejectsInvalidJsonParams() async throws {
        var seenMethods: [String] = []
        let isolatedDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("portico-client-test-\(UUID().uuidString)").path
        let client = DaemonClient(dataDir: isolatedDir) { method, _ in
            seenMethods.append(method)
            return try JSONEncoder().encode(TestFixtures.modernDaemonStatus(dataDir: isolatedDir))
        }

        XCTAssertEqual(client.dataDir, isolatedDir)
        XCTAssertEqual(client.socketPath, "\(isolatedDir)/porticod.sock")

        try await client.ensureRunning()
        XCTAssertTrue(seenMethods.isEmpty)

        let status: DaemonStatus = try await client.call("daemon.status")
        XCTAssertEqual(status.data_dir, isolatedDir)
        XCTAssertEqual(seenMethods, ["daemon.status"])

        do {
            let _: SimpleOkResult = try await client.call("broken.rpc", params: ["bad": Double.nan])
            XCTFail("Expected invalid JSON params to throw")
        } catch let err as DaemonError {
            guard case .rpcError(let code, _) = err else {
                return XCTFail("Expected DaemonError.rpcError, got \(err)")
            }
            XCTAssertEqual(code, "invalid_params")
        }
        XCTAssertEqual(seenMethods, ["daemon.status"])
    }

    func testMockDaemonRouterAndIsolatedStoreWireBothClientAndSecurityPolicyRpcs() async throws {
        let defaultsSnap = UserDefaultsSnapshot(clearDuringTest: true)
        defer { defaultsSnap.restore() }

        let router = MockDaemonRouter()
        let host = TestFixtures.host()
        router.hosts = [host]
        router.hostSecurityById[host.id] = TestFixtures.hostSecurityMetadata(id: host.id, tier: .prod, touchIdSudoEnabled: true)
        router.snapshots = [TestFixtures.onlineSnapshot(hostId: host.id)]
        router.vaultStatus = TestFixtures.vaultUnlocked(secretCount: 2)
        router.vaultSecrets = [TestFixtures.sshKeySecret(), TestFixtures.passwordSecret()]
        router.atomicCommands = [TestFixtures.atomicCommand()]
        router.playbooks = [TestFixtures.playbook()]
        router.extendedPolicyRules = [TestFixtures.extendedPolicyRule()]
        router.extendedApprovals = [TestFixtures.extendedApprovalRecord()]
        router.kbiChallenges = [TestFixtures.kbiChallenge()]
        router.jitGrants = [TestFixtures.jitGrant()]
        router.portForwardRules = [TestFixtures.portForwardRuleStatus()]
        router.aiActivity = TestFixtures.aiActivitySnapshot()
        router.telemetryLogs = [TestFixtures.telemetryLogEntry()]

        let store = makeIsolatedStore(router: router)
        XCTAssertTrue(store.client.dataDir.contains("portico-test-"))

        await store.reloadAll()
        await store.refreshCommandsAndPolicies()
        await store.refreshSavedPortForwardRules()
        await store.refreshSecurityPolicySnapshot()

        XCTAssertEqual(store.hosts.map(\.id), [host.id])
        XCTAssertEqual(store.snapshots[host.id]?.reachable, true)
        XCTAssertEqual(store.vaultSecrets.count, 2)
        XCTAssertEqual(store.atomicCommands.count, 1)
        XCTAssertEqual(store.playbooks.count, 1)
        XCTAssertEqual(store.policyRules.count, 1)
        XCTAssertEqual(store.savedPortForwardRules.count, 1)
        XCTAssertEqual(store.hostTier(for: host.id), .prod)
        XCTAssertEqual(store.securityPolicyState.extendedApprovals.count, 1)
        XCTAssertEqual(store.securityPolicyState.pendingKbiChallenges.count, 1)
        XCTAssertEqual(store.securityPolicyState.activeJitGrants.count, 1)
        XCTAssertGreaterThan(router.callCount(for: "host.list"), 0)
        XCTAssertGreaterThan(router.callCount(for: "tunnel.rule_list"), 0)
    }

    func testFixturesAndOffscreenRendererAndUserDefaultsSnapshot() throws {
        _ = TestFixtures.offlineSnapshot()
        _ = TestFixtures.authGuidanceSnapshot(onePasswordAvailable: true, remoteAllowsPassword: true)
        _ = TestFixtures.vaultUninitialized()
        _ = TestFixtures.vaultLocked()
        _ = TestFixtures.dedicatedPorticoKeySecret()
        _ = TestFixtures.legacyDaemonStatus()
        _ = TestFixtures.policyRule()
        _ = TestFixtures.hostServicesReport()
        XCTAssertEqual(TestFixtures.serviceInspectInfo().listening_ports, [80, 443])
        _ = TestFixtures.serviceActionResult(ok: false, requiresPrivilege: true)
        _ = TestFixtures.remoteFileEntry()
        _ = TestFixtures.aiApprovalRecord()
        _ = TestFixtures.containerInspect()
        _ = TestFixtures.detectedAgent()

        let sampleView = VStack(spacing: 8) {
            Text("Portico Harness").font(.headline)
            Text("Offscreen snapshot check").font(.caption)
        }
        .padding()
        .background(Color.gray.opacity(0.15))

        let both = try OffscreenViewRenderer.renderBothSchemes(sampleView, size: NSSize(width: 320, height: 120))
        XCTAssertGreaterThan(both.light.fittingSize.width, 0)
        XCTAssertGreaterThan(both.dark.pngData.count, 100)

        let probeKey = "portico.testHarness.ephemeralKey"
        UserDefaults.standard.removeObject(forKey: probeKey)
        let originalDisplayMode = UserDefaults.standard.string(forKey: "portico.hostsDisplayMode")

        UserDefaultsSnapshot.withIsolatedDefaults {
            UserDefaults.standard.set("temp-value", forKey: probeKey)
            UserDefaults.standard.set("list", forKey: "portico.hostsDisplayMode")
            XCTAssertEqual(UserDefaults.standard.string(forKey: probeKey), "temp-value")
        }

        XCTAssertNil(UserDefaults.standard.object(forKey: probeKey))
        XCTAssertEqual(UserDefaults.standard.string(forKey: "portico.hostsDisplayMode"), originalDisplayMode)
    }
}
