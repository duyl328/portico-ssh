import Foundation

/// Deterministic impact category extracted locally from a shell command so the user can
/// immediately verify what the command actually touches without relying solely on AI `task` text.
struct ApprovalCommandImpact: Identifiable, Equatable, Sendable {
    enum Severity: Int, Comparable, Sendable {
        case high = 0
        case medium = 1
        case info = 2

        static func < (lhs: Severity, rhs: Severity) -> Bool {
            lhs.rawValue < rhs.rawValue
        }
    }

    let id: String
    let label: String
    let keyword: String
    let severity: Severity
}

/// One logical sub-command split from a chained shell command (`&&`, `||`, `;`, or newline).
struct ApprovalCommandStep: Identifiable, Equatable, Sendable {
    let id: Int
    let connector: String?
    let command: String
    let isRiskTrigger: Bool
    let triggerKeyword: String?
    let impacts: [ApprovalCommandImpact]
}

/// Full local analysis of a pending approval command for readable, high-signal HUD presentation.
struct ApprovalCommandAnalysis: Equatable, Sendable {
    let steps: [ApprovalCommandStep]
    let impacts: [ApprovalCommandImpact]
    let localizedReason: String
    let triggerKeyword: String?
    let rawCommandLength: Int
    let rawLineCount: Int

    var isMultiStep: Bool {
        steps.count >= 2
    }

    var isLongCommand: Bool {
        rawCommandLength > 110 || rawLineCount >= 3 || steps.count >= 3
    }
}

/// Quote-aware shell command splitter, deterministic impact extractor, and Chinese reason localizer.
enum ApprovalCommandInspector {
    static func analyze(
        command: String,
        reason: String,
        risk: String,
        matchedRule: String? = nil
    ) -> ApprovalCommandAnalysis {
        let trimmedCmd = command.trimmingCharacters(in: .whitespacesAndNewlines)
        let rawSegments = splitShellSegments(trimmedCmd)
        let triggerKeyword = extractTriggerKeyword(from: reason)
        let isHighRisk = risk == "high_risk"

        var steps: [ApprovalCommandStep] = []
        var allImpacts: [ApprovalCommandImpact] = []
        var seenImpactIds = Set<String>()

        for (idx, seg) in rawSegments.enumerated() {
            let stepImpacts = detectImpacts(in: seg.command)
            for impact in stepImpacts where seenImpactIds.insert(impact.id).inserted {
                allImpacts.append(impact)
            }

            let stepTrigger: String? = {
                if let kw = triggerKeyword, commandContainsToken(seg.command, keyword: kw) {
                    return kw
                }
                if isHighRisk, let high = stepImpacts.first(where: { $0.severity == .high }) {
                    return high.keyword
                }
                return nil
            }()

            steps.append(
                ApprovalCommandStep(
                    id: idx + 1,
                    connector: seg.connector,
                    command: seg.command,
                    isRiskTrigger: stepTrigger != nil,
                    triggerKeyword: stepTrigger,
                    impacts: stepImpacts
                )
            )
        }

        allImpacts.sort { lhs, rhs in
            if lhs.severity != rhs.severity {
                return lhs.severity < rhs.severity
            }
            return lhs.id < rhs.id
        }

        let localized = localizeReason(reason, triggerKeyword: triggerKeyword, matchedRule: matchedRule)
        let lineCount = max(1, trimmedCmd.components(separatedBy: .newlines).count)

        return ApprovalCommandAnalysis(
            steps: steps,
            impacts: Array(allImpacts.prefix(5)),
            localizedReason: localized,
            triggerKeyword: triggerKeyword,
            rawCommandLength: trimmedCmd.count,
            rawLineCount: lineCount
        )
    }

    // MARK: - Quote-aware Shell Splitting

    private struct RawSegment {
        let connector: String?
        let command: String
    }

    /// Splits chained shell commands on unquoted `&&`, `||`, `;`, and newlines while respecting
    /// single/double quotes, backslash escapes, and `$(...)` command substitution depth.
    private static func splitShellSegments(_ command: String) -> [RawSegment] {
        guard !command.isEmpty else { return [] }

        let chars = Array(command)
        var segments: [RawSegment] = []
        var current = ""
        var pendingConnector: String? = nil

        var inSingle = false
        var inDouble = false
        var escaped = false
        var parenDepth = 0
        var i = 0

        func flush(nextConnector: String?) {
            let cleaned = current.trimmingCharacters(in: .whitespacesAndNewlines)
            if !cleaned.isEmpty {
                segments.append(RawSegment(connector: pendingConnector, command: cleaned))
                pendingConnector = nextConnector
            } else if pendingConnector == nil {
                pendingConnector = nextConnector
            }
            current = ""
        }

        while i < chars.count {
            let c = chars[i]

            if escaped {
                current.append(c)
                escaped = false
                i += 1
                continue
            }

            if c == "\\" && !inSingle {
                escaped = true
                current.append(c)
                i += 1
                continue
            }

            if c == "'" && !inDouble {
                inSingle.toggle()
                current.append(c)
                i += 1
                continue
            }

            if c == "\"" && !inSingle {
                inDouble.toggle()
                current.append(c)
                i += 1
                continue
            }

            if !inSingle && !inDouble {
                if c == "(" {
                    parenDepth += 1
                    current.append(c)
                    i += 1
                    continue
                }
                if c == ")" && parenDepth > 0 {
                    parenDepth -= 1
                    current.append(c)
                    i += 1
                    continue
                }

                if parenDepth == 0 {
                    if c == "&", i + 1 < chars.count, chars[i + 1] == "&" {
                        flush(nextConnector: "&&")
                        i += 2
                        continue
                    }
                    if c == "|", i + 1 < chars.count, chars[i + 1] == "|" {
                        flush(nextConnector: "||")
                        i += 2
                        continue
                    }
                    if c == ";" {
                        flush(nextConnector: ";")
                        i += 1
                        continue
                    }
                    if c == "\n" {
                        flush(nextConnector: "↵")
                        i += 1
                        continue
                    }
                }
            }

            current.append(c)
            i += 1
        }

        flush(nextConnector: nil)
        return segments
    }

    // MARK: - Impact Detection

    private struct ImpactRule {
        let id: String
        let label: String
        let keywords: [String]
        let severity: ApprovalCommandImpact.Severity
    }

    private static let impactRules: [ImpactRule] = [
        ImpactRule(id: "sudo", label: "提权执行", keywords: ["sudo", "doas", "su"], severity: .high),
        ImpactRule(id: "delete", label: "删除/清空", keywords: ["rm", "unlink", "rmdir", "truncate", "shred", "dd", "mkfs"], severity: .high),
        ImpactRule(id: "perm", label: "改权限", keywords: ["chmod", "chown", "chgrp", "setfacl"], severity: .high),
        ImpactRule(id: "power", label: "系统重启/关机", keywords: ["reboot", "shutdown", "poweroff", "halt"], severity: .high),
        ImpactRule(id: "service", label: "后台服务", keywords: ["launchctl", "systemctl", "service", "supervisorctl"], severity: .medium),
        ImpactRule(id: "container", label: "容器操作", keywords: ["docker", "docker-compose", "podman", "kubectl"], severity: .medium),
        ImpactRule(id: "process", label: "进程控制", keywords: ["kill", "pkill", "killall"], severity: .medium),
        ImpactRule(id: "package", label: "安装/包管理", keywords: ["brew", "apt", "apt-get", "yum", "dnf", "pacman", "pip", "pip3", "npm", "pnpm"], severity: .medium),
        ImpactRule(id: "network", label: "网络/传输", keywords: ["curl", "wget", "scp", "rsync", "ssh"], severity: .info),
        ImpactRule(id: "fs", label: "文件/目录", keywords: ["fs_write", "fs_patch", "mv", "cp", "mkdir", "ln", "tee"], severity: .info),
    ]

    private static func detectImpacts(in segment: String) -> [ApprovalCommandImpact] {
        var found: [ApprovalCommandImpact] = []
        for rule in impactRules {
            for kw in rule.keywords {
                if commandContainsToken(segment, keyword: kw) {
                    found.append(
                        ApprovalCommandImpact(
                            id: "\(rule.id):\(kw)",
                            label: rule.label,
                            keyword: kw,
                            severity: rule.severity
                        )
                    )
                    break
                }
            }
        }
        return found
    }

    static func commandContainsToken(_ segment: String, keyword: String) -> Bool {
        let escaped = NSRegularExpression.escapedPattern(for: keyword)
        let pattern = "(?:^|[\\s(\\|&;=/])\(escaped)(?:$|[\\s)\\|&;:/])"
        return segment.range(of: pattern, options: [.regularExpression, .caseInsensitive]) != nil
    }

    // MARK: - Trigger & Reason Localization

    private static func extractTriggerKeyword(from reason: String) -> String? {
        let patterns = [
            "high-risk command '([^']+)'",
            "destructive command '([^']+)'",
            "command '([^']+)'",
        ]
        for pattern in patterns {
            if let regex = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]),
               let match = regex.firstMatch(in: reason, range: NSRange(reason.startIndex..., in: reason)),
               match.numberOfRanges >= 2,
               let range = Range(match.range(at: 1), in: reason)
            {
                let kw = String(reason[range]).trimmingCharacters(in: .whitespacesAndNewlines)
                if !kw.isEmpty { return kw }
            }
        }
        if reason.range(of: "\\bsudo\\b", options: [.regularExpression, .caseInsensitive]) != nil {
            return "sudo"
        }
        return nil
    }

    private static func keywordChineseHint(_ keyword: String) -> String? {
        switch keyword.lowercased() {
        case "chmod": return "修改文件权限"
        case "chown", "chgrp": return "修改文件归属"
        case "rm", "unlink", "rmdir": return "删除文件或目录"
        case "sudo", "doas", "su": return "管理员提权执行"
        case "dd", "mkfs": return "底层磁盘写入"
        case "reboot", "shutdown", "poweroff", "halt": return "系统重启或关机"
        case "kill", "pkill", "killall": return "终止进程"
        case "launchctl", "systemctl", "service": return "变更系统服务"
        case "docker", "kubectl": return "变更容器或集群"
        case "nft", "iptables", "ip6tables", "ufw", "firewall-cmd": return "修改防火墙规则"
        default: return nil
        }
    }

    static func localizeReason(_ rawReason: String, triggerKeyword: String?, matchedRule: String?) -> String {
        let trimmed = rawReason.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return "" }

        // Preserve already-localized Chinese reasons as-is.
        if trimmed.range(of: "\\p{Han}", options: .regularExpression) != nil {
            return trimmed
        }

        let degradedSuffix = trimmed.localizedCaseInsensitiveContains("no active approval watcher")
            ? "（无活跃审批端，已降级为人工确认）"
            : ""

        if let kw = triggerKeyword,
           trimmed.localizedCaseInsensitiveContains("high-risk command")
        {
            if let hint = keywordChineseHint(kw) {
                return "命中高危命令 \(kw)（\(hint)），需人工确认\(degradedSuffix)"
            }
            return "命中高危命令 \(kw)，需人工确认\(degradedSuffix)"
        }

        if trimmed.localizedCaseInsensitiveContains("sudo")
            || trimmed.localizedCaseInsensitiveContains("privilege escalation")
        {
            return "包含 sudo 提权操作，需人工确认\(degradedSuffix)"
        }

        if trimmed.localizedCaseInsensitiveContains("write remote file") {
            let cleaned = trimmed.replacingOccurrences(
                of: "Write remote file ",
                with: "写入远端文件 ",
                options: [.caseInsensitive]
            )
            return "\(cleaned)\(degradedSuffix)"
        }

        if trimmed.localizedCaseInsensitiveContains("production") || matchedRule == "tier:prod" {
            return "生产主机策略要求所有变更人工确认\(degradedSuffix)"
        }

        if trimmed.localizedCaseInsensitiveContains("hardware") || matchedRule == "tier:hardware" {
            return "物理真机保护策略要求人工高警戒确认\(degradedSuffix)"
        }

        if trimmed.localizedCaseInsensitiveContains("high-risk") {
            return "命中高危操作策略，需人工明确确认\(degradedSuffix)"
        }

        if trimmed.localizedCaseInsensitiveContains("requires explicit confirmation")
            || trimmed.localizedCaseInsensitiveContains("requires explicit approval")
        {
            return "当前安全策略要求人工确认后执行\(degradedSuffix)"
        }

        return trimmed
    }
}
