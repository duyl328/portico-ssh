import Foundation

/// Parses RFC 3339 / ISO-8601 timestamps emitted by `porticod` (with or without fractional seconds).
enum SecurityPolicyDateParser {
    static func parse(_ raw: String) -> Date? {
        let withFrac = ISO8601DateFormatter()
        withFrac.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = withFrac.date(from: raw) {
            return date
        }
        let plain = ISO8601DateFormatter()
        plain.formatOptions = [.withInternetDateTime]
        return plain.date(from: raw)
    }
}

/// Security classification tier of a managed host (matches `portico_protocol::HostTier`).
enum HostTier: String, Codable, CaseIterable, Identifiable, Equatable, Hashable, Sendable {
    case dev = "dev"
    case staging = "staging"
    case prod = "prod"
    case hardware = "hardware"
    case readOnly = "read_only"

    var id: String { rawValue }

    var displayLabel: String {
        switch self {
        case .dev: return "开发 (DEV)"
        case .staging: return "预发 (STAGING)"
        case .prod: return "生产 (PROD)"
        case .hardware: return "硬件/真机 (HW)"
        case .readOnly: return "只读 (RO)"
        }
    }

    var badgeTitle: String {
        switch self {
        case .dev: return "DEV"
        case .staging: return "STAGING"
        case .prod: return "PROD"
        case .hardware: return "HARDWARE"
        case .readOnly: return "READ-ONLY"
        }
    }

    var isReadOnly: Bool {
        self == .readOnly
    }

    var allowsSilentL2: Bool {
        self == .dev
    }

    var allowsCountdownL2: Bool {
        self == .staging
    }
}

/// Single interactive expect/send step used to navigate a bastion menu (never stores secrets).
struct BastionStep: Codable, Equatable, Hashable, Sendable {
    var expect: String
    var send: String
    var send_newline: Bool
    var timeout_ms: UInt64

    static let defaultTimeoutMs: UInt64 = 10_000

    init(
        expect: String,
        send: String,
        send_newline: Bool = true,
        timeout_ms: UInt64 = BastionStep.defaultTimeoutMs
    ) {
        self.expect = expect
        self.send = send
        self.send_newline = send_newline
        self.timeout_ms = timeout_ms
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        expect = try c.decode(String.self, forKey: .expect)
        send = try c.decode(String.self, forKey: .send)
        send_newline = try c.decodeIfPresent(Bool.self, forKey: .send_newline) ?? true
        timeout_ms = try c.decodeIfPresent(UInt64.self, forKey: .timeout_ms) ?? Self.defaultTimeoutMs
    }
}

/// Remote command transport mode (matches `portico_protocol::TransportMode`).
enum TransportMode: Codable, Equatable, Hashable, Sendable {
    case exec
    case bastionShell(steps: [BastionStep], readyPrompt: String?)

    private enum CodingKeys: String, CodingKey {
        case type
        case steps
        case ready_prompt
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let type = try c.decodeIfPresent(String.self, forKey: .type) ?? "exec"
        switch type {
        case "exec":
            self = .exec
        case "bastion_shell":
            let steps = try c.decodeIfPresent([BastionStep].self, forKey: .steps) ?? []
            let readyPrompt = try c.decodeIfPresent(String.self, forKey: .ready_prompt)
            self = .bastionShell(steps: steps, readyPrompt: readyPrompt)
        default:
            throw DecodingError.dataCorruptedError(
                forKey: .type,
                in: c,
                debugDescription: "Unknown TransportMode type '\(type)'"
            )
        }
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        switch self {
        case .exec:
            try c.encode("exec", forKey: .type)
        case .bastionShell(let steps, let readyPrompt):
            try c.encode("bastion_shell", forKey: .type)
            try c.encode(steps, forKey: .steps)
            try c.encodeIfPresent(readyPrompt, forKey: .ready_prompt)
        }
    }
}

/// Per-host security boundary and approval overrides (matches `portico_protocol::HostSecurityPolicy`).
struct HostSecurityPolicy: Codable, Equatable, Hashable, Sendable {
    var allowed_write_paths: [String]
    var deny_paths: [String]
    var touch_id_sudo_enabled: Bool
    var countdown_secs: UInt64?

    init(
        allowed_write_paths: [String] = [],
        deny_paths: [String] = [],
        touch_id_sudo_enabled: Bool = false,
        countdown_secs: UInt64? = nil
    ) {
        self.allowed_write_paths = allowed_write_paths
        self.deny_paths = deny_paths
        self.touch_id_sudo_enabled = touch_id_sudo_enabled
        self.countdown_secs = countdown_secs
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        allowed_write_paths = try c.decodeIfPresent([String].self, forKey: .allowed_write_paths) ?? []
        deny_paths = try c.decodeIfPresent([String].self, forKey: .deny_paths) ?? []
        touch_id_sudo_enabled = try c.decodeIfPresent(Bool.self, forKey: .touch_id_sudo_enabled) ?? false
        countdown_secs = try c.decodeIfPresent(UInt64.self, forKey: .countdown_secs)
    }
}

/// Decodes security metadata from `host.list` / `host.security_policy.set` without touching `Models.swift`.
struct HostSecurityMetadata: Codable, Identifiable, Equatable, Hashable, Sendable {
    let id: String
    var tier: HostTier
    var transport_mode: TransportMode
    var security_policy: HostSecurityPolicy

    init(
        id: String,
        tier: HostTier = .dev,
        transport_mode: TransportMode = .exec,
        security_policy: HostSecurityPolicy = HostSecurityPolicy()
    ) {
        self.id = id
        self.tier = tier
        self.transport_mode = transport_mode
        self.security_policy = security_policy
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        tier = try c.decodeIfPresent(HostTier.self, forKey: .tier) ?? .dev
        transport_mode = try c.decodeIfPresent(TransportMode.self, forKey: .transport_mode) ?? .exec
        security_policy = try c.decodeIfPresent(HostSecurityPolicy.self, forKey: .security_policy) ?? HostSecurityPolicy()
    }
}

/// Scope selector for policy rules and JIT grants (matches `portico_protocol::PolicyScope`).
enum PolicyScope: Codable, Equatable, Hashable, Sendable {
    case global
    case tier(HostTier)
    case group(String)
    case tag(String)
    case host(String)

    private enum CodingKeys: String, CodingKey {
        case type
        case tier
        case group
        case tag
        case host
    }

    var specificity: Int {
        switch self {
        case .global: return 0
        case .tier: return 1
        case .group: return 2
        case .tag: return 3
        case .host: return 4
        }
    }

    var displayLabel: String {
        switch self {
        case .global: return "全局"
        case .tier(let tier): return "分级:\(tier.badgeTitle)"
        case .group(let group): return "分组:\(group)"
        case .tag(let tag): return "标签:\(tag)"
        case .host(let host): return "主机:\(host)"
        }
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let type = try c.decodeIfPresent(String.self, forKey: .type) ?? "global"
        switch type {
        case "global":
            self = .global
        case "tier":
            self = .tier(try c.decode(HostTier.self, forKey: .tier))
        case "group":
            self = .group(try c.decode(String.self, forKey: .group))
        case "tag":
            self = .tag(try c.decode(String.self, forKey: .tag))
        case "host":
            self = .host(try c.decode(String.self, forKey: .host))
        default:
            throw DecodingError.dataCorruptedError(
                forKey: .type,
                in: c,
                debugDescription: "Unknown PolicyScope type '\(type)'"
            )
        }
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        switch self {
        case .global:
            try c.encode("global", forKey: .type)
        case .tier(let tier):
            try c.encode("tier", forKey: .type)
            try c.encode(tier, forKey: .tier)
        case .group(let group):
            try c.encode("group", forKey: .type)
            try c.encode(group, forKey: .group)
        case .tag(let tag):
            try c.encode("tag", forKey: .type)
            try c.encode(tag, forKey: .tag)
        case .host(let host):
            try c.encode("host", forKey: .type)
            try c.encode(host, forKey: .host)
        }
    }

    /// Converts to a JSON dictionary accepted by `DaemonClient.call(_:params:)`.
    var jsonDictionary: [String: Any] {
        switch self {
        case .global:
            return ["type": "global"]
        case .tier(let tier):
            return ["type": "tier", "tier": tier.rawValue]
        case .group(let group):
            return ["type": "group", "group": group]
        case .tag(let tag):
            return ["type": "tag", "tag": tag]
        case .host(let host):
            return ["type": "host", "host": host]
        }
    }
}

/// Deterministic enforcement effect (matches `portico_protocol::PolicyEffect`).
enum PolicyEffect: String, Codable, CaseIterable, Identifiable, Equatable, Hashable, Sendable {
    case allow = "allow"
    case countdownAuto = "countdown_auto"
    case ask = "ask"
    case handoverOnly = "handover_only"
    case deny = "deny"

    var id: String { rawValue }

    var isAutoAllow: Bool {
        self == .allow || self == .countdownAuto
    }

    var displayLabel: String {
        switch self {
        case .allow: return "静默放行"
        case .countdownAuto: return "倒计时自动放行"
        case .ask: return "人工审批"
        case .handoverOnly: return "仅终端接管"
        case .deny: return "强制阻断"
        }
    }
}

/// Extended `PolicyRule` including backward-compatible `scope` and `effect`.
struct ExtendedPolicyRuleModel: Codable, Identifiable, Equatable, Sendable {
    let id: String
    let pattern: String
    let risk_level: String
    let reason: String?
    let scope: PolicyScope
    let effect: PolicyEffect?

    init(
        id: String,
        pattern: String,
        risk_level: String,
        reason: String? = nil,
        scope: PolicyScope = .global,
        effect: PolicyEffect? = nil
    ) {
        self.id = id
        self.pattern = pattern
        self.risk_level = risk_level
        self.reason = reason
        self.scope = scope
        self.effect = effect
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        pattern = try c.decode(String.self, forKey: .pattern)
        risk_level = try c.decode(String.self, forKey: .risk_level)
        reason = try c.decodeIfPresent(String.self, forKey: .reason)
        scope = try c.decodeIfPresent(PolicyScope.self, forKey: .scope) ?? .global
        effect = try c.decodeIfPresent(PolicyEffect.self, forKey: .effect)
    }

    var asLegacyRule: PolicyRuleModel {
        PolicyRuleModel(id: id, pattern: pattern, risk_level: risk_level, reason: reason)
    }
}

/// Detects privilege escalation tokens (`sudo`, `su`, `doas`, `pkexec`) across shell command segments.
enum SudoCommandInspector {
    private static let escalatedBinaries: Set<String> = ["sudo", "su", "doas", "pkexec"]

    static func requiresSudo(_ command: String) -> Bool {
        let segments = splitShellSegments(command)
        for segment in segments {
            let tokens = segment.split(whereSeparator: { $0.isWhitespace })
            guard let first = tokens.first(where: { !isEnvAssignment(String($0)) }) else {
                continue
            }
            let cleaned = String(first).trimmingCharacters(in: CharacterSet(charactersIn: "'\""))
            let base = cleaned.split(separator: "/").last.map(String.init) ?? cleaned
            if escalatedBinaries.contains(base.lowercased()) {
                return true
            }
        }
        return false
    }

    private static func isEnvAssignment(_ token: String) -> Bool {
        guard let eqIdx = token.firstIndex(of: "=") else { return false }
        let name = token[..<eqIdx]
        guard let first = name.first, first == "_" || first.isLetter else { return false }
        return name.allSatisfy { $0 == "_" || $0.isLetter || $0.isNumber }
    }

    private static func splitShellSegments(_ command: String) -> [String] {
        var segments: [String] = []
        var current = ""
        var inSingle = false
        var inDouble = false
        var escaped = false

        for ch in command {
            if escaped {
                current.append(ch)
                escaped = false
                continue
            }
            if ch == "\\" && !inSingle {
                current.append(ch)
                escaped = true
                continue
            }
            if ch == "'" && !inDouble {
                inSingle.toggle()
                current.append(ch)
                continue
            }
            if ch == "\"" && !inSingle {
                inDouble.toggle()
                current.append(ch)
                continue
            }
            if !inSingle && !inDouble && (ch == ";" || ch == "|" || ch == "&" || ch == "\n") {
                if !current.trimmingCharacters(in: .whitespaces).isEmpty {
                    segments.append(current)
                }
                current = ""
                continue
            }
            current.append(ch)
        }
        if !current.trimmingCharacters(in: .whitespaces).isEmpty {
            segments.append(current)
        }
        return segments
    }
}

/// Extended `ApprovalRecord` with 4D policy metadata (backward-compatible with legacy JSON).
struct ExtendedApprovalRecord: Codable, Identifiable, Equatable, Sendable {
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
    let host_tier: HostTier
    let effect: PolicyEffect
    let countdown_secs: UInt64?
    let matched_rule: String?
    let requires_touch_id: Bool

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
        created_at: String,
        host_tier: HostTier = .dev,
        effect: PolicyEffect = .ask,
        countdown_secs: UInt64? = nil,
        matched_rule: String? = nil,
        requires_touch_id: Bool = false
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
        self.host_tier = host_tier
        self.effect = effect
        self.countdown_secs = countdown_secs
        self.matched_rule = matched_rule
        self.requires_touch_id = requires_touch_id
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        host_name = try c.decode(String.self, forKey: .host_name)
        command = try c.decode(String.self, forKey: .command)
        risk = try c.decode(String.self, forKey: .risk)
        reason = try c.decode(String.self, forKey: .reason)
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
        host_tier = try c.decodeIfPresent(HostTier.self, forKey: .host_tier) ?? .dev
        effect = try c.decodeIfPresent(PolicyEffect.self, forKey: .effect) ?? .ask
        countdown_secs = try c.decodeIfPresent(UInt64.self, forKey: .countdown_secs)
        matched_rule = try c.decodeIfPresent(String.self, forKey: .matched_rule)
        requires_touch_id = try c.decodeIfPresent(Bool.self, forKey: .requires_touch_id) ?? false
    }

    /// Concise provenance label prioritizing caller project/workspace, falling back to session label.
    var callerContextBadgeLabel: String? {
        if let project = caller_project?.trimmingCharacters(in: .whitespacesAndNewlines), !project.isEmpty {
            return project
        }
        if let label = session_label?.trimmingCharacters(in: .whitespacesAndNewlines), !label.isEmpty {
            return label
        }
        return nil
    }

    var isSudo: Bool {
        SudoCommandInspector.requiresSudo(command)
    }

    var isHighRisk: Bool {
        risk == "high_risk"
    }

    var isHighRiskOrSudo: Bool {
        isHighRisk || isSudo
    }

    /// Safety invariant: only L2 Controlled non-sudo operations on non-ReadOnly hosts without
    /// HandoverOnly/Deny overrides may participate in batch approval.
    var isBatchApproveEligible: Bool {
        !isHighRiskOrSudo
            && risk == "controlled"
            && host_tier != .readOnly
            && effect != .handoverOnly
            && effect != .deny
    }

    /// Trimmed non-empty task intent supplied by the calling AI agent, if any.
    var displayTask: String? {
        guard let trimmed = task?.trimmingCharacters(in: .whitespacesAndNewlines), !trimmed.isEmpty else {
            return nil
        }
        return trimmed
    }

    /// Safety invariant: L3 HighRisk and sudo NEVER allow countdown auto-approval.
    var isCountdownAllowed: Bool {
        effect == .countdownAuto
            && countdown_secs != nil
            && !isHighRiskOrSudo
            && host_tier != .readOnly
    }

    func remainingCountdownSecs(now: Date = Date()) -> Int? {
        guard isCountdownAllowed,
              let total = countdown_secs,
              let createdAt = SecurityPolicyDateParser.parse(created_at)
        else { return nil }
        let elapsed = Int(max(0, now.timeIntervalSince(createdAt)))
        return max(0, Int(total) - elapsed)
    }

    /// Safety invariant: JIT exemption is strictly forbidden for L3, sudo, handover_only, deny, and read_only hosts.
    var canGrantJit: Bool {
        !isHighRiskOrSudo
            && effect != .handoverOnly
            && effect != .deny
            && host_tier != .readOnly
    }

    var asLegacyRecord: AiApprovalRecord {
        AiApprovalRecord(
            id: id,
            host_name: host_name,
            command: command,
            risk: risk,
            reason: reason,
            host_cautions: host_cautions,
            source: source,
            state: state,
            created_at: created_at
        )
    }
}
