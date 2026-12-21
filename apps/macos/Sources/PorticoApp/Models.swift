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
    var hardware: String?
    var os_hint: String?
    var work_dir: String?
    var key_services: [String]
    var notes: String?
    var cautions: [String]
    var workspaces: [WorkspaceProfile]

    init(
        purpose: String? = nil,
        hardware: String? = nil,
        os_hint: String? = nil,
        work_dir: String? = nil,
        key_services: [String] = [],
        notes: String? = nil,
        cautions: [String] = [],
        workspaces: [WorkspaceProfile] = []
    ) {
        self.purpose = purpose
        self.hardware = hardware
        self.os_hint = os_hint
        self.work_dir = work_dir
        self.key_services = key_services
        self.notes = notes
        self.cautions = cautions
        self.workspaces = workspaces
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        purpose = try c.decodeIfPresent(String.self, forKey: .purpose)
        hardware = try c.decodeIfPresent(String.self, forKey: .hardware)
        os_hint = try c.decodeIfPresent(String.self, forKey: .os_hint)
        work_dir = try c.decodeIfPresent(String.self, forKey: .work_dir)
        key_services = try c.decodeIfPresent([String].self, forKey: .key_services) ?? []
        notes = try c.decodeIfPresent(String.self, forKey: .notes)
        cautions = try c.decodeIfPresent([String].self, forKey: .cautions) ?? []
        workspaces = try c.decodeIfPresent([WorkspaceProfile].self, forKey: .workspaces) ?? []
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

    func supports(_ capability: String) -> Bool {
        capabilities?.contains(capability) ?? false
    }

    var hasActiveBackgroundWork: Bool {
        (active_async_jobs ?? 0) > 0 || (active_transfers ?? 0) > 0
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

    static let `default` = NetworkPolicyModel(
        probe_timeout_ms: 1200,
        connect_timeout_secs: 10,
        keepalive_interval_secs: 20,
        keepalive_count_max: 3
    )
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

struct AiApprovalRecord: Codable, Identifiable, Equatable {
    let id: String
    let host_name: String
    let command: String
    let risk: String
    let reason: String
    let host_cautions: [String]
    let source: String?
    let state: String
    let created_at: String

    enum CodingKeys: String, CodingKey {
        case id, host_name, command, risk, reason, host_cautions, source, state, created_at
    }

    init(
        id: String,
        host_name: String,
        command: String,
        risk: String,
        reason: String,
        host_cautions: [String] = [],
        source: String? = nil,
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

struct AiClientSessionModel: Codable, Identifiable, Equatable {
    let session_id: String
    let client_name: String
    let client_version: String?
    let transport: String
    let pid: UInt32?
    let connected_at: String
    let last_seen_at: String
    let last_host: String?
    let call_count: UInt64

    var id: String { session_id }
}

struct AiActivityEntryModel: Codable, Identifiable, Equatable {
    let id: String
    let timestamp: String
    let session_id: String?
    let source: String
    let host: String?
    let action: String
    let command: String
    let risk: String
    let status: String
    let duration_ms: UInt64
    let result_summary: String
    let result_preview: [String]?
    let output_ref: String?

    var previewLines: [String] { result_preview ?? [] }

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
        case "pending_approval": return "待审批"
        case "handed_over": return "终端接管"
        case "rejected": return "已拒绝"
        default: return "失败"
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

    var id: String { "\(ts)-\(category)-\(event)-\(detail ?? "")" }

    var isError: Bool { level.lowercased() == "error" }
    var isWarn: Bool { level.lowercased() == "warn" }
}

struct DiagExportResultModel: Codable, Equatable {
    let output_path: String
    let days_included: Int
    let log_entries_included: Int
    let recent_errors_included: Int?
    let bytes_written: UInt64
}

struct ApprovalHandoverResultModel: Codable, Equatable {
    let approval: AiApprovalRecord
    let launched: Bool
    let terminal_used: String
    let host_name: String
    let endpoint_label: String
    let endpoint_address: String
}
