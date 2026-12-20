import AppKit
import Darwin
import Foundation
import Network

struct DiagnosticStepResult: Identifiable, Equatable {
    enum Status: Equatable {
        case pass
        case warn
        case fail
    }

    let id = UUID()
    let stage: String
    let status: Status
    let detail: String
}

struct HostDiagnosticReport: Equatable {
    let target: String
    let steps: [DiagnosticStepResult]
    let likelyLocalNetworkBlocked: Bool
    let summary: String
}

/// Triggers macOS Local Network privacy authorization cleanly via `Network.framework`
/// and runs a transparent 3-step connectivity check (ICMP Ping → TCP Port → SSH Banner).
enum ConnectionDiagnostics {
    static func isPrivateLanHost(_ address: String) -> Bool {
        let trimmed = address.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if trimmed.hasSuffix(".local") { return true }
        let parts = trimmed.split(separator: ".").compactMap { Int($0) }
        guard parts.count == 4 else { return false }
        let (a, b) = (parts[0], parts[1])
        return a == 10 || (a == 192 && b == 168) || (a == 172 && (16...31).contains(b))
    }

    /// Nudges macOS 15+/26+ to present the native "Portico wants to find and connect to devices
    /// on your local network" permission dialog from the main GUI process.
    static func triggerLocalNetworkPermissionPrompt(address: String, port: UInt16) {
        guard isPrivateLanHost(address), let nwPort = NWEndpoint.Port(rawValue: port) else { return }
        let conn = NWConnection(host: NWEndpoint.Host(address), port: nwPort, using: .tcp)
        let queue = DispatchQueue(label: "io.portico.local-network-trigger", qos: .utility)
        conn.stateUpdateHandler = { state in
            switch state {
            case .ready, .failed, .cancelled:
                conn.cancel()
            default:
                break
            }
        }
        conn.start(queue: queue)
        queue.asyncAfter(deadline: .now() + 1.5) {
            conn.cancel()
        }
    }

    static func openLocalNetworkSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_LocalNetwork") {
            NSWorkspace.shared.open(url)
        }
    }

    /// Runs a full 3-step non-blocking diagnostic against `address:port`:
    /// 1. ICMP Ping (`/sbin/ping -c 1 -t 2`)
    /// 2. Direct TCP socket connect (detects EHOSTUNREACH / ECONNREFUSED / timeout)
    /// 3. SSH banner read (`SSH-2.0-...`)
    static func diagnose(address: String, port: UInt16) async -> HostDiagnosticReport {
        if isPrivateLanHost(address) {
            triggerLocalNetworkPermissionPrompt(address: address, port: port)
        }

        return await Task.detached(priority: .userInitiated) {
            var steps: [DiagnosticStepResult] = []
            let isLan = isPrivateLanHost(address)

            // Step 1: ICMP Ping
            let pingResult = runPing(address: address)
            switch pingResult {
            case .reachable(let rtt):
                steps.append(DiagnosticStepResult(
                    stage: "1. ICMP Ping",
                    status: .pass,
                    detail: "主机网络层可达（延迟 \(rtt)）"
                ))
            case .unreachable(let msg):
                steps.append(DiagnosticStepResult(
                    stage: "1. ICMP Ping",
                    status: .warn,
                    detail: "Ping 无响应（\(msg)，部分服务器可能禁 Ping）"
                ))
            }

            // Step 2 & 3: TCP connect + SSH Banner
            let tcpResult = probeTcpAndBanner(address: address, port: port, timeoutMs: 1800)
            var likelyLocalNetBlocked = false
            let summary: String

            switch tcpResult {
            case .bannerOk(let rtt, let banner):
                steps.append(DiagnosticStepResult(
                    stage: "2. TCP 端口 \(String(port))",
                    status: .pass,
                    detail: "端口连通正常（\(String(rtt))ms）"
                ))
                steps.append(DiagnosticStepResult(
                    stage: "3. SSH 握手",
                    status: .pass,
                    detail: "远端 SSH 服务正常响应（\(banner)）"
                ))
                summary = "网络与 SSH 端口均正常，若仍连接失败请检查用户名、私钥路径或主机指纹。"

            case .tcpOpenNoBanner(let rtt):
                steps.append(DiagnosticStepResult(
                    stage: "2. TCP 端口 \(String(port))",
                    status: .pass,
                    detail: "TCP 端口已开放（\(String(rtt))ms）"
                ))
                steps.append(DiagnosticStepResult(
                    stage: "3. SSH 握手",
                    status: .warn,
                    detail: "端口未返回 SSH Banner，请确认端口 \(String(port)) 是否运行 sshd"
                ))
                summary = "端口可达但未收到 SSH 协议握手响应，请核对端口号或检查目标 sshd 状态。"

            case .refused:
                steps.append(DiagnosticStepResult(
                    stage: "2. TCP 端口 \(String(port))",
                    status: .fail,
                    detail: "连接被目标拒绝（ECONNREFUSED）"
                ))
                summary = "目标机器在线，但 \(String(port)) 端口未监听 SSH（请确认目标 sshd/Dropbear 已启动且端口正确）。"

            case .hostUnreachable(let code):
                steps.append(DiagnosticStepResult(
                    stage: "2. TCP 端口 \(String(port))",
                    status: .fail,
                    detail: "系统返回无路由/禁止访问（errno \(code)）"
                ))
                if isLan {
                    likelyLocalNetBlocked = true
                    if case .reachable = pingResult {
                        summary = "主机 Ping 可达，但 Portico 的局域网连接被 macOS「本地网络」权限拦截。请在「系统设置 → 隐私与安全性 → 本地网络」允许 Portico 后重试。"
                    } else {
                        summary = "局域网路由不可达或被 macOS「本地网络」权限拦截，请确认与目标在同一局域网并已授权 Portico 本地网络访问。"
                    }
                } else {
                    summary = "当前网络无到达 \(address) 的路由，请检查 VPN / 组网是否已开启。"
                }

            case .timeout:
                steps.append(DiagnosticStepResult(
                    stage: "2. TCP 端口 \(String(port))",
                    status: .fail,
                    detail: "连接超时（1.8s 无响应）"
                ))
                if case .reachable = pingResult {
                    summary = "主机 Ping 可达，但 \(String(port)) 端口无响应——大概率是目标防火墙（ufw/iptables/Windows 防火墙）拦截了该端口。"
                } else {
                    summary = "主机与端口均超时无响应，请检查设备是否开机、IP 是否变更或 VPN 是否连接。"
                }

            case .dnsFailed:
                steps.append(DiagnosticStepResult(
                    stage: "2. DNS 解析",
                    status: .fail,
                    detail: "无法解析主机名 \(address)"
                ))
                summary = "域名解析失败，请检查拼写或本机 DNS / 内网解析配置。"
            }

            return HostDiagnosticReport(
                target: "\(address):\(String(port))",
                steps: steps,
                likelyLocalNetworkBlocked: likelyLocalNetBlocked,
                summary: summary
            )
        }.value
    }

    private enum PingOutcome {
        case reachable(String)
        case unreachable(String)
    }

    private static func runPing(address: String) -> PingOutcome {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/sbin/ping")
        proc.arguments = ["-c", "1", "-t", "2", address]
        let outPipe = Pipe()
        let errPipe = Pipe()
        proc.standardOutput = outPipe
        proc.standardError = errPipe
        do {
            try proc.run()
            let outData = outPipe.fileHandleForReading.readDataToEndOfFile()
            let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
            proc.waitUntilExit()
            let outStr = String(data: outData, encoding: .utf8) ?? ""
            if proc.terminationStatus == 0 {
                if let range = outStr.range(of: "time="),
                   let end = outStr[range.upperBound...].range(of: " ms") {
                    let ms = String(outStr[range.upperBound..<end.lowerBound])
                    return .reachable("\(ms)ms")
                }
                return .reachable("正常")
            } else {
                let errStr = (String(data: errData, encoding: .utf8) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                return .unreachable(errStr.isEmpty ? "请求超时" : errStr)
            }
        } catch {
            return .unreachable(error.localizedDescription)
        }
    }

    private enum TcpBannerOutcome {
        case bannerOk(Int, String)
        case tcpOpenNoBanner(Int)
        case refused
        case hostUnreachable(Int32)
        case timeout
        case dnsFailed
    }

    private static func probeTcpAndBanner(address: String, port: UInt16, timeoutMs: Int32) -> TcpBannerOutcome {
        var hints = addrinfo()
        hints.ai_socktype = SOCK_STREAM
        hints.ai_family = AF_UNSPEC

        var resPtr: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(address, String(port), &hints, &resPtr) == 0, let first = resPtr else {
            return .dnsFailed
        }
        defer { freeaddrinfo(first) }

        let start = CFAbsoluteTimeGetCurrent()
        var lastOutcome: TcpBannerOutcome = .timeout
        var curr: UnsafeMutablePointer<addrinfo>? = first

        while let info = curr {
            let fd = socket(info.pointee.ai_family, info.pointee.ai_socktype, info.pointee.ai_protocol)
            if fd < 0 {
                curr = info.pointee.ai_next
                continue
            }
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
                    if soErr == 0 {
                        connected = true
                    } else if soErr == ECONNREFUSED {
                        lastOutcome = .refused
                    } else if soErr == EHOSTUNREACH || soErr == ENETUNREACH || soErr == EACCES || soErr == EPERM {
                        lastOutcome = .hostUnreachable(soErr)
                    } else {
                        lastOutcome = .timeout
                    }
                } else {
                    lastOutcome = .timeout
                }
            } else if !connected {
                let err = errno
                if err == ECONNREFUSED {
                    lastOutcome = .refused
                } else if err == EHOSTUNREACH || err == ENETUNREACH || err == EACCES || err == EPERM {
                    lastOutcome = .hostUnreachable(err)
                } else {
                    lastOutcome = .timeout
                }
            }

            if connected {
                let rttMs = max(1, Int((CFAbsoluteTimeGetCurrent() - start) * 1000))
                var readPfd = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
                if poll(&readPfd, 1, 900) > 0 {
                    var buf = [UInt8](repeating: 0, count: 160)
                    let n = recv(fd, &buf, buf.count, 0)
                    if n > 0 {
                        let text = String(decoding: buf[0..<n], as: UTF8.self)
                        if let firstLine = text.components(separatedBy: .newlines).first?.trimmingCharacters(in: .whitespacesAndNewlines),
                           firstLine.hasPrefix("SSH-") {
                            return .bannerOk(rttMs, firstLine)
                        }
                    }
                }
                return .tcpOpenNoBanner(rttMs)
            }

            curr = info.pointee.ai_next
        }

        return lastOutcome
    }
}
