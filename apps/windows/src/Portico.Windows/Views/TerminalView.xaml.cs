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
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

public partial class TerminalView : UserControl
{
    private sealed class TabEntry
    {
        public required string Id { get; init; }
        public required string Title { get; init; }
        public required string HostId { get; init; }
        public string? WorkingDir { get; init; }
        public string? RemoteCommand { get; init; }
        public string? TmuxSession { get; set; }
        public int AutoReconnectAttempts { get; set; }
        public bool ManuallyClosed { get; set; }
        public ConPtySession? Pty { get; set; }
        public ConnectPlan? LastConnectPlan { get; set; }
        public bool IsDisconnected { get; set; }
        public int? ExitCode { get; set; }
        public StringBuilder PlainBuffer { get; } = new();
        public List<byte> RawBuffer { get; } = new();
    }

    private static readonly SolidColorBrush TabActiveBg = Freeze(Color.FromArgb(26, 255, 255, 255));
    private static readonly SolidColorBrush TabHoverBg = Freeze(Color.FromArgb(16, 255, 255, 255));
    private static readonly SolidColorBrush ChromeActiveFg = Freeze(Color.FromRgb(241, 245, 249));
    private static readonly SolidColorBrush ChromeMutedFg = Freeze(Color.FromRgb(148, 163, 184));

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private DaemonClient? _client;
    private ClientLogger? _logger;
    private HostItem? _host;
    private IReadOnlyDictionary<string, HostItem> _hostsById = new Dictionary<string, HostItem>();
    private IReadOnlyDictionary<string, HostSnapshot> _snapshotsById = new Dictionary<string, HostSnapshot>();
    private IReadOnlyList<PortForwardRuleStatusModel>? _forwards;

    private readonly List<TabEntry> _tabs = new();
    private string? _activeTabId;
    private string _terminalThemeId = "obsidian";
    private double _terminalFontSize = 12.5;
    private bool _headlessFallback;
    private bool _quickBarPinned;
    private bool _isDockedDrawer;
    private bool _sidebarUserVisible = true;
    private bool _searchBarOpen;
    private bool _splitOpen;
    private bool _sftpDrawerOpen;
    private int _fallbackSearchIndex = -1;

    private readonly TerminalBridge _primaryBridge = new();
    private TerminalBridge? _splitBridge;
    private ConPtySession? _splitPty;
    private readonly List<byte> _splitRawBuffer = new();
    private readonly StringBuilder _splitPlainBuffer = new();

    private short _termCols = 120;
    private short _termRows = 32;

    public event Action<string>? ToastRequested;
    public event Action? SessionsListChanged;
    public event Action<string>? ExpandFullScreenRequested;
    public event Action? CollapseDrawerRequested;
    public event Action<string, string>? QuickTierChangeRequested;
    public event Action<string>? OpenFilesRequested;
    public event Action<string>? OpenDetailRequested;
    public event Action<string, string>? OpenContainerShellRequested;
    public event Func<string, Task<ConnectPlan?>>? SplitConnectPlanRequested;
    public event Action<string, bool>? SftpDrawerToggled;

    public string? ActiveSessionId => _activeTabId;
    public string ActiveSessionTitle => ActiveTab?.Title ?? (_host?.Name ?? "ConPTY Terminal");
    public string? ActiveSessionHostId => ActiveTab?.HostId ?? _host?.Id;
    public bool HasRunningSessions => _tabs.Any(t => t.Pty is { IsRunning: true }) || _splitPty is { IsRunning: true };
    public int RunningSessionCount => _tabs.Count(t => t.Pty is { IsRunning: true }) + (_splitPty is { IsRunning: true } ? 1 : 0);
    public string ExternalTerminalPreference { get; set; } = "auto";

    private TabEntry? ActiveTab => _tabs.FirstOrDefault(t => t.Id == _activeTabId);

    public TerminalView()
    {
        InitializeComponent();
        OutputBox.Text = "点击「新标签」启动原生 ConPTY + xterm.js 交互式终端（完整支持 vim / htop / tmux / ANSI 色彩）。\r\n";

        _primaryBridge.Ready += (cols, rows) => Dispatcher.Invoke(() =>
        {
            _termCols = cols;
            _termRows = rows;
            ApplyTerminalAppearance(_terminalThemeId, _terminalFontSize);
            UpdateSurfaceVisibility();
            SyncActiveTabOutput();
            ActiveTab?.Pty?.Resize(_termCols, _termRows);
            UpdateStatusBar();
            _primaryBridge.Focus();
        });
        _primaryBridge.InputReceived += data => ActiveTab?.Pty?.SendInput(data);
        _primaryBridge.Resized += (cols, rows) => Dispatcher.Invoke(() =>
        {
            _termCols = cols;
            _termRows = rows;
            ActiveTab?.Pty?.Resize(_termCols, _termRows);
            UpdateStatusBar();
        });
        _primaryBridge.SearchResultChanged += (idx, total) => Dispatcher.Invoke(() => UpdateSearchCounter(idx, total));
        _primaryBridge.OpenSearchRequested += () => Dispatcher.Invoke(OpenSearchBar);
        _primaryBridge.InitFailed += () => Dispatcher.Invoke(UpdateSurfaceVisibility);

        HostInfoSidebar.QuickTierChangeRequested += (hostId, tier) => QuickTierChangeRequested?.Invoke(hostId, tier);
        HostInfoSidebar.OpenFilesRequested += hostId => OpenFilesRequested?.Invoke(hostId);
        HostInfoSidebar.OpenDetailRequested += hostId => OpenDetailRequested?.Invoke(hostId);
        HostInfoSidebar.OpenContainerShellRequested += (hostId, cid) => OpenContainerShellRequested?.Invoke(hostId, cid);
        HostInfoSidebar.CollapseRequested += () => { _sidebarUserVisible = false; UpdateAdaptiveSidebarLayout(); };

        RenderTabs();
        SyncHostSidebarAndStatus();
        SizeChanged += (_, _) => { UpdateAdaptiveSidebarLayout(); FitBridges(); };
    }

    public void Attach(DaemonClient client, ClientLogger? logger = null)
    {
        _client = client;
        _logger = logger ?? client.Logger;
    }

    public void SetHeadlessFallbackMode(bool headless) { _headlessFallback = headless; UpdateSurfaceVisibility(); }

    public void SetDrawerMode(bool isDockedDrawer)
    {
        _isDockedDrawer = isDockedDrawer;
        BtnExpandFull.Visibility = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;
        BtnCollapseDrawer.Visibility = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;
        // In docked/narrow split mode, collapse secondary toolbar buttons into the clean '⋯' overflow menu to prevent clipping.
        var fullOnlyVis = isDockedDrawer ? Visibility.Collapsed : Visibility.Visible;
        BtnToggleSidebar.Visibility = fullOnlyVis;
        BtnSplitPane.Visibility = fullOnlyVis;
        BtnSftpDrawer.Visibility = fullOnlyVis;
        BtnCtrlC.Visibility = fullOnlyVis;
        BtnClearTerm.Visibility = fullOnlyVis;
        BtnToggleQuickBar.Visibility = fullOnlyVis;
        BtnLaunchWt.Visibility = fullOnlyVis;
        BtnTermOverflow.Visibility = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;
        UpdateAdaptiveSidebarLayout();
        Dispatcher.BeginInvoke(FitBridges);
    }

    private void OnTermOverflowClick(object sender, RoutedEventArgs e)
    {
        if (BtnTermOverflow.ContextMenu is not null)
        {
            BtnTermOverflow.ContextMenu.PlacementTarget = BtnTermOverflow;
            BtnTermOverflow.ContextMenu.IsOpen = true;
        }
    }

    public void UpdateHostTelemetry(
        IReadOnlyDictionary<string, HostItem> hosts,
        IReadOnlyDictionary<string, HostSnapshot> snapshots,
        IReadOnlyList<PortForwardRuleStatusModel>? forwards = null)
    {
        _hostsById = hosts ?? new Dictionary<string, HostItem>();
        _snapshotsById = snapshots ?? new Dictionary<string, HostSnapshot>();
        _forwards = forwards;
        SyncHostSidebarAndStatus();
    }

    public void SetSftpDrawerContent(UIElement? content)
    {
        SftpDrawerHost.Content = content;
        TxtSftpEmptyHint.Visibility = content is null ? Visibility.Visible : Visibility.Collapsed;
    }

    public List<SidebarTerminalEntry> GetSidebarEntries()
        => _tabs.Select(t => new SidebarTerminalEntry(t.Id, t.Title, t.HostId)).ToList();

    public bool SelectSession(string sessionId) => ActivateTab(_tabs.FirstOrDefault(t => t.Id == sessionId));

    public bool SelectSessionForHost(string hostId) => ActivateTab(_tabs.FirstOrDefault(t => t.HostId == hostId));

    public void CloseSession(string sessionId) => CloseTab(sessionId);

    private bool ActivateTab(TabEntry? tab)
    {
        if (tab is null) return false;
        _activeTabId = tab.Id;
        RenderTabs();
        SyncActiveTabOutput();
        SyncHostSidebarAndStatus();
        return true;
    }

    public void ApplyTerminalAppearance(string themeId, double fontSize)
    {
        _terminalThemeId = string.IsNullOrWhiteSpace(themeId) ? "obsidian" : themeId;
        _terminalFontSize = Math.Clamp(fontSize, 10, 22);
        var palette = TerminalPalettes.Resolve(_terminalThemeId, ThemeManager.Current);
        var bg = new SolidColorBrush(palette.Background);
        var fg = new SolidColorBrush(palette.Foreground);

        TerminalSurface.Background = bg;
        SplitPaneHost.Background = bg;
        OutputBox.Foreground = fg;
        OutputBox.FontSize = _terminalFontSize;
        SplitOutputBox.Foreground = fg;
        SplitOutputBox.FontSize = _terminalFontSize;

        _primaryBridge.ApplyTheme(palette, _terminalFontSize);
        _splitBridge?.ApplyTheme(palette, _terminalFontSize);
    }

    public void SetHost(HostItem? host) { _host = host; SyncHostSidebarAndStatus(); }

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
        ActivateTab(t1);
        UpdateAdaptiveSidebarLayout();
        SessionsListChanged?.Invoke();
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
            if (!_headlessFallback)
                _ = _primaryBridge.EnsureInitializedAsync(WebViewHost, TerminalPalettes.Resolve(_terminalThemeId, ThemeManager.Current));

            var plan = await FetchConnectPlanAsync(host.Id, workingDir, remoteCommand);
            var pty = new ConPtySession(host.Id, host.Name, $"{plan.Endpoint.Label} {plan.Endpoint.RttMs}ms", _logger);
            var entry = new TabEntry
            {
                Id = pty.SessionId,
                Title = string.IsNullOrWhiteSpace(customTitle) ? $"{host.Name} · {plan.Endpoint.Label}" : customTitle,
                HostId = host.Id,
                WorkingDir = workingDir,
                RemoteCommand = remoteCommand,
                TmuxSession = plan.TmuxSession,
                Pty = pty,
                LastConnectPlan = plan
            };

            StartTabPty(entry, pty, plan);
            _tabs.Add(entry);
            ActivateTab(entry);
            SessionsListChanged?.Invoke();

            if (_primaryBridge.IsReady) _primaryBridge.Focus();
            else CmdBox.Focus();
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

    private Task<ConnectPlan> FetchConnectPlanAsync(string hostId, string? workingDir, string? remoteCommand, string? tmuxSession = null)
    {
        var payload = new Dictionary<string, object?> { ["host"] = hostId };
        if (!string.IsNullOrWhiteSpace(workingDir)) payload["working_dir"] = workingDir;
        if (!string.IsNullOrWhiteSpace(remoteCommand)) payload["remote_command"] = remoteCommand;
        if (!string.IsNullOrWhiteSpace(tmuxSession)) payload["tmux_session"] = tmuxSession;
        return _client!.CallAsync<ConnectPlan>("host.connect_plan", payload, TimeSpan.FromSeconds(20));
    }

    private void WirePtyStreams(
        ConPtySession pty, List<byte> rawBuf, StringBuilder plainBuf,
        Func<bool> isCurrent, Func<bool> isVisibleOnPrimary,
        Action<byte[]> writeXterm, Action<string> writeFallback, Action<int> onExited)
    {
        pty.RawOutputReceived += rawBytes =>
        {
            string clean = DisplayFormatters.StripAnsi(Encoding.UTF8.GetString(rawBytes));
            Dispatcher.Invoke(() =>
            {
                if (!isCurrent()) return;
                TerminalBridge.AppendBoundedBytes(rawBuf, rawBytes);
                plainBuf.Append(clean);
                if (plainBuf.Length > 120_000) plainBuf.Remove(0, plainBuf.Length - 80_000);
                if (isVisibleOnPrimary()) { writeXterm(rawBytes); writeFallback(clean); }
            });
        };
        pty.Exited += code => Dispatcher.Invoke(() => { if (isCurrent()) onExited(code); });
    }

    private void StartTabPty(TabEntry entry, ConPtySession pty, ConnectPlan plan)
    {
        if (!string.IsNullOrWhiteSpace(plan.TmuxSession))
            entry.TmuxSession = plan.TmuxSession;

        string banner = $"\x1b[90m[Portico ConPTY] 正在连接 {plan.HostName} ({plan.Endpoint.Address}:{plan.Endpoint.Port}, {plan.Endpoint.RttMs}ms)…\x1b[0m\r\n";
        TerminalBridge.AppendBoundedBytes(entry.RawBuffer, Encoding.UTF8.GetBytes(banner));
        entry.PlainBuffer.Append(DisplayFormatters.StripAnsi(banner));

        WirePtyStreams(
            pty, entry.RawBuffer, entry.PlainBuffer,
            isCurrent: () => ReferenceEquals(entry.Pty, pty) && _tabs.Contains(entry),
            isVisibleOnPrimary: () => _activeTabId == entry.Id,
            writeXterm: b => { if (_primaryBridge.IsReady) _primaryBridge.Write(b); },
            writeFallback: s => { if (!_primaryBridge.IsReady) { OutputBox.AppendText(s); OutputBox.ScrollToEnd(); } },
            onExited: code =>
            {
                entry.IsDisconnected = true;
                entry.ExitCode = code;
                bool willAutoReattach = code == 255
                    && !entry.ManuallyClosed
                    && !string.IsNullOrWhiteSpace(entry.TmuxSession)
                    && entry.AutoReconnectAttempts < 3;
                string msg = willAutoReattach
                    ? $"\r\n\x1b[33m[网络断开，正在自动重连并恢复远端 tmux 会话（第 {entry.AutoReconnectAttempts + 1}/3 次）…]\x1b[0m\r\n"
                    : $"\r\n\x1b[33m[会话已退出，exit code {code}]\x1b[0m\r\n";
                byte[] msgBytes = Encoding.UTF8.GetBytes(msg);
                TerminalBridge.AppendBoundedBytes(entry.RawBuffer, msgBytes);
                entry.PlainBuffer.Append(DisplayFormatters.StripAnsi(msg));
                if (_activeTabId == entry.Id)
                {
                    if (_primaryBridge.IsReady) _primaryBridge.Write(msgBytes);
                    else { OutputBox.AppendText(DisplayFormatters.StripAnsi(msg)); OutputBox.ScrollToEnd(); }
                }
                RenderTabs();
                UpdateStatusBar();
                if (willAutoReattach)
                    _ = AutoReattachTmuxTabAsync(entry);
            });

        pty.StartSsh(plan, TerminalBridge.ResolvePorticoCliPath(), _client!.DataDir, _client.PipeEndpoint, _termCols, _termRows);
    }

    private async Task AutoReattachTmuxTabAsync(TabEntry entry)
    {
        if (_client is null || string.IsNullOrWhiteSpace(entry.TmuxSession)) return;
        entry.AutoReconnectAttempts++;
        int attempt = entry.AutoReconnectAttempts;
        int delaySecs = Math.Min(2 * attempt, 8);
        _logger?.Info("terminal", "tmux.auto_reattach_scheduled",
            $"session={entry.TmuxSession} attempt={attempt} delay_s={delaySecs}", host: entry.Title);
        await Task.Delay(TimeSpan.FromSeconds(delaySecs));
        if (entry.ManuallyClosed || !_tabs.Contains(entry) || !entry.IsDisconnected) return;

        try
        {
            var plan = await FetchConnectPlanAsync(entry.HostId, entry.WorkingDir, entry.RemoteCommand, entry.TmuxSession);
            if (entry.ManuallyClosed || !_tabs.Contains(entry)) return;
            var oldPty = entry.Pty;
            var newPty = new ConPtySession(entry.HostId, plan.HostName, $"{plan.Endpoint.Label} {plan.Endpoint.RttMs}ms", _logger);
            entry.Pty = newPty;
            entry.LastConnectPlan = plan;
            entry.IsDisconnected = false;
            entry.ExitCode = null;
            entry.AutoReconnectAttempts = 0;
            try { oldPty?.Dispose(); } catch { }

            StartTabPty(entry, newPty, plan);
            RenderTabs();
            UpdateStatusBar();
            _logger?.Info("terminal", "tmux.auto_reattached", $"session={entry.TmuxSession}", host: plan.HostName);
            ToastRequested?.Invoke($"已恢复 {plan.HostName} 的远端 tmux 会话");
        }
        catch (Exception ex)
        {
            _logger?.Warn("terminal", "tmux.auto_reattach_failed", $"attempt={attempt} err={ex.Message}", host: entry.Title);
            if (!entry.ManuallyClosed && _tabs.Contains(entry) && entry.AutoReconnectAttempts < 3)
                _ = AutoReattachTmuxTabAsync(entry);
        }
    }

    private async Task ReconnectActiveTabAsync()
    {
        var entry = ActiveTab;
        if (entry is null || _client is null) return;
        BtnReconnectTab.IsEnabled = false;
        try
        {
            ConnectPlan? plan;
            try { plan = await FetchConnectPlanAsync(entry.HostId, entry.WorkingDir, entry.RemoteCommand, entry.TmuxSession); }
            catch { plan = entry.LastConnectPlan; }
            if (plan is null) { ToastRequested?.Invoke("无法获取重新连接方案"); return; }

            var oldPty = entry.Pty;
            var newPty = new ConPtySession(entry.HostId, plan.HostName, $"{plan.Endpoint.Label} {plan.Endpoint.RttMs}ms", _logger);
            entry.Pty = newPty;
            entry.LastConnectPlan = plan;
            entry.IsDisconnected = false;
            entry.ExitCode = null;
            entry.AutoReconnectAttempts = 0;
            try { oldPty?.Dispose(); } catch { }

            StartTabPty(entry, newPty, plan);
            ActivateTab(entry);
            SessionsListChanged?.Invoke();
            if (_primaryBridge.IsReady) _primaryBridge.Focus();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"重新连接失败: {ex.Message}"); }
        finally { BtnReconnectTab.IsEnabled = true; }
    }

    public async Task LaunchExternalTerminalAsync(string? workingDir = null, string? remoteCommand = null)
    {
        var host = ResolveActiveHost();
        if (_client is null || host is null) return;
        try
        {
            string termPref = string.IsNullOrWhiteSpace(ExternalTerminalPreference) || ExternalTerminalPreference == "auto"
                ? "windows_terminal" : ExternalTerminalPreference;
            var payload = new Dictionary<string, object?> { ["host"] = host.Id, ["terminal"] = termPref };
            if (!string.IsNullOrWhiteSpace(workingDir)) payload["working_dir"] = workingDir;
            if (!string.IsNullOrWhiteSpace(remoteCommand)) payload["remote_command"] = remoteCommand;

            JsonNode? res = await _client.CallRawAsync("host.launch_terminal", payload);
            string used = res?["terminal_used"]?.GetValue<string>() ?? "Windows Terminal";
            _logger?.Info("terminal", "external.launched", $"terminal={used}", host: host.Name);
            ToastRequested?.Invoke($"已在 {used} 打开 {host.Name}");
        }
        catch (Exception ex)
        {
            _logger?.Exception("terminal", "external.launch_failed", ex, host: host.Name);
            ToastRequested?.Invoke($"拉起外部终端失败: {ex.Message}");
        }
    }

    public void DisposeSessions()
    {
        CloseSplitPane();
        foreach (var t in _tabs)
        {
            t.ManuallyClosed = true;
            t.Pty?.Dispose();
        }
        _tabs.Clear();
        _primaryBridge.Dispose();
    }

    private HostItem? ResolveActiveHost()
    {
        string? hid = ActiveSessionHostId;
        return !string.IsNullOrEmpty(hid) && _hostsById.TryGetValue(hid, out var found) ? found : _host;
    }

    private void SyncHostSidebarAndStatus()
    {
        var host = ResolveActiveHost();
        HostSnapshot? snap = host is not null && _snapshotsById.TryGetValue(host.Id, out var s) ? s : null;
        HostInfoSidebar.SetHostContext(host, snap, _forwards);
        TxtSftpDrawerHost.Text = host?.Name ?? "";
        UpdateStatusBar();
    }

    private void UpdateAdaptiveSidebarLayout()
    {
        double width = ActualWidth;
        bool show = _sidebarUserVisible && !_isDockedDrawer && width > 0;
        if (show && width >= 900)
        {
            LeftSidebarCol.Width = new GridLength(216);
            TopSidebarRow.Height = new GridLength(0);
            Grid.SetRow(HostInfoSidebar, 0);
            Grid.SetRowSpan(HostInfoSidebar, 2);
            Grid.SetColumn(HostInfoSidebar, 0);
            HostInfoSidebar.SetCompactHorizontalMode(false);
            HostInfoSidebar.Visibility = Visibility.Visible;
        }
        else if (show && width >= 560)
        {
            LeftSidebarCol.Width = new GridLength(0);
            TopSidebarRow.Height = GridLength.Auto;
            Grid.SetRow(HostInfoSidebar, 0);
            Grid.SetRowSpan(HostInfoSidebar, 1);
            Grid.SetColumn(HostInfoSidebar, 1);
            HostInfoSidebar.SetCompactHorizontalMode(true);
            HostInfoSidebar.Visibility = Visibility.Visible;
        }
        else
        {
            LeftSidebarCol.Width = new GridLength(0);
            TopSidebarRow.Height = new GridLength(0);
            HostInfoSidebar.Visibility = Visibility.Collapsed;
        }
        BtnToggleSidebar.Foreground = HostInfoSidebar.Visibility == Visibility.Visible ? ChromeActiveFg : ChromeMutedFg;
        Dispatcher.BeginInvoke(FitBridges);
    }

    private void UpdateStatusBar()
    {
        var host = ResolveActiveHost();
        var tab = ActiveTab;
        HostSnapshot? snap = host is not null && _snapshotsById.TryGetValue(host.Id, out var s) ? s : null;

        bool disconnected = tab is { IsDisconnected: true };
        bool running = tab?.Pty is { IsRunning: true };
        DotStatusConnection.SetResourceReference(Shape.FillProperty,
            disconnected ? "ActionAmberBrush" : (running || snap is { Reachable: true } ? "StatusOnlineBrush" : "TextTertiaryBrush"));

        var ep = snap?.ActiveEndpoint ?? tab?.LastConnectPlan?.Endpoint;
        TxtStatusEndpoint.Text = host is null ? "未连接"
            : ep is not null ? $"{host.Username}@{ep.Address}:{ep.Port} · {ep.RttMs}ms"
            : host.Endpoints.FirstOrDefault() is { } first ? $"{host.Username}@{first.Address}:{first.Port}"
            : host.Name;
        TxtStatusDims.Text = $"{_termCols} × {_termRows}";
        BadgeSplitActive.Visibility = _splitOpen ? Visibility.Visible : Visibility.Collapsed;

        string activeTier = host?.EffectiveTier ?? HostTierHelper.Dev;
        UpdateStatusTierButton(BtnStatusTierDev, HostTierHelper.Dev, activeTier, "BadgeSuccessBgBrush", "BadgeSuccessFgBrush");
        UpdateStatusTierButton(BtnStatusTierStg, HostTierHelper.Staging, activeTier, "LatencyPillBgBrush", "GpuAccentBrush");
        UpdateStatusTierButton(BtnStatusTierProd, HostTierHelper.Prod, activeTier == HostTierHelper.Hardware ? HostTierHelper.Prod : activeTier, "BadgeWarnBgBrush", "BadgeWarnFgBrush");
        UpdateStatusTierButton(BtnStatusTierRo, HostTierHelper.ReadOnly, activeTier, "BadgeDangerBgBrush", "BadgeDangerFgBrush");
    }

    private static void UpdateStatusTierButton(UiButton btn, string tier, string activeTier, string bgKey, string fgKey)
    {
        bool selected = string.Equals(tier, activeTier, StringComparison.OrdinalIgnoreCase);
        btn.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        btn.ToolTip = $"{HostTierHelper.DisplayName(tier)} · {HostTierHelper.PresetSubtitle(tier)}";
        if (selected)
        {
            btn.SetResourceReference(Control.BackgroundProperty, bgKey);
            btn.SetResourceReference(Control.ForegroundProperty, fgKey);
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.Foreground = ChromeMutedFg;
        }
    }

    private void UpdateDisconnectBanner()
    {
        var tab = ActiveTab;
        if (tab is { IsDisconnected: true })
        {
            TxtDisconnectMessage.Text = $"会话已断开 (退出码 {tab.ExitCode ?? 0})";
            DisconnectBanner.Visibility = Visibility.Visible;
        }
        else DisconnectBanner.Visibility = Visibility.Collapsed;
    }

    private void OpenSearchBar()
    {
        _searchBarOpen = true;
        SearchBarBorder.Visibility = Visibility.Visible;
        BtnToggleSearch.Foreground = ChromeActiveFg;
        Dispatcher.BeginInvoke(() => { SearchBox.Focus(); SearchBox.SelectAll(); });
    }

    private void CloseSearchBar()
    {
        _searchBarOpen = false;
        SearchBarBorder.Visibility = Visibility.Collapsed;
        TxtSearchMatches.Text = "";
        _fallbackSearchIndex = -1;
        BtnToggleSearch.Foreground = ChromeMutedFg;
        if (_primaryBridge.IsReady) { _primaryBridge.ClearSearch(); _primaryBridge.Focus(); }
        else OutputBox.Select(OutputBox.Text.Length, 0);
    }

    private void ExecuteSearch(bool backward)
    {
        string query = SearchBox.Text ?? "";
        if (string.IsNullOrEmpty(query))
        {
            TxtSearchMatches.Text = "";
            _fallbackSearchIndex = -1;
            if (_primaryBridge.IsReady) _primaryBridge.ClearSearch();
            return;
        }
        if (_primaryBridge.IsReady) { _primaryBridge.Search(query, backward: backward, caseSensitive: false); return; }

        var hits = TerminalBridge.FindPlainTextMatches(OutputBox.Text, query);
        if (hits.Count == 0) { _fallbackSearchIndex = -1; UpdateSearchCounter(0, 0); return; }
        _fallbackSearchIndex = (_fallbackSearchIndex < 0 || _fallbackSearchIndex >= hits.Count)
            ? (backward ? hits.Count - 1 : 0)
            : (backward ? (_fallbackSearchIndex - 1 + hits.Count) % hits.Count : (_fallbackSearchIndex + 1) % hits.Count);

        int pos = hits[_fallbackSearchIndex];
        OutputBox.Select(pos, query.Length);
        int lineIdx = OutputBox.GetLineIndexFromCharacterIndex(pos);
        if (lineIdx >= 0) OutputBox.ScrollToLine(lineIdx);
        UpdateSearchCounter(_fallbackSearchIndex + 1, hits.Count);
    }

    private void UpdateSearchCounter(int matchIndex, int totalMatches)
    {
        if (!_searchBarOpen || string.IsNullOrEmpty(SearchBox.Text)) { TxtSearchMatches.Text = ""; return; }
        TxtSearchMatches.Text = totalMatches <= 0 ? "无结果" : $"{Math.Clamp(matchIndex, 1, totalMatches)}/{totalMatches}";
        TxtSearchMatches.SetResourceReference(TextBlock.ForegroundProperty, totalMatches <= 0 ? "BadgeWarnFgBrush" : "TextSecondaryBrush");
    }

    private async Task ToggleSplitPaneAsync()
    {
        if (_splitOpen) { CloseSplitPane(); return; }
        var host = ResolveActiveHost();
        if (host is null) { ToastRequested?.Invoke("请先选择一个主机后再开启分屏"); return; }

        _splitOpen = true;
        SplitSplitterCol.Width = new GridLength(4);
        SplitPaneCol.Width = new GridLength(1, GridUnitType.Star);
        SplitPaneSplitter.Visibility = Visibility.Visible;
        SplitPaneHost.Visibility = Visibility.Visible;
        BtnSplitPane.Foreground = ChromeActiveFg;
        UpdateStatusBar();

        _splitRawBuffer.Clear();
        _splitPlainBuffer.Clear();
        SplitOutputBox.Text = $"[分屏终端] 正在连接 {host.Name}…\r\n";

        var bridge = new TerminalBridge();
        _splitBridge = bridge;
        bridge.Ready += (cols, rows) => Dispatcher.Invoke(() =>
        {
            bridge.ApplyTheme(TerminalPalettes.Resolve(_terminalThemeId, ThemeManager.Current), _terminalFontSize);
            SplitWebViewHost.Visibility = Visibility.Visible;
            SplitFallbackSurface.Visibility = Visibility.Collapsed;
            if (_splitRawBuffer.Count > 0) bridge.ResetAndWrite(_splitRawBuffer.ToArray());
            _splitPty?.Resize(cols, rows);
            bridge.Focus();
        });
        bridge.InputReceived += data => _splitPty?.SendInput(data);
        bridge.Resized += (cols, rows) => _splitPty?.Resize(cols, rows);
        bridge.OpenSearchRequested += () => Dispatcher.Invoke(OpenSearchBar);
        bridge.InitFailed += () => Dispatcher.Invoke(() => { SplitWebViewHost.Visibility = Visibility.Collapsed; SplitFallbackSurface.Visibility = Visibility.Visible; });

        if (!_headlessFallback)
            _ = bridge.EnsureInitializedAsync(SplitWebViewHost, TerminalPalettes.Resolve(_terminalThemeId, ThemeManager.Current));
        else
        {
            SplitWebViewHost.Visibility = Visibility.Collapsed;
            SplitFallbackSurface.Visibility = Visibility.Visible;
        }

        try
        {
            ConnectPlan? plan = SplitConnectPlanRequested is not null ? await SplitConnectPlanRequested.Invoke(host.Id) : null;
            if (plan is null && _client is not null)
            {
                try { plan = await FetchConnectPlanAsync(host.Id, ActiveTab?.WorkingDir ?? host.Profile.WorkDir, null); }
                catch { plan = ActiveTab?.LastConnectPlan; }
            }
            plan ??= ActiveTab?.LastConnectPlan;

            if (plan is not null && _client is not null && !_headlessFallback)
            {
                var pty = new ConPtySession(host.Id, host.Name, $"Split · {plan.Endpoint.Label}", _logger);
                _splitPty = pty;
                string banner = $"\x1b[90m[Portico Split ConPTY] 正在连接 {plan.HostName} ({plan.Endpoint.Address}:{plan.Endpoint.Port}, {plan.Endpoint.RttMs}ms)…\x1b[0m\r\n";
                TerminalBridge.AppendBoundedBytes(_splitRawBuffer, Encoding.UTF8.GetBytes(banner));
                _splitPlainBuffer.Append(DisplayFormatters.StripAnsi(banner));

                WirePtyStreams(
                    pty, _splitRawBuffer, _splitPlainBuffer,
                    isCurrent: () => ReferenceEquals(_splitPty, pty),
                    isVisibleOnPrimary: () => true,
                    writeXterm: b => { if (_splitBridge is { IsReady: true }) _splitBridge.Write(b); },
                    writeFallback: s => { if (_splitBridge is not { IsReady: true }) { SplitOutputBox.AppendText(s); SplitOutputBox.ScrollToEnd(); } },
                    onExited: code =>
                    {
                        string msg = $"\r\n\x1b[33m[分屏会话已退出，exit code {code}]\x1b[0m\r\n";
                        byte[] msgBytes = Encoding.UTF8.GetBytes(msg);
                        TerminalBridge.AppendBoundedBytes(_splitRawBuffer, msgBytes);
                        if (_splitBridge is { IsReady: true }) _splitBridge.Write(msgBytes);
                        else { SplitOutputBox.AppendText(DisplayFormatters.StripAnsi(msg)); SplitOutputBox.ScrollToEnd(); }
                    });

                pty.StartSsh(plan, TerminalBridge.ResolvePorticoCliPath(), _client.DataDir, _client.PipeEndpoint, bridge.Cols, bridge.Rows);
                if (bridge.IsReady) bridge.ResetAndWrite(_splitRawBuffer.ToArray());
            }
            else SplitOutputBox.Text = $"[分屏终端 · {host.Name}]\r\n独立分屏已就绪。\r\n";
        }
        catch (Exception ex) { ToastRequested?.Invoke($"分屏启动失败: {ex.Message}"); }

        _ = Dispatcher.BeginInvoke(FitBridges);
    }

    private void CloseSplitPane()
    {
        _splitOpen = false;
        try { _splitPty?.Dispose(); } catch { }
        _splitPty = null;
        try { _splitBridge?.Dispose(); } catch { }
        _splitBridge = null;
        _splitRawBuffer.Clear();
        _splitPlainBuffer.Clear();

        SplitWebViewHost.Children.Clear();
        SplitWebViewHost.Visibility = Visibility.Collapsed;
        SplitFallbackSurface.Visibility = Visibility.Collapsed;
        SplitPaneHost.Visibility = Visibility.Collapsed;
        SplitPaneSplitter.Visibility = Visibility.Collapsed;
        SplitSplitterCol.Width = new GridLength(0);
        SplitPaneCol.Width = new GridLength(0);
        BtnSplitPane.Foreground = ChromeMutedFg;
        UpdateStatusBar();
        Dispatcher.BeginInvoke(FitBridges);
    }

    private void SetSftpDrawerOpen(bool open)
    {
        _sftpDrawerOpen = open;
        SftpDrawerPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
            Controls.ViewTransitionHelper.AnimateDrawerSlideIn(SftpDrawerPanel, 18, 185);
        SftpDrawerCol.Width = open ? new GridLength(440) : new GridLength(0);
        BtnSftpDrawer.Foreground = open ? ChromeActiveFg : ChromeMutedFg;
        TxtSftpDrawerHost.Text = ResolveActiveHost()?.Name ?? "";
        SftpDrawerToggled?.Invoke(ActiveSessionHostId ?? _host?.Id ?? "", open);
        Dispatcher.BeginInvoke(FitBridges);
    }

    private void FitBridges()
    {
        if (_primaryBridge.IsReady) _primaryBridge.Fit();
        if (_splitOpen && _splitBridge is { IsReady: true }) _splitBridge.Fit();
    }

    private void UpdateSurfaceVisibility()
    {
        bool useWebView = !_headlessFallback && !_primaryBridge.IsFailed && _primaryBridge.IsReady && _tabs.Count > 0;
        WebViewHost.Visibility = useWebView ? Visibility.Visible : Visibility.Collapsed;
        FallbackSurface.Visibility = useWebView ? Visibility.Collapsed : Visibility.Visible;
        bool hideQuickBar = useWebView && ActiveTab?.Pty is { IsRunning: true } && !_quickBarPinned;
        QuickExecStrip.Visibility = hideQuickBar ? Visibility.Collapsed : Visibility.Visible;
        TxtModeBadge.Text = useWebView ? "VT100" : (_tabs.Count > 0 ? "CONPTY" : "QUICK EXEC");
    }

    private void RenderTabs()
    {
        SessionTabsPanel.Children.Clear();
        if (_tabs.Count == 0)
        {
            SessionTabsPanel.Children.Add(new TextBlock
            {
                Text = _host is null ? "暂无活跃终端" : $"{_host.Name} · Quick Exec 就绪",
                FontSize = 11.5, Foreground = ChromeMutedFg, VerticalAlignment = VerticalAlignment.Center
            });
            UpdateSurfaceVisibility();
            UpdateDisconnectBanner();
            return;
        }

        foreach (var tab in _tabs)
        {
            bool active = tab.Id == _activeTabId;
            var pill = new Border
            {
                CornerRadius = new CornerRadius(5), Padding = new Thickness(9, 4, 5, 4), Margin = new Thickness(0, 0, 4, 0),
                Cursor = Cursors.Hand, Background = active ? TabActiveBg : Brushes.Transparent
            };
            pill.MouseEnter += (_, _) => { if (!active) pill.Background = TabHoverBg; };
            pill.MouseLeave += (_, _) => { if (!active) pill.Background = Brushes.Transparent; };

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var dot = new Ellipse { Width = 5.5, Height = 5.5, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            if (tab.IsDisconnected) dot.SetResourceReference(Shape.FillProperty, "ActionAmberBrush");
            else if (tab.Pty is { IsRunning: false }) dot.Fill = ChromeMutedFg;
            else dot.SetResourceReference(Shape.FillProperty, "StatusOnlineBrush");
            sp.Children.Add(dot);

            sp.Children.Add(new TextBlock
            {
                Text = tab.Title, FontSize = 11.5, FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = active ? ChromeActiveFg : ChromeMutedFg, VerticalAlignment = VerticalAlignment.Center
            });

            var closeBtn = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(4), Margin = new Thickness(6, 0, 0, 0),
                Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = "关闭会话",
                Child = new SymbolIcon(SymbolRegular.Dismiss12) { FontSize = 10, Foreground = ChromeMutedFg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            closeBtn.MouseEnter += (_, _) => closeBtn.Background = TabHoverBg;
            closeBtn.MouseLeave += (_, _) => closeBtn.Background = Brushes.Transparent;
            closeBtn.MouseLeftButtonDown += (_, ev) => { ev.Handled = true; CloseTab(tab.Id); };
            sp.Children.Add(closeBtn);
            pill.Child = sp;
            pill.MouseLeftButtonDown += (_, _) => { ActivateTab(tab); SessionsListChanged?.Invoke(); };
            SessionTabsPanel.Children.Add(pill);
        }
        UpdateSurfaceVisibility();
        UpdateDisconnectBanner();
    }

    private void CloseTab(string tabId)
    {
        var tab = _tabs.FirstOrDefault(t => t.Id == tabId);
        if (tab is null) return;
        tab.ManuallyClosed = true;
        _tabs.Remove(tab);
        try { tab.Pty?.Dispose(); } catch { }
        if (_activeTabId == tabId) _activeTabId = _tabs.LastOrDefault()?.Id;
        RenderTabs();
        SyncActiveTabOutput();
        SyncHostSidebarAndStatus();
        SessionsListChanged?.Invoke();
    }

    private void SyncActiveTabOutput()
    {
        UpdateSurfaceVisibility();
        UpdateDisconnectBanner();
        var tab = ActiveTab;
        if (tab is null)
        {
            OutputBox.Text = "点击「新标签」启动原生 ConPTY + xterm.js 交互式终端（完整支持 vim / htop / tmux / ANSI 色彩）。\r\n";
            return;
        }
        if (_primaryBridge.IsReady)
        {
            _primaryBridge.ResetAndWrite(tab.RawBuffer.ToArray());
            tab.Pty?.Resize(_termCols, _termRows);
            _primaryBridge.Focus();
        }
        else
        {
            OutputBox.Text = tab.PlainBuffer.ToString();
            OutputBox.ScrollToEnd();
        }
    }

    private async Task SendInputOrQuickExecAsync(string command)
    {
        if (ActiveTab?.Pty is { IsRunning: true } pty)
        {
            pty.SendInput(command + "\r");
            if (_primaryBridge.IsReady) _primaryBridge.Focus();
            return;
        }
        await ExecuteQuickCommandAsync(command);
    }

    private async Task ExecuteQuickCommandAsync(string command)
    {
        var host = ResolveActiveHost();
        if (_client is null || host is null || string.IsNullOrWhiteSpace(command)) return;
        BtnRun.IsEnabled = false;
        OutputBox.AppendText($"\r\n$ [{host.Name}] {command}\r\n");
        OutputBox.ScrollToEnd();
        try
        {
            var payload = new Dictionary<string, object?> { ["host"] = host.Id, ["command"] = command, ["raw"] = true, ["sample_secs"] = 30 };
            JsonNode? res = await _client.CallRawAsync("ai.exec", payload, TimeSpan.FromSeconds(40));
            string execStatus = res?["status"]?.GetValue<string>() ?? "ok";
            if (execStatus is "pending_approval" or "handed_over" or "rejected")
            {
                (string line, string toast) = execStatus switch
                {
                    "pending_approval" => ("[需要安全审批] 已进入 AI 安全审批队列。\r\n", "该指令需要安全审批"),
                    "handed_over" => ("[终端接管] 该指令已转交本地终端人工执行。\r\n", "该指令已转交本地终端执行"),
                    _ => ("[已拒绝] 安全审批拒绝了该指令执行。\r\n", "安全审批已拒绝该指令")
                };
                OutputBox.AppendText(line);
                ToastRequested?.Invoke(toast);
                return;
            }
            if (res?["lines"]?.AsArray() is { } lines)
                foreach (var l in lines) OutputBox.AppendText(DisplayFormatters.StripAnsi(l?.GetValue<string>() ?? "") + "\r\n");
            if (res?["exit_code"]?.GetValue<int?>() is { } rc && rc != 0)
                OutputBox.AppendText($"[exit {rc}]\r\n");
            OutputBox.ScrollToEnd();
        }
        catch (Exception ex)
        {
            _logger?.Exception("terminal", "quick_exec.failed", ex, host: host.Name);
            OutputBox.AppendText($"[error] {ex.Message}\r\n");
        }
        finally
        {
            BtnRun.IsEnabled = true;
        }
    }

    private void OnTerminalPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F) { OpenSearchBar(); e.Handled = true; }
    }

    private async void OnNewSessionClick(object sender, RoutedEventArgs e) { var h = ResolveActiveHost(); await StartEmbeddedSessionAsync(h, h?.Profile.WorkDir); }
    private async void OnLaunchWtClick(object sender, RoutedEventArgs e) => await LaunchExternalTerminalAsync(ResolveActiveHost()?.Profile.WorkDir);
    private void OnToggleSidebarClick(object sender, RoutedEventArgs e) { _sidebarUserVisible = !_sidebarUserVisible; UpdateAdaptiveSidebarLayout(); }
    private void OnToggleSearchClick(object sender, RoutedEventArgs e) { if (_searchBarOpen) CloseSearchBar(); else OpenSearchBar(); }
    private async void OnToggleSplitClick(object sender, RoutedEventArgs e) => await ToggleSplitPaneAsync();
    private void OnToggleSftpDrawerClick(object sender, RoutedEventArgs e) => SetSftpDrawerOpen(!_sftpDrawerOpen);
    private void OnCloseSftpDrawerClick(object sender, RoutedEventArgs e) => SetSftpDrawerOpen(false);
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) { _fallbackSearchIndex = -1; ExecuteSearch(backward: false); }
    private void OnSearchPrevClick(object sender, RoutedEventArgs e) => ExecuteSearch(backward: true);
    private void OnSearchNextClick(object sender, RoutedEventArgs e) => ExecuteSearch(backward: false);
    private void OnSearchCloseClick(object sender, RoutedEventArgs e) => CloseSearchBar();
    private async void OnReconnectTabClick(object sender, RoutedEventArgs e) => await ReconnectActiveTabAsync();
    private void OnCloseDisconnectedTabClick(object sender, RoutedEventArgs e) { if (_activeTabId is not null) CloseTab(_activeTabId); }
    private void OnSendCtrlCClick(object sender, RoutedEventArgs e) => ActiveTab?.Pty?.SendInput("\x03");
    private void OnExpandFullClick(object sender, RoutedEventArgs e) { if (_activeTabId is not null) ExpandFullScreenRequested?.Invoke(_activeTabId); }
    private void OnCollapseDrawerClick(object sender, RoutedEventArgs e) => CollapseDrawerRequested?.Invoke();

    private void OnSearchBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CloseSearchBar(); e.Handled = true; }
        else if (e.Key == Key.Enter) { ExecuteSearch(backward: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)); e.Handled = true; }
    }

    private void OnStatusTierClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tier } && ResolveActiveHost() is { } host)
            QuickTierChangeRequested?.Invoke(host.Id, tier);
    }

    private void OnToggleQuickBarClick(object sender, RoutedEventArgs e)
    {
        _quickBarPinned = !_quickBarPinned;
        UpdateSurfaceVisibility();
        if (QuickExecStrip.Visibility == Visibility.Visible) CmdBox.Focus();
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
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        string cmd = CmdBox.Text.Trim();
        CmdBox.Clear();
        await SendInputOrQuickExecAsync(cmd);
    }

    private async void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string cmd }) await SendInputOrQuickExecAsync(cmd);
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        ActiveTab?.PlainBuffer.Clear();
        ActiveTab?.RawBuffer.Clear();
        OutputBox.Clear();
        if (_primaryBridge.IsReady) _primaryBridge.Clear();
    }
}
