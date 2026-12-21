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

    /// <summary>Matches macOS `formatNetworkSpeed(_:)` for live host RX/TX indicators.</summary>
    public static string FormatNetworkSpeed(double? bytesPerSec)
    {
        if (bytesPerSec is null || double.IsNaN(bytesPerSec.Value) || bytesPerSec.Value < 0)
            return "—";
        double bps = bytesPerSec.Value;
        if (bps >= 1024.0 * 1024 * 1024) return $"{bps / (1024.0 * 1024 * 1024):F1} GB/s";
        if (bps >= 1024.0 * 1024) return $"{bps / (1024.0 * 1024):F1} MB/s";
        if (bps >= 1024.0) return $"{bps / 1024.0:F1} KB/s";
        return $"{bps:F0} B/s";
    }

    /// <summary>
    /// Matches macOS `AppStore.sshCommand(for:endpoint:)` and Rust `build_ssh_args_with_options`:
    /// isolates `~/.ssh/known_hosts` with `HostKeyAlias=portico-&lt;id&gt;` + `CheckHostIP=no` whenever
    /// a host has multiple endpoints or shares an IP:port with another registered device.
    /// </summary>
    public static string FormatSshCommand(
        HostItem host,
        HostSnapshot? snap,
        IReadOnlyList<HostItem> allHosts,
        HostEndpoint? endpoint = null)
    {
        string address = endpoint?.Address
            ?? snap?.ActiveEndpoint?.Address
            ?? host.Endpoints.FirstOrDefault()?.Address
            ?? "";
        int port = endpoint?.Port
            ?? snap?.ActiveEndpoint?.Port
            ?? host.Endpoints.FirstOrDefault()?.Port
            ?? 22;

        bool sharesEndpoint = !string.IsNullOrWhiteSpace(address) && allHosts.Any(other =>
            !string.Equals(other.Id, host.Id, StringComparison.OrdinalIgnoreCase) &&
            other.Endpoints.Any(ep =>
                string.Equals(ep.Address, address, StringComparison.OrdinalIgnoreCase) && ep.Port == port));

        var opts = new List<string>();
        if (host.Endpoints.Count > 1 || sharesEndpoint)
        {
            opts.Add($"-o HostKeyAlias=portico-{host.Id}");
            opts.Add("-o CheckHostIP=no");
        }
        if (port != 22)
        {
            opts.Add($"-p {port}");
        }
        string prefix = opts.Count == 0 ? "ssh" : "ssh " + string.Join(" ", opts);
        return $"{prefix} {host.Username}@{address}";
    }

    /// <summary>Matches macOS `AuthGuidanceCard.triedSummaryLine`.</summary>
    public static string FormatAuthGuidanceSummary(AuthFailureGuidance guidance)
    {
        if (guidance.VaultLocked)
            return "解锁密钥库后将自动匹配已存密钥";
        string? first = guidance.TriedSources.FirstOrDefault();
        if (!string.IsNullOrEmpty(first) && first.StartsWith("已绑定凭证", StringComparison.Ordinal))
            return $"{first}未匹配，请选择登录方式";
        return "本地密钥未匹配，请选择登录方式";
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

    public static string FormatRiskLabel(string? risk) => (risk ?? "").Trim().ToLowerInvariant() switch
    {
        "read_only" => "L1 只读",
        "controlled" => "L2 受控",
        "high_risk" => "L3 高危",
        _ => string.IsNullOrWhiteSpace(risk) ? "L2 受控" : risk
    };

    public static string FormatApprovalStateLabel(string? state) => (state ?? "").Trim().ToLowerInvariant() switch
    {
        "pending" or "pending_approval" => "待审批",
        "approved" => "已批准",
        "handed_over" => "终端接管",
        "rejected" => "已拒绝",
        "expired" => "已过期",
        _ => string.IsNullOrWhiteSpace(state) ? "未知" : state
    };

    public static string FormatAiStatusLabel(string? status) => (status ?? "").Trim().ToLowerInvariant() switch
    {
        "ok" or "approved" => "成功",
        "pending" or "pending_approval" => "待审批",
        "handed_over" => "终端接管",
        "rejected" => "已拒绝",
        "expired" => "已过期",
        "error" or "failed" => "失败",
        _ => string.IsNullOrWhiteSpace(status) ? "未知" : status
    };

    /// <summary>Returns semantic tone key: success | warning | handover | danger | muted.</summary>
    public static string ResolveAiStatusTone(string? status) => (status ?? "").Trim().ToLowerInvariant() switch
    {
        "ok" or "approved" => "success",
        "pending" or "pending_approval" => "warning",
        "handed_over" => "handover",
        "rejected" or "error" or "failed" => "danger",
        _ => "muted"
    };

    public static string StripAnsi(string text)
    {
        return AnsiRegex().Replace(text, "");
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled)]
    private static partial Regex AnsiRegex();
}
