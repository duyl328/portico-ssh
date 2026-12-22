import Foundation
import SwiftUI

// MARK: - HostTier UI Presentation Helpers

extension HostTier {
    /// Compact 2-4 letter tier badge code rendered on host lists, cards, and detail headers.
    var compactCode: String {
        switch self {
        case .dev: return "DEV"
        case .staging: return "STG"
        case .prod: return "PROD"
        case .hardware: return "HW"
        case .readOnly: return "RO"
        }
    }

    var shortPolicySummary: String {
        switch self {
        case .dev:
            return "L1 只读与 L2 常规变更默认静默放行；L3 高危与 sudo 强制人工审批"
        case .staging:
            return "L2 变更在有活跃审批哨兵时倒计时自动放行（可随时取消）；L3 与 sudo 强制审批"
        case .prod:
            return "生产主机：L2 与 L3 全部强制人工审批，越界写入系统路径直接阻断"
        case .hardware:
            return "物理硬件 / 机器人真机：L2/L3 强制人工高警戒确认，支持一键终端接管"
        case .readOnly:
            return "只读主机：强制阻断一切写操作、文件修改、端口写规则与提权命令"
        }
    }

    var accentColor: Color {
        switch self {
        case .dev:
            return PorticoTheme.healthy
        case .staging:
            return PorticoTheme.warn
        case .prod:
            return PorticoTheme.danger
        case .hardware:
            return Color(red: 0.45, green: 0.36, blue: 0.88)
        case .readOnly:
            return PorticoTheme.textSecondary
        }
    }

    var softBackgroundColor: Color {
        switch self {
        case .dev:
            return PorticoTheme.healthy.opacity(0.13)
        case .staging:
            return PorticoTheme.warnSoft
        case .prod:
            return PorticoTheme.dangerSoft
        case .hardware:
            return Color(red: 0.45, green: 0.36, blue: 0.88).opacity(0.13)
        case .readOnly:
            return PorticoTheme.subBg
        }
    }
}

/// Compact semantic tier badge (`DEV` / `STG` / `PROD` / `HW` / `RO`) shared across host lists, cards, and detail headers.
struct HostTierBadge: View {
    let tier: HostTier
    var compact: Bool = true

    var body: some View {
        Text(tier.compactCode)
            .font(.system(size: compact ? 9.5 : 10.5, weight: .bold, design: .monospaced))
            .foregroundStyle(tier.accentColor)
            .padding(.horizontal, compact ? 6 : 7.5)
            .padding(.vertical, compact ? 2 : 2.5)
            .background(tier.softBackgroundColor, in: Capsule())
            .overlay(
                Capsule()
                    .strokeBorder(tier.accentColor.opacity(0.28), lineWidth: 0.8)
            )
            .fixedSize()
            .help("\(tier.displayLabel)：\(tier.shortPolicySummary)")
    }
}

// MARK: - Editable Form Drafts

struct BastionStepDraft: Identifiable, Equatable, Hashable {
    let id: UUID
    var expect: String
    var send: String
    var sendNewline: Bool
    var timeoutMsText: String

    init(
        id: UUID = UUID(),
        expect: String = "",
        send: String = "",
        sendNewline: Bool = true,
        timeoutMsText: String = "\(BastionStep.defaultTimeoutMs)"
    ) {
        self.id = id
        self.expect = expect
        self.send = send
        self.sendNewline = sendNewline
        self.timeoutMsText = timeoutMsText
    }

    init(step: BastionStep) {
        self.id = UUID()
        self.expect = step.expect
        self.send = step.send
        self.sendNewline = step.send_newline
        self.timeoutMsText = "\(step.timeout_ms)"
    }

    func toModel() -> BastionStep {
        let parsedTimeout = UInt64(timeoutMsText.trimmingCharacters(in: .whitespacesAndNewlines))
            ?? BastionStep.defaultTimeoutMs
        return BastionStep(
            expect: expect,
            send: send,
            send_newline: sendNewline,
            timeout_ms: max(50, min(300_000, parsedTimeout))
        )
    }
}

struct HostSecurityPolicyDraft: Equatable {
    var tier: HostTier
    var allowedWritePaths: [String]
    var denyPaths: [String]
    var touchIdSudoEnabled: Bool
    var countdownSecsText: String
    var isBastionMode: Bool
    var bastionSteps: [BastionStepDraft]
    var bastionReadyPrompt: String

    init(from metadata: HostSecurityMetadata) {
        self.tier = metadata.tier
        self.allowedWritePaths = metadata.security_policy.allowed_write_paths
        self.denyPaths = metadata.security_policy.deny_paths
        self.touchIdSudoEnabled = metadata.security_policy.touch_id_sudo_enabled
        self.countdownSecsText = metadata.security_policy.countdown_secs.map { "\($0)" } ?? ""
        switch metadata.transport_mode {
        case .exec:
            self.isBastionMode = false
            self.bastionSteps = []
            self.bastionReadyPrompt = ""
        case .bastionShell(let steps, let readyPrompt):
            self.isBastionMode = true
            self.bastionSteps = steps.map(BastionStepDraft.init(step:))
            self.bastionReadyPrompt = readyPrompt ?? ""
        }
    }

    func toTransportMode() -> TransportMode {
        guard isBastionMode else { return .exec }
        let withoutNewlines = bastionReadyPrompt.trimmingCharacters(in: .newlines)
        let effectivePrompt = withoutNewlines.trimmingCharacters(in: .whitespaces).isEmpty ? nil : withoutNewlines
        return .bastionShell(
            steps: bastionSteps.map { $0.toModel() },
            readyPrompt: effectivePrompt
        )
    }

    func hasPolicyChanges(comparedTo metadata: HostSecurityMetadata) -> Bool {
        let trimmedCountdown = countdownSecsText.trimmingCharacters(in: .whitespacesAndNewlines)
        let currentCountdown = metadata.security_policy.countdown_secs.map { "\($0)" } ?? ""
        let effectiveTouchId = tier == .readOnly ? false : touchIdSudoEnabled
        return tier != metadata.tier
            || allowedWritePaths != metadata.security_policy.allowed_write_paths
            || denyPaths != metadata.security_policy.deny_paths
            || effectiveTouchId != metadata.security_policy.touch_id_sudo_enabled
            || trimmedCountdown != currentCountdown
    }

    func hasTransportChanges(comparedTo metadata: HostSecurityMetadata) -> Bool {
        toTransportMode() != metadata.transport_mode
    }

    func hasAnyChanges(comparedTo metadata: HostSecurityMetadata) -> Bool {
        hasPolicyChanges(comparedTo: metadata) || hasTransportChanges(comparedTo: metadata)
    }
}

// MARK: - Validation & Filtering (Mirrors Rust Core Safety Rules)

enum HostSecurityValidationError: LocalizedError, Equatable {
    case emptyPath
    case invalidPathNul
    case invalidCountdown(String)
    case tooManyBastionSteps(Int)
    case invalidBastionNul(stepIndex: Int)
    case bastionSecretForbidden(stepIndex: Int)
    case emptyRulePattern
    case highRiskAutoAllowForbidden

    var errorDescription: String? {
        switch self {
        case .emptyPath:
            return "路径不能为空"
        case .invalidPathNul:
            return "路径包含非法控制字符"
        case .invalidCountdown(let raw):
            return "倒计时秒数「\(raw)」无效，请填写 1～60 之间的整数或留空使用默认值"
        case .tooManyBastionSteps(let count):
            return "堡垒机菜单步骤最多支持 20 步（当前 \(count) 步）"
        case .invalidBastionNul(let idx):
            return "堡垒机第 \(idx) 步包含非法控制字符"
        case .bastionSecretForbidden(let idx):
            return "堡垒机第 \(idx) 步已被拦截：严禁在明文菜单步骤中存放密码、私钥口令或 OTP/2FA 验证码（请使用 Vault 凭证与交互式 2FA 通道）"
        case .emptyRulePattern:
            return "指令匹配模式不能为空"
        case .highRiskAutoAllowForbidden:
            return "L3 高危规则禁止设为静默放行或倒计时自动放行"
        }
    }
}

enum HostSecurityPolicyValidator {
    static let maxBastionSteps = 20
    static let maxCountdownSecs: UInt64 = 60

    private static let forbiddenSendSubstrings: [String] = [
        "password", "passwd", "passphrase", "passcode", "sshpass",
        "verification code", "verification_code", "authenticator",
        "auth_code", "authcode", "pin_code", "pincode",
        "secret_key", "api_key", "apikey", "bearer ",
        "otp=", "otp:", "totp=", "totp:", "2fa=", "2fa:", "mfa=", "mfa:",
        "token=", "token:", "secret=", "secret:", "pin=", "pin:"
    ]

    private static let forbiddenSendTokens: Set<String> = [
        "otp", "totp", "hotp", "2fa", "mfa", "secret", "token"
    ]

    private static let forbiddenExpectSubstrings: [String] = [
        "password", "passwd", "passphrase", "passcode",
        "verification code", "verification_code", "authenticator",
        "auth code", "enter pin", "pin code",
        "otp:", "otp ", "2fa:", "2fa ", "mfa:", "mfa "
    ]

    private static let forbiddenExpectTokens: Set<String> = [
        "otp", "totp", "hotp", "2fa", "mfa"
    ]

    static func validatePath(_ raw: String) -> Result<String, HostSecurityValidationError> {
        let cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleaned.isEmpty else { return .failure(.emptyPath) }
        guard !cleaned.contains("\0") else { return .failure(.invalidPathNul) }
        return .success(cleaned)
    }

    static func parseCountdownSecs(_ raw: String) -> Result<UInt64?, HostSecurityValidationError> {
        let cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if cleaned.isEmpty {
            return .success(nil)
        }
        guard let value = UInt64(cleaned), (1...maxCountdownSecs).contains(value) else {
            return .failure(.invalidCountdown(cleaned))
        }
        return .success(value)
    }

    static func validateBastionSteps(_ steps: [BastionStep]) -> Result<[BastionStep], HostSecurityValidationError> {
        if steps.count > maxBastionSteps {
            return .failure(.tooManyBastionSteps(steps.count))
        }
        for (idx, step) in steps.enumerated() {
            let stepNum = idx + 1
            if step.send.contains("\0") || step.expect.contains("\0") {
                return .failure(.invalidBastionNul(stepIndex: stepNum))
            }
            if containsSecretKeyword(step.send) || containsSecretPromptKeyword(step.expect) {
                return .failure(.bastionSecretForbidden(stepIndex: stepNum))
            }
        }
        return .success(steps)
    }

    static func allowedEffects(forRisk riskLevel: String) -> [PolicyEffect] {
        if riskLevel == "high_risk" {
            return [.deny, .ask, .handoverOnly]
        }
        if riskLevel == "read_only" {
            return [.allow, .ask, .deny]
        }
        return [.allow, .countdownAuto, .ask, .handoverOnly, .deny]
    }

    static func validateRule(pattern: String, riskLevel: String, effect: PolicyEffect) -> Result<String, HostSecurityValidationError> {
        let cleaned = pattern.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !cleaned.isEmpty else { return .failure(.emptyRulePattern) }
        if riskLevel == "high_risk" && effect.isAutoAllow {
            return .failure(.highRiskAutoAllowForbidden)
        }
        return .success(cleaned)
    }

    static func hostScopedRules(from rules: [ExtendedPolicyRuleModel], for host: Host) -> [ExtendedPolicyRuleModel] {
        rules.filter { rule in
            guard case .host(let target) = rule.scope else { return false }
            if target.caseInsensitiveCompare(host.name) == .orderedSame { return true }
            if target.caseInsensitiveCompare(host.id) == .orderedSame { return true }
            if let alias = host.alias, !alias.isEmpty, target.caseInsensitiveCompare(alias) == .orderedSame {
                return true
            }
            return false
        }
    }

    private static func containsSecretKeyword(_ text: String) -> Bool {
        let lower = text.lowercased()
        if forbiddenSendSubstrings.contains(where: { lower.contains($0) }) {
            return true
        }
        let tokens = lower.split { !$0.isASCII || (!$0.isLetter && !$0.isNumber) }
        return tokens.contains { forbiddenSendTokens.contains(String($0)) }
    }

    private static func containsSecretPromptKeyword(_ text: String) -> Bool {
        let lower = text.lowercased()
        if forbiddenExpectSubstrings.contains(where: { lower.contains($0) }) {
            return true
        }
        let tokens = lower.split { !$0.isASCII || (!$0.isLetter && !$0.isNumber) }
        return tokens.contains { forbiddenExpectTokens.contains(String($0)) }
    }
}

// MARK: - TransportMode JSON Serialization & AppStore Extensions

extension TransportMode {
    /// Converts `TransportMode` to a JSON dictionary matching `portico_protocol::TransportMode`.
    var jsonDictionary: [String: Any] {
        switch self {
        case .exec:
            return ["type": "exec"]
        case .bastionShell(let steps, let readyPrompt):
            let encodedSteps: [[String: Any]] = steps.map { step in
                [
                    "expect": step.expect,
                    "send": step.send,
                    "send_newline": step.send_newline,
                    "timeout_ms": step.timeout_ms
                ]
            }
            var dict: [String: Any] = [
                "type": "bastion_shell",
                "steps": encodedSteps
            ]
            if let readyPrompt, !readyPrompt.isEmpty {
                dict["ready_prompt"] = readyPrompt
            }
            return dict
        }
    }
}

extension AppStore {
    /// Persists a host's `TransportMode` (`exec` or `bastion_shell`) through `host.update` after static validation.
    @discardableResult
    func updateHostTransportMode(
        host: String,
        transportMode: TransportMode
    ) async throws -> HostSecurityMetadata {
        if case .bastionShell(let steps, _) = transportMode {
            if case .failure(let err) = HostSecurityPolicyValidator.validateBastionSteps(steps) {
                throw err
            }
        }
        let updated: HostSecurityMetadata = try await callSecurityRpc(
            "host.update",
            params: [
                "host": host,
                "transport_mode": transportMode.jsonDictionary
            ]
        )
        securityPolicyState.hostSecurityById[updated.id] = updated
        objectWillChange.send()
        return updated
    }

    /// Removes a scoped policy rule by ID and refreshes the extended policy list.
    func removeScopedPolicyRule(id: String) async throws {
        let _: ExtendedPolicyRuleModel = try await callSecurityRpc("cmd.policy_remove", params: ["id": id])
        await refreshExtendedPolicyRules()
    }
}
