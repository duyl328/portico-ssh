using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class TunnelsView : UserControl
{
    private DaemonClient? _client;
    private HostItem? _host;
    private string _mode = "local";
    private bool _showSystemPorts;
    private List<PortForwardRuleStatusModel> _lastRules = new();
    private List<ListeningPort> _lastPorts = new();

    public event Action<string>? ToastRequested;

    public TunnelsView()
    {
        InitializeComponent();
        UpdateModeUi();
    }

    public void Attach(DaemonClient client) => _client = client;

    public void SetHost(HostItem? host)
    {
        _host = host;
        TxtHeader.Text = host is null ? "端口转发与动态代理" : $"端口转发与代理 · {host.Name}";
        UpdateModeUi();
    }

    public void LoadFixture(List<PortForwardRuleStatusModel> rules, List<TunnelInfo> tunnels, List<ListeningPort> ports)
    {
        RenderSavedRules(rules);
        RenderTunnels(tunnels);
        RenderPorts(ports);
    }

    public async Task RefreshAsync()
    {
        if (_client is null) return;

        try
        {
            var rules = await _client.CallAsync<List<PortForwardRuleStatusModel>>("tunnel.rule_list");
            RenderSavedRules(rules);
        }
        catch { RenderSavedRules(new()); }

        try
        {
            var tunnels = await _client.CallAsync<List<TunnelInfo>>("ai.tunnel_list");
            RenderTunnels(tunnels);
        }
        catch { RenderTunnels(new()); }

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
            ToastRequested?.Invoke($"端口探测失败: {ex.Message}");
        }
    }

    private void RenderSavedRules(List<PortForwardRuleStatusModel> rules)
    {
        _lastRules = rules;
        SavedRulesPanel.Children.Clear();
        var visible = _host is null
            ? rules
            : rules.Where(r => string.Equals(r.Rule.HostId, _host.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        TxtSavedRulesTitle.Text = $"已保存的持久转发规则 ({visible.Count})";

        TunnelsRowBuilder.PopulatePersistentRules(
            SavedRulesPanel,
            visible,
            new TunnelRuleCallbacks(
                OnToggleActive: (id, active) => _ = ToggleRuleAsync(id, active),
                OnToggleAutoStart: (id, next) => _ = ToggleRuleAutoStartAsync(id, next),
                OnCopyAddress: val => { Clipboard.SetText(val); ToastRequested?.Invoke($"已复制 {val}"); },
                OnDelete: id => _ = DeleteRuleAsync(id)));
    }

    private void RenderTunnels(List<TunnelInfo> tunnels)
    {
        TunnelsPanel.Children.Clear();
        TxtTempTunnelsTitle.Text = $"临时回环隧道 ({tunnels.Count})";

        TunnelsRowBuilder.PopulateEphemeralTunnels(
            TunnelsPanel,
            tunnels,
            new EphemeralTunnelCallbacks(
                OnOpenInBrowser: localPort =>
                {
                    try { Process.Start(new ProcessStartInfo($"http://127.0.0.1:{localPort}") { UseShellExecute = true }); }
                    catch (Exception ex) { ToastRequested?.Invoke($"打开浏览器失败: {ex.Message}"); }
                },
                OnCopyAddress: addr => { Clipboard.SetText(addr); ToastRequested?.Invoke($"已复制 {addr}"); },
                OnClose: id => _ = CloseTunnelAsync(id)));
    }

    private void RenderPorts(List<ListeningPort> ports)
    {
        _lastPorts = ports;
        PortsPanel.Children.Clear();

        TunnelsRowBuilder.PopulateRemotePorts(
            PortsPanel,
            ports,
            hasHost: _host is not null,
            showSystemPorts: _showSystemPorts,
            new RemotePortCallbacks(
                OnToggleShowSystemPorts: show => { _showSystemPorts = show; RenderPorts(_lastPorts); },
                OnQuickMapLocal: (localPort, remotePort, svcName) => _ = OpenQuickLocalTunnelAsync(localPort, remotePort, svcName),
                OnPrefillForm: (localPort, remotePort, svcName) =>
                {
                    ModeLocalRadio.IsChecked = true;
                    LocalPortBox.Text = localPort.ToString();
                    RemoteHostBox.Text = "127.0.0.1";
                    RemotePortBox.Text = remotePort.ToString();
                    if (!string.IsNullOrWhiteSpace(svcName)) LabelBox.Text = $"{svcName} :{remotePort}";
                    LocalPortBox.Focus();
                }));
    }

    private async Task OpenQuickLocalTunnelAsync(int localPort, int remotePort, string? serviceName)
    {
        if (_client is null || _host is null) return;
        bool persistent = ChkSavePersistent.IsChecked == true;
        if (persistent)
        {
            await AddPersistentRuleAsync("local", localPort, "127.0.0.1", remotePort,
                string.IsNullOrWhiteSpace(serviceName) ? $"{_host.Name} :{remotePort}" : $"{serviceName} :{remotePort}");
            return;
        }
        try
        {
            await _client.CallRawAsync("ai.tunnel_open", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["local_port"] = localPort,
                ["remote_host"] = "127.0.0.1",
                ["remote_port"] = remotePort,
                ["ttl_secs"] = 3600
            });
            ToastRequested?.Invoke($"已开启 127.0.0.1:{localPort} → 127.0.0.1:{remotePort}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"隧道开启失败: {ex.Message}"); }
    }

    private async Task AddPersistentRuleAsync(string kind, int localPort, string remoteHost, int remotePort, string label)
    {
        if (_client is null || _host is null) return;
        string bindAddr = ChkBindLan.IsChecked == true ? "0.0.0.0" : "127.0.0.1";
        try
        {
            await _client.CallRawAsync("tunnel.rule_add", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["kind"] = kind,
                ["label"] = label,
                ["bind_address"] = bindAddr,
                ["local_port"] = localPort,
                ["remote_host"] = string.IsNullOrWhiteSpace(remoteHost) ? "127.0.0.1" : remoteHost,
                ["remote_port"] = kind == "dynamic_socks5" ? 0 : remotePort,
                ["auto_start"] = ChkAutoStart.IsChecked == true,
                ["start_now"] = true
            });
            ToastRequested?.Invoke($"已保存并启动规则「{label}」");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"创建转发规则失败: {ex.Message}"); }
    }

    private async Task ToggleRuleAutoStartAsync(string id, bool nextAutoStart)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("tunnel.rule_update_auto_start", new Dictionary<string, object?>
            {
                ["id"] = id,
                ["auto_start"] = nextAutoStart
            });
            ToastRequested?.Invoke(nextAutoStart ? "已开启自动恢复" : "已关闭自动恢复");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"切换自动恢复失败: {ex.Message}"); }
    }

    private async Task ToggleRuleAsync(string id, bool currentlyActive)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync(currentlyActive ? "tunnel.rule_stop" : "tunnel.rule_start",
                new Dictionary<string, object?> { ["id"] = id });
            ToastRequested?.Invoke(currentlyActive ? "已停止转发规则" : "已启动转发规则");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"规则操作失败: {ex.Message}");
            RenderSavedRules(_lastRules);
        }
    }

    private async Task DeleteRuleAsync(string id)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("tunnel.rule_remove", new Dictionary<string, object?> { ["id"] = id });
            ToastRequested?.Invoke("已删除持久转发规则");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"删除规则失败: {ex.Message}"); }
    }

    private async Task CloseTunnelAsync(string id)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("ai.tunnel_close", new Dictionary<string, object?> { ["id"] = id });
            ToastRequested?.Invoke("已关闭临时隧道");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"关闭隧道失败: {ex.Message}"); }
    }

    private void UpdateModeUi()
    {
        if (!IsInitialized || ModeLocalRadio is null || RemoteHostField is null || SocksPreviewBar is null) return;
        _mode = ModeSocks5Radio.IsChecked == true ? "dynamic_socks5"
            : ModeRemoteRadio.IsChecked == true ? "remote" : "local";

        bool isSocks = _mode == "dynamic_socks5";
        RemoteHostField.Visibility = isSocks ? Visibility.Collapsed : Visibility.Visible;
        RemotePortField.Visibility = isSocks ? Visibility.Collapsed : Visibility.Visible;
        RemoteHostGapCol.Width = isSocks ? new GridLength(0) : new GridLength(10);
        RemoteHostCol.Width = isSocks ? new GridLength(0) : new GridLength(1.1, GridUnitType.Star);
        RemotePortGapCol.Width = isSocks ? new GridLength(0) : new GridLength(10);
        RemotePortCol.Width = isSocks ? new GridLength(0) : new GridLength(116);

        SocksPreviewBar.Visibility = isSocks ? Visibility.Visible : Visibility.Collapsed;
        TxtLocalPortLabel.Text = _mode == "remote" ? "本机目标端口" : "本地监听端口";
        TxtRemotePortLabel.Text = _mode == "remote" ? "远端暴露端口" : "远端目标端口";

        string targetLabel = _host is null ? "远端" : _host.Name;
        TxtModeHint.Text = _mode switch
        {
            "dynamic_socks5" => $"通过 {targetLabel} 开启本地 SOCKS5 代理（支持远端 DNS 解析 socks5h）",
            "remote" => $"将本机服务暴露到 {targetLabel} 的指定端口（SSH -R）",
            _ => $"将 {targetLabel} 的远端服务安全映射到本地端口访问（SSH -L）"
        };

        if (isSocks && LocalPortBox.Text == "8080")
            LocalPortBox.Text = "1080";
        else if (!isSocks && LocalPortBox.Text == "1080")
            LocalPortBox.Text = "8080";

        UpdateOptionsUi();
    }

    private void UpdateOptionsUi()
    {
        if (!IsInitialized || ChkSavePersistent is null || BtnCreateTunnel is null || ChkAutoStart is null || TxtSocksPreview is null) return;
        bool persistent = ChkSavePersistent.IsChecked == true;
        ChkAutoStart.Visibility = persistent ? Visibility.Visible : Visibility.Collapsed;
        BtnCreateTunnel.Content = persistent ? "保存并启动" : "立即开启";

        string bind = ChkBindLan.IsChecked == true ? (HostMergeHelper.DetectPrimaryLanIpv4() ?? "0.0.0.0") : "127.0.0.1";
        string port = string.IsNullOrWhiteSpace(LocalPortBox.Text) ? "1080" : LocalPortBox.Text.Trim();
        TxtSocksPreview.Text = $"socks5h://{bind}:{port}   ·   export ALL_PROXY=socks5h://{bind}:{port}";
    }

    private void OnModeChanged(object sender, RoutedEventArgs e) => UpdateModeUi();
    private void OnOptionsChanged(object sender, RoutedEventArgs e) => UpdateOptionsUi();
    private void OnFieldTextChanged(object sender, TextChangedEventArgs e) => UpdateOptionsUi();

    private void OnCopySocksEnvClick(object sender, RoutedEventArgs e)
    {
        string bind = ChkBindLan.IsChecked == true ? (HostMergeHelper.DetectPrimaryLanIpv4() ?? "0.0.0.0") : "127.0.0.1";
        string port = string.IsNullOrWhiteSpace(LocalPortBox.Text) ? "1080" : LocalPortBox.Text.Trim();
        string cmd = $"export ALL_PROXY=socks5h://{bind}:{port}";
        Clipboard.SetText(cmd);
        ToastRequested?.Invoke($"已复制 {cmd}");
    }

    private async void OnOpenTunnelClick(object sender, RoutedEventArgs e)
    {
        if (_host is null)
        {
            ToastRequested?.Invoke("请先选择一台主机");
            return;
        }
        if (!int.TryParse(LocalPortBox.Text.Trim(), out int lp) || lp is < 1 or > 65535)
        {
            ToastRequested?.Invoke("请输入有效的端口（1–65535）");
            return;
        }
        if (_mode != "remote" && !HostMergeHelper.IsLocalPortAvailable(lp))
        {
            int freePort = HostMergeHelper.SuggestAvailableLocalPort(lp);
            LocalPortBox.Text = freePort.ToString();
            ToastRequested?.Invoke($"本机端口 :{lp} 已被占用，已自动切换为空闲端口 :{freePort}，请再次点击确认");
            return;
        }
        int rp = 0;
        if (_mode != "dynamic_socks5")
        {
            if (!int.TryParse(RemotePortBox.Text.Trim(), out rp) || rp is < 1 or > 65535)
            {
                ToastRequested?.Invoke("请输入有效的远端端口（1–65535）");
                return;
            }
        }

        string label = string.IsNullOrWhiteSpace(LabelBox.Text)
            ? (_mode == "dynamic_socks5" ? $"{_host.Name} · SOCKS5 :{lp}" : $"{_host.Name} :{lp}")
            : LabelBox.Text.Trim();

        if (ChkSavePersistent.IsChecked == true || _mode != "local")
        {
            await AddPersistentRuleAsync(_mode, lp, RemoteHostBox.Text.Trim(), rp, label);
        }
        else
        {
            if (_client is null) return;
            try
            {
                await _client.CallRawAsync("ai.tunnel_open", new Dictionary<string, object?>
                {
                    ["host"] = _host.Id,
                    ["local_port"] = lp,
                    ["remote_host"] = RemoteHostBox.Text.Trim(),
                    ["remote_port"] = rp,
                    ["ttl_secs"] = 3600
                });
                ToastRequested?.Invoke($"已开启 127.0.0.1:{lp} → {RemoteHostBox.Text.Trim()}:{rp}");
                await RefreshAsync();
            }
            catch (Exception ex) { ToastRequested?.Invoke($"开启隧道失败: {ex.Message}"); }
        }
    }

    private async void OnReconnectAllClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("tunnel.reconnect_all");
            ToastRequested?.Invoke("已重连所有自动恢复规则");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"重连失败: {ex.Message}"); }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
}
