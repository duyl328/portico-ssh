using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class MainWindow : FluentWindow
{
    private readonly DaemonClient _client;
    private readonly SecurityPolicyService _policyService;
    private readonly WindowsKeyStore _keyStore;
    private readonly TelemetryTracker _telemetry;
    private readonly LocalEditWatcher _editWatcher;
    private readonly FluentDialogService _dialogService = new();
    private readonly IDisposable _terminalOverlayRegistration;
    private readonly HashSet<WebView2> _suspendedWebViews = new();
    private readonly GlobalHotkeyService _hotkeyService = new();
    private readonly PowerLifecycleService _powerService = new();
    private readonly TrayIconService _trayService = new();
    private readonly UiPreferences _prefs;
    private readonly Stopwatch _bootWatch = Stopwatch.StartNew();
    private readonly DispatcherTimer _approvalTimer;
    private readonly DispatcherTimer _watcherHeartbeatTimer;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _editTimer;
    private readonly Wpf.Ui.SnackbarService _snackbarService = new();
    private readonly TerminalView _terminalView = new();
    private readonly FilesView _terminalSftpDrawerView = new();
    private readonly string _watcherId = $"win-app-{Environment.ProcessId}-{Guid.NewGuid():N}"[..32];

    private List<HostItem> _hosts = new();
    private Dictionary<string, HostSnapshot> _snapshots = new();
    private string _activeSection = "status"; // status | containers | snippets | ai | vault | settings
    private string? _inspectingHostId;
    private string _hostDetailTab = "overview"; // overview | files | tunnels
    private bool _dockedTerminalOpen;
    private bool _servicesSplitOpen = true;
    private string? _fullScreenTerminalId;
    private bool _wasFullScreenTerminal;
    private bool? _paneOpenBeforeFullScreen;
    private bool _suppressPaneTogglePrefSave;
    private string _lastAnimatedViewKey = "";
    private bool _vaultUnlocked = true;
    private int _pendingApprovalCount;
    private int _pendingKbiCount;
    private readonly bool _offlineDemoMode;
    private readonly bool _startMinimizedToTray;
    private bool _approvalPopupOpen;
    private Dialogs.ApprovalPopupWindow? _approvalPopup;
    private string? _activeKbiChallengeId;
    private CancellationTokenSource? _activeKbiCts;
    private readonly HashSet<string> _dismissedKbiIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressDetailTabEvent;
    private bool _suppressModeEvent;
    private bool _forceQuit;
    private bool _exitConfirmInProgress;
    private bool _editPollInFlight;
    private bool _approvalPollInFlight;
    private bool _autoRefreshInFlight;
    private DateTime _lastDetailRefreshUtc = DateTime.MinValue;
    private DateTime _lastOverviewRefreshUtc = DateTime.MinValue;
    private DateTime _lastOfflineRefreshUtc = DateTime.MinValue;
    private DateTime _lastContainerRefreshUtc = DateTime.MinValue;

    public IFluentDialogService DialogService => _dialogService;
    internal TerminalView TerminalViewForTesting => _terminalView;
    internal LocalEditWatcher EditWatcherForTesting => _editWatcher;

    public MainWindow(DaemonClient client, UiPreferences? prefs = null, bool offlineDemoMode = false, TelemetryTracker? telemetry = null, bool startMinimizedToTray = false)
    {
        InitializeComponent();
        _client = client;
        _policyService = new SecurityPolicyService(client);
        _prefs = prefs ?? UiPreferencesStore.Load(client.DataDir);
        _offlineDemoMode = offlineDemoMode;
        _startMinimizedToTray = startMinimizedToTray;
        _servicesSplitOpen = _prefs.DetailServicesSplitOpen;
        if (offlineDemoMode)
            ViewTransitionHelper.SuppressAnimations = true;

        _dialogService.AttachHost(RootContentDialogHost);
        _terminalOverlayRegistration = _dialogService.RegisterOverlayParticipant(suspended =>
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;
            if (Dispatcher.CheckAccess())
                ApplyTerminalAirspaceSuspension(suspended);
            else
                Dispatcher.Invoke(() => ApplyTerminalAirspaceSuspension(suspended));
        });

        _keyStore = new WindowsKeyStore(client.DataDir);
        _telemetry = telemetry ?? new TelemetryTracker(client);
        if (_client.Logger is null)
            _client.AttachLogger(_telemetry.Logger);
        _editWatcher = new LocalEditWatcher(client, msg => Dispatcher.Invoke(() => ShowToast(msg)), _telemetry.Logger)
        {
            ConflictResolver = ResolveLocalEditConflict
        };

        _terminalView.Attach(client, _telemetry.Logger);
        _terminalView.SetHeadlessFallbackMode(_offlineDemoMode);
        _terminalSftpDrawerView.Attach(client, _editWatcher);
        _terminalSftpDrawerView.ToastRequested += ShowToast;
        _terminalView.SetSftpDrawerContent(_terminalSftpDrawerView);
        ContainersView.Attach(client);
        FilesView.Attach(client, _editWatcher, _telemetry.Logger);
        HostDetailView.Attach(client, _dialogService);
        TunnelsView.Attach(client);
        CommandsView.Attach(client);
        AiCenterView.Attach(client, _dialogService);
        VaultView.Attach(client, _keyStore, _dialogService);
        SettingsView.Attach(client, _keyStore, _telemetry, _prefs, _dialogService);

        ApplyUiPreferencesToLayout();
        WireEvents();

        _approvalTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _approvalTimer.Tick += async (_, _) => await AdaptiveApprovalPollAsync();

        _watcherHeartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _watcherHeartbeatTimer.Tick += async (_, _) => await SendWatcherHeartbeatAsync();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += async (_, _) => await FocusAwareAutoRefreshTickAsync();

        _editTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _editTimer.Tick += async (_, _) =>
        {
            if (_editPollInFlight) return;
            _editPollInFlight = true;
            try { await Task.Run(() => _editWatcher.PollChangesAsync()); }
            finally { _editPollInFlight = false; }
        };

        _snackbarService.SetSnackbarPresenter(RootSnackbarPresenter);

        ThemeManager.EffectiveThemeChanged += mode =>
            Dispatcher.Invoke(() =>
            {
                _terminalView.ApplyTerminalAppearance(_prefs.TerminalTheme, _prefs.TerminalFontSize);
                SyncThemeToggleIcon(mode);
            });

        Loaded += async (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            SyncThemeToggleIcon(ThemeManager.Current);
            if (!_offlineDemoMode)
            {
                _hotkeyService.Attach(this, () => GlobalHotkeyService.ToggleWindow(this), _telemetry.Logger);
                SyncGlobalHotkey();
                _powerService.Start(() => Dispatcher.Invoke(() => _ = HandleSystemResumeAsync()), _telemetry.Logger);
                _trayService.Attach(
                    this,
                    onOpenRequested: () => Dispatcher.Invoke(RestoreFromTray),
                    onQuickJumpRequested: () => Dispatcher.Invoke(() => { RestoreFromTray(); OpenQuickJump(); }),
                    onExitRequested: () => Dispatcher.Invoke(RequestExplicitExit),
                    logger: _telemetry.Logger);
                _trayService.OpenAiCenterRequested += () => Dispatcher.Invoke(() => { RestoreFromTray(); SelectSection("ai"); });
                _trayService.RevokeAllJitRequested += () => Dispatcher.Invoke(() => _ = RevokeAllJitAsync());

                await BootstrapAsync();
                _ = SendWatcherHeartbeatAsync();
                _watcherHeartbeatTimer.Start();
                _approvalTimer.Start();
                _refreshTimer.Start();
                _editTimer.Start();
            }
        };

        Closing += OnWindowClosing;

        Closed += (_, _) =>
        {
            _watcherHeartbeatTimer.Stop();
            _approvalTimer.Stop();
            _refreshTimer.Stop();
            _editTimer.Stop();
            CancelActiveKbiChallenge();
            try { _approvalPopup?.ForceClose(); } catch { }
            if (!_offlineDemoMode)
            {
                try { Task.Run(() => _policyService.UnregisterWatcherAsync(_watcherId)).Wait(TimeSpan.FromMilliseconds(600)); } catch { }
            }
            _terminalOverlayRegistration.Dispose();
            _suspendedWebViews.Clear();
            _editWatcher.Dispose();
            _hotkeyService.Dispose();
            _powerService.Dispose();
            _trayService.Dispose();
            _terminalView.DisposeSessions();
        };
    }

    private RemoteConflictResolution ResolveLocalEditConflict(
        LocalEditWatcher.WatchedEntry entry,
        RemoteFileEntry remoteStat)
    {
        const string title = "远端文件已被修改（回传冲突）";
        string message =
            $"远端文件「{System.IO.Path.GetFileName(entry.LocalPath)}」在您编辑期间已变更（远端大小 {DisplayFormatters.FormatBytes(remoteStat.Size)}）。\n点击「覆盖远端」将覆盖远端版本；点击「取消」则另存为 .local 副本避免覆盖。";

        bool overwrite;
        if (Dispatcher.CheckAccess())
        {
            var frame = new DispatcherFrame();
            var confirmTask = Dialogs.ConfirmDialog.ShowConfirmAsync(
                _dialogService, title, message, confirmLabel: "覆盖远端", isDestructive: true);
            if (!confirmTask.IsCompleted)
            {
                _ = confirmTask.ContinueWith(
                    _ => Dispatcher.BeginInvoke(() => frame.Continue = false),
                    TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }
            overwrite = confirmTask.IsCompletedSuccessfully && confirmTask.Result;
        }
        else
        {
            overwrite = Dispatcher.InvokeAsync(() => Dialogs.ConfirmDialog.ShowConfirmAsync(
                    _dialogService, title, message, confirmLabel: "覆盖远端", isDestructive: true))
                .Task.Unwrap().GetAwaiter().GetResult();
        }

        return overwrite ? RemoteConflictResolution.OverwriteRemote : RemoteConflictResolution.SaveAsLocalCopy;
    }

    internal void ApplyTerminalAirspaceSuspension(bool suspended)
    {
        var primaryHost = _terminalView.FindName("WebViewHost") as Panel;
        var splitHost = _terminalView.FindName("SplitWebViewHost") as Panel;

        if (suspended)
        {
            SuspendVisibleWebViews(primaryHost);
            SuspendVisibleWebViews(splitHost);
            return;
        }

        foreach (var webView in _suspendedWebViews)
        {
            bool stillHosted = IsChildOfPanel(primaryHost, webView) || IsChildOfPanel(splitHost, webView);
            if (stillHosted && webView.Visibility == Visibility.Hidden)
            {
                webView.Visibility = Visibility.Visible;
            }
        }
        _suspendedWebViews.Clear();
    }

    private void SuspendVisibleWebViews(Panel? host)
    {
        if (host is null) return;
        foreach (UIElement child in host.Children)
        {
            if (child is WebView2 webView && webView.Visibility == Visibility.Visible)
            {
                webView.Visibility = Visibility.Hidden;
                _suspendedWebViews.Add(webView);
            }
        }
    }

    private static bool IsChildOfPanel(Panel? host, UIElement element)
        => host is not null && host.Children.Contains(element);

    private void SyncThemeToggleIcon(AppThemeMode mode)
    {
        BtnThemeToggle.Icon = new SymbolIcon(mode == AppThemeMode.Dark ? SymbolRegular.WeatherSunny20 : SymbolRegular.WeatherMoon20);
    }

    private void WireEvents()
    {
        Sidebar.HostSelected += id => OpenHostDetail(id, "overview");
        Sidebar.HostActivated += async h => await OpenDockedTerminalForHostAsync(h);
        Sidebar.TerminalSelected += OpenFullScreenTerminal;
        Sidebar.TerminalCloseRequested += id =>
        {
            _terminalView.CloseSession(id);
            if (_fullScreenTerminalId == id) _fullScreenTerminalId = _terminalView.ActiveSessionId;
            if (_terminalView.GetSidebarEntries().Count == 0) _dockedTerminalOpen = false;
            UpdateShellState();
        };
        Sidebar.BackToOverviewRequested += CloseHostDetail;

        var hostMenuCallbacks = new HostMenuCallbacks
        {
            OpenDetail = h => OpenHostDetail(h.Id, "overview"),
            OpenTerminal = async h => await OpenDockedTerminalForHostAsync(h),
            OpenExternalTerminal = async h => { _terminalView.SetHost(h); await _terminalView.LaunchExternalTerminalAsync(h.Profile.WorkDir); },
            OpenFiles = h => OpenHostDetail(h.Id, "files"),
            OpenTunnels = h => OpenHostDetail(h.Id, "tunnels"),
            ProbeHost = async h => await ProbeSingleHostAsync(h.Id),
            OpenAuth = OpenAuthAssistant,
            CopySshCommand = h =>
            {
                _snapshots.TryGetValue(h.Id, out var snap);
                string cmd = DisplayFormatters.FormatSshCommand(h, snap, _hosts);
                Clipboard.SetText(cmd);
                ShowToast($"已复制：{cmd}");
            },
            CopyAddress = h =>
            {
                string addr = (_snapshots.TryGetValue(h.Id, out var s) ? s.ActiveEndpoint?.Address : null) ?? h.Endpoints.FirstOrDefault()?.Address ?? "";
                if (!string.IsNullOrEmpty(addr)) { Clipboard.SetText(addr); ShowToast($"已复制地址 {addr}"); }
            },
            EditHost = OpenHostForm,
            GetAllHosts = () => _hosts,
            MergeIntoHost = async (target, source) => await MergeHostsAsync(target, source),
            DeleteHost = async h => await ConfirmDeleteHostAsync(h),
            EnrollKey = h => OpenEnrollKeyForHost(h.Id),
            ChangeTier = (h, tier) => _ = QuickChangeHostTierAsync(h.Id, tier)
        };
        Sidebar.SetHostMenuCallbacks(hostMenuCallbacks);
        FleetView.SetHostMenuCallbacks(hostMenuCallbacks);

        Sidebar.FilesDroppedOnHost += async (h, files) => { OpenHostDetail(h.Id, "files"); await FilesView.UploadExternalFilesAsync(h, files); };
        FleetView.FilesDroppedOnHost += async (h, files) => { OpenHostDetail(h.Id, "files"); await FilesView.UploadExternalFilesAsync(h, files); };

        FleetView.HostSelected += id => OpenHostDetail(id, "overview");
        FleetView.FilesRequested += h => OpenHostDetail(h.Id, "files");
        FleetView.TerminalRequested += async h => await OpenDockedTerminalForHostAsync(h);
        FleetView.AuthRequested += OpenAuthAssistant;
        FleetView.AddHostRequested += () => OpenHostForm(null);
        FleetView.ImportSshRequested += async () => await ImportSshConfigAsync();
        FleetView.ManageVaultRequested += () => SelectSection("vault");
        FleetView.MergeHostsRequested += async (primary, secondary) => await MergeHostsAsync(primary, secondary);
        FleetView.MergeAllCandidatesRequested += () => _ = MergeAllCandidatesAsync();
        FleetView.HostContainersRequested += hostId =>
        {
            var host = _hosts.FirstOrDefault(h => h.Id == hostId);
            SelectSection("containers");
            if (host is not null)
                ContainersView.FilterByHost(host.Name, exitedOnly: true);
        };
        FleetView.HostEnrollKeyRequested += OpenEnrollKeyForHost;
        FleetView.HostTierChangeRequested += (hostId, tier) => _ = QuickChangeHostTierAsync(hostId, tier);

        HostDetailView.AuthRequested += OpenAuthAssistant;
        HostDetailView.AuthResolvedRequested += async h => { await ReloadHostsAsync(); await ProbeSingleHostAsync(h.Id); };
        HostDetailView.VaultUnlockRequested += async h => { await OpenVaultDialogAsync(); await ReloadHostsAsync(); await ProbeSingleHostAsync(h.Id); };
        HostDetailView.ProbeEndpointsRequested += async h => await ProbeEndpointsAsync(h);
        HostDetailView.LockEndpointRequested += async (h, lbl) => await ToggleLockEndpointAsync(h, lbl);
        HostDetailView.CloneForFingerprintRequested += async (h, newName, fp) => await CloneHostForFingerprintAsync(h, newName, fp);
        HostDetailView.TrustFingerprintRequested += async (h, fp) => await TrustFingerprintAsync(h, fp);
        HostDetailView.SwitchHostRequested += id => OpenHostDetail(id, "overview");
        HostDetailView.AddWorkspaceRequested += async (h, name, root) => await AddWorkspaceAsync(h, name, root);
        HostDetailView.RemoveWorkspaceRequested += async (h, name) => await RemoveWorkspaceAsync(h, name);
        HostDetailView.ToastRequested += ShowToast;
        HostDetailView.LaunchWorkspaceTerminalRequested += async (h, dir) => await OpenDockedTerminalForHostAsync(h, dir);
        HostDetailView.HostUpdated += updated =>
        {
            int idx = _hosts.FindIndex(h => h.Id == updated.Id);
            if (idx >= 0) _hosts[idx] = updated;
            SyncAllViews();
            UpdateShellState();
        };
        HostDetailView.PolicyRulesChanged += () => _ = CommandsView.RefreshAsync();
        HostDetailView.OpenTerminalCommandRequested += async (hostId, shellCmd) =>
        {
            var host = _hosts.FirstOrDefault(h => h.Id == hostId);
            if (host is not null)
                await OpenDockedTerminalForHostAsync(host, null, shellCmd, $"服务 · {host.Name}");
        };
        HostDetailView.LeftWidthChanged += w => { _prefs.DetailLeftWidth = w; SavePrefs(); };
        HostDetailView.CloseServicesInspectorRequested += () =>
        {
            _servicesSplitOpen = false;
            _prefs.DetailServicesSplitOpen = false;
            SavePrefs();
            UpdateShellState();
        };
        HostDetailView.AlertStateChanged += SyncDetailServicesButtonVisual;
        SizeChanged += (_, _) => { if (_inspectingHostId is not null && _dockedTerminalOpen) UpdateShellState(); };

        _terminalView.ToastRequested += ShowToast;
        _terminalView.SessionsListChanged += UpdateShellState;
        _terminalView.ExpandFullScreenRequested += OpenFullScreenTerminal;
        _terminalView.CollapseDrawerRequested += () => { _dockedTerminalOpen = false; UpdateShellState(); };
        _terminalView.QuickTierChangeRequested += (hostId, tier) => _ = QuickChangeHostTierAsync(hostId, tier);
        _terminalView.OpenFilesRequested += hostId => OpenHostDetail(hostId, "files");
        _terminalView.OpenDetailRequested += hostId => OpenHostDetail(hostId, "overview");
        _terminalView.OpenContainerShellRequested += async (hostId, containerName) =>
        {
            var host = _hosts.FirstOrDefault(h => h.Id == hostId);
            if (host is not null)
                await OpenDockedTerminalForHostAsync(host, null, ContainersView.BuildDockerExecCommand(containerName), $"Docker · {containerName}");
        };
        _terminalView.SftpDrawerToggled += (hostId, isOpen) =>
        {
            if (!isOpen) return;
            var host = _hosts.FirstOrDefault(h => h.Id == hostId) ?? CurrentInspectedHost ?? _hosts.FirstOrDefault();
            if (host is not null)
            {
                _terminalSftpDrawerView.SetHost(host, _hosts);
                if (!_offlineDemoMode) _ = _terminalSftpDrawerView.RefreshAsync();
            }
        };

        ContainersView.RefreshHostRequested += async () => await ProbeAllAsync();
        ContainersView.RefreshSingleHostRequested += async hostId => await ProbeSingleHostAsync(hostId);
        ContainersView.OpenContainerTerminalRequested += async (host, cmd, title) => await OpenDockedTerminalForHostAsync(host, null, cmd, title);
        ContainersView.OpenHostDetailRequested += host => OpenHostDetail(host.Id, "overview");
        ContainersView.OpenPortForwardRequested += host => OpenHostDetail(host.Id, "tunnels");
        ContainersView.ToastRequested += ShowToast;
        FilesView.ToastRequested += ShowToast;
        FilesView.OpenTerminalHereRequested += async dir => { var h = CurrentInspectedHost; if (h is not null) await OpenDockedTerminalForHostAsync(h, dir); };
        TunnelsView.ToastRequested += ShowToast;
        CommandsView.ToastRequested += ShowToast;

        AiCenterView.ToastRequested += ShowToast;
        AiCenterView.PendingCountChanged += count =>
        {
            _pendingApprovalCount = count;
            SyncTrayCompanionStatus();
            UpdateShellState();
        };
        AiCenterView.NewPendingApprovalArrived += OnNewPendingApproval;
        AiCenterView.OpenApprovalPopupRequested += rec => OpenApprovalPopupForRecord(rec, userInitiated: true);
        AiCenterView.JitChanged += () => SyncTrayCompanionStatus();
        AiCenterView.TotalCallsChanged += _total => { _ = CommandsView.RefreshAsync(); };

        VaultView.ToastRequested += ShowToast;
        VaultView.OpenVaultDialogRequested += OpenVaultDialog;
        VaultView.VaultLockStateChanged += unlocked => { _vaultUnlocked = unlocked; UpdateShellState(); };
        VaultView.HostsChanged += () => _ = ReloadHostsAsync();

        SettingsView.ToastRequested += ShowToast;
        SettingsView.OpenVaultRequested += OpenVaultDialog;
        SettingsView.PreferencesChanged += p =>
        {
            ThemeManager.ApplyPreference(p.Appearance);
            _terminalView.ApplyTerminalAppearance(p.TerminalTheme, p.TerminalFontSize);
            _terminalView.ExternalTerminalPreference = p.ExternalTerminal;
            FilesView.SftpMissingPolicy = p.SftpMissingPolicy;
            SyncGlobalHotkey();
            SavePrefs();
        };
    }

    private HostItem? CurrentInspectedHost => _hosts.FirstOrDefault(h => h.Id == _inspectingHostId);

    private void ApplyUiPreferencesToLayout()
    {
        SetSidebarOpen(_prefs.SidebarOpen, save: false);
        SyncDisplayModeButtons();
        FleetView.SetLayoutMode(_prefs.FleetLayout);
        _terminalView.ApplyTerminalAppearance(_prefs.TerminalTheme, _prefs.TerminalFontSize);
        _terminalView.ExternalTerminalPreference = _prefs.ExternalTerminal;
        FilesView.SftpMissingPolicy = _prefs.SftpMissingPolicy;
    }

    private void SetSidebarOpen(bool open, bool save = true)
    {
        if (!_wasFullScreenTerminal)
            _prefs.SidebarOpen = open;
        _suppressPaneTogglePrefSave = !save || _wasFullScreenTerminal;
        try
        {
            RootNavigation.IsPaneOpen = open;
            Sidebar.SetPaneExpanded(open);
        }
        finally
        {
            _suppressPaneTogglePrefSave = false;
        }
        if (save && !_wasFullScreenTerminal) SavePrefs();
    }

    private void SyncGlobalHotkey()
    {
        bool ok = _hotkeyService.Configure(_prefs.GlobalHotkeyEnabled, _prefs.GlobalHotkeyPreset);
        SettingsView.SetHotkeyRegistered(ok);
    }

    private void SavePrefs()
    {
        if (!_offlineDemoMode)
            UiPreferencesStore.Save(_client.DataDir, _prefs);
    }

    public void LoadQaFixture(
        List<HostItem> hosts,
        Dictionary<string, HostSnapshot> snapshots,
        string? inspectingHostId,
        string section,
        string detailTab,
        bool dockedTerminalOpen,
        bool fullScreenTerminal,
        List<RemoteFileEntry> sampleFiles,
        List<TransferJob> sampleTransfers,
        List<ApprovalRecord> sampleApprovals,
        AiActivitySnapshot sampleActivity,
        List<AtomicCommandItem> sampleCommands,
        List<PlaybookItem> samplePlaybooks,
        List<PolicyRuleItem> samplePolicies,
        List<TelemetryLogEntryModel> sampleLogs,
        string? dockerInspectText = null,
        List<PortForwardRuleStatusModel>? sampleTunnelRules = null,
        List<TunnelInfo>? sampleTunnels = null,
        List<ListeningPort>? samplePorts = null,
        List<JitGrantModel>? sampleJitGrants = null,
        HostServicesReport? sampleServices = null)
    {
        _hosts = hosts;
        _snapshots = snapshots;
        _activeSection = section;
        _inspectingHostId = inspectingHostId;
        _hostDetailTab = detailTab;
        _dockedTerminalOpen = dockedTerminalOpen;
        _pendingApprovalCount = sampleApprovals.Count(a => a.State == "pending");
        _vaultUnlocked = true;

        var active = hosts.FirstOrDefault(h => h.Id == inspectingHostId) ?? hosts.FirstOrDefault();
        if (active is not null)
        {
            FilesView.LoadFixture(active, "/srv/portico-prod", sampleFiles, sampleTransfers);
            _terminalSftpDrawerView.LoadFixture(active, "/srv/portico-prod", sampleFiles, sampleTransfers);
            _terminalView.LoadQaFixture(active, _prefs.TerminalTheme);
            _terminalView.UpdateHostTelemetry(hosts.ToDictionary(h => h.Id, h => h), snapshots, sampleTunnelRules);
            TunnelsView.SetHost(active);
            if (sampleTunnelRules is not null && sampleTunnels is not null && samplePorts is not null)
                TunnelsView.LoadFixture(sampleTunnelRules, sampleTunnels, samplePorts);
            if (sampleServices is not null)
                HostDetailView.LoadQaServicesReport(active, sampleServices);
        }
        HostDetailView.SetPolicyRules(samplePolicies);
        _fullScreenTerminalId = fullScreenTerminal ? _terminalView.ActiveSessionId : null;
        if (!string.IsNullOrWhiteSpace(dockerInspectText))
            ContainersView.LoadQaInspect("容器详情 · vllm-inference", dockerInspectText);
        CommandsView.LoadFixture(sampleCommands, samplePlaybooks, samplePolicies);
        AiCenterView.LoadFixture("guard_high_risk", sampleApprovals, sampleActivity);
        if (sampleJitGrants is not null)
            AiCenterView.SetJitGrants(sampleJitGrants);
        VaultView.SetHosts(hosts);
        VaultView.LoadQaFixture();
        SettingsView.LoadQaFixture(_prefs, sampleLogs);

        SyncAllViews();
        UpdateShellState();
    }

    public void ShowToast(string message)
    {
        bool isErr = message.Contains("失败", StringComparison.OrdinalIgnoreCase)
                     || message.Contains("error", StringComparison.OrdinalIgnoreCase)
                     || message.Contains("异常", StringComparison.OrdinalIgnoreCase);
        bool isWarn = !isErr && (message.Contains("冲突", StringComparison.OrdinalIgnoreCase)
                                 || message.Contains("占用", StringComparison.OrdinalIgnoreCase)
                                 || message.Contains("审批", StringComparison.OrdinalIgnoreCase));

        var appearance = isErr ? ControlAppearance.Danger
            : isWarn ? ControlAppearance.Caution
            : ControlAppearance.Secondary;
        var symbol = isErr ? SymbolRegular.ErrorCircle24
            : isWarn ? SymbolRegular.Warning24
            : SymbolRegular.CheckmarkCircle24;
        string title = isErr ? "操作失败" : (isWarn ? "需要注意" : "Portico");

        try
        {
            _snackbarService.Show(title, message, appearance, new SymbolIcon(symbol), TimeSpan.FromSeconds(3.2));
        }
        catch (Exception ex)
        {
            _telemetry.Logger.Debug("ui", "snackbar.show_failed", ex.Message);
        }

        if (isErr)
            _telemetry.TrackError("toast.error", message);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ThemeManager.ApplyDpiAwareRendering(this, ThemeManager.Current, newDpi);
        FleetView.UpdateData(_hosts, _snapshots);
        if (CurrentInspectedHost is not null)
        {
            _snapshots.TryGetValue(CurrentInspectedHost.Id, out var snap);
            HostDetailView.UpdateHost(CurrentInspectedHost, snap, _hosts);
        }
    }
}
