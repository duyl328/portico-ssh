using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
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
        public StringBuilder PlainBuffer { get; } = new();
        public List<byte> RawBuffer { get; } = new();
    }

    private DaemonClient? _client;
    private ClientLogger? _logger;
    private HostItem? _host;
    private readonly List<TabEntry> _tabs = new();
    private string? _activeTabId;
    private string _terminalThemeId = "obsidian";
    private double _terminalFontSize = 12.5;
    private bool _headlessFallback;
    private bool _quickBarPinned;

    private WebView2? _webView;
    private bool _webViewInitStarted;
    private bool _webViewReady;
    private bool _webViewFailed;
    private short _termCols = 120;
    private short _termRows = 32;

    public event Action<string>? ToastRequested;
    public event Action? SessionsListChanged;
    public event Action<string>? ExpandFullScreenRequested;
    public event Action? CollapseDrawerRequested;

    public string? ActiveSessionId => _activeTabId;
    public string ActiveSessionTitle => _tabs.FirstOrDefault(t => t.Id == _activeTabId)?.Title ?? (_host?.Name ?? "ConPTY Terminal");
    public string? ActiveSessionHostId => _tabs.FirstOrDefault(t => t.Id == _activeTabId)?.HostId ?? _host?.Id;
    public bool HasRunningSessions => _tabs.Any(t => t.Pty is { IsRunning: true });
    public int RunningSessionCount => _tabs.Count(t => t.Pty is { IsRunning: true });
    public string ExternalTerminalPreference { get; set; } = "auto";

    public TerminalView()
    {
        InitializeComponent();
        OutputBox.Text = "点击「+ 新标签」启动原生 ConPTY + xterm.js 交互式终端（完整支持 vim / htop / tmux / ANSI 色彩）。\r\n";
        RenderTabs();
        SizeChanged += (_, _) =>
        {
            if (_webViewReady)
                PostToXterm(TerminalBridge.BuildFitMessage());
        };
    }

    public void Attach(DaemonClient client, ClientLogger? logger = null)
    {
        _client = client;
        _logger = logger ?? client.Logger;
    }

    public void SetHeadlessFallbackMode(bool headless)
    {
        _headlessFallback = headless;
        UpdateSurfaceVisibility();
    }

    public void SetDrawerMode(bool isDockedDrawer)
    {
        BtnExpandFull.Visibility = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;
        BtnCollapseDrawer.Visibility = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;
        if (_webViewReady)
            Dispatcher.BeginInvoke(() => PostToXterm(TerminalBridge.BuildFitMessage()));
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

        if (_webView is not null)
            _webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(palette.Background.R, palette.Background.G, palette.Background.B);
        if (_webViewReady)
            PostToXterm(TerminalBridge.BuildThemeMessage(palette, _terminalFontSize));
    }

    public void SetHost(HostItem? host) => _host = host;

    public void LoadQaFixture(HostItem host, string themeId)
    {
        _headlessFallback = true;
        _host = host;
        ApplyTerminalAppearance(themeId, 12.5);
        _tabs.Clear();
        var t1 = new TabEntry { Id = "qa-1", Title = $"{host.Name} · LAN", HostId = host.Id };
        t1.PlainBuffer.AppendLine("Connected to 5090-gpu-lab via LAN (192.168.8.142:22, 14ms) · VT100 xterm.js + ConPTY");
        t1.PlainBuffer.AppendLine("Welcome to Ubuntu 26.04.1 LTS (GNU/Linux 7.0.0-14-generic x86_64)");
        t1.PlainBuffer.AppendLine("");
        t1.PlainBuffer.AppendLine("jimmy@5090-gpu-lab:~/src/portico-linux$ nvidia-smi --query-gpu=name,utilization.gpu,memory.used --format=csv");
        t1.PlainBuffer.AppendLine("NVIDIA GeForce RTX 5090, 42 %, 11240 MiB / 32607 MiB");
        t1.PlainBuffer.AppendLine("jimmy@5090-gpu-lab:~/src/portico-linux$ docker ps --format 'table {{.Names}}\\t{{.Status}}'");
        t1.PlainBuffer.AppendLine("NAMES            STATUS");
        t1.PlainBuffer.AppendLine("vllm-inference   Up 6 days");
        t1.PlainBuffer.AppendLine("caddy-proxy      Up 12 days");
        t1.PlainBuffer.Append("jimmy@5090-gpu-lab:~/src/portico-linux$ █");
        var t2 = new TabEntry { Id = "qa-2", Title = "gomami-jp · Public", HostId = "h-jp" };
        t2.PlainBuffer.AppendLine("Connected to gomami-jp via Public (45.77.21.88:22, 42ms)");
        t2.PlainBuffer.Append("root@gomami-jp:/srv/gateway# █");
        _tabs.Add(t1);
        _tabs.Add(t2);
        _activeTabId = t1.Id;
        RenderTabs();
        SyncActiveTabOutput();
        SessionsListChanged?.Invoke();
    }

    private async Task EnsureWebViewInitializedAsync()
    {
        if (_headlessFallback || _webViewFailed || _webViewInitStarted)
            return;

        string assetsDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Terminal");
        if (!File.Exists(System.IO.Path.Combine(assetsDir, "terminal.html")))
        {
            _logger?.Warn("webview", "webview2.assets_missing", $"assets_dir={assetsDir}");
            _webViewFailed = true;
            UpdateSurfaceVisibility();
            return;
        }

        _webViewInitStarted = true;
        var sw = Stopwatch.StartNew();
        try
        {
            var palette = TerminalPalettes.Resolve(_terminalThemeId, ThemeManager.Current);
            var wv = new WebView2
            {
                DefaultBackgroundColor = System.Drawing.Color.FromArgb(palette.Background.R, palette.Background.G, palette.Background.B)
            };
            _webView = wv;
            WebViewHost.Children.Clear();
            WebViewHost.Children.Add(wv);
            WebViewHost.Visibility = Visibility.Visible;

            string userDataDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Portico", "webview2");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await wv.EnsureCoreWebView2Async(env);

            wv.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            wv.CoreWebView2.Settings.AreDevToolsEnabled = false;
            wv.CoreWebView2.Settings.IsStatusBarEnabled = false;
            wv.CoreWebView2.Settings.IsZoomControlEnabled = false;

            wv.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "portico.local",
                assetsDir,
                CoreWebView2HostResourceAccessKind.Allow);

            wv.CoreWebView2.ProcessFailed += OnWebViewProcessFailed;
            wv.CoreWebView2.NavigationCompleted += (_, navArgs) =>
            {
                if (!navArgs.IsSuccess)
                    _logger?.Error("webview", "webview2.navigation_failed", $"web_error={navArgs.WebErrorStatus}");
                else
                    _logger?.Debug("webview", "webview2.navigation_ok", $"nav_id={navArgs.NavigationId}", durationMs: sw.ElapsedMilliseconds);
            };
            wv.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            wv.CoreWebView2.Navigate("https://portico.local/terminal.html");
            _logger?.Info("webview", "webview2.initialized",
                $"runtime={env.BrowserVersionString} user_data={userDataDir}",
                durationMs: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger?.Exception("webview", "webview2.init_failed", ex, context: $"elapsed_ms={sw.ElapsedMilliseconds}");
            _webViewFailed = true;
            _webViewReady = false;
            UpdateSurfaceVisibility();
        }
    }

    private void OnWebViewProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        _logger?.Error("webview", "webview2.process_failed",
            $"kind={e.ProcessFailedKind} reason={e.Reason} exit_code={e.ExitCode}",
            errorCode: e.ProcessFailedKind.ToString());
        if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _webViewReady = false;
                _webViewFailed = true;
                UpdateSurfaceVisibility();
                ToastRequested?.Invoke($"终端渲染进程异常 ({e.ProcessFailedKind})，已切换至备用文本模式");
            });
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var msg = JsonNode.Parse(e.WebMessageAsJson);
            string? type = msg?["type"]?.GetValue<string>();
            if (string.IsNullOrEmpty(type)) return;

            switch (type)
            {
                case "ready":
                    _webViewReady = true;
                    _termCols = (short)Math.Clamp(msg?["cols"]?.GetValue<int>() ?? 120, 20, 400);
                    _termRows = (short)Math.Clamp(msg?["rows"]?.GetValue<int>() ?? 32, 6, 150);
                    _logger?.Info("webview", "xterm.ready", $"cols={_termCols} rows={_termRows}");
                    ApplyTerminalAppearance(_terminalThemeId, _terminalFontSize);
                    UpdateSurfaceVisibility();
                    SyncActiveTabOutput();
                    ResizeActivePty(_termCols, _termRows);
                    PostToXterm(TerminalBridge.BuildFocusMessage());
                    break;

                case "input":
                    string? data = msg?["data"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(data))
                    {
                        var active = _tabs.FirstOrDefault(t => t.Id == _activeTabId);
                        active?.Pty?.SendInput(data);
                    }
                    break;

                case "resize":
                    _termCols = (short)Math.Clamp(msg?["cols"]?.GetValue<int>() ?? _termCols, 20, 400);
                    _termRows = (short)Math.Clamp(msg?["rows"]?.GetValue<int>() ?? _termRows, 6, 150);
                    ResizeActivePty(_termCols, _termRows);
                    break;

                case "js_error":
                    string jsMsg = msg?["message"]?.GetValue<string>() ?? "unknown js error";
                    string jsSrc = msg?["source"]?.GetValue<string>() ?? "";
                    int jsLine = msg?["line"]?.GetValue<int>() ?? 0;
                    _logger?.Error("webview", "xterm.js_error", $"{jsMsg} ({jsSrc}:{jsLine})");
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("webview", "webmessage.parse_error", ex.Message);
        }
    }

    private void ResizeActivePty(short cols, short rows)
    {
        var active = _tabs.FirstOrDefault(t => t.Id == _activeTabId);
        active?.Pty?.Resize(cols, rows);
    }

    private void PostToXterm(string jsonMessage)
    {
        if (_webViewReady && _webView?.CoreWebView2 is not null)
        {
            try { _webView.CoreWebView2.PostWebMessageAsJson(jsonMessage); }
            catch (Exception ex) { _logger?.Debug("webview", "post_message_failed", ex.Message); }
        }
    }

    private void UpdateSurfaceVisibility()
    {
        bool useWebView = !_headlessFallback && !_webViewFailed && _webViewReady && _tabs.Count > 0;
        WebViewHost.Visibility = useWebView ? Visibility.Visible : Visibility.Collapsed;
        FallbackSurface.Visibility = useWebView ? Visibility.Collapsed : Visibility.Visible;

        bool hasRunningPty = _tabs.Any(t => t.Id == _activeTabId && t.Pty is { IsRunning: true });
        bool hideQuickBar = useWebView && hasRunningPty && !_quickBarPinned;
        QuickExecStrip.Visibility = hideQuickBar ? Visibility.Collapsed : Visibility.Visible;
        TxtModeBadge.Text = useWebView ? "VT100" : (_tabs.Count > 0 ? "CONPTY" : "QUICK EXEC");
    }

    public async Task<string?> StartEmbeddedSessionAsync(
        HostItem? targetHost = null,
        string? workingDir = null,
        string? remoteCommand = null,
        string? customTitle = null)
    {
        var host = targetHost ?? _host;
        if (_client is null || host is null) return null;

        BtnNewConPty.IsEnabled = false;
        try
        {
            _ = EnsureWebViewInitializedAsync();

            var payload = new Dictionary<string, object?> { ["host"] = host.Id };
            if (!string.IsNullOrWhiteSpace(workingDir))
                payload["working_dir"] = workingDir;
            if (!string.IsNullOrWhiteSpace(remoteCommand))
                payload["remote_command"] = remoteCommand;

            var plan = await _client.CallAsync<ConnectPlan>("host.connect_plan", payload, TimeSpan.FromSeconds(20));
            string porticoBin = ResolvePorticoCliPath();

            var pty = new ConPtySession(host.Id, host.Name, $"{plan.Endpoint.Label} {plan.Endpoint.RttMs}ms", _logger);
            var entry = new TabEntry
            {
                Id = pty.SessionId,
                Title = string.IsNullOrWhiteSpace(customTitle) ? $"{host.Name} · {plan.Endpoint.Label}" : customTitle,
                HostId = host.Id,
                Pty = pty
            };

            string banner = $"\x1b[90m[Portico ConPTY] 正在连接 {plan.HostName} ({plan.Endpoint.Address}:{plan.Endpoint.Port}, {plan.Endpoint.RttMs}ms)…\x1b[0m\r\n";
            byte[] bannerBytes = Encoding.UTF8.GetBytes(banner);
            TerminalBridge.AppendBoundedBytes(entry.RawBuffer, bannerBytes);
            entry.PlainBuffer.Append(DisplayFormatters.StripAnsi(banner));

            pty.RawOutputReceived += rawBytes =>
            {
                string clean = DisplayFormatters.StripAnsi(Encoding.UTF8.GetString(rawBytes));
                Dispatcher.Invoke(() =>
                {
                    TerminalBridge.AppendBoundedBytes(entry.RawBuffer, rawBytes);
                    entry.PlainBuffer.Append(clean);
                    if (entry.PlainBuffer.Length > 120_000)
                        entry.PlainBuffer.Remove(0, entry.PlainBuffer.Length - 80_000);

                    if (_activeTabId == entry.Id)
                    {
                        if (_webViewReady)
                        {
                            PostToXterm(TerminalBridge.BuildWriteMessage(rawBytes));
                        }
                        else
                        {
                            OutputBox.AppendText(clean);
                            OutputBox.ScrollToEnd();
                        }
                    }
                });
            };
            pty.Exited += code =>
            {
                Dispatcher.Invoke(() =>
                {
                    string msg = $"\r\n\x1b[33m[会话已退出，exit code {code}]\x1b[0m\r\n";
                    byte[] msgBytes = Encoding.UTF8.GetBytes(msg);
                    TerminalBridge.AppendBoundedBytes(entry.RawBuffer, msgBytes);
                    entry.PlainBuffer.Append(DisplayFormatters.StripAnsi(msg));
                    if (_activeTabId == entry.Id)
                    {
                        if (_webViewReady)
                            PostToXterm(TerminalBridge.BuildWriteMessage(msgBytes));
                        else
                        {
                            OutputBox.AppendText(DisplayFormatters.StripAnsi(msg));
                            OutputBox.ScrollToEnd();
                        }
                    }
                    UpdateSurfaceVisibility();
                });
            };

            pty.StartSsh(plan, porticoBin, _client.DataDir, _client.PipeEndpoint, _termCols, _termRows);
            _tabs.Add(entry);
            _activeTabId = entry.Id;
            RenderTabs();
            SyncActiveTabOutput();
            SessionsListChanged?.Invoke();
            if (_webViewReady)
                PostToXterm(TerminalBridge.BuildFocusMessage());
            else
                CmdBox.Focus();
            return entry.Id;
        }
        catch (Exception ex)
        {
            _logger?.Exception("terminal", "session.start_failed", ex, host: host.Name);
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
            string termPref = string.IsNullOrWhiteSpace(ExternalTerminalPreference) || ExternalTerminalPreference == "auto"
                ? "windows_terminal"
                : ExternalTerminalPreference;
            var payload = new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["terminal"] = termPref
            };
            if (!string.IsNullOrWhiteSpace(workingDir))
                payload["working_dir"] = workingDir;
            if (!string.IsNullOrWhiteSpace(remoteCommand))
                payload["remote_command"] = remoteCommand;

            JsonNode? res = await _client.CallRawAsync("host.launch_terminal", payload);
            string used = res?["terminal_used"]?.GetValue<string>() ?? "Windows Terminal";
            _logger?.Info("terminal", "external.launched", $"terminal={used}", host: _host.Name);
            ToastRequested?.Invoke($"已在 {used} 打开 {_host.Name}");
        }
        catch (Exception ex)
        {
            _logger?.Exception("terminal", "external.launch_failed", ex, host: _host.Name);
            ToastRequested?.Invoke($"拉起外部终端失败: {ex.Message}");
        }
    }

    public void DisposeSessions()
    {
        foreach (var t in _tabs)
            t.Pty?.Dispose();
        _tabs.Clear();
        try { _webView?.Dispose(); } catch { }
        _webView = null;
        _webViewReady = false;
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
            UpdateSurfaceVisibility();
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
                Fill = new SolidColorBrush(tab.Pty is { IsRunning: false } ? Color.FromRgb(148, 163, 184) : Color.FromRgb(52, 211, 153)),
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
        UpdateSurfaceVisibility();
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
        UpdateSurfaceVisibility();
        var tab = _tabs.FirstOrDefault(t => t.Id == _activeTabId);
        if (tab is not null)
        {
            if (_webViewReady)
            {
                PostToXterm(TerminalBridge.BuildResetAndWriteMessage(tab.RawBuffer.ToArray()));
                ResizeActivePty(_termCols, _termRows);
                PostToXterm(TerminalBridge.BuildFocusMessage());
            }
            else
            {
                OutputBox.Text = tab.PlainBuffer.ToString();
                OutputBox.ScrollToEnd();
            }
        }
        else
        {
            OutputBox.Text = "点击「+ 新标签」启动原生 ConPTY + xterm.js 交互式终端（完整支持 vim / htop / tmux / ANSI 色彩）。\r\n";
        }
    }

    private async Task SendInputOrQuickExecAsync(string command)
    {
        var activeTab = _tabs.FirstOrDefault(t => t.Id == _activeTabId);
        if (activeTab?.Pty is { IsRunning: true })
        {
            activeTab.Pty.SendInput(command + "\r");
            if (_webViewReady)
                PostToXterm(TerminalBridge.BuildFocusMessage());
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
            string execStatus = res?["status"]?.GetValue<string>() ?? "ok";
            if (execStatus == "pending_approval")
            {
                OutputBox.AppendText("[需要安全审批] 已进入 AI 安全审批队列。\r\n");
                ToastRequested?.Invoke("该指令需要安全审批");
                return;
            }
            if (execStatus == "handed_over")
            {
                OutputBox.AppendText("[终端接管] 该指令已转交本地终端人工执行。\r\n");
                ToastRequested?.Invoke("该指令已转交本地终端执行");
                return;
            }
            if (execStatus == "rejected")
            {
                OutputBox.AppendText("[已拒绝] 安全审批拒绝了该指令执行。\r\n");
                ToastRequested?.Invoke("安全审批已拒绝该指令");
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
            _logger?.Exception("terminal", "quick_exec.failed", ex, host: _host.Name);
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

    private void OnToggleQuickBarClick(object sender, RoutedEventArgs e)
    {
        _quickBarPinned = !_quickBarPinned;
        UpdateSurfaceVisibility();
        if (QuickExecStrip.Visibility == Visibility.Visible)
            CmdBox.Focus();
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
        tab?.PlainBuffer.Clear();
        tab?.RawBuffer.Clear();
        OutputBox.Clear();
        if (_webViewReady)
            PostToXterm(TerminalBridge.BuildClearMessage());
    }

    private void OnExpandFullClick(object sender, RoutedEventArgs e)
    {
        if (_activeTabId is not null)
            ExpandFullScreenRequested?.Invoke(_activeTabId);
    }

    private void OnCollapseDrawerClick(object sender, RoutedEventArgs e) => CollapseDrawerRequested?.Invoke();
}
