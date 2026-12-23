import Darwin
import Foundation

enum DaemonError: LocalizedError {
    case socketCreateFailed
    case socketPathTooLong
    case connectFailed(String)
    case writeFailed
    case readFailed
    case rpcError(code: String, message: String)
    case invalidResponse
    case daemonBinaryNotFound

    var errorDescription: String? {
        switch self {
        case .socketCreateFailed: return "Failed to create local Unix socket"
        case .socketPathTooLong: return "Local socket path exceeds macOS limit"
        case .connectFailed(let path): return "Cannot connect to porticod at \(path)"
        case .writeFailed: return "Failed to send request to porticod"
        case .readFailed: return "No response from porticod"
        case .rpcError(_, let message): return message
        case .invalidResponse: return "Invalid JSON-RPC response from porticod"
        case .daemonBinaryNotFound: return "Cannot locate porticod binary"
        }
    }
}

private struct AnyEncodable: Encodable {
    private let _encode: (Encoder) throws -> Void
    init(_ wrapped: Encodable) {
        self._encode = { try wrapped.encode(to: $0) }
    }
    func encode(to encoder: Encoder) throws {
        try _encode(encoder)
    }
}

private struct IpcEnvelope<T: Decodable>: Decodable {
    let id: UInt64
    let result: T?
    let error: IpcErrorBody?
}

private struct IpcErrorBody: Decodable {
    let code: String
    let message: String
}

final class DaemonClient {
    typealias RpcInterceptor = (String, [String: Any]) async throws -> Data

    let dataDir: String
    let socketPath: String
    private var managedProcess: Process?
    private let lock = NSLock()
    private var nextId: UInt64 = 1
    private var _rpcInterceptor: RpcInterceptor?

    var rpcInterceptor: RpcInterceptor? {
        get {
            lock.lock()
            defer { lock.unlock() }
            return _rpcInterceptor
        }
        set {
            lock.lock()
            defer { lock.unlock() }
            _rpcInterceptor = newValue
        }
    }

    init(
        dataDir: String? = nil,
        socketPath: String? = nil,
        rpcInterceptor: RpcInterceptor? = nil
    ) {
        let env = ProcessInfo.processInfo.environment
        if let dataDir, !dataDir.isEmpty {
            self.dataDir = dataDir
        } else if let customDir = env["PORTICO_DATA_DIR"], !customDir.isEmpty {
            self.dataDir = customDir
        } else {
            let home = FileManager.default.homeDirectoryForCurrentUser.path
            self.dataDir = "\(home)/Library/Application Support/io.portico.portico"
        }

        if let socketPath, !socketPath.isEmpty {
            self.socketPath = socketPath
        } else if dataDir == nil, let customSock = env["PORTICO_SOCKET"], !customSock.isEmpty {
            self.socketPath = customSock
        } else {
            self.socketPath = "\(self.dataDir)/porticod.sock"
        }

        self._rpcInterceptor = rpcInterceptor
    }

    func ensureRunning() async throws {
        if rpcInterceptor != nil {
            return
        }
        if let status: DaemonStatus = try? await callInternal(
            "daemon.status",
            params: [String: String](),
            suppressErrorLog: true
        ) {
            guard let restartReason = staleDaemonRestartReason(status: status) else {
                return
            }
            ClientLogger.shared.warn(
                "ipc",
                "daemon.restart_stale",
                detail: "pid=\(status.pid) reason=\(restartReason)"
            )
            // Restart outdated/re-signed daemon so the child process inherits the active
            // Portico.app bundle signature and macOS Local Network privacy authorization.
            if status.pid > 1 {
                kill(pid_t(status.pid), SIGTERM)
                for _ in 0..<25 {
                    try? await Task.sleep(nanoseconds: 50_000_000)
                    if kill(pid_t(status.pid), 0) != 0 {
                        break
                    }
                }
            }
            try? FileManager.default.removeItem(atPath: socketPath)
        }

        guard let bin = locateDaemonBinary() else {
            ClientLogger.shared.error(
                "ipc",
                "daemon.start_failed",
                detail: "reason=binary_not_found",
                errorCode: "daemon_binary_not_found"
            )
            throw DaemonError.daemonBinaryNotFound
        }

        let startNs = DispatchTime.now().uptimeNanoseconds
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: bin)
        proc.arguments = ["--data-dir", dataDir, "--socket", socketPath]
        proc.standardOutput = FileHandle.nullDevice
        proc.standardError = FileHandle.nullDevice
        do {
            try proc.run()
        } catch {
            ClientLogger.shared.error(
                "ipc",
                "daemon.start_failed",
                detail: "bin=\(bin) error=\(error.localizedDescription)",
                errorCode: "daemon_spawn_failed"
            )
            throw error
        }

        ClientLogger.shared.info(
            "ipc",
            "daemon.spawn",
            detail: "bin=\(bin) pid=\(proc.processIdentifier)"
        )

        lock.withLock {
            self.managedProcess = proc
        }

        for _ in 0..<40 {
            try await Task.sleep(nanoseconds: 50_000_000)
            if (try? await callInternal(
                "daemon.status",
                params: [String: String](),
                suppressErrorLog: true
            ) as DaemonStatus) != nil {
                let elapsedMs = (DispatchTime.now().uptimeNanoseconds - startNs) / 1_000_000
                ClientLogger.shared.info(
                    "ipc",
                    "daemon.ready",
                    detail: "pid=\(proc.processIdentifier)",
                    durationMs: elapsedMs
                )
                return
            }
        }
        let elapsedMs = (DispatchTime.now().uptimeNanoseconds - startNs) / 1_000_000
        ClientLogger.shared.error(
            "ipc",
            "daemon.start_failed",
            detail: "reason=connect_timeout socket=\(socketPath) pid=\(proc.processIdentifier)",
            durationMs: elapsedMs,
            errorCode: "connect_failed"
        )
        throw DaemonError.connectFailed(socketPath)
    }

    private func staleDaemonRestartReason(status: DaemonStatus) -> String? {
        // Require modern protocol capabilities so older daemons from other worktrees are cleanly upgraded.
        let requiredCaps = [
            "ai_async_exec",
            "sftp_pipelined",
            "host_services",
            "host_services_ops",
            "command_suggestions"
        ]
        let missingCaps = requiredCaps.filter { !status.supports($0) }
        if !missingCaps.isEmpty {
            return "missing_capabilities:\(missingCaps.joined(separator: ","))"
        }
        // Never kill a healthy daemon that currently owns in-flight async jobs or active transfers,
        // otherwise in-memory async exec handles and output buffers would be wiped mid-session.
        if status.hasActiveBackgroundWork {
            return nil
        }
        guard let startedAt = Self.parseIso8601(status.started_at) else {
            return nil
        }
        let fm = FileManager.default
        var candidatePaths: [String] = []
        if let bin = locateDaemonBinary() {
            candidatePaths.append(bin)
        }
        if let appExe = Bundle.main.executableURL?.path {
            candidatePaths.append(appExe)
        }
        for path in candidatePaths {
            if let attrs = try? fm.attributesOfItem(atPath: path),
               let mtime = attrs[.modificationDate] as? Date,
               mtime.timeIntervalSince(startedAt) > 1.5
            {
                let name = URL(fileURLWithPath: path).lastPathComponent
                return "binary_newer_than_daemon:\(name)"
            }
        }
        return nil
    }

    private static func parseIso8601(_ raw: String) -> Date? {
        let withFrac = ISO8601DateFormatter()
        withFrac.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let d = withFrac.date(from: raw) {
            return d
        }
        let plain = ISO8601DateFormatter()
        plain.formatOptions = [.withInternetDateTime]
        return plain.date(from: raw)
    }

    func shutdownManagedDaemonIfAny() {
        lock.lock()
        let proc = managedProcess
        managedProcess = nil
        lock.unlock()
        if let proc, proc.isRunning {
            proc.terminate()
        }
    }

    func call<R: Decodable>(_ method: String, params: [String: Any] = [:]) async throws -> R {
        try await callInternal(method, params: params, suppressErrorLog: false)
    }

    private func callInternal<R: Decodable>(
        _ method: String,
        params: [String: Any],
        suppressErrorLog: Bool
    ) async throws -> R {
        if let interceptor = self.rpcInterceptor {
            if !params.isEmpty && !JSONSerialization.isValidJSONObject(params) {
                throw DaemonError.rpcError(
                    code: "invalid_params",
                    message: "RPC params for '\(method)' are not a valid JSON object"
                )
            }
            let data = try await interceptor(method, params)
            return try JSONDecoder().decode(R.self, from: data)
        }

        let startNs = DispatchTime.now().uptimeNanoseconds
        let reqId = nextRequestId()
        let payloadDict: [String: Any] = [
            "id": reqId,
            "method": method,
            "params": params
        ]
        var reqData = try JSONSerialization.data(withJSONObject: payloadDict, options: [])
        reqData.append(0x0A) // newline delimiter

        let sockPath = self.socketPath
        let responseData: Data
        do {
            responseData = try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Data, Error>) in
                DispatchQueue.global(qos: .userInitiated).async {
                    do {
                        let data = try Self.exchangeUnixSocket(path: sockPath, requestData: reqData)
                        cont.resume(returning: data)
                    } catch {
                        cont.resume(throwing: error)
                    }
                }
            }
        } catch {
            let durationMs = (DispatchTime.now().uptimeNanoseconds - startNs) / 1_000_000
            if !suppressErrorLog && method != "telemetry.event" {
                ClientLogger.shared.error(
                    "ipc",
                    "socket.error",
                    detail: "method=\(method) error=\(error.localizedDescription)",
                    durationMs: durationMs,
                    errorCode: Self.errorCode(for: error)
                )
            }
            throw error
        }

        let durationMs = (DispatchTime.now().uptimeNanoseconds - startNs) / 1_000_000
        let decoder = JSONDecoder()
        let envelope: IpcEnvelope<R>
        do {
            envelope = try decoder.decode(IpcEnvelope<R>.self, from: responseData)
        } catch {
            if !suppressErrorLog && method != "telemetry.event" {
                ClientLogger.shared.error(
                    "ipc",
                    "rpc.decode_error",
                    detail: "method=\(method) error=\(error.localizedDescription)",
                    durationMs: durationMs,
                    errorCode: "decode_error"
                )
            }
            throw error
        }

        if let err = envelope.error {
            if !suppressErrorLog && method != "telemetry.event" {
                ClientLogger.shared.error(
                    "ipc",
                    "rpc.error",
                    detail: "method=\(method) message=\(err.message)",
                    durationMs: durationMs,
                    errorCode: err.code
                )
            }
            throw DaemonError.rpcError(code: err.code, message: err.message)
        }
        guard let result = envelope.result else {
            if !suppressErrorLog && method != "telemetry.event" {
                ClientLogger.shared.error(
                    "ipc",
                    "rpc.error",
                    detail: "method=\(method) message=missing_result",
                    durationMs: durationMs,
                    errorCode: "invalid_response"
                )
            }
            throw DaemonError.invalidResponse
        }

        if durationMs > 1000 {
            ClientLogger.shared.warn(
                "ipc",
                "rpc.slow",
                detail: "method=\(method)",
                durationMs: durationMs
            )
        }
        return result
    }

    private static func errorCode(for error: Error) -> String {
        guard let daemonErr = error as? DaemonError else {
            return "ipc_error"
        }
        switch daemonErr {
        case .socketCreateFailed: return "socket_create_failed"
        case .socketPathTooLong: return "socket_path_too_long"
        case .connectFailed: return "connect_failed"
        case .writeFailed: return "write_failed"
        case .readFailed: return "read_failed"
        case .rpcError(let code, _): return code
        case .invalidResponse: return "invalid_response"
        case .daemonBinaryNotFound: return "daemon_binary_not_found"
        }
    }

    private func nextRequestId() -> UInt64 {
        lock.lock()
        defer { lock.unlock() }
        let id = nextId
        nextId += 1
        return id
    }

    private func locateDaemonBinary() -> String? {
        let fm = FileManager.default
        if let envBin = ProcessInfo.processInfo.environment["PORTICOD_BIN"], fm.isExecutableFile(atPath: envBin) {
            return envBin
        }

        let exeDir = Bundle.main.executableURL?.deletingLastPathComponent().path ?? ""
        let candidates = [
            "\(exeDir)/porticod",
            "\(fm.currentDirectoryPath)/target/release/porticod",
            "\(fm.currentDirectoryPath)/target/debug/porticod",
            "/usr/local/bin/porticod",
            "/opt/homebrew/bin/porticod"
        ]
        for path in candidates where fm.isExecutableFile(atPath: path) {
            return path
        }

        // Walk upward from executable path to find workspace target/{release,debug}/porticod.
        var url = URL(fileURLWithPath: exeDir)
        for _ in 0..<8 {
            let rel = url.appendingPathComponent("target/release/porticod").path
            if fm.isExecutableFile(atPath: rel) { return rel }
            let dbg = url.appendingPathComponent("target/debug/porticod").path
            if fm.isExecutableFile(atPath: dbg) { return dbg }
            url.deleteLastPathComponent()
        }
        return nil
    }

    private static func exchangeUnixSocket(path: String, requestData: Data) throws -> Data {
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { throw DaemonError.socketCreateFailed }
        defer { close(fd) }

        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let maxLen = MemoryLayout.size(ofValue: addr.sun_path)
        let bytes = Array(path.utf8)
        guard bytes.count < maxLen else { throw DaemonError.socketPathTooLong }

        withUnsafeMutablePointer(to: &addr.sun_path) { ptr in
            ptr.withMemoryRebound(to: CChar.self, capacity: maxLen) { cPtr in
                for (i, b) in bytes.enumerated() {
                    cPtr[i] = CChar(bitPattern: b)
                }
                cPtr[bytes.count] = 0
            }
        }

        let addrLen = socklen_t(MemoryLayout<sockaddr_un>.size)
        let connectRes = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                connect(fd, sockPtr, addrLen)
            }
        }
        guard connectRes == 0 else {
            throw DaemonError.connectFailed(path)
        }

        try requestData.withUnsafeBytes { rawBuf in
            guard let base = rawBuf.baseAddress else { return }
            var total = 0
            while total < requestData.count {
                let written = write(fd, base.advanced(by: total), requestData.count - total)
                if written <= 0 {
                    throw DaemonError.writeFailed
                }
                total += written
            }
        }

        var response = Data()
        var buffer = [UInt8](repeating: 0, count: 16_384)
        while true {
            let n = read(fd, &buffer, buffer.count)
            if n < 0 {
                if errno == EINTR {
                    continue
                }
                throw DaemonError.readFailed
            }
            if n == 0 {
                break
            }
            let chunk = buffer[0..<n]
            if let nlIdx = chunk.firstIndex(of: 0x0A) {
                response.append(contentsOf: buffer[0..<nlIdx])
                return response
            }
            response.append(contentsOf: chunk)
        }
        if response.isEmpty {
            throw DaemonError.readFailed
        }
        return response
    }
}
