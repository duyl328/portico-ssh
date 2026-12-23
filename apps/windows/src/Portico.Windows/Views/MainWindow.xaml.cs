using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class MainWindow : FluentWindow
{
    private readonly DaemonClient _client;
    private readonly WindowsKeyStore _keyStore;
    private readonly TelemetryTracker _telemetry;
    private readonly LocalEditWatcher _editWatcher;
    private readonly GlobalHotkeyService _hotkeyService = new();
    private readonly PowerLifecycleService _powerService = new();
    private readonly TrayIconService _trayService = new();
    private readonly UiPreferences _prefs;
    private readonly Stopwatch _bootWatch = Stopwatch.StartNew();
    private readonly DispatcherTimer _approvalTimer;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _editTimer;
    private readonly Wpf.Ui.SnackbarService _snackbarService = new();
    private readonly TerminalView _terminalView = new();

    private List<HostItem> _hosts = new();
    private Dictionary<string, HostSnapshot> _snapshots = new();
    private string _activeSection = "status"; // status | containers | snippets | ai | vault | settings
    private string? _inspectingHostId;
    private string _hostDetailTab = "overview"; // overview | files | tunnels
    private bool _dockedTerminalOpen;
    private string? _fullScreenTerminalId;
    private bool _vaultUnlocked = true;
    private int _pendingApprovalCount;
    private readonly bool _offlineDemoMode;
    private bool _approvalPopupOpen;
    private bool _suppressDetailTabEvent;
    private bool _suppressModeEvent;
    private bool _forceQuit;
    private bool _approvalPollInFlight;
    private bool _autoRefreshInFlight;
    private DateTime _lastDetailRefreshUtc = DateTime.MinValue;
    private DateTime _lastOverviewRefreshUtc = DateTime.MinValue;
    private DateTime _lastOfflineRefreshUtc = DateTime.MinValue;
    private DateTime _lastContainerRefreshUtc = DateTime.MinValue;

    public MainWindow(DaemonClient client, UiPreferences? prefs = null, bool offlineDemoMode = false, TelemetryTracker? telemetry = null)
    {
        InitializeComponent();
        _client = client;
        _prefs = prefs ?? UiPreferencesStore.Load(client.DataDir);
        _offlineDemoMode = offlineDemoMode;
        _keyStore = new WindowsKeyStore(client.DataDir);
        _telemetry = telemetry ?? new TelemetryTracker(client);
        if (_client.Logger is null)
            _client.AttachLogger(_telemetry.Logger);
        _editWatcher = new LocalEditWatcher(client, msg => Dispatcher.Invoke(() => ShowToast(msg)), _telemetry.Logger)
        {
            ConflictResolver = (entry, remoteStat) => Dispatcher.Invoke(() =>
            {
                bool overwrite = Dialogs.ConfirmDialog.ShowConfirm(
                    this,
                    "远端文件已被修改（回传冲突）",
                    $"远端文件「{System.IO.Path.GetFileName(entry.LocalPath)}」在您编辑期间已变更（远端大小 {DisplayFormatters.FormatBytes(remoteStat.Size)}）。\n点击「覆盖远端」将覆盖远端版本；点击「取消」则另存为 .local 副本避免覆盖。",
                    confirmLabel: "覆盖远端",
                    isDestructive: true);
                return overwrite ? RemoteConflictResolution.OverwriteRemote : RemoteConflictResolution.SaveAsLocalCopy;
            })
        };

        _terminalView.Attach(client, _telemetry.Logger);
        _terminalView.SetHeadlessFallbackMode(_offlineDemoMode);
        ContainersView.Attach(client);
        FilesView.Attach(client, _editWatcher, _telemetry.Logger);
        HostDetailView.Attach(client);
        TunnelsView.Attach(client);
        CommandsView.Attach(client);
        AiCenterView.Attach(client);
        VaultView.Attach(client, _keyStore);
        SettingsView.Attach(client, _keyStore, _telemetry, _prefs);

        ApplyUiPreferencesToLayout();
        WireEvents();

        _approvalTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _approvalTimer.Tick += async (_, _) => await AdaptiveApprovalPollAsync();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += async (_, _) => await FocusAwareAutoRefreshTickAsync();

        _editTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _editTimer.Tick += async (_, _) => await _editWatcher.PollChangesAsync();

        _snackbarService.SetSnackbarPresenter(RootSnackbarPresenter);

        ThemeManager.EffectiveThemeChanged += mode =>
            Dispatcher.Invoke(() =>
            {
                _terminalView.ApplyTerminalAppearance(_prefs.TerminalTheme, _prefs.TerminalFontSize);
                IconThemeToggle.Kind = mode == AppThemeMode.Dark ? "Sun" : "Moon";
            });

        Loaded += async (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            IconThemeToggle.Kind = ThemeManager.Current == AppThemeMode.Dark ? "Sun" : "Moon";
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

                await BootstrapAsync();
                _approvalTimer.Start();
                _refreshTimer.Start();
                _editTimer.Start();
            }
        };

        Closing += OnWindowClosing;

        Closed += (_, _) =>
        {
            _approvalTimer.Stop();
            _refreshTimer.Stop();
            _editTimer.Stop();
            _editWatcher.Dispose();
            _hotkeyService.Dispose();
            _powerService.Dispose();
            _trayService.Dispose();
            _terminalView.DisposeSessions();
        };
    }

    private void WireEvents()
    {
        Sidebar.SectionSelected += SelectSection;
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
        Sidebar.ToggleSidebarRequested += () => SetSidebarOpen(!_prefs.SidebarOpen);
        Sidebar.BackToOverviewRequested += CloseHostDetail;
        Sidebar.AiActivityRequested += () => SelectSection("ai");
        Sidebar.DragWindowRequested += HandleTitlebarDrag;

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
            DeleteHost = async h => await ConfirmDeleteHostAsync(h)
        };
        Sidebar.SetHostMenuCallbacks(hostMenuCallbacks);
        FleetView.SetHostMenuCallbacks(hostMenuCallbacks);

        Sidebar.FilesDroppedOnHost += async (h, files) => { OpenHostDetail(h.Id, "files"); await FilesView.UploadExternalFilesAsync(h, files); };
        FleetView.FilesDroppedOnHost += async (h, files) => { OpenHostDetail(h.Id, "files"); await FilesView.UploadExternalFilesAsync(h, files); };

        FleetView.HostSelected += id => OpenHostDetail(id, "overview");
        FleetView.FilesRequested += h => OpenHostDetail(h.Id, "files");
        FleetView.TerminalRequested += async h => await OpenDockedTerminalForHostAsync(h);
        FleetView.AddHostRequested += () => OpenHostForm(null);
        FleetView.ImportSshRequested += async () => await ImportSshConfigAsync();
        FleetView.ManageVaultRequested += () => SelectSection("vault");
        FleetView.MergeHostsRequested += async (primary, secondary) => await MergeHostsAsync(primary, secondary);

        HostDetailView.AuthRequested += OpenAuthAssistant;
        HostDetailView.AuthResolvedRequested += async h => { await ReloadHostsAsync(); await ProbeSingleHostAsync(h.Id); };
        HostDetailView.VaultUnlockRequested += async h => { OpenVaultDialog(); await ReloadHostsAsync(); await ProbeSingleHostAsync(h.Id); };
        HostDetailView.ProbeEndpointsRequested += async h => await ProbeEndpointsAsync(h);
        HostDetailView.LockEndpointRequested += async (h, lbl) => await ToggleLockEndpointAsync(h, lbl);
        HostDetailView.CloneForFingerprintRequested += async (h, newName, fp) => await CloneHostForFingerprintAsync(h, newName, fp);
        HostDetailView.TrustFingerprintRequested += async (h, fp) => await TrustFingerprintAsync(h, fp);
        HostDetailView.SwitchHostRequested += id => OpenHostDetail(id, "overview");
        HostDetailView.AddWorkspaceRequested += async (h, name, root) => await AddWorkspaceAsync(h, name, root);
        HostDetailView.RemoveWorkspaceRequested += async (h, name) => await RemoveWorkspaceAsync(h, name);
        HostDetailView.ToastRequested += ShowToast;
        HostDetailView.LaunchWorkspaceTerminalRequested += async (h, dir) => await OpenDockedTerminalForHostAsync(h, dir);

        _terminalView.ToastRequested += ShowToast;
        _terminalView.SessionsListChanged += UpdateShellState;
        _terminalView.ExpandFullScreenRequested += OpenFullScreenTerminal;
        _terminalView.CollapseDrawerRequested += () => { _dockedTerminalOpen = false; UpdateShellState(); };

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
            _trayService.UpdateTooltip(count > 0 ? $"Portico — {count} 条待审批 AI 请求" : "Portico — SSH Control Plane");
            UpdateShellState();
        };
        AiCenterView.NewPendingApprovalArrived += OnNewPendingApproval;
        AiCenterView.TotalCallsChanged += _total => { _ = CommandsView.RefreshAsync(); };

        VaultView.ToastRequested += ShowToast;
        VaultView.OpenVaultDialogRequested += OpenVaultDialog;
        VaultView.VaultLockStateChanged += unlocked => { _vaultUnlocked = unlocked; UpdateShellState(); };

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
        SidebarCol.Width = new GridLength(Math.Clamp(_prefs.SidebarWidth, 176, 340));
        bool listMode = string.Equals(_prefs.FleetLayout, "list", StringComparison.OrdinalIgnoreCase);
        _suppressModeEvent = true;
        BtnModeList.IsChecked = listMode;
        BtnModeCard.IsChecked = !listMode;
        _suppressModeEvent = false;
        FleetView.SetLayoutMode(_prefs.FleetLayout);
        _terminalView.ApplyTerminalAppearance(_prefs.TerminalTheme, _prefs.TerminalFontSize);
        _terminalView.ExternalTerminalPreference = _prefs.ExternalTerminal;
        FilesView.SftpMissingPolicy = _prefs.SftpMissingPolicy;
    }

    private void SetSidebarOpen(bool open, bool save = true)
    {
        _prefs.SidebarOpen = open;
        SidebarCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SidebarSplitter.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SidebarCol.MinWidth = open ? 176 : 0;
        SidebarCol.Width = open ? new GridLength(Math.Clamp(_prefs.SidebarWidth, 176, 340)) : new GridLength(0);
        SplitterCol.Width = open ? new GridLength(7) : new GridLength(0);
        WorkspaceCard.Margin = open ? new Thickness(0, 0, 8, 8) : new Thickness(8, 0, 8, 8);
        if (save) SavePrefs();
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
        List<ListeningPort>? samplePorts = null)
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
            _terminalView.LoadQaFixture(active, _prefs.TerminalTheme);
            TunnelsView.SetHost(active);
            if (sampleTunnelRules is not null && sampleTunnels is not null && samplePorts is not null)
                TunnelsView.LoadFixture(sampleTunnelRules, sampleTunnels, samplePorts);
        }
        _fullScreenTerminalId = fullScreenTerminal ? _terminalView.ActiveSessionId : null;
        if (!string.IsNullOrWhiteSpace(dockerInspectText))
            ContainersView.LoadQaInspect("容器详情 · vllm-inference", dockerInspectText);
        CommandsView.LoadFixture(sampleCommands, samplePlaybooks, samplePolicies);
        AiCenterView.LoadFixture("guard_high_risk", sampleApprovals, sampleActivity);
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
