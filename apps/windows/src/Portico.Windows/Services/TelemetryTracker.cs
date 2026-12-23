using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portico.Windows.Models;

namespace Portico.Windows.Services;

/// <summary>
/// Client telemetry, local structured JSONL + crash writer, merged log reader,
/// and 1-click diagnostic ZIP bundle exporter with offline fallback.
/// </summary>
public sealed class TelemetryTracker
{
    private readonly DaemonClient _client;
    private readonly string _source;

    public ClientLogger Logger { get; }

    public TelemetryTracker(DaemonClient client, ClientLogger? logger = null, string source = "windows-wpf")
    {
        _client = client;
        _source = string.IsNullOrWhiteSpace(source) ? "windows-wpf" : source;
        Logger = logger ?? client.Logger ?? new ClientLogger(client.DataDir, client.PipeEndpoint, _source);
    }

    public void Track(
        string kind,
        string? name = null,
        string? detail = null,
        long? durationMs = null,
        string? level = null,
        string? host = null,
        string? category = null)
    {
        string effectiveLevel = !string.IsNullOrWhiteSpace(level)
            ? level.Trim().ToLowerInvariant()
            : (kind is "crash" or "ui_error" ? "error" : "info");
        string effectiveCategory = !string.IsNullOrWhiteSpace(category)
            ? category.Trim()
            : kind switch
            {
                "crash" => "crash",
                "cold_start" => "lifecycle",
                _ => "ui"
            };
        string eventName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : kind;
        string? sanitizedDetail = string.IsNullOrWhiteSpace(detail) ? null : ClientLogger.Sanitize(detail, 4096);

        // Always persist locally first (full 4096-char scrubbed detail, no 320-char truncation).
        Logger.Log(effectiveLevel, effectiveCategory, eventName, sanitizedDetail, host, durationMs);

        var payload = new Dictionary<string, object?>
        {
            ["kind"] = kind,
            ["level"] = effectiveLevel,
            ["source"] = _source
        };
        if (!string.IsNullOrWhiteSpace(name))
            payload["name"] = name;
        if (!string.IsNullOrWhiteSpace(host))
            payload["host"] = host;
        if (!string.IsNullOrWhiteSpace(sanitizedDetail))
            payload["detail"] = sanitizedDetail;
        if (durationMs is not null)
            payload["duration_ms"] = Math.Max(0, durationMs.Value);

        _ = Task.Run(async () =>
        {
            try
            {
                await _client.CallRawAsync("telemetry.event", payload, TimeSpan.FromSeconds(3));
            }
            catch
            {
                // Best-effort telemetry forwarding never blocks UI.
            }
        });
    }

    public void TrackError(string name, string detail, string? host = null, string? category = "ui")
        => Track("ui_error", name, detail, level: "error", host: host, category: category);

    public void RecordCrash(Exception ex, string origin = "unknown")
    {
        string safeOrigin = string.IsNullOrWhiteSpace(origin) ? "unknown" : origin.Trim();
        Logger.Exception("crash", safeOrigin, ex);
        Logger.AppendCrashReport(ex, safeOrigin);

        string summary = ClientLogger.Sanitize($"{safeOrigin}: {ex.GetType().Name}: {ex.Message}", 1024);
        var payload = new Dictionary<string, object?>
        {
            ["kind"] = "crash",
            ["name"] = $"{safeOrigin}:{ex.GetType().Name}",
            ["level"] = "error",
            ["source"] = _source,
            ["detail"] = summary
        };
        _ = Task.Run(async () =>
        {
            try
            {
                await _client.CallRawAsync("telemetry.event", payload, TimeSpan.FromSeconds(2));
            }
            catch { }
        });
    }

    public async Task<DiagExportResultModel> ExportDiagnosticBundleAsync(string? userNote = null, bool revealInExplorer = true)
    {
        string? safeNote = string.IsNullOrWhiteSpace(userNote) ? null : ClientLogger.Sanitize(userNote.Trim(), 2048);
        var payload = new Dictionary<string, object?>
        {
            ["days"] = 7,
            ["format"] = "zip",
            ["client_env"] = Logger.CollectEnvironmentSnapshot()
        };
        if (!string.IsNullOrWhiteSpace(safeNote))
            payload["user_note"] = safeNote;

        DiagExportResultModel? result = null;
        try
        {
            JsonNode? res = await _client.CallRawAsync("telemetry.export_diag", payload, TimeSpan.FromSeconds(20));
            if (res is not null)
                result = res.Deserialize<DiagExportResultModel>(PorticoJson.Options);
        }
        catch (Exception ex)
        {
            Logger.Warn("ipc", "telemetry.export_diag.fallback", $"porticod export failed, using offline ZIP fallback: {ex.Message}");
        }

        if (result is null || string.IsNullOrWhiteSpace(result.OutputPath))
        {
            result = Logger.ExportOfflineZipFallback(safeNote);
            Logger.Info("lifecycle", "diag.exported_offline",
                $"path={Path.GetFileName(result.OutputPath)} files={result.FilesIncluded} bytes={result.BytesWritten}");
        }
        else
        {
            Logger.Info("lifecycle", "diag.exported",
                $"path={Path.GetFileName(result.OutputPath)} format={result.Format ?? "zip"} files={result.FilesIncluded} entries={result.LogEntriesIncluded} bytes={result.BytesWritten}");
        }

        if (revealInExplorer && !string.IsNullOrWhiteSpace(result.OutputPath) && File.Exists(result.OutputPath))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{result.OutputPath}\"")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Logger.Warn("ui", "explorer.reveal_failed", ex.Message);
            }
        }

        return result;
    }

    /// <summary>
    /// Combines daemon `telemetry.logs` and local `windows-gui-*.jsonl` entries, deduplicated and sorted newest first.
    /// </summary>
    public async Task<List<TelemetryLogEntryModel>> ReadMergedLogsAsync(int limit = 200)
    {
        int capped = Math.Clamp(limit, 1, 500);
        var localEntries = Logger.ReadRecentLocalLogs(capped);
        var daemonEntries = new List<TelemetryLogEntryModel>();

        try
        {
            daemonEntries = await _client.CallAsync<List<TelemetryLogEntryModel>>(
                "telemetry.logs",
                new Dictionary<string, object?> { ["limit"] = capped },
                TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            Logger.Warn("ipc", "telemetry.logs.read_failed", $"using local logs only: {ex.Message}");
        }

        var merged = new List<TelemetryLogEntryModel>(localEntries.Count + daemonEntries.Count);
        var seenExact = new HashSet<string>(StringComparer.Ordinal);
        var localIndex = new List<(DateTimeOffset Ts, string EventKey)>(localEntries.Count);

        foreach (var local in localEntries)
        {
            if (string.IsNullOrWhiteSpace(local.Source))
                local.Source = _source;
            string exactKey = BuildExactKey(local);
            if (seenExact.Add(exactKey))
            {
                merged.Add(local);
                if (TryParseTimestamp(local.Ts, out var dto))
                    localIndex.Add((dto, BuildClientMirrorKey(local)));
            }
        }

        foreach (var remote in daemonEntries)
        {
            if (string.IsNullOrWhiteSpace(remote.Source))
                remote.Source = "porticod";

            // Deduplicate client events mirrored to daemon via `telemetry.event` (prefer local full-detail record).
            if (string.Equals(remote.Source, _source, StringComparison.OrdinalIgnoreCase)
                && TryParseTimestamp(remote.Ts, out var remoteTs))
            {
                string mirrorKey = BuildClientMirrorKey(remote);
                bool alreadyLocal = localIndex.Any(l =>
                    string.Equals(l.EventKey, mirrorKey, StringComparison.OrdinalIgnoreCase)
                    && Math.Abs((l.Ts - remoteTs).TotalSeconds) <= 5.0);
                if (alreadyLocal)
                    continue;
            }

            if (seenExact.Add(BuildExactKey(remote)))
                merged.Add(remote);
        }

        merged.Sort((a, b) =>
        {
            bool pa = TryParseTimestamp(a.Ts, out var ta);
            bool pb = TryParseTimestamp(b.Ts, out var tb);
            if (pa && pb)
            {
                int cmp = tb.CompareTo(ta);
                if (cmp != 0) return cmp;
            }
            return string.Compare(b.Ts, a.Ts, StringComparison.Ordinal);
        });

        if (merged.Count > capped)
            merged.RemoveRange(capped, merged.Count - capped);
        return merged;
    }

    private static bool TryParseTimestamp(string? ts, out DateTimeOffset dto)
        => DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dto);

    private static string BuildExactKey(TelemetryLogEntryModel e)
        => $"{e.Ts}|{e.Source}|{e.Level}|{e.Category}|{e.Event}|{e.Host}|{e.Detail}";

    private static string BuildClientMirrorKey(TelemetryLogEntryModel e)
        => $"{e.Event}|{e.Host}";
}
