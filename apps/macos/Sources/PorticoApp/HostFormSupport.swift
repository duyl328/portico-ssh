import Darwin
import Foundation

struct ParsedSshTarget: Equatable {
    var username: String?
    var address: String?
    var port: String?
    var identityFile: String?
    var suggestedName: String?
}

enum QuickSshCommandParser {
    /// Returns true only when the user pasted or typed an SSH command / `user@host` / `host:port`
    /// expression rather than a plain IP address or hostname.
    static func shouldAutoParseOnEdit(_ raw: String) -> Bool {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return false }
        if trimmed.contains(" ") || trimmed.contains("@") || trimmed.hasPrefix("ssh://") {
            return true
        }
        return splitHostAndPort(trimmed) != nil
    }

    static func parse(_ raw: String) -> ParsedSshTarget? {
        let trimmed = raw
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: "ssh://", with: "")
        guard !trimmed.isEmpty else { return nil }

        let tokens = trimmed.split(whereSeparator: { $0.isWhitespace }).map(String.init)
        var result = ParsedSshTarget()
        var idx = 0

        while idx < tokens.count {
            let tok = tokens[idx]
            if tok == "-p", idx + 1 < tokens.count {
                let candidate = tokens[idx + 1]
                if !candidate.isEmpty, candidate.allSatisfy(\.isNumber) {
                    result.port = candidate
                }
                idx += 2
                continue
            }
            if tok.hasPrefix("-p"), tok.count > 2, tok.dropFirst(2).allSatisfy(\.isNumber) {
                result.port = String(tok.dropFirst(2))
                idx += 1
                continue
            }
            if tok == "-i", idx + 1 < tokens.count {
                result.identityFile = tokens[idx + 1]
                idx += 2
                continue
            }
            if !tok.hasPrefix("-") && tok != "ssh" {
                var hostPart = tok
                if tok.contains("@") {
                    let parts = tok.split(separator: "@", maxSplits: 1).map(String.init)
                    if parts.count == 2 {
                        if !parts[0].isEmpty { result.username = parts[0] }
                        hostPart = parts[1]
                    }
                }
                if let hp = splitHostAndPort(hostPart) {
                    hostPart = hp.host
                    result.port = hp.port
                } else if hostPart.hasPrefix("["), hostPart.hasSuffix("]"), hostPart.count > 2 {
                    hostPart = String(hostPart.dropFirst().dropLast())
                }
                if !hostPart.isEmpty, (tok.contains("@") || result.port != nil || tokens.count == 1 || tokens.first == "ssh") {
                    result.address = hostPart
                    result.suggestedName = hostPart
                }
            }
            idx += 1
        }

        if result.username == nil && result.address == nil && result.port == nil && result.identityFile == nil {
            return nil
        }
        return result
    }

    private static func splitHostAndPort(_ input: String) -> (host: String, port: String)? {
        if input.hasPrefix("["), let closeBracket = input.firstIndex(of: "]") {
            let host = String(input[input.index(after: input.startIndex)..<closeBracket])
            let afterBracket = input.index(after: closeBracket)
            guard afterBracket < input.endIndex, input[afterBracket] == ":" else { return nil }
            let port = String(input[input.index(after: afterBracket)...])
            guard !host.isEmpty, !port.isEmpty, port.allSatisfy(\.isNumber) else { return nil }
            return (host, port)
        }
        guard input.filter({ $0 == ":" }).count == 1 else { return nil }
        let parts = input.split(separator: ":", maxSplits: 1).map(String.init)
        guard parts.count == 2, !parts[0].isEmpty, !parts[1].isEmpty, parts[1].allSatisfy(\.isNumber) else {
            return nil
        }
        return (parts[0], parts[1])
    }
}

struct HostProbeTarget: Equatable, Sendable {
    let id: UUID
    let label: String
    let address: String
    let port: UInt16
}

struct HostEndpointProbeOutcome: Equatable, Sendable {
    let target: HostProbeTarget
    let rttMs: Int?
    let banner: String?
    let error: String?

    var reachable: Bool { rttMs != nil }
}

enum HostConnectionTestState: Equatable, Sendable {
    case idle
    case testing
    case success(summary: String, detail: String?)
    case failed(summary: String, detail: String?)
}

enum EndpointDraftHelper {
    /// Picks the next unused remembered label (case-insensitive), falling back to cyclic selection.
    static func nextLabel(existing: [EndpointDraft], remembered: [String]) -> String {
        let pool = remembered
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        guard !pool.isEmpty else { return "备用" }

        let used = existing.map { $0.label.trimmingCharacters(in: .whitespacesAndNewlines) }
        if let unused = pool.first(where: { candidate in
            !used.contains(where: { $0.caseInsensitiveCompare(candidate) == .orderedSame })
        }) {
            return unused
        }
        return pool[existing.count % pool.count]
    }

    @discardableResult
    static func moveUp(id: UUID, in endpoints: inout [EndpointDraft]) -> Bool {
        guard let idx = endpoints.firstIndex(where: { $0.id == id }), idx > 0 else {
            return false
        }
        endpoints.swapAt(idx, idx - 1)
        return true
    }

    static func validTargets(from endpoints: [EndpointDraft]) -> [HostProbeTarget] {
        endpoints.compactMap { draft in
            let addr = draft.address.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !addr.isEmpty else { return nil }
            let trimmedLabel = draft.label.trimmingCharacters(in: .whitespacesAndNewlines)
            let label = trimmedLabel.isEmpty ? "LAN" : trimmedLabel
            let port = UInt16(draft.port.trimmingCharacters(in: .whitespacesAndNewlines)) ?? 22
            return HostProbeTarget(id: draft.id, label: label, address: addr, port: port)
        }
    }
}

enum HostEndpointProbe {
    static func probeAll(_ targets: [HostProbeTarget], timeoutMs: Int32 = 1800) async -> [HostEndpointProbeOutcome] {
        guard !targets.isEmpty else { return [] }
        return await withTaskGroup(of: (Int, HostEndpointProbeOutcome).self) { group in
            for (idx, target) in targets.enumerated() {
                group.addTask(priority: .userInitiated) {
                    (idx, probeSingle(target, timeoutMs: timeoutMs))
                }
            }
            var ordered = Array<HostEndpointProbeOutcome?>(repeating: nil, count: targets.count)
            for await (idx, outcome) in group {
                ordered[idx] = outcome
            }
            return ordered.compactMap { $0 }
        }
    }

    static func summarize(_ outcomes: [HostEndpointProbeOutcome]) -> HostConnectionTestState {
        guard !outcomes.isEmpty else { return .idle }

        let detailLines = outcomes.map { item -> String in
            let endpointDesc = "\(item.target.label) (\(item.target.address):\(item.target.port))"
            if let rtt = item.rttMs {
                if let banner = item.banner, !banner.isEmpty {
                    return "\(endpointDesc): 可达 \(rtt)ms · \(banner)"
                }
                return "\(endpointDesc): 可达 \(rtt)ms"
            }
            return "\(endpointDesc): \(item.error ?? "不可达")"
        }
        let detail = detailLines.joined(separator: "\n")

        if outcomes.count == 1, let only = outcomes.first {
            if let rtt = only.rttMs {
                return .success(summary: "可达 · \(rtt)ms", detail: detail)
            }
            return .failed(summary: only.error ?? "不可达", detail: detail)
        }

        let reachable = outcomes.filter(\.reachable)
        if let preferred = reachable.first, let rtt = preferred.rttMs {
            return .success(
                summary: "\(reachable.count)/\(outcomes.count) 可达 · \(preferred.target.label) \(rtt)ms",
                detail: detail
            )
        }
        let primaryErr = outcomes.first?.error ?? "全部不可达"
        return .failed(summary: "全部不可达（\(primaryErr)）", detail: detail)
    }

    static func probeSingle(_ target: HostProbeTarget, timeoutMs: Int32 = 1800) -> HostEndpointProbeOutcome {
        var hints = addrinfo()
        hints.ai_socktype = SOCK_STREAM
        hints.ai_family = AF_UNSPEC
        var resPtr: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(target.address, String(target.port), &hints, &resPtr) == 0, let first = resPtr else {
            return HostEndpointProbeOutcome(target: target, rttMs: nil, banner: nil, error: "无法解析主机名")
        }
        defer { freeaddrinfo(first) }

        let start = CFAbsoluteTimeGetCurrent()
        var lastError = "连接超时"
        var curr: UnsafeMutablePointer<addrinfo>? = first
        while let info = curr {
            let fd = socket(info.pointee.ai_family, info.pointee.ai_socktype, info.pointee.ai_protocol)
            if fd < 0 { curr = info.pointee.ai_next; continue }
            defer { close(fd) }

            let flags = fcntl(fd, F_GETFL, 0)
            _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
            let rc = connect(fd, info.pointee.ai_addr, info.pointee.ai_addrlen)
            var connected = (rc == 0)
            if !connected && errno == EINPROGRESS {
                var pfd = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
                if poll(&pfd, 1, timeoutMs) > 0 {
                    var soErr: Int32 = 0
                    var len = socklen_t(MemoryLayout<Int32>.size)
                    getsockopt(fd, SOL_SOCKET, SO_ERROR, &soErr, &len)
                    connected = (soErr == 0)
                    if !connected { lastError = (soErr == ECONNREFUSED) ? "端口拒绝连接" : "无法连接主机" }
                } else {
                    lastError = "连接超时"
                }
            } else if !connected {
                lastError = (errno == ECONNREFUSED) ? "端口拒绝连接" : "网络不可达"
            }

            if connected {
                let rttMs = max(1, Int((CFAbsoluteTimeGetCurrent() - start) * 1000))
                var readPfd = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
                var banner: String?
                if poll(&readPfd, 1, 600) > 0 {
                    var buf = [UInt8](repeating: 0, count: 128)
                    let n = recv(fd, &buf, buf.count, 0)
                    if n > 0 {
                        banner = String(decoding: buf[0..<n], as: UTF8.self)
                            .components(separatedBy: .newlines).first?
                            .trimmingCharacters(in: .whitespacesAndNewlines)
                    }
                }
                return HostEndpointProbeOutcome(target: target, rttMs: rttMs, banner: banner, error: nil)
            }
            curr = info.pointee.ai_next
        }
        return HostEndpointProbeOutcome(target: target, rttMs: nil, banner: nil, error: lastError)
    }
}
