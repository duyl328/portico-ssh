using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portico.Windows.Models;

namespace Portico.Windows.Services;

public sealed class DaemonException : Exception
{
    public string Code { get; }

    public DaemonException(string message, string code = "ipc_error") : base(message)
    {
        Code = code;
    }
}

/// <summary>
/// Thread-safe line-delimited JSON-RPC client over Windows Named Pipes talking to Rust `porticod.exe`.
/// </summary>
public sealed class DaemonClient
{
    private const ulong FnvOffsetBasis = 0xcbf29ce484222325UL;
    private const ulong FnvPrime = 0x00000100000001b3UL;

    private long _nextId;
    private Process? _spawnedProcess;
    private const long SlowRpcThresholdMs = 1000;
    private static readonly HashSet<string> NoisyPollingMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "daemon.status",
        "ai.approvals",
        "ai.activity",
        "transfer.list",
        "telemetry.event",
        "telemetry.logs"
    };

    public string DataDir { get; }
    public string PipeEndpoint { get; }
    public TimeSpan DefaultTimeout { get; }
    public ClientLogger? Logger { get; private set; }

    public DaemonClient(string? dataDir = null, string? pipeEndpoint = null, TimeSpan? timeout = null, ClientLogger? logger = null)
    {
        DataDir = string.IsNullOrWhiteSpace(dataDir) ? ResolveDefaultDataDir() : dataDir;
        PipeEndpoint = string.IsNullOrWhiteSpace(pipeEndpoint) ? ResolveDefaultPipeEndpoint(DataDir) : pipeEndpoint;
        DefaultTimeout = timeout ?? TimeSpan.FromSeconds(25);
        Logger = logger;
    }

    public void AttachLogger(ClientLogger? logger) => Logger = logger;

    /// <summary>
    /// Matches Rust `directories::ProjectDirs::from("io", "portico", "portico").data_local_dir()` on Windows:
    /// `%LOCALAPPDATA%\portico\portico\data`.
    /// </summary>
    public static string ResolveDefaultDataDir()
    {
        var env = Environment.GetEnvironmentVariable("PORTICO_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return env.Trim();

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "portico", "portico", "data");
    }

    /// <summary>
    /// Matches Rust `portico_core::paths::stable_path_hash` (FNV-1a 64-bit over UTF-8 path bytes).
    /// </summary>
    public static ulong ComputeStablePathHash(string path)
    {
        ulong hash = FnvOffsetBasis;
        foreach (byte b in Encoding.UTF8.GetBytes(path))
        {
            hash ^= b;
            hash = unchecked(hash * FnvPrime);
        }
        return hash;
    }

    public static string ResolveDefaultPipeEndpoint(string dataDir)
    {
        var env = Environment.GetEnvironmentVariable("PORTICO_SOCKET");
        if (!string.IsNullOrWhiteSpace(env))
            return env.Trim();

        ulong hash = ComputeStablePathHash(dataDir);
        return $@"\\.\pipe\portico-daemon-{hash:x16}";
    }

    /// <summary>
    /// Extracts the pipe name segment expected by <see cref="NamedPipeClientStream"/> from `\\.\pipe\<name>`.
    /// </summary>
    public static string StripPipePrefix(string endpoint)
    {
        const string prefix = @"\\.\pipe\";
        if (endpoint.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return endpoint[prefix.Length..];
        return endpoint.TrimStart('\\');
    }

    public static string? FindDaemonBinary()
    {
        var envBin = Environment.GetEnvironmentVariable("PORTICO_DAEMON_BIN");
        if (!string.IsNullOrWhiteSpace(envBin) && File.Exists(envBin))
            return envBin;

        var exeDir = AppContext.BaseDirectory;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var candidates = new List<string>
        {
            Path.Combine(exeDir, "porticod.exe"),
            Path.GetFullPath(Path.Combine(exeDir, "..", "bin", "porticod.exe")),
            Path.Combine(localAppData, "Portico", "bin", "porticod.exe"),
            Path.Combine(localAppData, "Portico", "porticod.exe"),
            Path.Combine(userProfile, ".local", "bin", "porticod.exe"),
            Path.Combine(userProfile, ".cargo", "bin", "porticod.exe")
        };

        // Walk up from app output directory to locate workspace target/{release,debug}/porticod.exe
        var cur = new DirectoryInfo(exeDir);
        for (int i = 0; i < 7 && cur is not null; i++)
        {
            candidates.Add(Path.Combine(cur.FullName, "target", "release", "porticod.exe"));
            candidates.Add(Path.Combine(cur.FullName, "target", "debug", "porticod.exe"));
            cur = cur.Parent;
        }

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "porticod.exe");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static readonly string[] RequiredCapabilities = ["ai_async_exec", "sftp_pipelined"];

    /// <summary>
    /// Decides whether an already-running porticod.exe should be gracefully upgraded/restarted.
    /// Never restarts when active async jobs or transfers are in flight unless required capabilities are missing.
    /// </summary>
    public static bool ShouldRestartDaemon(DaemonStatus status, DateTime? binaryWriteUtc, DateTime? processStartUtc)
    {
        bool missingRequiredCap = status.Capabilities.Count > 0 &&
            RequiredCapabilities.Any(cap => !status.Capabilities.Contains(cap, StringComparer.OrdinalIgnoreCase));
        if (missingRequiredCap)
            return true;

        if (status.HasActiveBackgroundWork)
            return false;

        if (binaryWriteUtc is not null && processStartUtc is not null &&
            (binaryWriteUtc.Value - processStartUtc.Value) > TimeSpan.FromSeconds(2))
        {
            return true;
        }
        return false;
    }

    public async Task<DaemonStatus> EnsureRunningAsync(TimeSpan? waitBudget = null, CancellationToken ct = default)
    {
        var binary = FindDaemonBinary();
        try
        {
            var running = await CallAsync<DaemonStatus>("daemon.status", null, TimeSpan.FromSeconds(2), ct);
            if (binary is not null)
            {
                DateTime? binMtime = null;
                DateTime? procStart = null;
                try { binMtime = File.GetLastWriteTimeUtc(binary); } catch { }
                try
                {
                    if (running.Pid > 0)
                    {
                        using var proc = Process.GetProcessById((int)running.Pid);
                        procStart = proc.StartTime.ToUniversalTime();
                    }
                }
                catch { }

                if (ShouldRestartDaemon(running, binMtime, procStart))
                {
                    Logger?.Info("ipc", "daemon.restart_requested",
                        $"pid={running.Pid} version={running.Version} binary={binary} bin_mtime={binMtime:O} proc_start={procStart:O}");
                    try { await CallRawAsync("daemon.stop", null, TimeSpan.FromSeconds(2), ct); }
                    catch (Exception stopEx)
                    {
                        Logger?.Warn("ipc", "daemon.stop_failed", $"pid={running.Pid} err={stopEx.Message}");
                    }
                    await Task.Delay(350, ct);
                }
                else
                {
                    Logger?.Debug("ipc", "daemon.already_running", $"pid={running.Pid} version={running.Version}");
                    return running;
                }
            }
            else
            {
                Logger?.Debug("ipc", "daemon.already_running", $"pid={running.Pid} version={running.Version} (no local binary)");
                return running;
            }
        }
        catch (Exception ex)
        {
            Logger?.Debug("ipc", "daemon.probe_miss", $"launching local daemon: {ex.Message}");
        }

        if (binary is null)
        {
            Logger?.Error("ipc", "daemon.not_found", $"pipe={PipeEndpoint} data_dir={DataDir}", errorCode: "daemon_not_found");
            throw new DaemonException(
                "Could not locate porticod.exe. Build with `cargo build --release -p portico-daemon -p portico-cli` or run apps/windows/scripts/install.ps1.",
                "daemon_not_found");
        }

        Directory.CreateDirectory(DataDir);

        var psi = new ProcessStartInfo
        {
            FileName = binary,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(DataDir);
        psi.ArgumentList.Add("--socket");
        psi.ArgumentList.Add(PipeEndpoint);

        var spawnSw = Stopwatch.StartNew();
        _spawnedProcess = Process.Start(psi);
        Logger?.Info("ipc", "daemon.spawn", $"binary={binary} pid={_spawnedProcess?.Id} pipe={PipeEndpoint}");

        var deadline = DateTime.UtcNow + (waitBudget ?? TimeSpan.FromSeconds(6));
        Exception? lastErr = null;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (_spawnedProcess is not null && _spawnedProcess.HasExited)
            {
                int exitCode = _spawnedProcess.ExitCode;
                Logger?.Error("ipc", "daemon.exited_early",
                    $"binary={binary} exit_code={exitCode}",
                    durationMs: spawnSw.ElapsedMilliseconds,
                    errorCode: "daemon_exited_early");
                throw new DaemonException(
                    $"porticod.exe exited prematurely with code {exitCode}",
                    "daemon_exited_early");
            }
            try
            {
                var ready = await CallAsync<DaemonStatus>("daemon.status", null, TimeSpan.FromSeconds(1.5), ct);
                Logger?.Info("ipc", "daemon.ready",
                    $"pid={ready.Pid} version={ready.Version} hosts={ready.HostCount}",
                    durationMs: spawnSw.ElapsedMilliseconds);
                return ready;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                await Task.Delay(120, ct);
            }
        }

        Logger?.Error("ipc", "daemon.start_timeout",
            $"pipe={PipeEndpoint} last_err={lastErr?.Message}",
            durationMs: spawnSw.ElapsedMilliseconds,
            errorCode: "daemon_start_timeout");
        throw new DaemonException(
            $"Timed out waiting for porticod.exe at {PipeEndpoint}: {lastErr?.Message}",
            "daemon_start_timeout");
    }

    public async Task<T> CallAsync<T>(
        string method,
        object? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var node = await CallRawAsync(method, parameters, timeout, ct);
        if (node is null)
            return default!;
        return node.Deserialize<T>(PorticoJson.Options)
            ?? throw new DaemonException($"Failed to deserialize response for '{method}'", "deserialize_error");
    }

    public async Task<JsonNode?> CallRawAsync(
        string method,
        object? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        bool isTelemetryEvent = string.Equals(method, "telemetry.event", StringComparison.OrdinalIgnoreCase);

        long reqId = Interlocked.Increment(ref _nextId);
        var payloadObj = new Dictionary<string, object?>
        {
            ["id"] = reqId,
            ["method"] = method,
            ["params"] = parameters ?? new Dictionary<string, object?>()
        };
        string jsonLine = JsonSerializer.Serialize(payloadObj, PorticoJson.Options) + "\n";
        byte[] requestBytes = Encoding.UTF8.GetBytes(jsonLine);

        var effectiveTimeout = timeout ?? DefaultTimeout;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(effectiveTimeout);

        string pipeName = StripPipePrefix(PipeEndpoint);
        int connectMs = Math.Clamp((int)effectiveTimeout.TotalMilliseconds, 500, 15000);

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(connectMs, linkedCts.Token);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            if (!isTelemetryEvent)
            {
                if (string.Equals(method, "daemon.status", StringComparison.OrdinalIgnoreCase))
                    Logger?.Debug("ipc", "pipe.connect_failed", $"method={method} pipe={PipeEndpoint} err={ex.Message}", durationMs: sw.ElapsedMilliseconds);
                else
                    Logger?.Error("ipc", "pipe.connect_failed", $"method={method} pipe={PipeEndpoint} err={ex.Message}", durationMs: sw.ElapsedMilliseconds, errorCode: "connect_failed");
            }
            throw new DaemonException($"Cannot reach porticod at {PipeEndpoint}: {ex.Message}", "connect_failed");
        }

        string? line;
        try
        {
            await pipe.WriteAsync(requestBytes, linkedCts.Token);
            await pipe.FlushAsync(linkedCts.Token);

            using var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);
            line = await reader.ReadLineAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!isTelemetryEvent)
                Logger?.Error("ipc", "rpc.timeout", $"method={method} req_id={reqId} timeout_ms={(long)effectiveTimeout.TotalMilliseconds}", durationMs: sw.ElapsedMilliseconds, errorCode: "rpc_timeout");
            throw new DaemonException($"RPC '{method}' timed out after {(long)effectiveTimeout.TotalMilliseconds}ms", "rpc_timeout");
        }
        catch (IOException ex)
        {
            if (!isTelemetryEvent)
                Logger?.Error("ipc", "pipe.io_error", $"method={method} req_id={reqId} err={ex.Message}", durationMs: sw.ElapsedMilliseconds, errorCode: "pipe_io_error");
            throw new DaemonException($"IPC I/O error on '{method}': {ex.Message}", "pipe_io_error");
        }

        if (string.IsNullOrWhiteSpace(line))
        {
            if (!isTelemetryEvent)
                Logger?.Error("ipc", "rpc.empty_response", $"method={method} req_id={reqId}", durationMs: sw.ElapsedMilliseconds, errorCode: "empty_response");
            throw new DaemonException($"Empty response from porticod for '{method}'", "empty_response");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(line);
        }
        catch (JsonException ex)
        {
            if (!isTelemetryEvent)
                Logger?.Error("ipc", "rpc.invalid_json", $"method={method} req_id={reqId} err={ex.Message}", durationMs: sw.ElapsedMilliseconds, errorCode: "invalid_json");
            throw new DaemonException($"Invalid JSON from porticod: {ex.Message}", "invalid_json");
        }

        var errorNode = root?["error"];
        if (errorNode is not null)
        {
            string code = errorNode["code"]?.GetValue<string>() ?? "daemon_error";
            string msg = errorNode["message"]?.GetValue<string>() ?? "Unknown daemon error";
            if (!isTelemetryEvent)
                Logger?.Warn("ipc", "rpc.error", $"method={method} code={code} msg={msg}", durationMs: sw.ElapsedMilliseconds, errorCode: code);
            throw new DaemonException(msg, code);
        }

        long elapsedMs = sw.ElapsedMilliseconds;
        if (elapsedMs >= SlowRpcThresholdMs)
            Logger?.Warn("ipc", "rpc.slow", $"method={method} req_id={reqId}", durationMs: elapsedMs);
        else if (!NoisyPollingMethods.Contains(method))
            Logger?.Debug("ipc", "rpc.ok", $"method={method} req_id={reqId}", durationMs: elapsedMs);

        return root?["result"];
    }
}
