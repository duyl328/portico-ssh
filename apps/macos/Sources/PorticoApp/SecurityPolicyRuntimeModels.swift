import Foundation

/// Time-bounded Just-In-Time (JIT) approval exemption (matches `portico_protocol::JitGrant`).
struct JitGrantModel: Codable, Identifiable, Equatable, Sendable {
    static let defaultTtlSecs: Int = 900
    static let defaultMaxWritesPerMin: UInt32 = 12

    let id: String
    let scope: PolicyScope
    let max_risk: String
    let allowed_paths: [String]
    let source: String?
    let reason: String?
    let created_at: String
    let expires_at: String
    let revoked_at: String?
    let max_writes_per_min: UInt32

    init(
        id: String,
        scope: PolicyScope = .global,
        max_risk: String = "controlled",
        allowed_paths: [String] = [],
        source: String? = nil,
        reason: String? = nil,
        created_at: String,
        expires_at: String,
        revoked_at: String? = nil,
        max_writes_per_min: UInt32 = JitGrantModel.defaultMaxWritesPerMin
    ) {
        self.id = id
        self.scope = scope
        self.max_risk = max_risk
        self.allowed_paths = allowed_paths
        self.source = source
        self.reason = reason
        self.created_at = created_at
        self.expires_at = expires_at
        self.revoked_at = revoked_at
        self.max_writes_per_min = max_writes_per_min
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(String.self, forKey: .id)
        scope = try c.decodeIfPresent(PolicyScope.self, forKey: .scope) ?? .global
        max_risk = try c.decodeIfPresent(String.self, forKey: .max_risk) ?? "controlled"
        allowed_paths = try c.decodeIfPresent([String].self, forKey: .allowed_paths) ?? []
        source = try c.decodeIfPresent(String.self, forKey: .source)
        reason = try c.decodeIfPresent(String.self, forKey: .reason)
        created_at = try c.decode(String.self, forKey: .created_at)
        expires_at = try c.decode(String.self, forKey: .expires_at)
        revoked_at = try c.decodeIfPresent(String.self, forKey: .revoked_at)
        max_writes_per_min = try c.decodeIfPresent(UInt32.self, forKey: .max_writes_per_min) ?? Self.defaultMaxWritesPerMin
    }

    func isActive(at now: Date = Date()) -> Bool {
        guard revoked_at == nil, let expires = SecurityPolicyDateParser.parse(expires_at) else {
            return false
        }
        return now < expires
    }

    func remainingSeconds(at now: Date = Date()) -> Int {
        guard revoked_at == nil, let expires = SecurityPolicyDateParser.parse(expires_at) else {
            return 0
        }
        return max(0, Int(expires.timeIntervalSince(now)))
    }

    /// Hard invariant: JIT grants NEVER allow `high_risk` (L3).
    func allowsRisk(_ risk: String) -> Bool {
        if risk == "high_risk" { return false }
        if max_risk == "read_only" { return risk == "read_only" }
        return risk == "read_only" || risk == "controlled"
    }
}

/// Single prompt item in an SSH `keyboard-interactive` 2FA/OTP challenge.
struct KbiPromptModel: Codable, Equatable, Hashable, Sendable {
    let prompt: String
    let echo: Bool

    init(prompt: String, echo: Bool = false) {
        self.prompt = prompt
        self.echo = echo
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        prompt = try c.decode(String.self, forKey: .prompt)
        echo = try c.decodeIfPresent(Bool.self, forKey: .echo) ?? false
    }
}

/// Pending SSH `keyboard-interactive` 2FA/OTP authentication challenge (matches `portico_protocol::KbiChallenge`).
struct KbiChallengeModel: Codable, Identifiable, Equatable, Sendable {
    let challenge_id: String
    let host_name: String
    let username: String
    let name: String
    let instructions: String
    let prompts: [KbiPromptModel]
    let created_at: String
    let expires_at: String

    var id: String { challenge_id }

    init(
        challenge_id: String,
        host_name: String,
        username: String = "",
        name: String = "",
        instructions: String = "",
        prompts: [KbiPromptModel] = [],
        created_at: String,
        expires_at: String
    ) {
        self.challenge_id = challenge_id
        self.host_name = host_name
        self.username = username
        self.name = name
        self.instructions = instructions
        self.prompts = prompts
        self.created_at = created_at
        self.expires_at = expires_at
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        challenge_id = try c.decode(String.self, forKey: .challenge_id)
        host_name = try c.decode(String.self, forKey: .host_name)
        username = try c.decodeIfPresent(String.self, forKey: .username) ?? ""
        name = try c.decodeIfPresent(String.self, forKey: .name) ?? ""
        instructions = try c.decodeIfPresent(String.self, forKey: .instructions) ?? ""
        prompts = try c.decodeIfPresent([KbiPromptModel].self, forKey: .prompts) ?? []
        created_at = try c.decode(String.self, forKey: .created_at)
        expires_at = try c.decode(String.self, forKey: .expires_at)
    }

    func isExpired(at now: Date = Date()) -> Bool {
        guard let expires = SecurityPolicyDateParser.parse(expires_at) else { return false }
        return now >= expires
    }
}

/// User reply to a `KbiChallengeModel`; secret response values are redacted from descriptions.
struct KbiChallengeReplyModel: Codable, Equatable, CustomStringConvertible, CustomDebugStringConvertible, Sendable {
    let challenge_id: String
    let responses: [String]
    let cancelled: Bool

    init(challenge_id: String, responses: [String] = [], cancelled: Bool = false) {
        self.challenge_id = challenge_id
        self.responses = responses
        self.cancelled = cancelled
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        challenge_id = try c.decode(String.self, forKey: .challenge_id)
        responses = try c.decodeIfPresent([String].self, forKey: .responses) ?? []
        cancelled = try c.decodeIfPresent(Bool.self, forKey: .cancelled) ?? false
    }

    var description: String {
        "KbiChallengeReplyModel(challenge_id: \(challenge_id), response_count: \(responses.count), cancelled: \(cancelled))"
    }

    var debugDescription: String { description }
}

struct WatcherInfoModel: Codable, Identifiable, Equatable, Sendable {
    let watcher_id: String
    let kind: String
    let pid: UInt32?
    let last_seen: String
    let expires_at: String

    var id: String { watcher_id }
}

struct WatcherHeartbeatResponse: Codable, Equatable, Sendable {
    let ok: Bool
    let watcher_id: String
    let active_watchers: Int
    let expires_at: String
}

struct WatcherUnregisterResponse: Codable, Equatable, Sendable {
    let ok: Bool
    let removed: Bool
    let active_watchers: Int
}

struct WatcherStatusResponse: Codable, Equatable, Sendable {
    let active_watchers: Int
    let watchers: [WatcherInfoModel]
}

struct SudoCredentialStatusModel: Codable, Equatable, Sendable {
    let host_id: String
    let host_name: String
    let touch_id_sudo_enabled: Bool
    let has_stored_password: Bool
}

struct SudoTouchIdApprovalResponse: Codable, Equatable, Sendable {
    let approval: ExtendedApprovalRecord
    let touch_id_verified: Bool
}

struct SudoPasswordApprovalResponse: Codable, Equatable, Sendable {
    let approval: ExtendedApprovalRecord
    let saved_for_touch_id: Bool
    let touch_id_sudo_enabled: Bool
}

struct DecideWithJitResponse: Codable, Equatable, Sendable {
    let approval: ExtendedApprovalRecord
    let jit_grant: JitGrantModel?
    let auto_approved_ids: [String]?

    init(
        approval: ExtendedApprovalRecord,
        jit_grant: JitGrantModel?,
        auto_approved_ids: [String]? = nil
    ) {
        self.approval = approval
        self.jit_grant = jit_grant
        self.auto_approved_ids = auto_approved_ids
    }
}

struct DecideBatchSkippedItem: Codable, Equatable, Sendable {
    let id: String
    let reason: String
}

struct DecideBatchResponse: Codable, Equatable, Sendable {
    let approved_ids: [String]
    let rejected_ids: [String]
    let skipped: [DecideBatchSkippedItem]
}

/// Pure, unit-testable rolling-window tracker detecting repeated L2 approval popups on the same host.
/// Never recommends tier downgrades for L3 high-risk, sudo, physical hardware, or read-only hosts.
struct ApprovalFatigueTracker: Equatable, Sendable {
    var windowSecs: TimeInterval = 120
    var threshold: Int = 3
    private(set) var recordedIds: Set<String> = []
    private(set) var timestampsByHost: [String: [Date]] = [:]
    private(set) var dismissedHosts: Set<String> = []

    mutating func recordIfEligible(_ record: ExtendedApprovalRecord, now: Date = Date()) {
        guard record.isBatchApproveEligible else { return }
        guard !recordedIds.contains(record.id) else { return }
        recordedIds.insert(record.id)
        let key = record.host_name.lowercased()
        var stamps = (timestampsByHost[key] ?? []).filter { now.timeIntervalSince($0) <= windowSecs }
        stamps.append(now)
        timestampsByHost[key] = stamps
    }

    func recentL2Count(for hostName: String, now: Date = Date()) -> Int {
        let key = hostName.lowercased()
        return (timestampsByHost[key] ?? []).filter { now.timeIntervalSince($0) <= windowSecs }.count
    }

    func shouldShowFatigueBanner(
        for hostName: String,
        hostTier: HostTier,
        hasBatchEligibleL2: Bool,
        now: Date = Date()
    ) -> Bool {
        guard hasBatchEligibleL2 else { return false }
        guard hostTier == .prod || hostTier == .staging else { return false }
        let key = hostName.lowercased()
        guard !dismissedHosts.contains(key) else { return false }
        return recentL2Count(for: hostName, now: now) >= threshold
    }

    mutating func dismissBanner(for hostName: String) {
        dismissedHosts.insert(hostName.lowercased())
    }
}

struct JitRevokeResponse: Codable, Equatable, Sendable {
    let id: String
    let revoked: Bool
}

struct JitRevokeAllResponse: Codable, Equatable, Sendable {
    let revoked_count: Int
}

struct KbiRespondResponse: Codable, Equatable, Sendable {
    let ok: Bool
    let accepted: Bool?
    let cancelled: Bool
    let challenge_id: String
}

/// Result of attempting a Touch ID-gated sudo approval decision.
enum SudoTouchIdApprovalOutcome: Equatable, Sendable {
    case approved(SudoTouchIdApprovalResponse)
    case deniedReadOnly
    case disabledForHost
    case notSudoCommand
    case authFailed(TouchIdAuthResult)
    case rpcFailed(String)
}

/// Result of approving a sudo command with an inline one-shot password in the floating HUD.
enum SudoPasswordApprovalOutcome: Equatable, Sendable {
    case approved(SudoPasswordApprovalResponse)
    case emptyPassword
    case deniedReadOnly
    case notSudoCommand
    case rpcFailed(String)
}

/// Aggregated state rendered in the native macOS `NSStatusItem` menu bar companion.
struct MenuBarStatusSummary: Equatable, Sendable {
    let onlineHostCount: Int
    let totalHostCount: Int
    let pendingApprovalCount: Int
    let pendingKbiCount: Int
    let activeJitCount: Int
    let activeWatcherCount: Int
    let isAgentOnlyMode: Bool

    var attentionCount: Int {
        pendingApprovalCount + pendingKbiCount
    }

    var hasUrgentAttention: Bool {
        attentionCount > 0
    }

    var statusBarTitle: String {
        hasUrgentAttention ? " \(attentionCount)" : ""
    }

    var statusBarSymbol: String {
        hasUrgentAttention ? "exclamationmark.shield.fill" : "shield.lefthalf.filled"
    }

    var modeHeaderText: String {
        isAgentOnlyMode ? "Portico · 伴侣常驻模式" : "Portico · 工作台运行中"
    }

    var onlineHostsText: String {
        "在线主机：\(onlineHostCount) / \(totalHostCount)"
    }

    var pendingApprovalsText: String {
        pendingApprovalCount > 0
            ? "待审批操作：\(pendingApprovalCount)（点击处理）"
            : "待审批操作：0"
    }

    var pendingKbiText: String {
        "待输入 2FA/OTP：\(pendingKbiCount)"
    }

    var activeJitText: String {
        "活跃 JIT 免批：\(activeJitCount)"
    }

    var revokeAllJitText: String {
        activeJitCount > 0
            ? "急停：撤销全部 JIT 免批（\(activeJitCount)）"
            : "急停：撤销全部 JIT 免批"
    }
}
