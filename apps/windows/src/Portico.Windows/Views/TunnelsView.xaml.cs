using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Portico.Windows.Services;
using UiButton = Wpf.Ui.Controls.Button;
using ControlAppearance = Wpf.Ui.Controls.ControlAppearance;

namespace Portico.Windows.Views;

public partial class TunnelsView : UserControl
{
    private DaemonClient? _client;
    private HostItem? _host;
    private string _mode = "local";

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
        SavedRulesPanel.Children.Clear();
        var visible = _host is null
            ? rules
            : rules.Where(r => string.Equals(r.Rule.HostId, _host.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        TxtSavedRulesTitle.Text = $"已保存的持久转发规则（{visible.Count}）";

        if (visible.Count == 0)
        {
            var empty = MakeText("暂无持久转发规则。勾选「保存为持久规则」后，重启 Portico 或休眠唤醒均可自动恢复。", 12, "TextTertiaryBrush");
            empty.TextWrapping = TextWrapping.Wrap;
            empty.Margin = new Thickness(0, 4, 0, 4);
            SavedRulesPanel.Children.Add(empty);
            return;
        }

        for (int i = 0; i < visible.Count; i++)
        {
            if (i > 0) SavedRulesPanel.Children.Add(MakeDivider());
            var item = visible[i];
            var r = item.Rule;
            var row = MakeHoverRow();

            var dock = new DockPanel();
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var btnCopy = MakeActionBtn("复制地址", ControlAppearance.Secondary, new Thickness(0, 0, 5, 0));
            btnCopy.Click += (_, _) =>
            {
                string val = string.IsNullOrWhiteSpace(item.AccessUrl) ? r.RouteDescription : item.AccessUrl;
                Clipboard.SetText(val);
                ToastRequested?.Invoke($"已复制 {val}");
            };
            btns.Children.Add(btnCopy);

            var btnAuto = MakeActionBtn(r.AutoStart ? "自启: 开" : "自启: 关", ControlAppearance.Secondary, new Thickness(0, 0, 5, 0));
            btnAuto.ToolTip = "切换重启或休眠唤醒后是否自动恢复此转发规则";
            btnAuto.Click += async (_, _) => await ToggleRuleAutoStartAsync(r.Id, !r.AutoStart);
            btns.Children.Add(btnAuto);

            var btnToggle = MakeActionBtn(item.Active ? "停止" : "启动",
                item.Active ? ControlAppearance.Secondary : ControlAppearance.Primary, new Thickness(0, 0, 5, 0));
            btnToggle.Click += async (_, _) => await ToggleRuleAsync(r.Id, item.Active);
            btns.Children.Add(btnToggle);

            var btnDel = MakeActionBtn("删除", ControlAppearance.Secondary);
            btnDel.SetResourceReference(Control.ForegroundProperty, "BadgeDangerFgBrush");
            btnDel.Click += async (_, _) => await DeleteRuleAsync(r.Id);
            btns.Children.Add(btnDel);

            DockPanel.SetDock(btns, Dock.Right);
            dock.Children.Add(btns);

            var info = new StackPanel { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var nameTxt = MakeText(string.IsNullOrWhiteSpace(r.Label) ? r.KindLabel : r.Label, 12.5, "TextPrimaryBrush", FontWeights.SemiBold);
            nameTxt.Margin = new Thickness(0, 0, 6, 0);
            nameTxt.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Children.Add(nameTxt);

            // Calm active status pill (neutral LatencyPillBg + 5px emerald dot)
            if (item.Active)
                titleRow.Children.Add(BuildPill("运行中", "LatencyPillBgBrush", "LatencyPillFgBrush", "StatusOnlineBrush"));
            else
                titleRow.Children.Add(BuildPill("已停止", "LatencyPillBgBrush", "TextTertiaryBrush"));

            titleRow.Children.Add(BuildPill(r.KindFlag, "LatencyPillBgBrush", "GpuAccentBrush", mono: true));

            if (r.AutoStart)
                titleRow.Children.Add(BuildPill("自动恢复", "LatencyPillBgBrush", "TextSecondaryBrush"));

            info.Children.Add(titleRow);

            string sub = $"{r.RouteDescription}" + (item.Active && item.ActiveConnections > 0 ? $" · {item.ActiveConnections} 活跃连接" : "");
            var subTxt = MakeText(sub, 11.5, "TextSecondaryBrush", tabular: true);
            subTxt.Margin = new Thickness(0, 3, 0, 0);
            subTxt.TextTrimming = TextTrimming.CharacterEllipsis;
            info.Children.Add(subTxt);

            if (!string.IsNullOrWhiteSpace(item.LastError))
            {
                var errTxt = MakeText(item.LastError, 11, "BadgeDangerFgBrush");
                errTxt.Margin = new Thickness(0, 2, 0, 0);
                errTxt.TextWrapping = TextWrapping.Wrap;
                info.Children.Add(errTxt);
            }

            dock.Children.Add(info);
            row.Child = dock;
            SavedRulesPanel.Children.Add(row);
        }
    }

    private void RenderTunnels(List<TunnelInfo> tunnels)
    {
        TunnelsPanel.Children.Clear();
        TxtTempTunnelsTitle.Text = $"临时回环隧道（{tunnels.Count}）";
        if (tunnels.Count == 0)
        {
            var empty = MakeText("当前无临时隧道。", 12, "TextTertiaryBrush");
            empty.Margin = new Thickness(0, 4, 0, 4);
            TunnelsPanel.Children.Add(empty);
            return;
        }

        for (int i = 0; i < tunnels.Count; i++)
        {
            if (i > 0) TunnelsPanel.Children.Add(MakeDivider());
            var t = tunnels[i];
            var row = MakeHoverRow();
            var dock = new DockPanel();
            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var btnOpen = MakeActionBtn("浏览器打开", ControlAppearance.Secondary, new Thickness(0, 0, 6, 0));
            btnOpen.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo($"http://127.0.0.1:{t.LocalPort}") { UseShellExecute = true }); }
                catch { }
            };
            var btnClose = MakeActionBtn("关闭", ControlAppearance.Secondary);
            btnClose.SetResourceReference(Control.ForegroundProperty, "BadgeDangerFgBrush");
            btnClose.Click += async (_, _) => await CloseTunnelAsync(t.Id);
            btns.Children.Add(btnOpen);
            btns.Children.Add(btnClose);
            DockPanel.SetDock(btns, Dock.Right);
            dock.Children.Add(btns);

            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(MakeText($"127.0.0.1:{t.LocalPort} → {t.HostName} ({t.RemoteHost}:{t.RemotePort})",
                12.5, "TextPrimaryBrush", FontWeights.SemiBold, tabular: true));
            var meta = MakeText(t.TtlSecs is not null ? $"TTL {t.TtlSecs}s · id {t.Id}" : $"id {t.Id}",
                11, "TextTertiaryBrush", tabular: true);
            meta.Margin = new Thickness(0, 2, 0, 0);
            sp.Children.Add(meta);
            dock.Children.Add(sp);
            row.Child = dock;
            TunnelsPanel.Children.Add(row);
        }
    }

    private static readonly HashSet<int> SystemPorts = [22, 53, 68, 111, 135, 139, 445, 631, 5353];
    private bool _showSystemPorts;
    private List<ListeningPort> _lastPorts = new();

    private void RenderPorts(List<ListeningPort> ports)
    {
        _lastPorts = ports;
        PortsPanel.Children.Clear();
        if (ports.Count == 0)
        {
            var empty = MakeText(_host is null ? "请先选择主机以探测监听端口。" : "未探测到远端 TCP 监听端口。", 12, "TextTertiaryBrush");
            empty.Margin = new Thickness(0, 4, 0, 4);
            PortsPanel.Children.Add(empty);
            return;
        }

        int hiddenCount = ports.Count(p => SystemPorts.Contains(p.Port) || string.Equals(p.Process, "sshd", StringComparison.OrdinalIgnoreCase));
        var visible = _showSystemPorts
            ? ports
            : ports.Where(p => !SystemPorts.Contains(p.Port) && !string.Equals(p.Process, "sshd", StringComparison.OrdinalIgnoreCase)).ToList();

        if (hiddenCount > 0)
        {
            var chk = new CheckBox
            {
                Content = _showSystemPorts ? $"已显示系统端口（含 {hiddenCount} 个系统/SSH 端口）" : $"显示被隐藏的 {hiddenCount} 个系统端口（22/53/5353 等）",
                IsChecked = _showSystemPorts,
                FontSize = 11.5,
                Margin = new Thickness(0, 2, 0, 8)
            };
            chk.SetResourceReference(CheckBox.ForegroundProperty, "TextSecondaryBrush");
            chk.Checked += (_, _) => { _showSystemPorts = true; RenderPorts(_lastPorts); };
            chk.Unchecked += (_, _) => { _showSystemPorts = false; RenderPorts(_lastPorts); };
            PortsPanel.Children.Add(chk);
        }

        var ordered = visible.OrderBy(x => x.Port).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            if (i > 0) PortsPanel.Children.Add(MakeDivider());
            var p = ordered[i];
            bool localBusy = !HostMergeHelper.IsLocalPortAvailable(p.Port);
            int suggestedPort = localBusy ? HostMergeHelper.SuggestAvailableLocalPort(p.Port) : p.Port;
            var row = MakeHoverRow();
            var dock = new DockPanel();

            var btnFwd = MakeActionBtn(localBusy ? $"换 :{suggestedPort} 映射" : "映射 (-L)", ControlAppearance.Secondary);
            btnFwd.ToolTip = localBusy ? $"本机 :{p.Port} 已被占用，将自动改用空闲端口 :{suggestedPort}" : $"映射到本机 :{p.Port}";
            int remotePort = p.Port;
            string? svcName = p.Container ?? p.Process;
            btnFwd.Click += async (_, _) => await OpenQuickLocalTunnelAsync(suggestedPort, remotePort, svcName);
            DockPanel.SetDock(btnFwd, Dock.Right);
            dock.Children.Add(btnFwd);

            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            string label = $":{p.Port} ({p.Proto})";
            if (!string.IsNullOrWhiteSpace(p.Container)) label += $" · docker:{p.Container}";
            else if (!string.IsNullOrWhiteSpace(p.Process)) label += $" · {p.Process}";

            var portTxt = MakeText(label, 12.5, "TextPrimaryBrush", FontWeights.SemiBold, tabular: true);
            portTxt.VerticalAlignment = VerticalAlignment.Center;
            titleRow.Children.Add(portTxt);

            if (localBusy)
                titleRow.Children.Add(BuildPill("本机占用", "BadgeWarnBgBrush", "BadgeWarnFgBrush", margin: new Thickness(6, 0, 0, 0)));

            sp.Children.Add(titleRow);

            var bindTxt = MakeText($"监听 {p.BindAddress}" + (p.Pid is not null ? $" · pid {p.Pid}" : ""),
                11, "TextTertiaryBrush", tabular: true);
            bindTxt.Margin = new Thickness(0, 2, 0, 0);
            sp.Children.Add(bindTxt);
            dock.Children.Add(sp);
            row.Child = dock;
            PortsPanel.Children.Add(row);
        }
    }

    private Border MakeHoverRow()
    {
        var row = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 8, 6, 8), Background = Brushes.Transparent };
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        return row;
    }

    private Border BuildPill(string text, string bgKey, string fgKey, string? dotKey = null, bool mono = false, Thickness? margin = null)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = margin ?? new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (dotKey is not null)
        {
            var dot = new Ellipse { Width = 5, Height = 5, Margin = new Thickness(0, 0, 4.5, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty, dotKey);
            row.Children.Add(dot);
        }
        var tb = MakeText(text, 10.5, fgKey, FontWeights.Medium, mono: mono, tabular: true);
        tb.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(tb);
        pill.Child = row;
        return pill;
    }

    private TextBlock MakeText(string text, double size, string fgKey, FontWeight? weight = null, bool mono = false, bool tabular = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight ?? FontWeights.Normal
        };
        if (mono) tb.FontFamily = (FontFamily)FindResource("MonoFont");
        if (tabular) Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        return tb;
    }

    private static UiButton MakeActionBtn(string label, ControlAppearance appearance, Thickness? margin = null) => new()
    {
        Content = label,
        Appearance = appearance,
        Padding = new Thickness(9, 3, 9, 3),
        FontSize = 11,
        Margin = margin ?? new Thickness(0)
    };

    private static Border MakeDivider()
    {
        var sep = new Border { Height = 1 };
        sep.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
        return sep;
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
        catch (Exception ex) { ToastRequested?.Invoke($"规则操作失败: {ex.Message}"); }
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
        if (!IsInitialized || ModeLocalRadio is null || RemoteFieldsPanel is null || SocksPreviewBar is null) return;
        _mode = ModeSocks5Radio.IsChecked == true ? "dynamic_socks5"
            : ModeRemoteRadio.IsChecked == true ? "remote" : "local";

        RemoteFieldsPanel.Visibility = _mode == "dynamic_socks5" ? Visibility.Collapsed : Visibility.Visible;
        SocksPreviewBar.Visibility = _mode == "dynamic_socks5" ? Visibility.Visible : Visibility.Collapsed;
        TxtLocalPortLabel.Text = _mode == "remote" ? "本机目标端口" : "本地监听端口";
        TxtRemotePortLabel.Text = _mode == "remote" ? "远端暴露端口" : "远端目标端口";
        TxtModeHint.Text = _mode switch
        {
            "dynamic_socks5" => "开启本地 SOCKS5 代理（支持远端 DNS 解析 socks5h）",
            "remote" => "将本机服务暴露到远端主机端口（SSH -R）",
            _ => "将远端服务安全映射到本机端口访问（SSH -L）"
        };

        if (_mode == "dynamic_socks5" && LocalPortBox.Text == "8080")
            LocalPortBox.Text = "1080";
        else if (_mode != "dynamic_socks5" && LocalPortBox.Text == "1080")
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
