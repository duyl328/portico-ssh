using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;

namespace Portico.Windows.Services;

/// <summary>
/// Fire-and-forget client telemetry, local crash log writer, and 1-click diagnostic bundle export.
/// </summary>
public sealed class TelemetryTracker
{
    private readonly DaemonClient _client;
    private readonly string _logsDir;
    private readonly string _source;

    public TelemetryTracker(DaemonClient client, string source = "windows-wpf")
    {
        _client = client;
        _logsDir = Path.Combine(client.DataDir, "logs");
        _source = source;
    }

    public void Track(string kind, string? name = null, string? detail = null, long? durationMs = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["kind"] = kind,
            ["source"] = _source
        };
        if (!string.IsNullOrWhiteSpace(name))
            payload["name"] = name;
        if (!string.IsNullOrWhiteSpace(detail))
            payload["detail"] = detail.Length > 320 ? detail[..320] : detail;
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
                // Best-effort telemetry never blocks UI.
            }
        });
    }

    public void TrackError(string name, string detail) => Track("ui_error", name, detail);

    public void RecordCrash(Exception ex)
    {
        string summary = $"{ex.GetType().Name}: {ex.Message}";
        Track("crash", ex.GetType().Name, summary);
        try
        {
            Directory.CreateDirectory(_logsDir);
            string path = Path.Combine(_logsDir, "windows-gui-crashes.log");
            File.AppendAllText(path, $"=== {DateTime.UtcNow:O} ===\r\n{ex}\r\n\r\n");
        }
        catch
        {
            // Ignore secondary I/O failures in crash hook.
        }
    }

    public async Task<string?> ExportDiagnosticBundleAsync(string? userNote = null, bool revealInExplorer = true)
    {
        var payload = new Dictionary<string, object?> { ["days"] = 7 };
        if (!string.IsNullOrWhiteSpace(userNote))
            payload["user_note"] = userNote.Trim();

        JsonNode? res = await _client.CallRawAsync("telemetry.export_diag", payload, TimeSpan.FromSeconds(15));
        string? outPath = res?["output_path"]?.GetValue<string>();
        if (revealInExplorer && !string.IsNullOrWhiteSpace(outPath) && File.Exists(outPath))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{outPath}\"")
                {
                    UseShellExecute = true
                });
            }
            catch
            {
                // Ignore Explorer launch failure.
            }
        }
        return outPath;
    }
}
