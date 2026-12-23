using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;

namespace Portico.Windows.Views;

public partial class TerminalView : UserControl
{
    private const string EmptyOutputPrompt =
        "点击「+」启动原生 ConPTY + xterm.js 交互式终端（完整支持 vim / htop / tmux / ANSI 色彩）。\r\n";

    private readonly TerminalSessionCoordinator _sessions;
    private readonly Action<AppThemeMode> _effectiveThemeChangedHandler;

    private HostItem? _host;
    private IReadOnlyDictionary<string, HostItem> _hostsById = new Dictionary<string, HostItem>();
    private IReadOnlyDictionary<string, HostSnapshot> _snapshotsById = new Dictionary<string, HostSnapshot>();
    private IReadOnlyList<PortForwardRuleStatusModel>? _forwards;

    private string _terminalThemeId = TerminalPalettes.FollowThemeId;
    private double _terminalFontSize = 12.5;
    private TerminalPaletteSpec _resolvedPalette;
    private TerminalChromePalette _resolvedChrome;

    private bool _quickBarPinned;
    private bool _isDockedDrawer;
    private bool _sidebarUserVisible = true;
    private bool _searchBarOpen;
    private bool _sftpDrawerOpen;
    private int _fallbackSearchIndex = -1;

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

    public string? ActiveSessionId => _sessions.ActiveTabId;
    public string ActiveSessionTitle => _sessions.ActiveTab?.Title ?? (_host?.Name ?? "ConPTY Terminal");
    public string? ActiveSessionHostId => _sessions.ActiveTab?.HostId ?? _host?.Id;
    public bool HasRunningSessions => _sessions.HasRunningSessions;
    public int RunningSessionCount => _sessions.RunningSessionCount;
    public string ExternalTerminalPreference
    {
        get => _sessions.ExternalTerminalPreference;
        set => _sessions.ExternalTerminalPreference = value;
    }

    public TerminalPaletteSpec ResolvedPalette => _resolvedPalette;
    public TerminalChromePalette ResolvedChrome => _resolvedChrome;
    public string ConfiguredThemeId => _terminalThemeId;

    public TerminalView()
    {
        _resolvedPalette = TerminalPalettes.Resolve(_terminalThemeId, ThemeManager.Current);
        _resolvedChrome = TerminalPalettes.ResolveChrome(_resolvedPalette);
        InitializeComponent();

        _sessions = new TerminalSessionCoordinator(Dispatcher);
        WireSessionCoordinatorEvents();
        WireSidebarEvents();

        OutputBox.Text = EmptyOutputPrompt;
        ApplyTerminalAppearance(_terminalThemeId, _terminalFontSize);

        _effectiveThemeChangedHandler = OnEffectiveThemeChanged;
        ThemeManager.EffectiveThemeChanged += _effectiveThemeChangedHandler;

        RefreshChromeState();
        SizeChanged += (_, _) => { UpdateAdaptiveSidebarLayout(); _sessions.FitBridges(); };
    }

    public void Attach(DaemonClient client, ClientLogger? logger = null)
        => _sessions.Attach(client, logger);

    public void SetHeadlessFallbackMode(bool headless)
        => _sessions.SetHeadlessFallbackMode(headless);

    public void SetDrawerMode(bool isDockedDrawer)
    {
        _isDockedDrawer = isDockedDrawer;
        BtnExpandFull.Visibility = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;
        BtnCollapseDrawer.Visibility = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;

        var fullOnlyVis = isDockedDrawer ? Visibility.Collapsed : Visibility.Visible;
        BtnToggleSidebar.Visibility = fullOnlyVis;
        BtnSplitPane.Visibility = fullOnlyVis;
        BtnSftpDrawer.Visibility = fullOnlyVis;
        BtnLaunchWt.Visibility = fullOnlyVis;

        var dockedMenuVis = isDockedDrawer ? Visibility.Visible : Visibility.Collapsed;
        MenuDockedOnlySep.Visibility = dockedMenuVis;
        MenuToggleSplit.Visibility = dockedMenuVis;
        MenuToggleSftp.Visibility = dockedMenuVis;
        MenuLaunchWt.Visibility = dockedMenuVis;

        UpdateAdaptiveSidebarLayout();
        Dispatcher.BeginInvoke(() => _sessions.FitBridges());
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

    public List<SidebarTerminalEntry> GetSidebarEntries() => _sessions.GetSidebarEntries();

    public bool SelectSession(string sessionId) => _sessions.SelectTab(sessionId);

    public bool SelectSessionForHost(string hostId) => _sessions.SelectTabForHost(hostId);

    public void CloseSession(string sessionId) => _sessions.CloseTab(sessionId);

    public void ApplyTerminalAppearance(string themeId, double fontSize)
    {
        _terminalThemeId = string.IsNullOrWhiteSpace(themeId) ? TerminalPalettes.FollowThemeId : themeId.Trim();
        _terminalFontSize = Math.Clamp(fontSize, 10, 22);

        _resolvedPalette = TerminalPalettes.Resolve(_terminalThemeId, ThemeManager.Current);
        _resolvedChrome = TerminalPalettes.ResolveChrome(_resolvedPalette);

        TerminalChromeRenderer.ApplyChromePalette(
            this, TopChromeBar, QuickExecStrip, StatusBarBorder,
            TerminalSurface, SplitPaneHost, OutputBox, SplitOutputBox,
            _resolvedChrome, _terminalFontSize);

        _sessions.ApplyAppearance(_resolvedPalette, _terminalFontSize);
        RefreshChromeState();
    }

    public void SetHost(HostItem? host)
    {
        _host = host;
        SyncHostSidebarAndStatus();
    }

    public void LoadQaFixture(HostItem host, string themeId)
    {
        _host = host;
        ApplyTerminalAppearance(themeId, 12.5);
        _sessions.LoadQaFixture(host);
        UpdateAdaptiveSidebarLayout();
    }

    public Task<string?> StartEmbeddedSessionAsync(
        HostItem? targetHost = null,
        string? workingDir = null,
        string? remoteCommand = null,
        string? customTitle = null)
    {
        var host = targetHost ?? _host;
        return _sessions.StartSessionAsync(host, WebViewHost, _resolvedPalette, workingDir, remoteCommand, customTitle);
    }

    public Task LaunchExternalTerminalAsync(string? workingDir = null, string? remoteCommand = null)
        => _sessions.LaunchExternalTerminalAsync(ResolveActiveHost(), workingDir, remoteCommand);

    public void DisposeSessions()
    {
        ThemeManager.EffectiveThemeChanged -= _effectiveThemeChangedHandler;
        _sessions.DisposeAll(SplitWebViewHost);
        ResetSplitLayoutVisuals();
    }

    private void WireSessionCoordinatorEvents()
    {
        _sessions.StateChanged += RefreshChromeState;
        _sessions.ActiveTabContentChanged += SyncActiveTabOutput;
        _sessions.PrimaryFallbackAppended += text =>
        {
            OutputBox.AppendText(text);
            OutputBox.ScrollToEnd();
        };
        _sessions.SplitFallbackReplaced += text => SplitOutputBox.Text = text;
        _sessions.SplitFallbackAppended += text =>
        {
            SplitOutputBox.AppendText(text);
            SplitOutputBox.ScrollToEnd();
        };
        _sessions.SplitWebViewSurfaceChanged += useWebView =>
        {
            SplitWebViewHost.Visibility = useWebView ? Visibility.Visible : Visibility.Collapsed;
            SplitFallbackSurface.Visibility = useWebView ? Visibility.Collapsed : Visibility.Visible;
        };
        _sessions.SearchResultChanged += UpdateSearchCounter;
        _sessions.OpenSearchRequested += OpenSearchBar;
        _sessions.ToastRequested += msg => ToastRequested?.Invoke(msg);
        _sessions.SessionsListChanged += () => SessionsListChanged?.Invoke();
        _sessions.NewSessionBusyChanged += busy => BtnNewConPty.IsEnabled = !busy;
        _sessions.ReconnectBusyChanged += busy => BtnReconnectTab.IsEnabled = !busy;
        _sessions.QuickExecBusyChanged += busy => BtnRun.IsEnabled = !busy;
        _sessions.FocusQuickInputRequested += () => CmdBox.Focus();
    }

    private void WireSidebarEvents()
    {
        HostInfoSidebar.QuickTierChangeRequested += (hostId, tier) => QuickTierChangeRequested?.Invoke(hostId, tier);
        HostInfoSidebar.OpenFilesRequested += hostId => OpenFilesRequested?.Invoke(hostId);
        HostInfoSidebar.OpenDetailRequested += hostId => OpenDetailRequested?.Invoke(hostId);
        HostInfoSidebar.OpenContainerShellRequested += (hostId, cid) => OpenContainerShellRequested?.Invoke(hostId, cid);
        HostInfoSidebar.CollapseRequested += () => { _sidebarUserVisible = false; UpdateAdaptiveSidebarLayout(); };
    }

    private void OnEffectiveThemeChanged(AppThemeMode mode)
    {
        if (!TerminalPalettes.IsFollowTheme(_terminalThemeId))
            return;
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        if (Dispatcher.CheckAccess())
            ApplyTerminalAppearance(_terminalThemeId, _terminalFontSize);
        else
            Dispatcher.BeginInvoke(() => ApplyTerminalAppearance(_terminalThemeId, _terminalFontSize));
    }

    private HostItem? ResolveActiveHost()
    {
        string? hid = ActiveSessionHostId;
        return !string.IsNullOrEmpty(hid) && _hostsById.TryGetValue(hid, out var found) ? found : _host;
    }

    private FontFamily ResolveMonoFont()
        => TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Cascadia Mono, Consolas, Courier New");

    private void RefreshChromeState()
    {
        TerminalChromeRenderer.RenderSessionTabs(
            SessionTabsPanel,
            _sessions.Tabs,
            _sessions.ActiveTabId,
            _host,
            _resolvedChrome,
            ResolveMonoFont(),
            onSelectTab: tab => { _sessions.ActivateTab(tab); SessionsListChanged?.Invoke(); },
            onCloseTab: tabId => _sessions.CloseTab(tabId));

        UpdateSurfaceVisibility();
        UpdateDisconnectBanner();
        SyncHostSidebarAndStatus();
        UpdateActionToggleHighlights();
    }

    private void SyncHostSidebarAndStatus()
    {
        var host = ResolveActiveHost();
        HostSnapshot? snap = host is not null && _snapshotsById.TryGetValue(host.Id, out var s) ? s : null;
        HostInfoSidebar.SetHostContext(host, snap, _forwards);
        TxtSftpDrawerHost.Text = host?.Name ?? "";

        TerminalChromeRenderer.UpdateStatusBar(
            host, snap, _sessions.ActiveTab,
            _sessions.TermCols, _sessions.TermRows, _sessions.IsSplitOpen,
            _resolvedChrome,
            BadgeConPty, DotStatusConnection, TxtConPtyLabel,
            TxtStatusEndpoint, TxtStatusDims, BadgeSplitActive,
            BtnStatusTierDev, BtnStatusTierStg, BtnStatusTierProd, BtnStatusTierRo);
    }

    private void UpdateAdaptiveSidebarLayout()
    {
        double width = ActualWidth > 0 ? ActualWidth : Width;
        bool show = _sidebarUserVisible && !_isDockedDrawer && width > 0;
        if (show && width >= 900)
        {
            LeftSidebarCol.Width = new GridLength(236);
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

        UpdateActionToggleHighlights();
        Dispatcher.BeginInvoke(() => _sessions.FitBridges());
    }

    private void UpdateActionToggleHighlights()
    {
        bool sidebarVisible = HostInfoSidebar.Visibility == Visibility.Visible;
        BtnToggleSidebar.Content = sidebarVisible ? "收起遥测栏" : "展开遥测栏";
        BtnToggleSidebar.Foreground = sidebarVisible ? _resolvedChrome.TextPrimary : _resolvedChrome.TextSecondary;

        BtnSplitPane.Content = _sessions.IsSplitOpen ? "取消分屏" : "双终端分屏";
        BtnSplitPane.Foreground = _sessions.IsSplitOpen ? _resolvedChrome.TextPrimary : _resolvedChrome.TextSecondary;

        BtnSftpDrawer.Foreground = _sftpDrawerOpen ? _resolvedChrome.TextPrimary : _resolvedChrome.TextSecondary;
        BtnLaunchWt.Foreground = _resolvedChrome.TextPrimary;
        BtnExpandFull.Foreground = _resolvedChrome.TextPrimary;
        BtnCollapseDrawer.Foreground = _resolvedChrome.TextSecondary;
        BtnTermOverflow.Foreground = _searchBarOpen ? _resolvedChrome.TextPrimary : _resolvedChrome.TextSecondary;
        BtnNewConPty.Foreground = _resolvedChrome.TextPrimary;
    }

    private void UpdateDisconnectBanner()
    {
        var tab = _sessions.ActiveTab;
        if (tab is { IsDisconnected: true })
        {
            DisconnectInfoBar.Message = $"SSH 会话已断开（退出码 {tab.ExitCode ?? 0}），可直接重新连接或关闭当前标签。";
            DisconnectInfoBar.IsOpen = true;
            DisconnectInfoBar.Visibility = Visibility.Visible;
        }
        else
        {
            DisconnectInfoBar.IsOpen = false;
            DisconnectInfoBar.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateSurfaceVisibility()
    {
        bool useWebView = !_sessions.IsHeadlessFallback
            && !_sessions.PrimaryBridge.IsFailed
            && _sessions.PrimaryBridge.IsReady
            && _sessions.Tabs.Count > 0;
        WebViewHost.Visibility = useWebView ? Visibility.Visible : Visibility.Collapsed;
        FallbackSurface.Visibility = useWebView ? Visibility.Collapsed : Visibility.Visible;

        bool hideQuickBar = useWebView && _sessions.ActiveTab?.Pty is { IsRunning: true } && !_quickBarPinned;
        QuickExecStrip.Visibility = hideQuickBar ? Visibility.Collapsed : Visibility.Visible;
        TxtModeBadge.Text = useWebView ? "VT100" : (_sessions.Tabs.Count > 0 ? "CONPTY" : "QUICK");
    }

    private void SyncActiveTabOutput()
    {
        UpdateSurfaceVisibility();
        UpdateDisconnectBanner();
        var tab = _sessions.ActiveTab;
        if (tab is null)
        {
            OutputBox.Text = EmptyOutputPrompt;
            return;
        }
        if (_sessions.PrimaryBridge.IsReady)
        {
            _sessions.PrimaryBridge.ResetAndWrite(tab.RawBuffer.ToArray());
            tab.Pty?.Resize(_sessions.TermCols, _sessions.TermRows);
            _sessions.PrimaryBridge.Focus();
        }
        else
        {
            OutputBox.Text = tab.PlainBuffer.ToString();
            OutputBox.ScrollToEnd();
        }
    }

    private void OpenSearchBar()
    {
        _searchBarOpen = true;
        SearchBarBorder.Visibility = Visibility.Visible;
        UpdateActionToggleHighlights();
        Dispatcher.BeginInvoke(() => { SearchBox.Focus(); SearchBox.SelectAll(); });
    }

    private void CloseSearchBar()
    {
        _searchBarOpen = false;
        SearchBarBorder.Visibility = Visibility.Collapsed;
        TxtSearchMatches.Text = "";
        _fallbackSearchIndex = -1;
        UpdateActionToggleHighlights();
        if (_sessions.PrimaryBridge.IsReady) { _sessions.PrimaryBridge.ClearSearch(); _sessions.PrimaryBridge.Focus(); }
        else OutputBox.Select(OutputBox.Text.Length, 0);
    }

    private void ExecuteSearch(bool backward)
    {
        string query = SearchBox.Text ?? "";
        if (string.IsNullOrEmpty(query))
        {
            TxtSearchMatches.Text = "";
            _fallbackSearchIndex = -1;
            if (_sessions.PrimaryBridge.IsReady) _sessions.PrimaryBridge.ClearSearch();
            return;
        }
        if (_sessions.PrimaryBridge.IsReady) { _sessions.PrimaryBridge.Search(query, backward: backward, caseSensitive: false); return; }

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
        TxtSearchMatches.SetResourceReference(TextBlock.ForegroundProperty, totalMatches <= 0 ? "StatusWarnBrush" : "TextFillColorSecondaryBrush");
    }

    private async Task ToggleSplitPaneAsync()
    {
        if (_sessions.IsSplitOpen)
        {
            _sessions.CloseSplitPane(SplitWebViewHost);
            ResetSplitLayoutVisuals();
            return;
        }

        var host = ResolveActiveHost();
        if (host is null) { ToastRequested?.Invoke("请先选择一个主机后再开启分屏"); return; }

        SplitSplitterCol.Width = new GridLength(9);
        SplitPaneCol.Width = new GridLength(1, GridUnitType.Star);
        SplitPaneSplitter.Visibility = Visibility.Visible;
        SplitPaneHost.Visibility = Visibility.Visible;

        await _sessions.OpenSplitPaneAsync(host, SplitWebViewHost, _resolvedPalette, _terminalFontSize, SplitConnectPlanRequested);
        _ = Dispatcher.BeginInvoke(() => _sessions.FitBridges());
    }

    private void ResetSplitLayoutVisuals()
    {
        SplitWebViewHost.Visibility = Visibility.Collapsed;
        SplitFallbackSurface.Visibility = Visibility.Collapsed;
        SplitPaneHost.Visibility = Visibility.Collapsed;
        SplitPaneSplitter.Visibility = Visibility.Collapsed;
        SplitSplitterCol.Width = new GridLength(0);
        SplitPaneCol.Width = new GridLength(0);
        UpdateActionToggleHighlights();
        Dispatcher.BeginInvoke(() => _sessions.FitBridges());
    }

    private void SetSftpDrawerOpen(bool open)
    {
        _sftpDrawerOpen = open;
        SftpDrawerPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) Controls.ViewTransitionHelper.AnimateDrawerSlideIn(SftpDrawerPanel, 18, 185);
        SftpDrawerCol.Width = open ? new GridLength(440) : new GridLength(0);
        TxtSftpDrawerHost.Text = ResolveActiveHost()?.Name ?? "";
        UpdateActionToggleHighlights();
        SftpDrawerToggled?.Invoke(ActiveSessionHostId ?? _host?.Id ?? "", open);
        Dispatcher.BeginInvoke(() => _sessions.FitBridges());
    }

    private void OnTermOverflowClick(object sender, RoutedEventArgs e)
    {
        if (BtnTermOverflow.ContextMenu is not null)
        {
            BtnTermOverflow.ContextMenu.PlacementTarget = BtnTermOverflow;
            BtnTermOverflow.ContextMenu.IsOpen = true;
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
    private async void OnReconnectTabClick(object sender, RoutedEventArgs e) => await _sessions.ReconnectActiveTabAsync();
    private void OnCloseDisconnectedTabClick(object sender, RoutedEventArgs e) { if (_sessions.ActiveTabId is not null) _sessions.CloseTab(_sessions.ActiveTabId); }
    private void OnSendCtrlCClick(object sender, RoutedEventArgs e) => _sessions.SendCtrlC();
    private void OnExpandFullClick(object sender, RoutedEventArgs e) { if (_sessions.ActiveTabId is not null) ExpandFullScreenRequested?.Invoke(_sessions.ActiveTabId); }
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
        await _sessions.SendInputOrQuickExecAsync(ResolveActiveHost(), cmd);
    }

    private async void OnCmdKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        string cmd = CmdBox.Text.Trim();
        CmdBox.Clear();
        await _sessions.SendInputOrQuickExecAsync(ResolveActiveHost(), cmd);
    }

    private async void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string cmd }) await _sessions.SendInputOrQuickExecAsync(ResolveActiveHost(), cmd);
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _sessions.ClearActiveTab();
        OutputBox.Clear();
    }
}
