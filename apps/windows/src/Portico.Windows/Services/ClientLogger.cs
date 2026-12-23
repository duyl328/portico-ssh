using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Portico.Windows.Models;

namespace Portico.Windows.Services;

/// <summary>
/// Thread-safe local structured JSONL logger, secret scrubber, and crash recorder
/// for the Windows WPF client. Never throws to callers.
/// </summary>
public sealed partial class ClientLogger
{
    public const long MaxDailyFileBytes = 30L * 1024 * 1024; // 30 MiB/day cap
    public const int DefaultRetentionDays = 14;
    private const int DefaultMaxDetailLen = 4096;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex PemBlockRegex = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex PemTruncatedRegex = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex SshKeyMaterialRegex = new(
        @"\b(ssh-(?:ed25519|rsa|dss)|ecdsa-sha2-nistp(?:256|384|521)|sk-ssh-ed25519@openssh\.com)\s+[A-Za-z0-9+/=]{16,}(?:\s+[^\r\n\s]+)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex BearerTokenRegex = new(
        @"\b(Bearer)\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex JsonSecretStringRegex = new(
        @"(""(?:[^""\\]*(?:password|passwd|passphrase|secret|token|api_?key|otp|totp|sudo_password|private_key|authorization)[^""\\]*)""\s*:\s*)""(?:\\.|[^""\\])*""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex JsonOtpNumberRegex = new(
        @"(""(?:[^""\\]*(?:otp|totp)[^""\\]*)""\s*:\s*)\d{4,10}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex KeyValueSecretRegex = new(
        @"(\b(?:sudo_password|passphrase|password|passwd|secret|api_?key|apikey|access_token|refresh_token|auth_token|askpass_token|token|totp|otp)\b\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s,;}\]]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex CliFlagSecretRegex = new(
        @"(--(?:password|passwd|passphrase|token|secret|api-?key|otp|totp)\s+)(?:""[^""]*""|'[^']*'|[^\s]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true
    };

    private readonly object _sync = new();
    private readonly string _dataDir;
    private readonly string _logsDir;
    private readonly string _pipeEndpoint;
    private readonly string _source;
    private readonly int _retentionDays;

    private string _currentDateKey = "";
    private long _currentFileBytes;

    public string DataDir => _dataDir;
    public string LogsDir => _logsDir;
    public string Source => _source;

    public ClientLogger(
        string dataDir,
        string? pipeEndpoint = null,
        string source = "windows-wpf",
        int retentionDays = DefaultRetentionDays)
    {
        _dataDir = dataDir;
        _logsDir = Path.Combine(dataDir, "logs");
        _pipeEndpoint = pipeEndpoint ?? "";
        _source = string.IsNullOrWhiteSpace(source) ? "windows-wpf" : source;
        _retentionDays = Math.Clamp(retentionDays, 1, 90);

        TryInitializeAndPrune();
    }

    /// <summary>
    /// Redacts private key blocks, credentials, tokens, OTP codes, and SSH key blobs before logging.
    /// </summary>
    public static string Sanitize(string? input, int maxLen = DefaultMaxDetailLen)
    {
        if (string.IsNullOrEmpty(input))
            return "";

        string s = input;
        try
        {
            s = PemBlockRegex.Replace(s, "[REDACTED_PRIVATE_KEY]");
            s = PemTruncatedRegex.Replace(s, "[REDACTED_PRIVATE_KEY]");
            s = SshKeyMaterialRegex.Replace(s, "$1 [REDACTED_KEY]");
            s = BearerTokenRegex.Replace(s, "$1 [REDACTED]");
            s = JsonSecretStringRegex.Replace(s, "$1\"[REDACTED]\"");
            s = JsonOtpNumberRegex.Replace(s, "$1\"[REDACTED]\"");
            s = KeyValueSecretRegex.Replace(s, "$1[REDACTED]");
            s = CliFlagSecretRegex.Replace(s, "$1[REDACTED]");
        }
        catch (RegexMatchTimeoutException)
        {
            s = "[REDACTED_TIMEOUT]";
        }

        if (maxLen > 0 && s.Length > maxLen)
        {
            s = maxLen >= 4 ? s[..(maxLen - 3)] + "..." : s[..maxLen];
        }
        return s;
    }

    public void Debug(string category, string eventName, string? detail = null, string? host = null, long? durationMs = null)
        => Log("debug", category, eventName, detail, host, durationMs);

    public void Info(string category, string eventName, string? detail = null, string? host = null, long? durationMs = null)
        => Log("info", category, eventName, detail, host, durationMs);

    public void Warn(string category, string eventName, string? detail = null, string? host = null, long? durationMs = null, string? errorCode = null)
        => Log("warn", category, eventName, detail, host, durationMs, errorCode);

    public void Error(string category, string eventName, string? detail = null, string? host = null, long? durationMs = null, string? errorCode = null)
        => Log("error", category, eventName, detail, host, durationMs, errorCode);

    public void Exception(string category, string eventName, Exception ex, string? host = null, string? context = null, string? errorCode = null)
    {
        string code = errorCode ?? (ex is DaemonException de ? de.Code : ex.GetType().Name);
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(context))
            sb.Append(context.Trim()).Append(" | ");
        sb.Append(FormatExceptionSummary(ex));
        Log("error", category, eventName, sb.ToString(), host, null, code);
    }

    public void Log(
        string level,
        string category,
        string eventName,
        string? detail = null,
        string? host = null,
        long? durationMs = null,
        string? errorCode = null)
    {
        try
        {
            DateTime utcNow = DateTime.UtcNow;
            string dateKey = utcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var entry = new TelemetryLogEntryModel
            {
                Ts = utcNow.ToString("O", CultureInfo.InvariantCulture),
                Level = NormalizeLevel(level),
                Category = string.IsNullOrWhiteSpace(category) ? "ui" : category.Trim(),
                Event = string.IsNullOrWhiteSpace(eventName) ? "unknown" : eventName.Trim(),
                DurationMs = durationMs is not null ? Math.Max(0, durationMs.Value) : null,
                Host = string.IsNullOrWhiteSpace(host) ? null : host.Trim(),
                Source = _source,
                ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? null : errorCode.Trim(),
                Detail = string.IsNullOrWhiteSpace(detail) ? null : Sanitize(detail, DefaultMaxDetailLen)
            };

            string line = JsonSerializer.Serialize(entry, PorticoJson.Options) + "\n";
            byte[] bytes = Utf8NoBom.GetBytes(line);

            lock (_sync)
            {
                Directory.CreateDirectory(_logsDir);
                string filePath = Path.Combine(_logsDir, $"windows-gui-{dateKey}.jsonl");

                if (!string.Equals(_currentDateKey, dateKey, StringComparison.Ordinal))
                {
                    _currentDateKey = dateKey;
                    _currentFileBytes = File.Exists(filePath) ? new FileInfo(filePath).Length : 0;
                    PruneOldLogsUnsafe(utcNow.Date);
                }

                if (_currentFileBytes + bytes.Length > MaxDailyFileBytes)
                    return;

                using var fs = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                fs.Write(bytes, 0, bytes.Length);
                _currentFileBytes += bytes.Length;
            }
        }
        catch
        {
            // Logging must never throw back into UI or background callers.
        }
    }

    public void AppendCrashReport(Exception ex, string origin)
    {
        try
        {
            string envJson = JsonSerializer.Serialize(CollectEnvironmentSnapshot(), IndentedJson);
            string sanitizedEx = Sanitize(ex.ToString(), maxLen: 32768);
            var sb = new StringBuilder();
            sb.Append("=== ").Append(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture))
              .Append(" | origin=").Append(string.IsNullOrWhiteSpace(origin) ? "unknown" : origin)
              .AppendLine(" ===");
            sb.AppendLine("--- Environment ---");
            sb.AppendLine(Sanitize(envJson, 4096));
            sb.AppendLine("--- Exception ---");
            sb.AppendLine(sanitizedEx);
            sb.AppendLine();

            lock (_sync)
            {
                Directory.CreateDirectory(_logsDir);
                string path = Path.Combine(_logsDir, "windows-gui-crashes.log");
                File.AppendAllText(path, sb.ToString(), Utf8NoBom);
            }
        }
        catch
        {
            // Ignore secondary I/O failures in crash hook.
        }
    }

    private void TryInitializeAndPrune()
    {
        try
        {
            lock (_sync)
            {
                Directory.CreateDirectory(_logsDir);
                DateTime today = DateTime.UtcNow.Date;
                _currentDateKey = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                string filePath = Path.Combine(_logsDir, $"windows-gui-{_currentDateKey}.jsonl");
                _currentFileBytes = File.Exists(filePath) ? new FileInfo(filePath).Length : 0;
                PruneOldLogsUnsafe(today);
            }
        }
        catch { }
    }

    private void PruneOldLogsUnsafe(DateTime todayUtc)
    {
        try
        {
            foreach (string file in Directory.GetFiles(_logsDir, "windows-gui-*.jsonl"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                const string prefix = "windows-gui-";
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string datePart = name[prefix.Length..];
                if (DateTime.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var fileDate))
                {
                    if ((todayUtc - fileDate.Date).TotalDays >= _retentionDays)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
        }
        catch { }
    }

    private static string NormalizeLevel(string? level) => (level ?? "info").Trim().ToLowerInvariant() switch
    {
        "debug" => "debug",
        "warn" or "warning" => "warn",
        "error" or "fatal" or "critical" => "error",
        _ => "info"
    };

    private static string FormatExceptionSummary(Exception ex)
    {
        var sb = new StringBuilder();
        Exception? cur = ex;
        int depth = 0;
        while (cur is not null && depth < 4)
        {
            if (depth > 0) sb.Append(" ---> ");
            sb.Append(cur.GetType().Name).Append(": ").Append(cur.Message);
            cur = cur.InnerException;
            depth++;
        }
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            var topFrames = ex.StackTrace
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Take(4);
            sb.Append(" | stack: ").Append(string.Join(" ; ", topFrames));
        }
        return sb.ToString();
    }
}
