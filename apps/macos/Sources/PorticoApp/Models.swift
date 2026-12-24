import Foundation

typealias PorticoHost = Host

struct Host: Codable, Identifiable, Equatable, Hashable {
    let id: String
    var name: String
    var alias: String?
    var group: String?
    var tags: [String]
    var profile: HostProfile
    var endpoints: [Endpoint]
    var username: String
    var auth: AuthRef
    var proxy_jump: String?
    var fingerprint: String?
    var probe_policy: ProbePolicy
    var created_at: String
    var updated_at: String

    /// Returns a user-meaningful group name, hiding legacy auto-import placeholder `"imported"`.
    var displayGroup: String? {
        guard let g = group?.trimmingCharacters(in: .whitespacesAndNewlines),
              !g.isEmpty,
              g.lowercased() != "imported"
        else { return nil }
        return g
    }
}

struct WorkspaceProfile: Codable, Equatable, Hashable, Identifiable {
    var id: String { name }
    var name: String
    var root: String
    var env_bootstrap: String?
    var build_cmd: String?
    var test_cmd: String?
}

struct AtomicParamSpecModel: Codable, Equatable, Hashable {
    var name: String
    var description: String
    var required: Bool
    var default_value: String?
}

struct AtomicCommandModel: Codable, Equatable, Identifiable {
    let id: String
    let name: String
    let description: String
    let risk_level: String
    let command_template: String
    let params: [AtomicParamSpecModel]?
    let target_tags: [String]?
}

struct InferredParamSpecModel: Codable, Equatable, Hashable {
    var name: String
    var description: String
    var required: Bool
    var default_value: String?
    var sample_values: [String]?

    func toAtomicParamSpec() -> AtomicParamSpecModel {
        AtomicParamSpecModel(
            name: name,
            description: description,
            required: required,
            default_value: default_value
        )
    }
}

enum AiCommandPurposeFormatter {
    static func isBoilerplate(_ desc: String?) -> Bool {
        let trimmed = (desc ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty
            || trimmed.hasPrefix("自动沉淀")
            || trimmed.hasPrefix("固化自 ")
            || trimmed.hasPrefix("收藏自 ")
            || trimmed.hasPrefix("自动收藏自 ")
            || trimmed == "AI 收藏的常用命令"
    }

    static func resolve(command: String, explicit: String? = nil) -> String {
        if let exp = explicit?.trimmingCharacters(in: .whitespacesAndNewlines),
           !exp.isEmpty,
           !isBoilerplate(exp)
        {
            return exp
        }
        let lower = command.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if lower.contains("nvidia-smi") { return "检查 NVIDIA GPU 负载、温度与显存" }
        if lower.contains("docker compose up") { return "启动/更新 Docker Compose 服务" }
        if lower.contains("docker compose restart") { return "重启 Docker Compose 服务" }
        if lower.contains("docker compose logs") { return "查看 Docker Compose 服务日志" }
        if lower.contains("docker ps") { return "查看 Docker 容器运行状态" }
        if lower.contains("docker logs") { return "查看 Docker 容器日志" }
        if lower.contains("systemctl restart") { return "重启 systemd 服务" }
        if lower.contains("systemctl status") { return "查看 systemd 服务状态" }
        if lower.contains("journalctl") { return "查看系统服务日志" }
        if lower.contains("cargo test") { return "运行 Rust 单元测试" }
        if lower.contains("cargo build") { return "编译 Rust 项目" }
        if lower.contains("dotnet test") { return "编译并运行 .NET 测试" }
        if lower.contains("dotnet build") { return "编译 .NET 项目" }
        if lower.contains("swift test") { return "编译并运行 Swift 测试" }
        if lower.contains("swift build") { return "编译 Swift 项目" }
        if lower.contains("df ") && lower.contains("free ") { return "检查磁盘空间与内存使用" }
        if lower.hasPrefix("df ") || lower == "df" { return "检查磁盘空间使用率" }
        if lower.hasPrefix("free ") || lower == "free" { return "检查系统内存占用" }
        if lower.contains("git status") { return "查看 Git 工作区状态" }
        if lower.contains("git diff") { return "查看 Git 代码变更差异" }
        if lower.contains("git log") { return "查看 Git 提交历史" }
        let firstTok = command.split(whereSeparator: { $0.isWhitespace }).first.map(String.init) ?? "command"
        return "执行远程命令（\(firstTok)）"
    }
}

struct CommandSuggestionModel: Codable, Equatable, Identifiable {
    let id: String
    let skeleton_hash: String
    let suggested_name: String
    let description: String?
    let host_id: String?
    let host_name: String?
    let os_family: String
    let workspace: String?
    let skeleton_template: String
    let inferred_params: [InferredParamSpecModel]
    let inferred_risk: String
    let success_count: UInt32
    let prevented_retries: UInt32
    let shell_friction_bonus: UInt32?
    let friction_score: UInt32
    let sample_commands: [String]
    let last_seen_at: String
    let status: String
    let accepted_command_id: String?
}

struct CommandSuggestionAcceptResultModel: Codable, Equatable {
    let suggestion: CommandSuggestionModel
    let command: AtomicCommandModel
}

struct CreateAtomicCommandPayloadModel: Codable, Equatable {
    let name: String
    let description: String
    let risk_level: String
    let command_template: String
    let params: [AtomicParamSpecModel]?
    let target_tags: [String]?
}

struct CommandSuggestionExportResultModel: Codable, Equatable {
    let suggestion_id: String
    let shell: String
    let filename: String
    let script_content: String
    let atomic_command: CreateAtomicCommandPayloadModel
}

struct PlaybookStepModel: Codable, Equatable, Hashable {
    let command_id: String
    let stop_on_error: Bool?
}

struct PlaybookModel: Codable, Equatable, Identifiable {
    let id: String
    let name: String
    let description: String
    let steps: [PlaybookStepModel]
    let target_tags: [String]?
}

struct PolicyRuleModel: Codable, Equatable, Identifiable {
    let id: String
    let pattern: String
    let risk_level: String
    let reason: String?
}

struct PortForwardRuleModel: Codable, Equatable, Identifiable {
    let id: String
    let host_id: String
    let host_name: String
    let kind: String
    let label: String
    let bind_address: String
    let local_port: UInt16
    let remote_host: String
    let remote_port: UInt16
    let target_host_id: String?
    let auto_start: Bool
    let created_at: String

    var kindFlag: String {
        switch kind {
        case "remote": return "-R"
        case "dynamic_socks5": return "-D"
        default: return "-L"
        }
    }

    var kindLabel: String {
        switch kind {
        case "remote": return "远程暴露 (-R)"
        case "dynamic_socks5": return "SOCKS5 (-D)"
        default: return "本地映射 (-L)"
        }
    }

    var routeDescription: String {
        switch kind {
        case "dynamic_socks5":
            return "SOCKS5 \(bind_address):\(local_port) → \(host_name)"
        case "remote":
            return "\(host_name):\(remote_port) ← \(remote_host):\(local_port)"
        default:
            return "\(bind_address):\(local_port) → \(host_name) (\(remote_host):\(remote_port))"
        }
    }
}

struct PortForwardRuleStatusModel: Codable, Equatable, Identifiable {
    let rule: PortForwardRuleModel
    let active: Bool
    let active_connections: UInt64
    let access_url: String
    let last_error: String?

    var id: String { rule.id }
}

struct HostProfile: Codable, Equatable, Hashable {
    var purpose: String?
    var architecture: String?
    var hardware: String?
    var os_hint: String?
    var work_dir: String?
    var key_services: [String]
    var notes: String?
    var cautions: [String]
    var workspaces: [WorkspaceProfile]
    var dossier_updated_at: String?
    var dossier_updated_by: String?
    var human_locked_fields: [String]

    init(
        purpose: String? = nil,
        architecture: String? = nil,
        hardware: String? = nil,
        os_hint: String? = nil,
        work_dir: String? = nil,
        key_services: [String] = [],
        notes: String? = nil,
        cautions: [String] = [],
        workspaces: [WorkspaceProfile] = [],
        dossier_updated_at: String? = nil,
        dossier_updated_by: String? = nil,
        human_locked_fields: [String] = []
    ) {
        self.purpose = purpose
        self.architecture = architecture
        self.hardware = hardware
        self.os_hint = os_hint
        self.work_dir = work_dir
        self.key_services = key_services
        self.notes = notes
        self.cautions = cautions
        self.workspaces = workspaces
        self.dossier_updated_at = dossier_updated_at
        self.dossier_updated_by = dossier_updated_by
        self.human_locked_fields = human_locked_fields
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        purpose = try c.decodeIfPresent(String.self, forKey: .purpose)
        architecture = try c.decodeIfPresent(String.self, forKey: .architecture)
        hardware = try c.decodeIfPresent(String.self, forKey: .hardware)
        os_hint = try c.decodeIfPresent(String.self, forKey: .os_hint)
        work_dir = try c.decodeIfPresent(String.self, forKey: .work_dir)
        key_services = try c.decodeIfPresent([String].self, forKey: .key_services) ?? []
        notes = try c.decodeIfPresent(String.self, forKey: .notes)
        cautions = try c.decodeIfPresent([String].self, forKey: .cautions) ?? []
        workspaces = try c.decodeIfPresent([WorkspaceProfile].self, forKey: .workspaces) ?? []
        dossier_updated_at = try c.decodeIfPresent(String.self, forKey: .dossier_updated_at)
        dossier_updated_by = try c.decodeIfPresent(String.self, forKey: .dossier_updated_by)
        human_locked_fields = try c.decodeIfPresent([String].self, forKey: .human_locked_fields) ?? []
    }
}

struct Endpoint: Codable, Identifiable, Equatable, Hashable {
    let id: String
    var label: String
    var address: String
    var port: UInt16
    var priority: UInt16
    var locked: Bool
}

struct AuthRef: Codable, Equatable, Hashable {
    var type: String
    var secret_id: String?
    var path: String?

    var displayLabel: String {
        switch type {
        case "vault_secret": return "密钥库托管"
        case "external_key_file": return "本地私钥"
        default: return "自动匹配"
        }
    }
}

struct ProbePolicy: Codable, Equatable, Hashable {
    var mode: String
    var interval_secs: UInt64
    var collect_docker: Bool
    var collect_gpu: Bool
}

struct SystemInfo: Codable, Equatable {
    let os_name: String?
    let kernel: String?
    let arch: String?
    let cpu_model: String?
    let cpu_cores: UInt32?
    let memory_spec: String?
    let board_model: String?
    let uptime_secs: UInt64?
}

struct HostSnapshot: Codable, Equatable {
    let host_id: String
    let reachable: Bool
    let active_endpoint: EndpointHit?
    let system_info: SystemInfo?
    let cpu_percent: Double?
    let memory: UsageBytes?
    let disks: [DiskUsage]
    let gpus: [GpuUsage]
    let network: NetworkThroughput?
    let containers: [ContainerSummary]
    let docker_error: String?
    let error: String?
    let auth_guidance: AuthFailureGuidance?
    let auto_bound_label: String?
    let sampled_at: String
}

struct AuthFailureGuidance: Codable, Equatable {
    let tried_sources: [String]
    let vault_locked: Bool
    let vault_key_count: Int
    let local_key_count: Int
    let system_agent_available: Bool
    let one_password_agent_available: Bool
    let one_password_key_matched: Bool
    let remote_allows_password: Bool
    let recommended_action: String
    let summary: String
}

struct AutoAuthResult: Codable, Equatable {
    let host_id: String
    let host_name: String
    let authenticated: Bool
    let matched_source: String?
    let matched_label: String?
    let bound_auth: AuthRef?
    let enrolled_secret_id: String?
    let enrolled_secret_name: String?
    let host_fingerprint: String?
    let guidance: AuthFailureGuidance?
    let error: String?
}

struct ConnectWithPasswordResult: Codable, Equatable {
    let host_id: String
    let host_name: String
    let save_mode: String
    let secret_id: String
    let secret_name: String
    let public_key: String?
    let host_fingerprint: String
    let verified: Bool
}

struct AuthGuideContext: Identifiable, Equatable {
    var id: String { host.id }
    let host: Host
    var guidance: AuthFailureGuidance
}

struct EndpointHit: Codable, Equatable {
    let endpoint_id: String
    let label: String
    let address: String
    let port: UInt16
    let rtt_ms: UInt32
}

struct UsageBytes: Codable, Equatable {
    let used_bytes: UInt64
    let total_bytes: UInt64
}

struct DiskUsage: Codable, Equatable, Identifiable {
    var id: String { mount_point }
    let mount_point: String
    let used_bytes: UInt64
    let total_bytes: UInt64
}

struct GpuUsage: Codable, Equatable, Identifiable {
    var id: String { name }
    let name: String
    let utilization_percent: Double?
    let memory_used_mb: UInt64?
    let memory_total_mb: UInt64?
    let temperature_celsius: Double?
}

struct NetworkThroughput: Codable, Equatable {
    let rx_bytes_per_sec: Double?
    let tx_bytes_per_sec: Double?
    let rx_bytes_total: UInt64
    let tx_bytes_total: UInt64
}

func formatNetworkSpeed(_ bytesPerSec: Double?) -> String {
    guard let bps = bytesPerSec, bps >= 0 else { return "—" }
    if bps >= 1024 * 1024 * 1024 {
        return String(format: "%.1f GB/s", bps / (1024 * 1024 * 1024))
    }
    if bps >= 1024 * 1024 {
        return String(format: "%.1f MB/s", bps / (1024 * 1024))
    }
    if bps >= 1024 {
        return String(format: "%.1f KB/s", bps / 1024)
    }
    return String(format: "%.0f B/s", bps)
}

struct ContainerSummary: Codable, Equatable, Identifiable {
    let id: String
    let name: String
    let image: String
    let state: String
    let status: String
    let ports: String?
    let cpu_percent: Double?
    let memory_used_bytes: UInt64?
    let memory_limit_bytes: UInt64?
    let memory_percent: Double?
    let net_io: String?
    let block_io: String?
}

struct ContainerMount: Codable, Equatable, Identifiable {
    let mount_type: String
    let source: String
    let destination: String
    let read_write: Bool
    var id: String { "\(mount_type):\(source)->\(destination)" }
}

struct ContainerPortBinding: Codable, Equatable, Identifiable {
    let host_ip: String
    let host_port: UInt16
    let container_port: String
    var id: String { "\(host_ip):\(host_port)->\(container_port)" }

    var isLocalOnly: Bool {
        host_ip == "127.0.0.1" || host_ip == "::1" || host_ip == "localhost"
    }
}

struct ContainerNetworkEndpoint: Codable, Equatable, Identifiable {
    let network: String
    let ip_address: String
    let gateway: String?
    var id: String { "\(network):\(ip_address)" }
}

struct ContainerInspectInfo: Codable, Equatable {
    let container_id: String
    let full_id: String?
    let image: String?
    let working_dir: String?
    let command: String?
    let compose_project: String?
    let compose_dir: String?
    let size_display: String?
    let restart_policy: String?
    let started_at: String?
    let networks: [String]
    let network_endpoints: [ContainerNetworkEndpoint]
    let mounts: [ContainerMount]
    let port_bindings: [ContainerPortBinding]
    let gpu_memory_mb: UInt64?
}

struct DockerActionResult: Codable, Equatable {
    let ok: Bool
    let action: String
    let container_id: String
}

struct EndpointProbeResult: Codable, Equatable, Identifiable {
    var id: String { endpoint_id }
    let endpoint_id: String
    let label: String
    let address: String
    let port: UInt16
    let priority: UInt16
    let locked: Bool
    let reachable: Bool
    let rtt_ms: UInt32?
    let ssh_banner: String?
    let error: String?
}

struct EndpointSelection: Codable, Equatable {
    let host_id: String
    let host_name: String
    let selected: EndpointProbeResult?
    let candidates: [EndpointProbeResult]
}

struct VaultStatus: Codable, Equatable {
    let initialized: Bool
    let unlocked: Bool
    let secret_count: Int
    let vault_path: String
}

struct VaultSecretMeta: Codable, Identifiable, Equatable {
    let id: String
    let name: String
    let kind: String
    let public_key: String?
    let created_at: String
    let updated_at: String
    let expires_at: String?
}

struct VaultSecretPayload: Codable, Equatable {
    let kind: String
    let password: String?
    let private_key_pem: String?
    let passphrase: String?
    let public_key: String?
}

struct RevealedVaultSecret: Codable, Equatable {
    let meta: VaultSecretMeta
    let payload: VaultSecretPayload
}

enum HostsDisplayMode: String, CaseIterable, Identifiable {
    case card
    case list

    var id: String { rawValue }
}

enum SidebarSection: String, CaseIterable, Identifiable {
    case status
    case containers
    case snippets
    case ai
    case keys
    case settings

    var id: String { rawValue }

    var title: String {
        switch self {
        case .status: return "主机"
        case .containers: return "容器"
        case .snippets: return "命令片段"
        case .ai: return "AI 协同"
        case .keys: return "密钥"
        case .settings: return "设置"
        }
    }

    var symbol: String {
        switch self {
        case .status: return "server.rack"
        case .containers: return "square.stack.3d.up"
        case .snippets: return "chevron.left.forwardslash.chevron.right"
        case .ai: return "bolt.circle"
        case .keys: return "key"
        case .settings: return "gearshape"
        }
    }

    static var primaryItems: [SidebarSection] {
        [.status, .containers, .snippets, .ai]
    }

    static var footerItems: [SidebarSection] {
        [.keys, .settings]
    }
}

struct DaemonStatus: Codable, Equatable {
    let version: String
    let protocol_version: String
    let pid: UInt32
    let started_at: String
    let data_dir: String
    let socket_path: String
    let host_count: Int
    let vault_initialized: Bool
    let vault_unlocked: Bool
    let capabilities: [String]?
    let binary_path: String?
    let active_async_jobs: Int?
    let active_transfers: Int?
    let active_exec_calls: Int?

    func supports(_ capability: String) -> Bool {
        capabilities?.contains(capability) ?? false
    }

    var hasActiveBackgroundWork: Bool {
        (active_async_jobs ?? 0) > 0
            || (active_transfers ?? 0) > 0
            || (active_exec_calls ?? 0) > 0
    }
}

struct ImportSshConfigResult: Codable {
    let source_path: String
    let imported: Int
    let skipped: Int
    let host_names: [String]
}

struct LaunchTerminalResult: Codable {
    let launched: Bool
    let terminal_used: String
    let host_name: String
    let endpoint_label: String
    let endpoint_address: String
    let rtt_ms: UInt32
}

struct ConnectPlan: Codable {
    let host_id: String
    let host_name: String
    let username: String
    let endpoint: EndpointProbeResult
    let host_key_alias: String
    let agent_socket: String?
    let askpass_token: String?
    let identity_file: String?
    let proxy_jump: String?
    let ssh_args: [String]
    let tmux_session: String?
}

struct EnrollKeyResult: Codable {
    let host_id: String
    let host_name: String
    let secret_id: String
    let secret_name: String
    let public_key: String
    let host_fingerprint: String
    let verified: Bool
}

struct NetworkPolicyModel: Codable, Equatable {
    var probe_timeout_ms: UInt64
    var connect_timeout_secs: UInt64
    var keepalive_interval_secs: UInt64
    var keepalive_count_max: UInt32
    var persistent_terminal_tmux: Bool
    var tmux_idle_ttl_mins: UInt64

    static let `default` = NetworkPolicyModel(
        probe_timeout_ms: 1200,
        connect_timeout_secs: 10,
        keepalive_interval_secs: 20,
        keepalive_count_max: 3,
        persistent_terminal_tmux: false,
        tmux_idle_ttl_mins: 480
    )

    init(
        probe_timeout_ms: UInt64,
        connect_timeout_secs: UInt64,
        keepalive_interval_secs: UInt64,
        keepalive_count_max: UInt32,
        persistent_terminal_tmux: Bool = false,
        tmux_idle_ttl_mins: UInt64 = 480
    ) {
        self.probe_timeout_ms = probe_timeout_ms
        self.connect_timeout_secs = connect_timeout_secs
        self.keepalive_interval_secs = keepalive_interval_secs
        self.keepalive_count_max = keepalive_count_max
        self.persistent_terminal_tmux = persistent_terminal_tmux
        self.tmux_idle_ttl_mins = tmux_idle_ttl_mins
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        probe_timeout_ms = try c.decodeIfPresent(UInt64.self, forKey: .probe_timeout_ms) ?? 1200
        connect_timeout_secs = try c.decodeIfPresent(UInt64.self, forKey: .connect_timeout_secs) ?? 10
        keepalive_interval_secs = try c.decodeIfPresent(UInt64.self, forKey: .keepalive_interval_secs) ?? 20
        keepalive_count_max = try c.decodeIfPresent(UInt32.self, forKey: .keepalive_count_max) ?? 3
        persistent_terminal_tmux = try c.decodeIfPresent(Bool.self, forKey: .persistent_terminal_tmux) ?? false
        tmux_idle_ttl_mins = try c.decodeIfPresent(UInt64.self, forKey: .tmux_idle_ttl_mins) ?? 480
    }
}

struct VaultBackupExportResult: Codable {
    let envelope_json: String
    let secret_count: Int
    let host_count: Int
}

struct VaultBackupImportResult: Codable {
    let imported_secrets: Int
    let skipped_secrets: Int
    let imported_hosts: Int
    let skipped_hosts: Int
}

struct SimpleOkResult: Codable {
    let ok: Bool
}

struct ApprovalContextStepModel: Codable, Identifiable, Equatable, Sendable {
    let action: String
    let summary: String
    let host: String?
    let timestamp: String

    var id: String { "\(timestamp)|\(action)|\(summary)" }

    var shortTimeLabel: String {
        if let tIdx = timestamp.firstIndex(of: "T") {
            let afterT = timestamp[timestamp.index(after: tIdx)...]
            if afterT.count >= 8 {
                return String(afterT.prefix(8))
            }
        }
        return String(timestamp.prefix(8))
    }

    var actionBadgeLabel: String {
        switch action {
        case "remote.cp": return "传输"
        case "remote.sync": return "同步"
        case "fs_write": return "写入"
        case "fs_patch": return "修改"
        case "fs_read": return "读取"
        case "exec", "exec_start": return "执行"
        default: return action
        }
    }
}

struct AiApprovalRecord: Codable, Identifiable, Equatable {
    let id: String
    let host_name: String
    let command: String
    let risk: String
    let reason: String
    let host_cautions: [String]
    let source: String?
    let task: String?
    let session_id: String?
    let agent_kind: String?
    let session_label: String?
    let caller_project: String?
    let recent_context: [ApprovalContextStepModel]
    let state: String
    let created_at: String

    enum CodingKeys: String, CodingKey {
        case id, host_name, command, risk, reason, host_cautions, source, task
        case session_id, agent_kind, session_label, caller_project, recent_context
        case state, created_at
    }

    init(
        id: String,
        host_name: String,
        command: String,
        risk: String,
        reason: String,
        host_cautions: [String] = [],
        source: String? = nil,
        task: String? = nil,
        session_id: String? = nil,
        agent_kind: String? = nil,
        session_label: String? = nil,
        caller_project: String? = nil,
        recent_context: [ApprovalContextStepModel] = [],
        state: String,
        created_at: String
    ) {
        self.id = id
        self.host_name = host_name
        self.command = command
        self.risk = risk
        self.reason = reason
        self.host_cautions = host_cautions
        self.source = source
        self.task = task
        self.session_id = session_id
        self.agent_kind = agent_kind
        self.session_label = session_label
        self.caller_project = caller_project
        self.recent_context = recent_context
        self.state = state
        self.created_at = created_at
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        host_name = try c.decode(String.self, forKey: .host_name)
        command = try c.decode(String.self, forKey: .command)
        risk = try c.decode(String.self, forKey: .risk)
        reason = try c.decode(String.self, forKey: .reason)
        // Rust omits `host_cautions` via `skip_serializing_if = "Vec::is_empty"` when empty!
        host_cautions = try c.decodeIfPresent([String].self, forKey: .host_cautions) ?? []
        source = try c.decodeIfPresent(String.self, forKey: .source)
        task = try c.decodeIfPresent(String.self, forKey: .task)
        session_id = try c.decodeIfPresent(String.self, forKey: .session_id)
        agent_kind = try c.decodeIfPresent(String.self, forKey: .agent_kind)
        session_label = try c.decodeIfPresent(String.self, forKey: .session_label)
        caller_project = try c.decodeIfPresent(String.self, forKey: .caller_project)
        recent_context = try c.decodeIfPresent([ApprovalContextStepModel].self, forKey: .recent_context) ?? []
        state = try c.decode(String.self, forKey: .state)
        created_at = try c.decode(String.self, forKey: .created_at)
    }

    var isHighRisk: Bool {
        risk == "high_risk"
    }

    var riskBadgeTitle: String {
        switch risk {
        case "high_risk": return "L3 高危拦截"
        case "controlled": return "L2 受控操作"
        default: return "L1 只读"
        }
    }

    var sourceDisplayName: String {
        guard let raw = source?.trimmingCharacters(in: .whitespacesAndNewlines), !raw.isEmpty else {
            return "AI Agent"
        }
        switch raw.lowercased() {
        case "mcp": return "MCP Agent"
        case "cli-ai": return "Portico CLI"
        default: return raw
        }
    }
}

enum AiApprovalModeModel: String, Codable, CaseIterable, Identifiable {
    case guardHighRisk = "guard_high_risk"
    case delegateToAgent = "delegate_to_agent"
    case strict = "strict"

    var id: String { rawValue }

    var title: String {
        switch self {
        case .guardHighRisk: return "仅兜底 L3 高危（推荐）"
        case .delegateToAgent: return "完全交由 Agent"
        case .strict: return "Portico 严格托管"
        }
    }

    var subtitle: String {
        switch self {
        case .guardHighRisk:
            return "L1/L2 交由 Codex / Claude 自身权限管理，Portico 仅拦截 rm / sudo / reboot / 实车控制等高危操作"
        case .delegateToAgent:
            return "纯桥接模式：所有审核均交由调用方 Agent 自身权限控制，Portico 不二次弹窗"
        case .strict:
            return "L2 受控变更与 L3 高危操作均需 Portico 桌面弹窗确认（适合生产机与共享真机）"
        }
    }
}

struct AiApprovalPolicyConfigModel: Codable, Equatable {
    let mode: AiApprovalModeModel
}

enum AiAgentIdentity {
    static func normalize(_ raw: String) -> String {
        let lower = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if lower.isEmpty { return "mcp" }
        if lower.contains("antigravity") || lower == "agy" || lower.hasPrefix("agy-") { return "antigravity" }
        if lower.contains("codex") { return "codex" }
        if lower.contains("claude") { return "claude-code" }
        if lower.contains("cursor") { return "cursor" }
        if lower.contains("gemini") { return "gemini-cli" }
        if lower.contains("windsurf") || lower.contains("codeium") { return "windsurf" }
        if lower.contains("opencode") { return "opencode" }
        if lower.contains("cline") || lower.contains("roo") { return "cline" }
        if lower == "zed" || lower.hasPrefix("zed-") || lower.contains("zed-editor") { return "zed" }
        if lower == "cli" || lower == "cli-ai" || lower == "pssh" || lower == "portico" { return "cli" }
        if lower == "mcp" || lower == "mcp-client" || lower == "ai client" { return "mcp" }
        if lower.contains("macos") || lower.contains("windows") || lower.contains("linux-gtk") { return "portico-app" }
        return lower
    }

    static func displayName(kind: String, fallback: String) -> String {
        switch kind {
        case "antigravity": return "Antigravity"
        case "codex": return "Codex"
        case "claude-code": return "Claude Code"
        case "cursor": return "Cursor"
        case "gemini-cli": return "Gemini CLI"
        case "windsurf": return "Windsurf"
        case "opencode": return "OpenCode"
        case "cline": return "Cline"
        case "zed": return "Zed"
        case "portico-app": return "Portico App"
        case "cli": return "CLI"
        case "mcp":
            let cleaned = fallback.trimmingCharacters(in: .whitespacesAndNewlines)
            return (cleaned.isEmpty || cleaned.lowercased() == "mcp") ? "MCP" : cleaned
        default:
            let cleaned = fallback.trimmingCharacters(in: .whitespacesAndNewlines)
            return cleaned.isEmpty ? kind : cleaned
        }
    }

    static func shortSessionTag(sessionLabel: String?, sessionId: String?) -> String? {
        if let lbl = sessionLabel?.trimmingCharacters(in: .whitespacesAndNewlines), !lbl.isEmpty {
            return lbl
        }
        if let sid = sessionId?.trimmingCharacters(in: .whitespacesAndNewlines), !sid.isEmpty {
            let core = sid.hasPrefix("ai_") ? String(sid.dropFirst(3)) : sid
            let prefix = String(core.prefix(6))
            return prefix.isEmpty ? nil : "#\(prefix)"
        }
        return nil
    }
}

struct AiClientSessionModel: Codable, Identifiable, Equatable {
    let session_id: String
    let client_name: String
    let client_version: String?
    let agent_kind: String?
    let session_label: String?
    let cwd: String?
    let transport: String
    let pid: UInt32?
    let connected_at: String
    let last_seen_at: String
    let last_host: String?
    let call_count: UInt64

    init(
        session_id: String,
        client_name: String,
        client_version: String? = nil,
        agent_kind: String? = nil,
        session_label: String? = nil,
        cwd: String? = nil,
        transport: String,
        pid: UInt32? = nil,
        connected_at: String,
        last_seen_at: String,
        last_host: String? = nil,
        call_count: UInt64
    ) {
        self.session_id = session_id
        self.client_name = client_name
        self.client_version = client_version
        self.agent_kind = agent_kind
        self.session_label = session_label
        self.cwd = cwd
        self.transport = transport
        self.pid = pid
        self.connected_at = connected_at
        self.last_seen_at = last_seen_at
        self.last_host = last_host
        self.call_count = call_count
    }

    var id: String { session_id }

    var resolvedAgentKind: String {
        if let k = agent_kind?.trimmingCharacters(in: .whitespacesAndNewlines), !k.isEmpty {
            return AiAgentIdentity.normalize(k)
        }
        return AiAgentIdentity.normalize(client_name)
    }

    var agentDisplayName: String {
        AiAgentIdentity.displayName(kind: resolvedAgentKind, fallback: client_name)
    }

    var resolvedSessionTag: String? {
        AiAgentIdentity.shortSessionTag(sessionLabel: session_label, sessionId: session_id)
    }
}

struct AiActivityEntryModel: Codable, Identifiable, Equatable {
    let id: String
    let timestamp: String
    let session_id: String?
    let source: String
    let agent_kind: String?
    let session_label: String?
    let task: String?
    let host: String?
    let action: String
    let command: String
    let risk: String
    let status: String
    let duration_ms: UInt64
    let result_summary: String
    let result_preview: [String]?
    let output_ref: String?

    init(
        id: String,
        timestamp: String,
        session_id: String? = nil,
        source: String,
        agent_kind: String? = nil,
        session_label: String? = nil,
        task: String? = nil,
        host: String? = nil,
        action: String,
        command: String,
        risk: String,
        status: String,
        duration_ms: UInt64,
        result_summary: String,
        result_preview: [String]? = nil,
        output_ref: String? = nil
    ) {
        self.id = id
        self.timestamp = timestamp
        self.session_id = session_id
        self.source = source
        self.agent_kind = agent_kind
        self.session_label = session_label
        self.task = task
        self.host = host
        self.action = action
        self.command = command
        self.risk = risk
        self.status = status
        self.duration_ms = duration_ms
        self.result_summary = result_summary
        self.result_preview = result_preview
        self.output_ref = output_ref
    }

    var previewLines: [String] { result_preview ?? [] }

    var resolvedAgentKind: String {
        if let k = agent_kind?.trimmingCharacters(in: .whitespacesAndNewlines), !k.isEmpty {
            return AiAgentIdentity.normalize(k)
        }
        return AiAgentIdentity.normalize(source)
    }

    var agentDisplayName: String {
        AiAgentIdentity.displayName(kind: resolvedAgentKind, fallback: source)
    }

    var resolvedSessionTag: String? {
        AiAgentIdentity.shortSessionTag(sessionLabel: session_label, sessionId: session_id)
    }

    var sessionGroupKey: String {
        if let sid = session_id?.trimmingCharacters(in: .whitespacesAndNewlines), !sid.isEmpty {
            return "sess:\(sid)"
        }
        if let lbl = session_label?.trimmingCharacters(in: .whitespacesAndNewlines), !lbl.isEmpty {
            return "agent:\(resolvedAgentKind):\(lbl)"
        }
        return "agent:\(resolvedAgentKind)"
    }

    var cleanTask: String? {
        let trimmed = task?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return trimmed.isEmpty ? nil : trimmed
    }

    var isHighRisk: Bool { risk == "high_risk" }
    var isControlled: Bool { risk == "controlled" }

    var riskLabel: String {
        switch risk {
        case "high_risk": return "L3 高危"
        case "controlled": return "L2 受控"
        default: return "L1 只读"
        }
    }

    var statusLabel: String {
        switch status {
        case "ok": return "成功"
        case "running": return "运行中"
        case "pending_approval": return "待审批"
        case "handed_over": return "终端接管"
        case "rejected": return "已拒绝"
        default: return "失败"
        }
    }

    var actionDisplayLabel: String {
        switch action.lowercased() {
        case "exec", "exec.run", "ai.exec": return "远程命令"
        case "exec_start", "exec.start", "ai.exec_start": return "异步任务"
        case "exec_poll", "exec.poll", "ai.exec_poll": return "拉取日志"
        case "exec_cancel", "exec.cancel", "ai.exec_cancel": return "取消任务"
        case "read_output", "exec.read_output", "ai.read_output": return "读取输出"
        case "overview", "fleet.overview", "ai.overview": return "主机概览"
        case "inspect", "host.inspect", "ai.inspect": return "主机巡检"
        case "service", "host.service", "ai.service": return "服务排查"
        case "services", "remote.services", "ai.services": return "服务列表"
        case "run_atomic", "cmd.run", "ai.run_atomic": return "原子指令"
        case "fs_list", "remote.fs_list", "ai.fs_list": return "列出目录"
        case "fs_read", "remote.fs_read", "ai.fs_read": return "读取文件"
        case "fs_search", "remote.fs_search", "ai.fs_search": return "搜索代码"
        case "fs_patch", "remote.fs_patch", "ai.fs_patch": return "修改文件"
        case "fs_write", "remote.fs_write", "ai.fs_write": return "写入文件"
        case "fs_undo", "remote.fs_undo", "ai.fs_undo": return "撤销修改"
        case "repo_status", "remote.repo_status", "ai.repo_status": return "仓库状态"
        case "tunnel_open", "tunnel.open", "ai.tunnel_open": return "开启隧道"
        case "tunnel_list", "tunnel.list", "ai.tunnel_list": return "隧道列表"
        case "tunnel_close", "tunnel.close", "ai.tunnel_close": return "关闭隧道"
        case "cp", "remote.cp": return "传输文件"
        case "sync", "remote.sync": return "同步目录"
        default: return action
        }
    }
}

struct AiActivitySnapshotModel: Codable, Equatable {
    let active_sessions: [AiClientSessionModel]
    let recent_events: [AiActivityEntryModel]
    let total_calls: UInt64

    static let empty = AiActivitySnapshotModel(active_sessions: [], recent_events: [], total_calls: 0)
}

struct DetectedAgentModel: Codable, Identifiable, Equatable {
    let id: String
    let display_name: String
    let detected: Bool
    let base_dir: String
    let skill_path: String
    let skill_installed: Bool
    let mcp_config_path: String?
    let mcp_installed: Bool
}

struct AgentInstallItemModel: Codable, Equatable {
    let agent_id: String
    let display_name: String
    let skill_updated: Bool
    let mcp_updated: Bool
    let note: String?
}

struct AgentInstallReportModel: Codable, Equatable {
    let action: String
    let portico_bin: String
    let results: [AgentInstallItemModel]
}

enum AiApprovalBiometricPolicy: String, CaseIterable, Identifiable {
    case off = "off"
    case highRiskOnly = "high_risk_only"
    case all = "all"

    var id: String { rawValue }

    var title: String {
        switch self {
        case .off: return "一键点击批准（默认）"
        case .highRiskOnly: return "仅 L3 高危需指纹"
        case .all: return "全部审批需指纹"
        }
    }

    func requiresBiometric(forRisk risk: String) -> Bool {
        switch self {
        case .all: return true
        case .highRiskOnly: return risk == "high_risk"
        case .off: return false
        }
    }
}

struct ListeningPortModel: Codable, Identifiable, Equatable, Hashable {
    let port: UInt16
    let bind_address: String
    let local_only: Bool
    let process_name: String?
    let pid: UInt32?
    let container_name: String?
    let service_hint: String?

    var id: UInt16 { port }

    var isSystemPort: Bool {
        if port == 22 || port == 53 || port == 631 || port == 5353 {
            return true
        }
        if let proc = process_name?.lowercased() {
            if ["sshd", "systemd-resolve", "cupsd", "rpcbind", "dnsmasq", "rapportd", "controlce"].contains(proc) {
                return true
            }
        }
        return false
    }

    var primaryLabel: String {
        if let c = container_name, !c.isEmpty { return c }
        if let proc = process_name, !proc.isEmpty, proc != "docker-proxy", proc != "com.docke" {
            return proc
        }
        if let hint = service_hint, !hint.isEmpty { return hint }
        if let proc = process_name, !proc.isEmpty { return proc }
        return "TCP 服务"
    }

    var secondaryDetail: String? {
        var parts: [String] = []
        if let c = container_name, !c.isEmpty {
            parts.append("Docker 容器")
            if let p = process_name, !p.isEmpty, p != "docker-proxy", p != "com.docke" {
                parts.append(p)
            }
        } else if let hint = service_hint, !hint.isEmpty, hint != primaryLabel {
            parts.append(hint)
        }
        if let pid {
            parts.append("PID \(pid)")
        }
        return parts.isEmpty ? nil : parts.joined(separator: " · ")
    }
}

enum TerminalPreference: String, CaseIterable, Identifiable {
    case auto = "auto"
    case systemDefault = "system_default"
    case ghostty = "ghostty"
    case iterm2 = "i_term2"
    case kitty = "kitty"

    var id: String { rawValue }

    var title: String {
        switch self {
        case .auto: return "Auto"
        case .systemDefault: return "Terminal.app"
        case .ghostty: return "Ghostty"
        case .iterm2: return "iTerm2"
        case .kitty: return "Kitty"
        }
    }
}

struct TelemetryConfigModel: Codable, Equatable {
    var verbose_logging: Bool
}

struct TelemetryLogEntryModel: Codable, Identifiable, Equatable {
    let ts: String
    let level: String
    let category: String
    let event: String
    let duration_ms: UInt64?
    let host: String?
    let source: String?
    let error_code: String?
    let detail: String?

    var id: String { "\(ts)-\(source ?? "")-\(category)-\(event)-\(detail ?? "")" }

    var isError: Bool { level.lowercased() == "error" }
    var isWarn: Bool { level.lowercased() == "warn" }
    var isClientSource: Bool {
        let s = (source ?? "").lowercased()
        return s == "macos-app" || s == "macos-gui" || s == "windows-app" || s == "client"
    }
}

struct DiagExportResultModel: Codable, Equatable {
    let output_path: String
    let days_included: Int
    let log_entries_included: Int
    let recent_errors_included: Int?
    let bytes_written: UInt64
    let files_included: Int?
    let format: String?

    init(
        output_path: String,
        days_included: Int,
        log_entries_included: Int,
        recent_errors_included: Int? = nil,
        bytes_written: UInt64,
        files_included: Int? = nil,
        format: String? = nil
    ) {
        self.output_path = output_path
        self.days_included = days_included
        self.log_entries_included = log_entries_included
        self.recent_errors_included = recent_errors_included
        self.bytes_written = bytes_written
        self.files_included = files_included
        self.format = format
    }
}

struct ApprovalHandoverResultModel: Codable, Equatable {
    let approval: AiApprovalRecord
    let launched: Bool
    let terminal_used: String
    let host_name: String
    let endpoint_label: String
    let endpoint_address: String
}

enum HostServicesViewFilter: String, CaseIterable, Identifiable {
    case active
    case autostart
    case starting
    case all

    var id: String { rawValue }

    var title: String {
        switch self {
        case .active: return "运行与启动"
        case .autostart: return "自启动列表"
        case .starting: return "启动中 / 异常"
        case .all: return "全部服务"
        }
    }
}

struct HostServiceEntryModel: Codable, Identifiable, Equatable {
    let name: String
    let description: String?
    let manager: String
    let scope: String
    let state: String
    let raw_state: String?
    let auto_start: Bool
    let auto_start_state: String
    let pid: UInt32?
    let command_or_path: String?
    let startup_duration_ms: UInt64?
    let is_system: Bool

    var id: String { "\(manager):\(scope):\(name)" }

    var formattedStartupDuration: String? {
        guard let ms = startup_duration_ms, ms > 0 else { return nil }
        if ms >= 60_000 {
            let mins = ms / 60_000
            let secs = Double(ms % 60_000) / 1000.0
            return String(format: "%dm%.1fs", mins, secs)
        }
        if ms >= 1000 {
            return String(format: "%.2fs", Double(ms) / 1000.0)
        }
        return "\(ms)ms"
    }

    var supportsLifecycleActions: Bool {
        ["systemd", "systemd_user", "brew", "launchd", "openwrt", "openrc", "sysv", "windows_service"].contains(manager)
    }

    var supportsReload: Bool {
        ["systemd", "systemd_user", "openwrt", "openrc", "sysv"].contains(manager)
    }

    var supportsResetFailed: Bool {
        manager == "systemd" || manager == "systemd_user"
    }

    var isStarting: Bool { state == "starting" }
    var isFailed: Bool { state == "failed" }
    var isRunning: Bool { state == "running" }
    var isStartingOrFailed: Bool { state == "starting" || state == "failed" }
    var isActiveOrStarting: Bool {
        state == "starting" || state == "running" || state == "stopping" || state == "failed"
    }
    var isAutoStartInactive: Bool {
        auto_start && (state == "stopped" || state == "failed")
    }

    var stateDisplayLabel: String {
        switch state {
        case "starting": return "正在启动"
        case "running": return "运行中"
        case "exited": return "已执行"
        case "stopping": return "停止中"
        case "failed": return "启动失败"
        case "stopped": return "已停止"
        default: return "未知"
        }
    }

    var autoStartDisplayLabel: String {
        switch auto_start_state {
        case "enabled": return "开机自启"
        case "enabled_runtime": return "临时自启"
        case "static": return "静态依赖"
        case "disabled": return "未自启"
        case "masked": return "已屏蔽"
        case "indirect": return "间接启动"
        case "manual": return "手动"
        default: return auto_start ? "开机自启" : "未知"
        }
    }

    var managerDisplayLabel: String {
        switch manager {
        case "systemd": return "systemd"
        case "systemd_user": return "systemd·用户"
        case "launchd": return scope == "system" ? "launchd·系统" : "launchd"
        case "brew": return "Homebrew"
        case "openwrt": return "OpenWrt"
        case "openrc": return "OpenRC"
        case "sysv": return "SysV"
        case "cron": return "cron @reboot"
        case "rc_local": return "rc.local"
        case "windows_service": return "Windows 服务"
        case "windows_startup": return scope == "system" ? "Win 公共启动" : "Win 用户启动"
        default: return manager
        }
    }

    var suggestedLogCommand: String? {
        let safe = name.replacingOccurrences(of: "'", with: "'\\''")
        switch manager {
        case "systemd":
            return "journalctl -u '\(safe)' -n 100 -f --no-pager || systemctl status '\(safe)' --no-pager"
        case "systemd_user":
            return "journalctl --user -u '\(safe)' -n 100 -f --no-pager || systemctl --user status '\(safe)' --no-pager"
        case "brew":
            return "brew services info '\(safe)'"
        case "launchd":
            return "launchctl list '\(safe)' 2>/dev/null || log show --last 15m --predicate 'process CONTAINS[c] \"\(safe)\"' --style compact | tail -n 80"
        case "windows_service":
            return "Get-Service -Name '\(name)' | Format-List *; Get-EventLog -LogName Application -Newest 30 | Where-Object { $_.Source -like '*\(name)*' }"
        default:
            return nil
        }
    }

    var suggestedErrorLogCommand: String? {
        let safe = name.replacingOccurrences(of: "'", with: "'\\''")
        switch manager {
        case "systemd":
            return "journalctl -u '\(safe)' -p warning..emerg -n 80 --no-pager"
        case "systemd_user":
            return "journalctl --user -u '\(safe)' -p warning..emerg -n 80 --no-pager"
        case "windows_service":
            return "Get-EventLog -LogName System,Application -EntryType Error,Warning -Newest 50 | Where-Object { $_.Source -like '*\(name)*' -or $_.Message -like '*\(name)*' }"
        default:
            return nil
        }
    }
}

enum HostServiceActionKind: String, Identifiable {
    case start
    case stop
    case restart
    case reload
    case enable
    case disable
    case resetFailed = "reset_failed"

    var id: String { rawValue }

    var title: String {
        switch self {
        case .start: return "启动"
        case .stop: return "停止"
        case .restart: return "重启"
        case .reload: return "重载配置"
        case .enable: return "启用自启"
        case .disable: return "禁用自启"
        case .resetFailed: return "重置失败"
        }
    }

    var requiresConfirm: Bool {
        switch self {
        case .stop, .restart, .disable: return true
        default: return false
        }
    }
}

struct ServiceInspectInfoModel: Codable, Equatable {
    let name: String
    let manager: String
    let scope: String
    let load_state: String?
    let active_state: String?
    let sub_state: String?
    let active_enter_timestamp: String?
    let exec_start: String?
    let working_dir: String?
    let unit_file_path: String?
    let main_pid: UInt32?
    let memory_bytes: UInt64?
    let tasks_current: UInt64?
    let exit_code: String?
    let startup_duration_ms: UInt64?
    let unit_file_content: String?
    let recent_errors: [String]
    let listening_ports: [UInt16]

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        name = try c.decode(String.self, forKey: .name)
        manager = try c.decode(String.self, forKey: .manager)
        scope = try c.decode(String.self, forKey: .scope)
        load_state = try c.decodeIfPresent(String.self, forKey: .load_state)
        active_state = try c.decodeIfPresent(String.self, forKey: .active_state)
        sub_state = try c.decodeIfPresent(String.self, forKey: .sub_state)
        active_enter_timestamp = try c.decodeIfPresent(String.self, forKey: .active_enter_timestamp)
        exec_start = try c.decodeIfPresent(String.self, forKey: .exec_start)
        working_dir = try c.decodeIfPresent(String.self, forKey: .working_dir)
        unit_file_path = try c.decodeIfPresent(String.self, forKey: .unit_file_path)
        main_pid = try c.decodeIfPresent(UInt32.self, forKey: .main_pid)
        memory_bytes = try c.decodeIfPresent(UInt64.self, forKey: .memory_bytes)
        tasks_current = try c.decodeIfPresent(UInt64.self, forKey: .tasks_current)
        exit_code = try c.decodeIfPresent(String.self, forKey: .exit_code)
        startup_duration_ms = try c.decodeIfPresent(UInt64.self, forKey: .startup_duration_ms)
        unit_file_content = try c.decodeIfPresent(String.self, forKey: .unit_file_content)
        recent_errors = try c.decodeIfPresent([String].self, forKey: .recent_errors) ?? []
        listening_ports = try c.decodeIfPresent([UInt16].self, forKey: .listening_ports) ?? []
    }
}

struct ServiceActionResultModel: Codable, Equatable {
    let ok: Bool
    let service: String
    let manager: String
    let action: String
    let requires_privilege: Bool
    let suggested_terminal_command: String?
    let message: String
}

struct HostServicesSummaryModel: Codable, Equatable {
    let total: Int
    let running: Int
    let starting: Int
    let failed: Int
    let stopped: Int
    let auto_start_enabled: Int
    let auto_start_inactive: Int
}

struct HostServicesReportModel: Codable, Equatable {
    let host_id: String
    let host_name: String
    let managers: [String]
    let platform: String?
    let summary: HostServicesSummaryModel
    let services: [HostServiceEntryModel]
    let warnings: [String]
    let sampled_at: String

    func filtered(
        mode: HostServicesViewFilter,
        includeSystem: Bool,
        query: String
    ) -> [HostServiceEntryModel] {
        let q = query.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return services.filter { svc in
            if !includeSystem && svc.is_system && !svc.isStartingOrFailed {
                return false
            }
            let modeOk: Bool
            switch mode {
            case .all:
                modeOk = true
            case .active:
                modeOk = svc.isActiveOrStarting
            case .starting:
                modeOk = svc.state == "starting" || svc.state == "failed" || svc.state == "stopping"
            case .autostart:
                modeOk = svc.auto_start
            }
            guard modeOk else { return false }
            guard !q.isEmpty else { return true }
            return svc.name.lowercased().contains(q)
                || (svc.description?.lowercased().contains(q) ?? false)
                || svc.manager.lowercased().contains(q)
                || (svc.command_or_path?.lowercased().contains(q) ?? false)
        }
    }
}
