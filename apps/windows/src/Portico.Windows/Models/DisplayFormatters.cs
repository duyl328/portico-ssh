using System.Text.RegularExpressions;

namespace Portico.Windows.Models;

public static partial class DisplayFormatters
{
    private static readonly string[] SizeUnits = ["B", "KiB", "MiB", "GiB", "TiB"];

    public static string FormatBytes(double? numBytes)
    {
        if (numBytes is null || double.IsNaN(numBytes.Value))
            return "—";
        double value = Math.Max(0, numBytes.Value);
        int idx = 0;
        while (value >= 1024.0 && idx < SizeUnits.Length - 1)
        {
            value /= 1024.0;
            idx++;
        }
        return idx == 0 ? $"{(long)value} B" : $"{value:F1} {SizeUnits[idx]}";
    }

    public static string FormatSpeed(double? bps)
    {
        if (bps is null || bps <= 0)
            return "0 B/s";
        return $"{FormatBytes(bps)}/s";
    }

    public static string FormatUptime(long? seconds)
    {
        if (seconds is null || seconds < 0)
            return "—";
        long s = seconds.Value;
        long days = s / 86400;
        long hours = (s % 86400) / 3600;
        long mins = (s % 3600) / 60;
        if (days > 0) return $"{days}d {hours}h";
        if (hours > 0) return $"{hours}h {mins}m";
        return $"{mins}m";
    }

    public static string HostDisplayGroup(HostItem host)
    {
        var raw = (host.Group ?? "").Trim();
        if (string.IsNullOrEmpty(raw) || raw.Equals("imported", StringComparison.OrdinalIgnoreCase))
            return "Hosts";
        return raw;
    }

    public static string PrimaryEndpointLabel(HostItem host)
    {
        if (host.Endpoints.Count == 0)
            return "—";
        var ep = host.Endpoints.FirstOrDefault(e => e.Locked)
            ?? host.Endpoints.OrderBy(e => e.Priority).First();
        return ep.Port != 22 ? $"{ep.Address}:{ep.Port}" : ep.Address;
    }

    public static string AuthDisplayLabel(HostAuthRef? auth)
    {
        if (auth is null) return "Auto Cascade";
        return auth.Type switch
        {
            "vault_secret" => "Vault Managed",
            "external_key_file" => "Local Key",
            _ => "Auto Cascade"
        };
    }

    public static string OsBadge(string? osName)
    {
        var lower = (osName ?? "").ToLowerInvariant();
        if (lower.Contains("windows")) return "WIN";
        if (lower.Contains("ubuntu") || lower.Contains("debian") || lower.Contains("linux") || lower.Contains("fedora") || lower.Contains("arch") || lower.Contains("jetson"))
            return "LNX";
        if (lower.Contains("mac") || lower.Contains("darwin")) return "MAC";
        if (lower.Contains("openwrt") || lower.Contains("router")) return "NET";
        return "SSH";
    }

    public static string RttSeverity(int? rttMs)
    {
        if (rttMs is null) return "muted";
        if (rttMs <= 25) return "ok";
        if (rttMs <= 120) return "warn";
        return "danger";
    }

    public static bool HostMatchesQuery(HostItem host, string? query)
    {
        var needle = (query ?? "").Trim();
        if (string.IsNullOrEmpty(needle))
            return true;
        var haystack = string.Join(" ", new[]
        {
            host.Name,
            host.Alias ?? "",
            host.Group ?? "",
            host.Username,
            string.Join(" ", host.Tags),
            host.Profile.Purpose ?? "",
            host.Profile.Hardware ?? "",
            string.Join(" ", host.Endpoints.Select(e => $"{e.Label} {e.Address}"))
        });
        return haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    public static List<RemoteFileEntry> SortRemoteEntries(IEnumerable<RemoteFileEntry> entries, bool showHidden)
    {
        return entries
            .Where(e => showHidden || !e.Name.StartsWith('.'))
            .OrderBy(e => !e.IsDir)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string StripAnsi(string text)
    {
        return AnsiRegex().Replace(text, "");
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled)]
    private static partial Regex AnsiRegex();
}
