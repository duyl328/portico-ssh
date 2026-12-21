using System.Net.NetworkInformation;
using System.Net.Sockets;
using Portico.Windows.Models;

namespace Portico.Windows.Services;

public sealed record HostMergeSuggestion(HostItem Primary, HostItem Secondary, string Reason);

/// <summary>
/// Pure helper algorithms for smart duplicate-host merge detection and local network port/IP helpers.
/// Matches macOS `AppStore.mergeSuggestions` and `PortForwardManager` local port checks.
/// </summary>
public static class HostMergeHelper
{
    private static readonly string[] NetworkSuffixes =
    [
        "-lan", "-tailscale", "-ts", "-easytier", "-zerotier", "-zt", "-vpn", "-public", "-wan", "-local", "-intranet",
        "_lan", "_tailscale", "_ts", "_vpn", "_public", "_wan", "_local"
    ];

    public static string StripNetworkSuffix(string name)
    {
        string trimmed = (name ?? "").Trim();
        foreach (string suffix in NetworkSuffixes)
        {
            if (trimmed.Length > suffix.Length && trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return trimmed[..^suffix.Length].Trim();
        }
        return trimmed;
    }

    public static List<HostMergeSuggestion> DetectMergeSuggestions(IReadOnlyList<HostItem> hosts)
    {
        var suggestions = new List<HostMergeSuggestion>();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < hosts.Count; i++)
        {
            var a = hosts[i];
            if (claimed.Contains(a.Id)) continue;
            for (int j = i + 1; j < hosts.Count; j++)
            {
                var b = hosts[j];
                if (claimed.Contains(b.Id)) continue;

                // 1. Same trusted SSH host key fingerprint -> definitely the same physical/virtual machine
                if (!string.IsNullOrWhiteSpace(a.Fingerprint) &&
                    string.Equals(a.Fingerprint, b.Fingerprint, StringComparison.Ordinal))
                {
                    var (primary, secondary) = PickPrimary(a, b);
                    suggestions.Add(new HostMergeSuggestion(primary, secondary, "相同 SSH 主机指纹"));
                    claimed.Add(secondary.Id);
                    continue;
                }

                // 2. Same username + same base name after stripping network suffix (-lan / -tailscale / -vpn ...)
                if (string.Equals(a.Username, b.Username, StringComparison.OrdinalIgnoreCase))
                {
                    string baseA = StripNetworkSuffix(a.Name);
                    string baseB = StripNetworkSuffix(b.Name);
                    bool stripped = !string.Equals(baseA, a.Name, StringComparison.OrdinalIgnoreCase)
                                    || !string.Equals(baseB, b.Name, StringComparison.OrdinalIgnoreCase);
                    if (stripped && !string.IsNullOrWhiteSpace(baseA) &&
                        string.Equals(baseA, baseB, StringComparison.OrdinalIgnoreCase))
                    {
                        var (primary, secondary) = PickPrimary(a, b);
                        suggestions.Add(new HostMergeSuggestion(primary, secondary, $"同名多网段入口（{baseA}）"));
                        claimed.Add(secondary.Id);
                    }
                }
            }
        }
        return suggestions;
    }

    private static (HostItem Primary, HostItem Secondary) PickPrimary(HostItem a, HostItem b)
    {
        // Prefer the one with shorter base-like name or more endpoints
        if (a.Endpoints.Count != b.Endpoints.Count)
            return a.Endpoints.Count > b.Endpoints.Count ? (a, b) : (b, a);
        return a.Name.Length <= b.Name.Length ? (a, b) : (b, a);
    }

    public static bool IsLocalPortAvailable(int port)
    {
        if (port is < 1 or > 65535) return false;
        try
        {
            using var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static int SuggestAvailableLocalPort(int preferredPort)
    {
        if (IsLocalPortAvailable(preferredPort)) return preferredPort;
        for (int delta = 1; delta <= 40; delta++)
        {
            int cand = preferredPort + delta;
            if (cand <= 65535 && IsLocalPortAvailable(cand))
                return cand;
        }
        using var ep = new TcpListener(System.Net.IPAddress.Loopback, 0);
        ep.Start();
        int free = ((System.Net.IPEndPoint)ep.LocalEndpoint).Port;
        ep.Stop();
        return free;
    }

    public static string? DetectPrimaryLanIpv4()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("127.", StringComparison.Ordinal) || ip.StartsWith("169.254.", StringComparison.Ordinal))
                        continue;
                    return ip;
                }
            }
        }
        catch { }
        return null;
    }
}
