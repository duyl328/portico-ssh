using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Views;

public partial class TerminalView : UserControl
{
    private sealed class TabEntry
    {
        public required string Id { get; init; }
        public required string Title { get; init; }
        public required string HostId { get; init; }
        public ConPtySession? Pty { get; init; }
        public StringBuilder Buffer { get; } = new();
    }

    private DaemonClient? _client;
    private HostItem? _host;
    private readonly List<TabEntry> _tabs = new();
    private string? _activeTabId;
    private string _terminalThemeId = "obsidian";
    private double _terminalFontSize = 12.5;

    public event Action<string>? ToastRequested;
    public event Action? SessionsListChanged;
    public event Action<string>? ExpandFullScreenRequested;
    public event Action? CollapseDrawerRequested;

    public string? ActiveSessionId => _activeTabId;
    public string ActiveSessionTitle => _tabs.FirstOrDefault(t => t.Id == _activeTabId)?.Title ?? (_host?.Name ?? "ConPTY Terminal");
    public string? ActiveSessionHostId => _tabs.FirstOrDefault(t => t.Id == _activeTabId)?.HostId ?? _host?.Id;

    public TerminalView()
    {
        InitializeComponent();
        OutputBox.Text = "点击「+ 新标签」启动原生 ConPTY 交互式 SSH 会话，或直接在下方输入命令执行。\r\n";
        RenderTabs();
    }

    public void Attach(DaemonClient client) => _client = client;

    public void SetDrawerMode(bool isDockedDrawer)
    {
        BtnExpandFull.Visibility = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;
        BtnCollapseDrawer.Visibility = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;
    }

    public List<SidebarTerminalEntry> GetSidebarEntries()
        => _tabs.Select(t => new SidebarTerminalEntry(t.Id, t.Title, t.HostId)).ToList();

    public bool SelectSession(string sessionId)
    {
        var tab = _tabs.FirstOrDefault(t => t.Id == sessionId);
        if (tab is null) return false;
        _activeTabId = tab.Id;
        RenderTabs();
        SyncActiveTabOutput();
        return true;
    }

    public bool SelectSessionForHost(string hostId)
    {
        var tab = _tabs.FirstOrDefault(t => t.HostId == hostId);
        if (tab is null) return false;
        _activeTabId = tab.Id;
        RenderTabs();
        SyncActiveTabOutput();
        return true;
    }

    public void CloseSession(string sessionId) => CloseTab(sessionId);

    public void ApplyTerminalAppearance(string themeId, double fontSize)
    {
        _terminalThemeId = string.IsNullOrWhiteSpace(themeId) ? "obsidian" : themeId;
        _terminalFontSize = Math.Clamp(fontSize, 10, 22);
        var palette = TerminalPalettes.Resolve(_terminalThemeId, ThemeManager.Current);
        TerminalSurface.Background = new SolidColorBrush(palette.Background);
        OutputBox.Foreground = new SolidColorBrush(palette.Foreground);
        OutputBox.FontSize = _terminalFontSize;
    }

    public void SetHost(HostItem? host) => _host = host;

    public void LoadQaFixture(HostItem host, string themeId)
    {
        _host = host;
        ApplyTerminalAppearance(themeId, 12.5);
        _tabs.Clear();
        var t1 = new TabEntry { Id = "qa-1", Title = $"{host.Name} · LAN", HostId = host.Id };
        t1.Buffer.AppendLine("Connected to 5090-gpu-lab via LAN (192.168.8.142:22, 14ms) · Named Pipe SSH Agent");
        t1.Buffer.AppendLine("Welcome to Ubuntu 26.04.1 LTS (GNU/Linux 7.0.0-14-generic x86_64)");
        t1.Buffer.AppendLine("");
        t1.Buffer.AppendLine("jimmy@5090-gpu-lab:~/src/portico-linux$ nvidia-smi --query-gpu=name,utilization.gpu,memory.used --format=csv");
        t1.Buffer.AppendLine("NVIDIA GeForce RTX 5090, 42 %, 11240 MiB / 32607 MiB");
        t1.Buffer.AppendLine("jimmy@5090-gpu-lab:~/src/portico-linux$ docker ps --format 'table {{.Names}}\\t{{.Status}}'");
        t1.Buffer.AppendLine("NAMES            STATUS");
        t1.Buffer.AppendLine("vllm-inference   Up 6 days");
        t1.Buffer.AppendLine("caddy-proxy      Up 12 days");
        t1.Buffer.Append("jimmy@5090-gpu-lab:~/src/portico-linux$ _");
        var t2 = new TabEntry { Id = "qa-2", Title = "gomami-jp · Public", HostId = "h-jp" };
        t2.Buffer.AppendLine("Connected to gomami-jp via Public (45.77.21.88:22, 42ms)");
        t2.Buffer.Append("root@gomami-jp:/srv/gateway# _");
        _tabs.Add(t1);
        _tabs.Add(t2);
        _activeTabId = t1.Id;
        RenderTabs();
        SyncActiveTabOutput();
        SessionsListChanged?.Invoke();
    }

    public async Task<string?> StartEmbeddedSessionAsync(HostItem? targetHost = null, string? workingDir = null)
    {
        var host = targetHost ?? _host;
        if (_client is null || host is null) return null;

        BtnNewConPty.IsEnabled = false;
        try
        {
            var payload = new Dictionary<string, object?> { ["host"] = host.Id };
            if (!string.IsNullOrWhiteSpace(workingDir))
                payload["working_dir"] = workingDir;

            var plan = await _client.CallAsync<ConnectPlan>("host.connect_plan", payload, TimeSpan.FromSeconds(20));
            string porticoBin = ResolvePorticoCliPath();

            var pty = new ConPtySession(host.Id, host.Name, $"{plan.Endpoint.Label} {plan.Endpoint.RttMs}ms");
            var entry = new TabEntry
            {
                Id = pty.SessionId,
                Title = $"{host.Name} · {plan.Endpoint.Label}",
                HostId = host.Id,
                Pty = pty
            };
            entry.Buffer.AppendLine($"[ConPTY] 正在连接 {plan.HostName} ({plan.Endpoint.Address}:{plan.Endpoint.Port}, {plan.Endpoint.RttMs}ms)…");

            pty.OutputReceived += chunk =>
            {
                string clean = DisplayFormatters.StripAnsi(chunk);
                Dispatcher.Invoke(() =>
                {
                    entry.Buffer.Append(clean);
                    if (entry.Buffer.Length > 120_000)
                        entry.Buffer.Remove(0, entry.Buffer.Length - 80_000);
                    if (_activeTabId == entry.Id)
                    {
                        OutputBox.AppendText(clean);
                        OutputBox.ScrollToEnd();
                    }
                });
            };
            pty.Exited += code =>
            {
                Dispatcher.Invoke(() =>
                {
                    string msg = $"\r\n[会话已退出，exit code {code}]\r\n";
                    entry.Buffer.Append(msg);
                    if (_activeTabId == entry.Id)
                    {
                        OutputBox.AppendText(msg);
                        OutputBox.ScrollToEnd();
                    }
                });
            };

            pty.StartSsh(plan, porticoBin, _client.DataDir, _client.PipeEndpoint);
            _tabs.Add(entry);
            _activeTabId = entry.Id;
            RenderTabs();
            SyncActiveTabOutput();
            SessionsListChanged?.Invoke();
            CmdBox.Focus();
            return entry.Id;
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"ConPTY 启动失败: {ex.Message}");
            return null;
        }
        finally
        {
            BtnNewConPty.IsEnabled = true;
        }
    }

    public async Task LaunchExternalTerminalAsync(string? workingDir = null, string? remoteCommand = null)
    {
        if (_client is null || _host is null) return;
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["terminal"] = "windows_terminal"
            };
            if (!string.IsNullOrWhiteSpace(workingDir))
                payload["working_dir"] = workingDir;
            if (!string.IsNullOrWhiteSpace(remoteCommand))
                payload["remote_command"] = remoteCommand;

            JsonNode? res = await _client.CallRawAsync("host.launch_terminal", payload);
            string used = res?["terminal_used"]?.GetValue<string>() ?? "Windows Terminal";
            ToastRequested?.Invoke($"已在 {used} 打开 {_host.Name}");
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"拉起外部终端失败: {ex.Message}");
        }
    }

    public void DisposeSessions()
    {
        foreach (var t in _tabs)
            t.Pty?.Dispose();
        _tabs.Clear();
    }

    private void RenderTabs()
    {
        SessionTabsPanel.Children.Clear();
        if (_tabs.Count == 0)
        {
            SessionTabsPanel.Children.Add(new TextBlock
            {
                Text = _host is null ? "暂无活跃终端" : $"{_host.Name} · Quick Exec 就绪",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                VerticalAlignment = VerticalAlignment.Center
            });
            TxtModeBadge.Text = "QUICK EXEC";
            return;
        }

        foreach (var tab in _tabs)
        {
            bool active = tab.Id == _activeTabId;
            var pill = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 3.5, 6, 3.5),
                Margin = new Thickness(0, 0, 5, 0),
                Cursor = Cursors.Hand,
                Background = active
                    ? new SolidColorBrush(Color.FromArgb(36, 255, 255, 255))
                    : new SolidColorBrush(Color.FromArgb(14, 255, 255, 255))
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(new TextBlock
            {
                Text = tab.Title,
                FontSize = 11.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = new SolidColorBrush(active ? Color.FromRgb(241, 245, 249) : Color.FromRgb(148, 163, 184)),
                VerticalAlignment = VerticalAlignment.Center
            });
            var closeLbl = new TextBlock
            {
                Text = "×",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontSize = 13,
                Margin = new Thickness(7, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                ToolTip = "关闭会话"
            };
            closeLbl.MouseLeftButtonDown += (_, ev) =>
            {
                ev.Handled = true;
                CloseTab(tab.Id);
            };
            sp.Children.Add(closeLbl);
            pill.Child = sp;
            pill.MouseLeftButtonDown += (_, _) =>
            {
                _activeTabId = tab.Id;
                RenderTabs();
                SyncActiveTabOutput();
                SessionsListChanged?.Invoke();
            };
            SessionTabsPanel.Children.Add(pill);
        }
        TxtModeBadge.Text = "CONPTY";
    }

    private void CloseTab(string tabId)
    {
        var tab = _tabs.FirstOrDefault(t => t.Id == tabId);
        if (tab is null) return;
        tab.Pty?.Dispose();
        _tabs.Remove(tab);
        if (_activeTabId == tabId)
            _activeTabId = _tabs.LastOrDefault()?.Id;
        RenderTabs();
        SyncActiveTabOutput();
        SessionsListChanged?.Invoke();
    }

    private void SyncActiveTabOutput()
    {
        var tab = _tabs.FirstOrDefault(t => t.Id == _activeTabId);
        if (tab is not null)
        {
            OutputBox.Text = tab.Buffer.ToString();
            OutputBox.ScrollToEnd();
        }
        else
        {
            OutputBox.Text = "点击「+ 新标签」启动原生 ConPTY 交互式 SSH 会话，或直接在下方输入命令执行。\r\n";
        }
    }

    private async Task SendInputOrQuickExecAsync(string command)
    {
        var activeTab = _tabs.FirstOrDefault(t => t.Id == _activeTabId);
        if (activeTab?.Pty is { IsRunning: true })
        {
            activeTab.Pty.SendInput(command + "\r");
            return;
        }
        await ExecuteQuickCommandAsync(command);
    }

    private async Task ExecuteQuickCommandAsync(string command)
    {
        if (_client is null || _host is null || string.IsNullOrWhiteSpace(command)) return;
        BtnRun.IsEnabled = false;
        OutputBox.AppendText($"\r\n$ [{_host.Name}] {command}\r\n");
        OutputBox.ScrollToEnd();
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["command"] = command,
                ["raw"] = true,
                ["sample_secs"] = 30
            };

            JsonNode? res = await _client.CallRawAsync("ai.exec", payload, TimeSpan.FromSeconds(40));
            if (res?["status"]?.GetValue<string>() == "pending_approval")
            {
                OutputBox.AppendText("[需要安全审批] 已进入 AI 安全审批队列。\r\n");
                ToastRequested?.Invoke("该指令需要安全审批");
                return;
            }
            var lines = res?["lines"]?.AsArray();
            if (lines is not null)
            {
                foreach (var l in lines)
                    OutputBox.AppendText(DisplayFormatters.StripAnsi(l?.GetValue<string>() ?? "") + "\r\n");
            }
            int? rc = res?["exit_code"]?.GetValue<int?>();
            if (rc is not null && rc != 0)
                OutputBox.AppendText($"[exit {rc}]\r\n");
            OutputBox.ScrollToEnd();
        }
        catch (Exception ex)
        {
            OutputBox.AppendText($"[error] {ex.Message}\r\n");
        }
        finally
        {
            BtnRun.IsEnabled = true;
        }
    }

    private static string ResolvePorticoCliPath()
    {
        string? selfPath = Environment.ProcessPath;
        bool IsSafeCli(string path) =>
            File.Exists(path) &&
            (selfPath is null || !string.Equals(System.IO.Path.GetFullPath(path), System.IO.Path.GetFullPath(selfPath), StringComparison.OrdinalIgnoreCase));

        string? daemon = DaemonClient.FindDaemonBinary();
        if (daemon is not null)
        {
            string sibling = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(daemon) ?? "", "portico.exe");
            if (IsSafeCli(sibling)) return sibling;
        }

        string relBin = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "bin", "portico.exe"));
        if (IsSafeCli(relBin)) return relBin;

        string localBin = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Portico", "bin", "portico.exe");
        if (IsSafeCli(localBin)) return localBin;

        return "portico.exe";
    }

    private async void OnNewSessionClick(object sender, RoutedEventArgs e) => await StartEmbeddedSessionAsync(_host, _host?.Profile.WorkDir);
    private async void OnLaunchWtClick(object sender, RoutedEventArgs e) => await LaunchExternalTerminalAsync(_host?.Profile.WorkDir);

    private void OnSendCtrlCClick(object sender, RoutedEventArgs e)
    {
        var activeTab = _tabs.FirstOrDefault(t => t.Id == _activeTabId);
        activeTab?.Pty?.SendInput("\x03");
    }

    private async void OnRunClick(object sender, RoutedEventArgs e)
    {
        string cmd = CmdBox.Text.Trim();
        if (string.IsNullOrEmpty(cmd)) return;
        CmdBox.Clear();
        await SendInputOrQuickExecAsync(cmd);
    }

    private async void OnCmdKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            string cmd = CmdBox.Text.Trim();
            CmdBox.Clear();
            await SendInputOrQuickExecAsync(cmd);
        }
    }

    private async void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string cmd)
            await SendInputOrQuickExecAsync(cmd);
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        var tab = _tabs.FirstOrDefault(t => t.Id == _activeTabId);
        tab?.Buffer.Clear();
        OutputBox.Clear();
    }

    private void OnExpandFullClick(object sender, RoutedEventArgs e)
    {
        if (_activeTabId is not null)
            ExpandFullScreenRequested?.Invoke(_activeTabId);
    }

    private void OnCollapseDrawerClick(object sender, RoutedEventArgs e) => CollapseDrawerRequested?.Invoke();
}
