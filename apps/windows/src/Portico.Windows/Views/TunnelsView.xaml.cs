using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class TunnelsView : UserControl
{
    private DaemonClient? _client;
    private HostItem? _host;

    public event Action<string>? ToastRequested;

    public TunnelsView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client) => _client = client;

    public void SetHost(HostItem? host)
    {
        _host = host;
        TxtHeader.Text = host is null ? "Ports & Loopback Tunnels" : $"Ports · {host.Name}";
    }

    public async Task RefreshAsync()
    {
        if (_client is null) return;
        try
        {
            var tunnels = await _client.CallAsync<List<TunnelInfo>>("ai.tunnel_list");
            RenderTunnels(tunnels);
        }
        catch { }

        if (_host is null)
        {
            RenderPorts(new());
            return;
        }
        try
        {
            var ports = await _client.CallAsync<List<ListeningPort>>("host.listening_ports", new Dictionary<string, object?>
            {
                ["host"] = _host.Id
            });
            RenderPorts(ports);
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"Port discovery failed: {ex.Message}");
        }
    }

    private void RenderTunnels(List<TunnelInfo> tunnels)
    {
        TunnelsPanel.Children.Clear();
        if (tunnels.Count == 0)
        {
            TunnelsPanel.Children.Add(new TextBlock
            {
                Text = "No active loopback tunnels.",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 12
            });
            return;
        }

        foreach (var t in tunnels)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
                Background = (Brush)FindResource("SurfaceAltBgBrush")
            };
            var dock = new DockPanel();
            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            var btnOpen = new Button
            {
                Content = "Browser",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11,
                Margin = new Thickness(0, 0, 6, 0)
            };
            btnOpen.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo($"http://127.0.0.1:{t.LocalPort}") { UseShellExecute = true }); }
                catch { }
            };
            var btnClose = new Button
            {
                Content = "Close",
                Style = (Style)FindResource("DangerButton"),
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11
            };
            btnClose.Click += async (_, _) => await CloseTunnelAsync(t.Id);
            btns.Children.Add(btnOpen);
            btns.Children.Add(btnClose);
            DockPanel.SetDock(btns, Dock.Right);
            dock.Children.Add(btns);

            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = $"127.0.0.1:{t.LocalPort}  ->  {t.HostName} ({t.RemoteHost}:{t.RemotePort})",
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(new TextBlock
            {
                Text = t.TtlSecs is not null ? $"TTL {t.TtlSecs}s · id {t.Id}" : $"id {t.Id}",
                FontSize = 11,
                Foreground = (Brush)FindResource("TextMutedBrush")
            });
            dock.Children.Add(sp);
            row.Child = dock;
            TunnelsPanel.Children.Add(row);
        }
    }

    private void RenderPorts(List<ListeningPort> ports)
    {
        PortsPanel.Children.Clear();
        if (ports.Count == 0)
        {
            PortsPanel.Children.Add(new TextBlock
            {
                Text = _host is null ? "Select a host to discover listening ports." : "No listening TCP ports discovered.",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 12
            });
            return;
        }

        foreach (var p in ports.OrderBy(x => x.Port))
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 6),
                Background = (Brush)FindResource("SurfaceAltBgBrush")
            };
            var dock = new DockPanel();
            var btnFwd = new Button
            {
                Content = "Forward",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11
            };
            btnFwd.Click += async (_, _) => await OpenTunnelAsync(p.Port, "127.0.0.1", p.Port);
            DockPanel.SetDock(btnFwd, Dock.Right);
            dock.Children.Add(btnFwd);

            var sp = new StackPanel();
            string label = $":{p.Port} ({p.Proto})";
            if (!string.IsNullOrWhiteSpace(p.Container)) label += $" · docker:{p.Container}";
            else if (!string.IsNullOrWhiteSpace(p.Process)) label += $" · {p.Process}";
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(new TextBlock
            {
                Text = $"bind {p.BindAddress}" + (p.Pid is not null ? $" · pid {p.Pid}" : ""),
                FontSize = 11,
                Foreground = (Brush)FindResource("TextMutedBrush")
            });
            dock.Children.Add(sp);
            row.Child = dock;
            PortsPanel.Children.Add(row);
        }
    }

    private async Task OpenTunnelAsync(int localPort, string remoteHost, int remotePort)
    {
        if (_client is null || _host is null) return;
        try
        {
            await _client.CallRawAsync("ai.tunnel_open", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["local_port"] = localPort,
                ["remote_host"] = remoteHost,
                ["remote_port"] = remotePort,
                ["ttl_secs"] = 3600
            });
            ToastRequested?.Invoke($"Opened 127.0.0.1:{localPort} -> {remoteHost}:{remotePort}");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"Tunnel open failed: {ex.Message}");
        }
    }

    private async Task CloseTunnelAsync(string id)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("ai.tunnel_close", new Dictionary<string, object?> { ["id"] = id });
            ToastRequested?.Invoke("Tunnel closed");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"Close tunnel failed: {ex.Message}");
        }
    }

    private async void OnOpenTunnelClick(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(LocalPortBox.Text, out int lp) || !int.TryParse(RemotePortBox.Text, out int rp))
        {
            ToastRequested?.Invoke("Invalid port number");
            return;
        }
        await OpenTunnelAsync(lp, RemoteHostBox.Text.Trim(), rp);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
}
