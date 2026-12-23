using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Portico.Windows.Models;

namespace Portico.Windows.Services;

public sealed partial class ClientLogger
{
    public Dictionary<string, object?> CollectEnvironmentSnapshot()
    {
        var env = new Dictionary<string, object?>
        {
            ["source"] = _source,
            ["captured_at_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["os_version"] = Environment.OSVersion.ToString(),
            ["os_description"] = RuntimeInformation.OSDescription,
            ["os_architecture"] = RuntimeInformation.OSArchitecture.ToString(),
            ["process_architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["framework"] = RuntimeInformation.FrameworkDescription,
            ["app_version"] = typeof(ClientLogger).Assembly.GetName().Version?.ToString() ?? "0.1.0",
            ["executable_path"] = Environment.ProcessPath ?? AppContext.BaseDirectory,
            ["pid"] = Environment.ProcessId,
            ["data_dir"] = _dataDir,
            ["logs_dir"] = _logsDir,
            ["pipe_endpoint"] = _pipeEndpoint,
            ["processor_count"] = Environment.ProcessorCount,
            ["working_set_mb"] = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1),
            ["conpty_available"] = ConPtySession.IsConPtyAvailable()
        };

        try
        {
            env["webview2_runtime_version"] = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (Exception ex)
        {
            env["webview2_runtime_version"] = $"unavailable ({ex.GetType().Name})";
        }

        try
        {
            int monitors = GetSystemMetrics(80); // SM_CMONITORS
            if (monitors > 0)
                env["monitor_count"] = monitors;
        }
        catch { }

        try
        {
            if (Application.Current?.Dispatcher is { } disp && disp.CheckAccess() && Application.Current.MainWindow is { } mw)
            {
                var dpi = VisualTreeHelper.GetDpi(mw);
                env["dpi_scale_x"] = Math.Round(dpi.DpiScaleX, 2);
                env["dpi_scale_y"] = Math.Round(dpi.DpiScaleY, 2);
            }
            else
            {
                uint sysDpi = GetDpiForSystem();
                if (sysDpi > 0)
                    env["dpi_scale_system"] = Math.Round(sysDpi / 96.0, 2);
            }
        }
        catch { }

        try
        {
            env["primary_screen_width"] = SystemParameters.PrimaryScreenWidth;
            env["primary_screen_height"] = SystemParameters.PrimaryScreenHeight;
        }
        catch { }

        return env;
    }

    public List<TelemetryLogEntryModel> ReadRecentLocalLogs(int limit = 200)
    {
        int cappedLimit = Math.Clamp(limit, 1, 2000);
        var entries = new List<TelemetryLogEntryModel>();
        if (!Directory.Exists(_logsDir))
            return entries;

        DateTime today = DateTime.UtcNow.Date;
        string[] candidateFiles =
        [
            Path.Combine(_logsDir, $"windows-gui-{today.AddDays(-1):yyyy-MM-dd}.jsonl"),
            Path.Combine(_logsDir, $"windows-gui-{today:yyyy-MM-dd}.jsonl")
        ];

        foreach (string file in candidateFiles)
        {
            if (!File.Exists(file))
                continue;
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    try
                    {
                        var item = JsonSerializer.Deserialize<TelemetryLogEntryModel>(line, PorticoJson.Options);
                        if (item is not null)
                        {
                            if (string.IsNullOrWhiteSpace(item.Source))
                                item.Source = _source;
                            entries.Add(item);
                        }
                    }
                    catch
                    {
                        // Skip malformed line.
                    }
                }
            }
            catch
            {
                // Ignore read failure for individual log file.
            }
        }

        entries.Sort((a, b) => string.Compare(b.Ts, a.Ts, StringComparison.Ordinal));
        if (entries.Count > cappedLimit)
            entries.RemoveRange(cappedLimit, entries.Count - cappedLimit);
        return entries;
    }

    /// <summary>
    /// Packages scrubbed daemon & client logs + environment snapshot + optional user note into a ZIP
    /// directly from disk when `porticod` is unreachable.
    /// </summary>
    public DiagExportResultModel ExportOfflineZipFallback(string? userNote = null)
    {
        Directory.CreateDirectory(_dataDir);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string zipPath = Path.Combine(_dataDir, $"portico-diag-offline-{stamp}.zip");

        int filesIncluded = 0;
        int logEntriesIncluded = 0;
        int recentErrorsIncluded = 0;

        using (var zipStream = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false))
        {
            string envJson = Sanitize(JsonSerializer.Serialize(CollectEnvironmentSnapshot(), IndentedJson), 16384);
            WriteTextEntry(archive, "client_env.json", envJson);
            filesIncluded++;

            if (!string.IsNullOrWhiteSpace(userNote))
            {
                WriteTextEntry(archive, "user_note.txt", Sanitize(userNote.Trim(), 8192));
                filesIncluded++;
            }

            if (Directory.Exists(_logsDir))
            {
                foreach (string file in CollectDiagnosticLogFiles(_logsDir))
                {
                    string fileName = Path.GetFileName(file);
                    bool isJsonl = fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
                    bool isCrashFile = fileName.Contains("crash", StringComparison.OrdinalIgnoreCase)
                                    || fileName.Contains("panic", StringComparison.OrdinalIgnoreCase);

                    try
                    {
                        var entry = archive.CreateEntry($"logs/{fileName}", CompressionLevel.Optimal);
                        using var entryStream = entry.Open();
                        using var writer = new StreamWriter(entryStream, Utf8NoBom);
                        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var reader = new StreamReader(fs, Encoding.UTF8);

                        string? line;
                        while ((line = reader.ReadLine()) is not null)
                        {
                            string clean = Sanitize(line, 16384);
                            writer.WriteLine(clean);
                            if (isJsonl && !string.IsNullOrWhiteSpace(clean))
                            {
                                logEntriesIncluded++;
                                if (clean.Contains("\"level\":\"error\"", StringComparison.OrdinalIgnoreCase)
                                    || clean.Contains("\"level\":\"warn\"", StringComparison.OrdinalIgnoreCase))
                                {
                                    recentErrorsIncluded++;
                                }
                            }
                            else if (isCrashFile && clean.StartsWith("===", StringComparison.Ordinal))
                            {
                                recentErrorsIncluded++;
                            }
                        }
                        filesIncluded++;
                    }
                    catch
                    {
                        // Skip unreadable file without failing bundle export.
                    }
                }
            }
        }

        ulong bytesWritten = File.Exists(zipPath) ? (ulong)new FileInfo(zipPath).Length : 0UL;
        return new DiagExportResultModel
        {
            OutputPath = zipPath,
            DaysIncluded = 7,
            LogEntriesIncluded = logEntriesIncluded,
            RecentErrorsIncluded = recentErrorsIncluded,
            BytesWritten = bytesWritten,
            FilesIncluded = filesIncluded,
            Format = "zip",
            IsOfflineFallback = true
        };
    }

    private static List<string> CollectDiagnosticLogFiles(string logsDir)
    {
        var result = new List<string>();
        DateTime cutoffUtc = DateTime.UtcNow.AddDays(-7);
        string[] patterns =
        [
            "porticod-*.jsonl",
            "porticod-trace-*.log",
            "windows-gui-*.jsonl"
        ];
        foreach (string pattern in patterns)
        {
            try
            {
                var recent = Directory.GetFiles(logsDir, pattern)
                    .Where(f => File.GetLastWriteTimeUtc(f) >= cutoffUtc)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Take(10);
                result.AddRange(recent);
            }
            catch { }
        }

        string[] staticFiles = ["porticod-panics.log", "windows-gui-crashes.log"];
        foreach (string name in staticFiles)
        {
            string full = Path.Combine(logsDir, name);
            if (File.Exists(full))
                result.Add(full);
        }
        return result;
    }

    private static void WriteTextEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Utf8NoBom);
        writer.Write(content);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}
