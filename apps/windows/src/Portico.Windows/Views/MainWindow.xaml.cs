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
    private readonly UiPreferences _prefs;
    private readonly Stopwatch _bootWatch = Stopwatch.StartNew();
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _editTimer;
    private readonly DispatcherTimer _toastTimer;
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

    public MainWindow(DaemonClient client, UiPreferences? prefs = null, bool offlineDemoMode = false)
    {
        InitializeComponent();
        _client = client;
        _prefs = prefs ?? UiPreferencesStore.Load(client.DataDir);
        _offlineDemoMode = offlineDemoMode;
        _keyStore = new WindowsKeyStore(client.DataDir);
        _telemetry = new TelemetryTracker(client);
        _editWatcher = new LocalEditWatcher(client, msg => Dispatcher.Invoke(() => ShowToast(msg)));

        _terminalView.Attach(client);
        _terminalView.SetHeadlessFallbackMode(_offlineDemoMode);
        ContainersView.Attach(client);
        FilesView.Attach(client, _editWatcher);
        HostDetailView.Attach(client);
        TunnelsView.Attach(client);
        CommandsView.Attach(client);
        AiCenterView.Attach(client);
        VaultView.Attach(client, _keyStore);
        SettingsView.Attach(client, _keyStore, _telemetry, _prefs);

        ApplyUiPreferencesToLayout();
        WireEvents();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _pollTimer.Tick += async (_, _) => await PeriodicPollAsync();

        _editTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _editTimer.Tick += async (_, _) => await _editWatcher.PollChangesAsync();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.0) };
        _toastTimer.Tick += (_, _) => { ToastBorder.Visibility = Visibility.Collapsed; _toastTimer.Stop(); };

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
                _hotkeyService.Attach(this, () => GlobalHotkeyService.ToggleWindow(this));
                SyncGlobalHotkey();
                _powerService.Start(() => Dispatcher.Invoke(() => _ = HandleSystemResumeAsync()));

                await BootstrapAsync();
                _pollTimer.Start();
                _editTimer.Start();
            }
        };

        Closed += (_, _) =>
        {
            _pollTimer.Stop();
            _editTimer.Stop();
            _editWatcher.Dispose();
            _hotkeyService.Dispose();
            _powerService.Dispose();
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

        ContainersView.RefreshHostRequested += async () => { if (_inspectingHostId is not null) await ProbeSingleHostAsync(_inspectingHostId); else await ProbeAllAsync(); };
        ContainersView.ToastRequested += ShowToast;
        FilesView.ToastRequested += ShowToast;
        FilesView.OpenTerminalHereRequested += async dir => { var h = CurrentInspectedHost; if (h is not null) await OpenDockedTerminalForHostAsync(h, dir); };
        TunnelsView.ToastRequested += ShowToast;
        CommandsView.ToastRequested += ShowToast;

        AiCenterView.ToastRequested += ShowToast;
        AiCenterView.PendingCountChanged += count => { _pendingApprovalCount = count; UpdateShellState(); };
        AiCenterView.NewPendingApprovalArrived += OnNewPendingApproval;

        VaultView.ToastRequested += ShowToast;
        VaultView.OpenVaultDialogRequested += OpenVaultDialog;
        VaultView.VaultLockStateChanged += unlocked => { _vaultUnlocked = unlocked; UpdateShellState(); };

        SettingsView.ToastRequested += ShowToast;
        SettingsView.OpenVaultRequested += OpenVaultDialog;
        SettingsView.PreferencesChanged += p =>
        {
            ThemeManager.ApplyPreference(p.Appearance);
            _terminalView.ApplyTerminalAppearance(p.TerminalTheme, p.TerminalFontSize);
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
        TxtToast.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
        if (message.Contains("失败", StringComparison.OrdinalIgnoreCase) || message.Contains("error", StringComparison.OrdinalIgnoreCase))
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
