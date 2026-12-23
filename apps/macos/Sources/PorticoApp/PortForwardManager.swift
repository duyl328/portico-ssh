import Darwin
import Foundation

enum PortForwardMode: String, CaseIterable, Identifiable {
    case localOnly
    case lanShared
    case targetHost
    case dynamicSocks5

    var id: String { rawValue }

    var title: String {
        switch self {
        case .localOnly: return "仅本机 (127.0.0.1)"
        case .lanShared: return "局域网共享 (0.0.0.0)"
        case .targetHost: return "映射到指定主机"
        case .dynamicSocks5: return "SOCKS5 代理 (-D)"
        }
    }

    var shortBadge: String {
        switch self {
        case .localOnly: return "本机"
        case .lanShared: return "内网共享"
        case .targetHost: return "跨机映射"
        case .dynamicSocks5: return "SOCKS5 -D"
        }
    }
}

enum PortForwardState: Equatable {
    case starting
    case running
    case failed(String)
}

struct PortForwardDraft: Identifiable, Equatable {
    let id = UUID()
    let sourceHost: Host
    var remoteTargetHost: String
    /// Optional pre-selected port (e.g., when opened from a specific Docker container port pill).
    /// When `nil`, opens straight into the host's live listening-port scanner without a blind default port.
    var remotePort: UInt16?
    var serviceLabel: String
}

/// Active managed SSH tunnel process (supports local loopback, direct LAN `0.0.0.0` sharing,
/// and cross-host relay onto any other managed target host via standard OpenSSH `-L` / `-R`).
final class ManagedPortForward: Identifiable, ObservableObject {
    let id = UUID()
    let sourceHost: Host
    let targetHost: Host?
    let mode: PortForwardMode
    let serviceLabel: String
    let remoteTargetHost: String
    let remotePort: UInt16
    let exposedPort: UInt16
    let bindAllInterfaces: Bool
    let accessHost: String
    let createdAt = Date()

    @Published var state: PortForwardState = .starting
    private var processes: [Process] = []

    var accessUrl: String {
        if mode == .dynamicSocks5 {
            return "socks5h://\(accessHost):\(exposedPort)"
        }
        return "http://\(accessHost):\(exposedPort)"
    }

    var routeSummary: String {
        switch mode {
        case .localOnly:
            return "\(sourceHost.name):\(remotePort)  →  127.0.0.1:\(exposedPort)"
        case .lanShared:
            return "\(sourceHost.name):\(remotePort)  →  \(accessHost):\(exposedPort) (局域网)"
        case .targetHost:
            let tgt = targetHost?.name ?? accessHost
            return "\(sourceHost.name):\(remotePort)  →  \(tgt):\(exposedPort)"
        case .dynamicSocks5:
            return "SOCKS5 \(accessHost):\(exposedPort)  →  \(sourceHost.name)"
        }
    }

    init(
        sourceHost: Host,
        targetHost: Host?,
        mode: PortForwardMode,
        serviceLabel: String,
        remoteTargetHost: String,
        remotePort: UInt16,
        exposedPort: UInt16,
        bindAllInterfaces: Bool,
        accessHost: String
    ) {
        self.sourceHost = sourceHost
        self.targetHost = targetHost
        self.mode = mode
        self.serviceLabel = serviceLabel
        self.remoteTargetHost = remoteTargetHost
        self.remotePort = remotePort
        self.exposedPort = exposedPort
        self.bindAllInterfaces = bindAllInterfaces
        self.accessHost = accessHost
    }

    func attach(processes: [Process]) {
        self.processes = processes
    }

    func terminate() {
        for proc in processes where proc.isRunning {
            proc.terminate()
        }
        processes.removeAll()
    }
}

/// Helper utilities for discovering the Mac's primary IPv4 LAN address and picking free local bridge ports.
enum LocalNetworkHelper {
    /// Returns the first active non-loopback IPv4 address on Wi-Fi/Ethernet (`en0`/`en1`/etc.)
    /// so LAN-shared port forwards immediately display a copyable URL for teammates.
    static func primaryLanIPv4() -> String? {
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return nil }
        defer { freeifaddrs(ifaddr) }

        var preferred: String?
        var fallback: String?

        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let current = ptr {
            let flags = Int32(current.pointee.ifa_flags)
            let isUp = (flags & IFF_UP) != 0 && (flags & IFF_RUNNING) != 0
            let isLoopback = (flags & IFF_LOOPBACK) != 0
            if isUp && !isLoopback, let addr = current.pointee.ifa_addr, addr.pointee.sa_family == UInt8(AF_INET) {
                var hostBuf = [CChar](repeating: 0, count: Int(NI_MAXHOST))
                if getnameinfo(
                    addr,
                    socklen_t(addr.pointee.sa_len),
                    &hostBuf,
                    socklen_t(hostBuf.count),
                    nil,
                    0,
                    NI_NUMERICHOST
                ) == 0 {
                    let ip = String(cString: hostBuf)
                    let ifName = String(cString: current.pointee.ifa_name)
                    if !ip.hasPrefix("169.254.") {
                        if ifName == "en0" || ifName == "en1" {
                            preferred = ip
                            break
                        } else if fallback == nil {
                            fallback = ip
                        }
                    }
                }
            }
            ptr = current.pointee.ifa_next
        }
        return preferred ?? fallback
    }

    /// Checks whether a local TCP port can currently be bound on this Mac (detects local conflicts).
    static func isLocalPortAvailable(_ port: UInt16, bindAll: Bool = false) -> Bool {
        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return false }
        defer { Darwin.close(fd) }

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr = in_addr(s_addr: bindAll ? INADDR_ANY : inet_addr("127.0.0.1"))

        let res = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        return res == 0
    }

    /// Suggests the nearest free local port starting from `preferred` (tries preferred, +10000, +1..+50, then ephemeral).
    static func suggestAvailableLocalPort(near preferred: UInt16, excluding: Set<UInt16> = []) -> UInt16 {
        if preferred >= 1024 && !excluding.contains(preferred) && isLocalPortAvailable(preferred, bindAll: true) {
            return preferred
        }
        if preferred <= 55000 {
            let shifted = preferred + 10000
            if !excluding.contains(shifted) && isLocalPortAvailable(shifted, bindAll: true) {
                return shifted
            }
        }
        let start = max(Int(preferred) + 1, 10000)
        for offset in 0..<50 {
            let candidate = start + offset
            if candidate <= 65535 {
                let p = UInt16(candidate)
                if !excluding.contains(p) && isLocalPortAvailable(p, bindAll: true) {
                    return p
                }
            }
        }
        return findFreeLocalPort() ?? max(preferred, 18080)
    }

    /// Allocates an ephemeral free TCP port on `127.0.0.1` for 2-hop cross-host port relay.
    static func findFreeLocalPort() -> UInt16? {
        let fd = Darwin.socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return nil }
        defer { Darwin.close(fd) }

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = 0
        addr.sin_addr = in_addr(s_addr: inet_addr("127.0.0.1"))

        let bound = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bound == 0 else { return nil }

        var outAddr = sockaddr_in()
        var outLen = socklen_t(MemoryLayout<sockaddr_in>.size)
        let gotName = withUnsafeMutablePointer(to: &outAddr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.getsockname(fd, $0, &outLen)
            }
        }
        guard gotName == 0 else { return nil }
        return UInt16(bigEndian: outAddr.sin_port)
    }

    /// Builds non-interactive background SSH tunnel command arguments & environment from a Portico `ConnectPlan`.
    static func spawnSshTunnel(
        plan: ConnectPlan,
        forwardFlag: String,
        forwardSpec: String,
        porticoBin: String,
        dataDir: String,
        socketPath: String,
        onExit: @escaping @Sendable (Int32, String) -> Void
    ) throws -> Process {
        // Strip `-t` (pseudo-TTY) and any remote command; keep auth/endpoint options cleanly.
        var sshArgs: [String] = [
            "-N",
            "-o", "ExitOnForwardFailure=yes",
            "-o", "BatchMode=no",
            forwardFlag, forwardSpec
        ]
        for arg in plan.ssh_args where arg != "-t" {
            sshArgs.append(arg)
        }

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/bin/ssh")
        proc.arguments = sshArgs

        var env = ProcessInfo.processInfo.environment
        if let sock = plan.agent_socket {
            env["SSH_AUTH_SOCK"] = sock
        }
        if let token = plan.askpass_token {
            env["PORTICO_ASKPASS_TOKEN"] = token
            env["PORTICO_DATA_DIR"] = dataDir
            env["PORTICO_SOCKET"] = socketPath
            env["SSH_ASKPASS"] = porticoBin
            env["SSH_ASKPASS_REQUIRE"] = "force"
            env["DISPLAY"] = "portico:0"
        }
        proc.environment = env

        let errPipe = Pipe()
        proc.standardInput = FileHandle.nullDevice
        proc.standardOutput = FileHandle.nullDevice
        proc.standardError = errPipe

        let hostName = plan.host_name
        proc.terminationHandler = { terminated in
            let errData = errPipe.fileHandleForReading.readDataToEndOfFile()
            let errText = String(data: errData, encoding: .utf8)?
                .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            if terminated.terminationStatus != 0 {
                ClientLogger.shared.warn(
                    "tunnel",
                    "ssh_tunnel.exited",
                    detail: "flag=\(forwardFlag) spec=\(forwardSpec) exit=\(terminated.terminationStatus) stderr=\(errText)",
                    host: hostName,
                    errorCode: "tunnel_exit_\(terminated.terminationStatus)"
                )
            }
            onExit(terminated.terminationStatus, errText)
        }

        try proc.run()
        ClientLogger.shared.info(
            "tunnel",
            "ssh_tunnel.spawn",
            detail: "flag=\(forwardFlag) spec=\(forwardSpec) pid=\(proc.processIdentifier)",
            host: hostName
        )
        return proc
    }
}
