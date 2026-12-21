using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Portico.Windows.Controls;
using Portico.Windows.Dialogs;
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

        Sidebar.FilesDroppedOnHost += async (h, files) =>
        {
            OpenHostDetail(h.Id, "files");
            await FilesView.UploadExternalFilesAsync(h, files);
        };
        FleetView.FilesDroppedOnHost += async (h, files) =>
        {
            OpenHostDetail(h.Id, "files");
            await FilesView.UploadExternalFilesAsync(h, files);
        };

        FleetView.HostSelected += id => OpenHostDetail(id, "overview");
        FleetView.FilesRequested += h => OpenHostDetail(h.Id, "files");
        FleetView.TerminalRequested += async h => await OpenDockedTerminalForHostAsync(h);
        FleetView.AddHostRequested += () => OpenHostForm(null);
        FleetView.ImportSshRequested += async () => await ImportSshConfigAsync();
        FleetView.ManageVaultRequested += () => SelectSection("vault");

        HostDetailView.AuthRequested += OpenAuthAssistant;
        HostDetailView.AuthResolvedRequested += async h => { await ReloadHostsAsync(); await ProbeSingleHostAsync(h.Id); };
        HostDetailView.VaultUnlockRequested += async h =>
        {
            OpenVaultDialog();
            await ReloadHostsAsync();
            await ProbeSingleHostAsync(h.Id);
        };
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
        FilesView.OpenTerminalHereRequested += async dir =>
        {
            var h = CurrentInspectedHost;
            if (h is not null) await OpenDockedTerminalForHostAsync(h, dir);
        };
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
            ContainersView.LoadQaInspect("Inspect · vllm-inference", dockerInspectText);
        CommandsView.LoadFixture(sampleCommands, samplePlaybooks, samplePolicies);
        AiCenterView.LoadFixture("guard_high_risk", sampleApprovals, sampleActivity);
        VaultView.LoadQaFixture();
        SettingsView.LoadQaFixture(_prefs, sampleLogs);

        SyncAllViews();
        UpdateShellState();
    }

    public void SelectSection(string section)
    {
        _fullScreenTerminalId = null;
        if (section == "status")
        {
            _inspectingHostId = null;
            _dockedTerminalOpen = false;
        }
        _activeSection = section;
        UpdateShellState();

        if (!_offlineDemoMode)
        {
            if (section == "snippets") _ = CommandsView.RefreshAsync();
            else if (section == "ai") _ = AiCenterView.RefreshAsync(notifyPopup: false);
            else if (section == "vault") _ = VaultView.RefreshAsync();
            else if (section == "settings") _ = SettingsView.RefreshAsync();
        }
    }

    public void OpenHostDetail(string hostId, string detailTab = "overview")
    {
        _fullScreenTerminalId = null;
        _activeSection = "status";
        _inspectingHostId = hostId;
        _hostDetailTab = detailTab;
        SyncAllViews();
        UpdateShellState();

        if (!_offlineDemoMode)
        {
            if (detailTab == "files") _ = FilesView.RefreshAsync();
            else if (detailTab == "tunnels") _ = TunnelsView.RefreshAsync();
        }
    }

    private void CloseHostDetail()
    {
        _inspectingHostId = null;
        _dockedTerminalOpen = false;
        UpdateShellState();
    }

    private void OpenFullScreenTerminal(string sessionId)
    {
        _terminalView.SelectSession(sessionId);
        _fullScreenTerminalId = sessionId;
        UpdateShellState();
    }

    private void UpdateShellState()
    {
        bool isFullTerm = _fullScreenTerminalId is not null;
        var inspected = (!isFullTerm && _activeSection == "status") ? CurrentInspectedHost : null;
        bool isDetail = inspected is not null;

        // Sidebar contextual device list (macOS anti-duplication rule!)
        bool showQuickDevices = _hosts.Count > 0 && (isFullTerm || _activeSection != "status" || isDetail);
        int totalContainers = _snapshots.Values.Sum(s => s.Containers.Count);
        Sidebar.SetActiveSection(_activeSection, isFullTerm);
        Sidebar.UpdateBadges(totalContainers, _pendingApprovalCount, _vaultUnlocked);
        Sidebar.UpdateData(_hosts, _snapshots, _inspectingHostId, showQuickDevices, _terminalView.GetSidebarEntries(), _fullScreenTerminalId);

        // Header Mode Switching
        HeaderStandardLeft.Visibility = (!isDetail && !isFullTerm) ? Visibility.Visible : Visibility.Collapsed;
        HeaderStandardActions.Visibility = (!isDetail && !isFullTerm) ? Visibility.Visible : Visibility.Collapsed;
        HeaderDetailLeft.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        HeaderDetailActions.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        HeaderTerminalLeft.Visibility = isFullTerm ? Visibility.Visible : Visibility.Collapsed;
        HeaderTerminalActions.Visibility = isFullTerm ? Visibility.Visible : Visibility.Collapsed;

        if (isFullTerm)
        {
            TxtFullTermTitle.Text = _terminalView.ActiveSessionTitle;
        }
        else if (isDetail && inspected is not null)
        {
            UpdateDetailHeader(inspected);
        }
        else
        {
            UpdateStandardHeader();
        }

        // Body Visibility Switching
        FleetView.Visibility = (!isFullTerm && _activeSection == "status" && !isDetail) ? Visibility.Visible : Visibility.Collapsed;
        HostDetailShell.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        FullScreenTerminalContainer.Visibility = isFullTerm ? Visibility.Visible : Visibility.Collapsed;
        ContainersView.Visibility = (!isFullTerm && _activeSection == "containers") ? Visibility.Visible : Visibility.Collapsed;
        CommandsView.Visibility = (!isFullTerm && _activeSection == "snippets") ? Visibility.Visible : Visibility.Collapsed;
        AiCenterView.Visibility = (!isFullTerm && _activeSection == "ai") ? Visibility.Visible : Visibility.Collapsed;
        VaultView.Visibility = (!isFullTerm && _activeSection == "vault") ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = (!isFullTerm && _activeSection == "settings") ? Visibility.Visible : Visibility.Collapsed;

        if (isDetail)
        {
            HostDetailView.Visibility = _hostDetailTab == "overview" ? Visibility.Visible : Visibility.Collapsed;
            FilesView.Visibility = _hostDetailTab == "files" ? Visibility.Visible : Visibility.Collapsed;
            TunnelsView.Visibility = _hostDetailTab == "tunnels" ? Visibility.Visible : Visibility.Collapsed;

            _suppressDetailTabEvent = true;
            DetailTabOverview.IsChecked = _hostDetailTab == "overview";
            DetailTabFiles.IsChecked = _hostDetailTab == "files";
            _suppressDetailTabEvent = false;
        }

        // Smooth TerminalView reparenting (preserves active ConPTY sessions with zero drop!)
        if (isFullTerm)
        {
            DetachTerminalView();
            _terminalView.SetDrawerMode(isDockedDrawer: false);
            FullScreenTerminalContainer.Child = _terminalView;
        }
        else if (isDetail && _dockedTerminalOpen)
        {
            DetachTerminalView();
            _terminalView.SetDrawerMode(isDockedDrawer: true);
            DockedTerminalContainer.Child = _terminalView;
            DockedTermSplitter.Visibility = Visibility.Visible;
            DockedTerminalContainer.Visibility = Visibility.Visible;
            DockedTermSplitterRow.Height = new GridLength(5);
            if (DockedTermRow.Height.Value < 120)
                DockedTermRow.Height = new GridLength(255);
            DockedTermRow.MinHeight = 140;
            TxtDetailTermBtn.Text = "收起终端";
        }
        else
        {
            DockedTermSplitter.Visibility = Visibility.Collapsed;
            DockedTerminalContainer.Visibility = Visibility.Collapsed;
            DockedTermSplitterRow.Height = new GridLength(0);
            DockedTermRow.MinHeight = 0;
            DockedTermRow.Height = new GridLength(0);
            TxtDetailTermBtn.Text = "打开终端";
        }

        // Floating Bottom-Right AI Approval Capsule (lift above terminal command strip when terminal is visible)
        FloatingCapsulesStack.Margin = (isFullTerm || (isDetail && _dockedTerminalOpen))
            ? new Thickness(0, 0, 20, 56)
            : new Thickness(0, 0, 20, 18);
        if (_pendingApprovalCount > 0)
        {
            ApprovalPill.Visibility = Visibility.Visible;
            TxtApprovalPill.Text = $"待审批 AI 请求 ({_pendingApprovalCount})";
        }
        else
        {
            ApprovalPill.Visibility = Visibility.Collapsed;
        }
    }

    private void DetachTerminalView()
    {
        if (DockedTerminalContainer.Child == _terminalView) DockedTerminalContainer.Child = null;
        if (FullScreenTerminalContainer.Child == _terminalView) FullScreenTerminalContainer.Child = null;
    }

    private void UpdateStandardHeader()
    {
        int online = _hosts.Count(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable);
        (TxtHeaderTitle.Text, TxtHeaderSubtitle.Text) = _activeSection switch
        {
            "status" => ("主机状态", _hosts.Count == 0 ? "实时设备状态与连接入口" : $"{online}/{_hosts.Count} 在线"),
            "containers" => ("Docker 容器", "跨主机 Docker 聚合视图"),
            "snippets" => ("指令编排", "人机共享的原子化运维积木"),
            "ai" => ("AI 接入", "省 Token MCP / CLI 与桌面安全审批"),
            "vault" => ("密钥库 Vault", "Windows DPAPI + Argon2id + XChaCha20-Poly1305"),
            "settings" => ("设置", "原生内嵌 ConPTY 终端与本地守护进程"),
            _ => ("Portico", "")
        };

        bool showStatusTools = _activeSection == "status" && _hosts.Count > 0;
        DisplayModePill.Visibility = showStatusTools ? Visibility.Visible : Visibility.Collapsed;
        BtnHeaderImport.Visibility = _activeSection == "status" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateDetailHeader(HostItem host)
    {
        _snapshots.TryGetValue(host.Id, out var snap);
        DetailOsBadgeHost.Content = OsBadgeFactory.Create(snap?.System?.OsName ?? host.Profile.OsHint, 18);
        TxtDetailHostName.Text = host.Name;

        string epAddr = snap?.ActiveEndpoint?.Address ?? host.Endpoints.FirstOrDefault()?.Address ?? "-";
        int epPort = snap?.ActiveEndpoint?.Port ?? host.Endpoints.FirstOrDefault()?.Port ?? 22;
        string authLbl = host.Auth?.Type switch { "vault_secret" => "密钥库托管", "external_key_file" => "本地私钥", _ => "自动匹配" };
        TxtDetailSub.Text = $"{host.Username}@{epAddr}:{epPort} · {authLbl}";

        DetailTagsPanel.Children.Clear();
        string grp = DisplayFormatters.HostDisplayGroup(host);
        if (!string.IsNullOrWhiteSpace(grp) && !grp.Equals("General", StringComparison.OrdinalIgnoreCase))
            DetailTagsPanel.Children.Add(BuildTagCapsule(grp, isGroup: true));
        foreach (var tag in host.Tags.Where(t => !t.Equals("ssh-config", StringComparison.OrdinalIgnoreCase)).Take(3))
            DetailTagsPanel.Children.Add(BuildTagCapsule($"#{tag}", isGroup: false));
    }

    private Border BuildTagCapsule(string text, bool isGroup) => new()
    {
        CornerRadius = new CornerRadius(9),
        Padding = new Thickness(7, 1.5, 7, 1.5),
        Margin = new Thickness(0, 0, 5, 0),
        Background = (Brush)FindResource("SurfaceAltBgBrush"),
        Child = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = (Brush)FindResource(isGroup ? "TextSecondaryBrush" : "TextMutedBrush")
        }
    };

    private async Task BootstrapAsync()
    {
        try
        {
            var status = await _client.EnsureRunningAsync();
            _telemetry.Track("cold_start", "windows.bootstrap", durationMs: _bootWatch.ElapsedMilliseconds);

            if (!status.VaultInitialized || !status.VaultUnlocked)
            {
                try
                {
                    var (key, _) = _keyStore.LoadOrCreateKey();
                    string method = status.VaultInitialized ? "vault.unlock" : "vault.init";
                    await _client.CallRawAsync(method, new Dictionary<string, object?> { ["passphrase"] = key });
                    _vaultUnlocked = true;
                }
                catch { _vaultUnlocked = false; }
            }
            else
            {
                _vaultUnlocked = status.VaultUnlocked;
            }

            await ReloadHostsAsync();
            await AiCenterView.RefreshAsync(notifyPopup: false);
            _ = ProbeAllAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"守护进程启动异常: {ex.Message}");
        }
    }

    private async Task HandleSystemResumeAsync()
    {
        if (!_prefs.AutoReconnectOnWake) return;
        try { await _client.CallRawAsync("daemon.reset_pool"); } catch { }
        await Task.Delay(2000);
        await ProbeAllAsync();
        ShowToast("休眠唤醒后已自动恢复 SSH 连接池");
    }

    private async Task ReloadHostsAsync()
    {
        try
        {
            _hosts = await _client.CallAsync<List<HostItem>>("host.list");
            if (_inspectingHostId is not null && !_hosts.Any(h => h.Id == _inspectingHostId))
                _inspectingHostId = null;
            SyncAllViews();
            UpdateShellState();
        }
        catch (Exception ex) { ShowToast($"加载主机列表失败: {ex.Message}"); }
    }

    private async Task ProbeAllAsync()
    {
        try
        {
            var snaps = await _client.CallAsync<List<HostSnapshot>>("host.probe_all", null, TimeSpan.FromSeconds(35));
            foreach (var s in snaps) _snapshots[s.HostId] = s;
            SyncAllViews();
            UpdateShellState();
        }
        catch (Exception ex) { ShowToast($"探测失败: {ex.Message}"); }
    }

    private async Task ProbeSingleHostAsync(string hostId)
    {
        try
        {
            var snap = await _client.CallAsync<HostSnapshot>("host.snapshot",
                new Dictionary<string, object?> { ["host"] = hostId }, TimeSpan.FromSeconds(25));
            _snapshots[snap.HostId] = snap;
            SyncAllViews();
            UpdateShellState();
            ShowToast($"已刷新 {snap.HostName}");
        }
        catch (Exception ex) { ShowToast($"刷新失败: {ex.Message}"); }
    }

    private async Task ProbeEndpointsAsync(HostItem host)
    {
        try
        {
            await _client.CallRawAsync("host.probe_endpoints", new Dictionary<string, object?> { ["host"] = host.Id });
            await ProbeSingleHostAsync(host.Id);
        }
        catch (Exception ex) { ShowToast($"多入口探测失败: {ex.Message}"); }
    }

    private async Task ToggleLockEndpointAsync(HostItem host, string label)
    {
        try
        {
            var ep = host.Endpoints.FirstOrDefault(e => e.Label == label);
            bool nextLock = ep is not null && !ep.Locked;
            await _client.CallRawAsync("host.lock_endpoint", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["endpoint_label"] = nextLock ? label : null
            });
            await ReloadHostsAsync();
            ShowToast(nextLock ? $"已锁定入口「{label}」" : "已恢复自动延迟选路");
        }
        catch (Exception ex) { ShowToast($"入口锁定失败: {ex.Message}"); }
    }

    private async Task CloneHostForFingerprintAsync(HostItem source, string newName, string fingerprint)
    {
        try
        {
            var created = await _client.CallAsync<HostItem>("host.clone_for_fingerprint", new Dictionary<string, object?>
            {
                ["source_host"] = source.Id,
                ["new_name"] = newName,
                ["fingerprint"] = fingerprint
            });
            await ReloadHostsAsync();
            OpenHostDetail(created.Id, "overview");
            _ = ProbeSingleHostAsync(created.Id);
            ShowToast($"已另存为独立设备「{created.Name}」");
        }
        catch (Exception ex) { ShowToast($"另存失败: {ex.Message}"); }
    }

    private async Task TrustFingerprintAsync(HostItem host, string fingerprint)
    {
        try
        {
            await _client.CallRawAsync("host.trust_fingerprint", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["fingerprint"] = fingerprint
            });
            await ReloadHostsAsync();
            await ProbeSingleHostAsync(host.Id);
            ShowToast($"已信任「{host.Name}」的新指纹");
        }
        catch (Exception ex) { ShowToast($"更新指纹失败: {ex.Message}"); }
    }

    private async Task AddWorkspaceAsync(HostItem host, string name, string root)
    {
        try
        {
            await _client.CallRawAsync("host.workspace_set", new Dictionary<string, object?> { ["host"] = host.Id, ["name"] = name, ["root"] = root });
            await ReloadHostsAsync();
            ShowToast($"已登记工作区「{name}」");
        }
        catch (Exception ex) { ShowToast($"添加工作区失败: {ex.Message}"); }
    }

    private async Task RemoveWorkspaceAsync(HostItem host, string name)
    {
        try
        {
            await _client.CallRawAsync("host.workspace_remove", new Dictionary<string, object?> { ["host"] = host.Id, ["name"] = name });
            await ReloadHostsAsync();
            ShowToast($"已移除工作区「{name}」");
        }
        catch (Exception ex) { ShowToast($"移除工作区失败: {ex.Message}"); }
    }

    private async Task PeriodicPollAsync()
    {
        await AiCenterView.RefreshAsync(notifyPopup: true);
        if (_inspectingHostId is not null && _hostDetailTab == "files")
            await FilesView.RefreshTransfersAsync();
    }

    private async void OnNewPendingApproval(ApprovalRecord rec)
    {
        if (_offlineDemoMode || _approvalPopupOpen) return;
        _approvalPopupOpen = true;
        try
        {
            var popup = new ApprovalPopupWindow(rec);
            popup.ShowDialog();
            if (popup.Choice == ApprovalPopupChoice.Approve) await AiCenterView.DecideAsync(rec.Id, true);
            else if (popup.Choice == ApprovalPopupChoice.Reject) await AiCenterView.DecideAsync(rec.Id, false);
            else if (popup.Choice == ApprovalPopupChoice.Handover) await AiCenterView.HandoverAsync(rec.Id);
        }
        finally { _approvalPopupOpen = false; }
    }

    private void SyncAllViews()
    {
        var active = CurrentInspectedHost ?? _hosts.FirstOrDefault();
        HostSnapshot? snap = active is not null && _snapshots.TryGetValue(active.Id, out var s) ? s : null;

        FleetView.UpdateData(_hosts, _snapshots);
        HostDetailView.UpdateHost(CurrentInspectedHost, snap, _hosts);
        _terminalView.SetHost(active);
        ContainersView.UpdateData(active, snap);
        FilesView.SetHost(active, _hosts);
        TunnelsView.SetHost(active);
        CommandsView.SetHosts(_hosts, active);
    }

    private async Task OpenDockedTerminalForHostAsync(HostItem host, string? workingDir = null)
    {
        OpenHostDetail(host.Id, _hostDetailTab);
        _dockedTerminalOpen = true;
        UpdateShellState();
        if (workingDir is null && _terminalView.SelectSessionForHost(host.Id))
            return;
        await _terminalView.StartEmbeddedSessionAsync(host, workingDir ?? host.Profile.WorkDir);
    }

    private async Task ImportSshConfigAsync()
    {
        try
        {
            string sshConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
            await _client.CallRawAsync("host.import_ssh_config", new Dictionary<string, object?> { ["path"] = sshConfigPath });
            await ReloadHostsAsync();
            ShowToast("已从 ~/.ssh/config 无损导入主机");
            _ = ProbeAllAsync();
        }
        catch (Exception ex) { ShowToast($"导入失败: {ex.Message}"); }
    }

    private async Task ConfirmDeleteHostAsync(HostItem host)
    {
        if (!ConfirmDialog.ShowConfirm(this, "移除主机",
                $"确定从 Portico 移除主机「{host.Name}」？\n（不会改动远端服务器或 ~/.ssh/config）",
                confirmLabel: "移除主机", isDestructive: true))
            return;
        try
        {
            await _client.CallRawAsync("host.remove", new Dictionary<string, object?> { ["query"] = host.Id });
            _inspectingHostId = null;
            _dockedTerminalOpen = false;
            await ReloadHostsAsync();
            ShowToast($"已移除「{host.Name}」");
        }
        catch (Exception ex) { ShowToast($"删除失败: {ex.Message}"); }
    }

    private void OpenHostForm(HostItem? existing)
    {
        var dlg = new HostFormDialog(_client, existing) { Owner = this };
        if (dlg.ShowDialog() == true) _ = ReloadHostsAsync();
    }

    private void OpenAuthAssistant(HostItem host)
    {
        var dlg = new AuthAssistantDialog(_client, host) { Owner = this };
        dlg.ShowDialog();
        if (dlg.AuthChanged)
        {
            _ = ReloadHostsAsync();
            _ = ProbeSingleHostAsync(host.Id);
        }
    }

    private void OpenVaultDialog()
    {
        var dlg = new VaultDialog(_client, _keyStore) { Owner = this };
        dlg.ShowDialog();
        if (!_offlineDemoMode) _ = VaultView.RefreshAsync();
    }

    private void OpenQuickJump()
    {
        var dlg = new QuickJumpDialog(_hosts) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ChosenHost is not null)
        {
            if (dlg.OpenTerminal) _ = OpenDockedTerminalForHostAsync(dlg.ChosenHost);
            else OpenHostDetail(dlg.ChosenHost.Id, "overview");
        }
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

    private void HandleTitlebarDrag(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else if (e.ButtonState == MouseButtonState.Pressed)
            try { DragMove(); } catch { }
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && (fe is ButtonBase || fe is System.Windows.Controls.TextBox)) return;
        HandleTitlebarDrag(e);
    }

    private void OnSidebarResized(object sender, DragCompletedEventArgs e)
    {
        _prefs.SidebarWidth = Math.Clamp(SidebarCol.ActualWidth, 176, 340);
        SavePrefs();
    }

    private void OnToggleSidebarClick(object sender, RoutedEventArgs e) => SetSidebarOpen(!_prefs.SidebarOpen);
    private void OnAppMenuClick(object sender, RoutedEventArgs e)
    {
        if (BtnAppMenu.ContextMenu is not null)
        {
            BtnAppMenu.ContextMenu.PlacementTarget = BtnAppMenu;
            BtnAppMenu.ContextMenu.IsOpen = true;
        }
    }
    private void OnMenuVaultClick(object sender, RoutedEventArgs e) => SelectSection("vault");
    private void OnMenuSettingsClick(object sender, RoutedEventArgs e) => SelectSection("settings");
    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        string next = ThemeManager.Current == AppThemeMode.Dark ? "light" : "dark";
        _prefs.Appearance = next;
        ThemeManager.ApplyPreference(next);
        SavePrefs();
    }
    private void OnMinimizeWindowClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximizeWindowClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnCloseWindowClick(object sender, RoutedEventArgs e) => Close();
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        IconMaximize.Kind = maximized ? "Restore" : "Square";
        WindowOuterGrid.Margin = maximized ? new Thickness(6) : new Thickness(0);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ThemeManager.ApplyDpiAwareRendering(this, ThemeManager.Current, newDpi);
        // Re-apply host cards & detail view so low-PPI contrast brushes and vector rings redraw immediately.
        FleetView.UpdateData(_hosts, _snapshots);
        if (CurrentInspectedHost is not null)
        {
            _snapshots.TryGetValue(CurrentInspectedHost.Id, out var snap);
            HostDetailView.UpdateHost(CurrentInspectedHost, snap, _hosts);
        }
    }
    private void OnQuickJumpClick(object sender, RoutedEventArgs e) => OpenQuickJump();
    private void OnAddHostClick(object sender, RoutedEventArgs e) => OpenHostForm(null);
    private async void OnImportSshClick(object sender, RoutedEventArgs e) => await ImportSshConfigAsync();
    private void OnApprovalPillClick(object sender, MouseButtonEventArgs e) => SelectSection("ai");
    private void OnCloseDetailClick(object sender, RoutedEventArgs e) => CloseHostDetail();
    private void OnDetailEditClick(object sender, RoutedEventArgs e) { if (CurrentInspectedHost is not null) OpenHostForm(CurrentInspectedHost); }

    private void OnCopyDetailAddressClick(object sender, RoutedEventArgs e)
    {
        var h = CurrentInspectedHost;
        if (h is null) return;
        string addr = (h is not null && _snapshots.TryGetValue(h.Id, out var s) ? s.ActiveEndpoint?.Address : null) ?? h?.Endpoints.FirstOrDefault()?.Address ?? "";
        if (!string.IsNullOrEmpty(addr))
        {
            Clipboard.SetText(addr);
            ShowToast($"已复制地址 {addr}");
        }
    }

    private async void OnDetailToggleTerminalClick(object sender, RoutedEventArgs e)
    {
        var h = CurrentInspectedHost;
        if (h is null) return;
        if (_dockedTerminalOpen)
        {
            _dockedTerminalOpen = false;
            UpdateShellState();
        }
        else
        {
            await OpenDockedTerminalForHostAsync(h);
        }
    }

    private void OnDetailMoreClick(object sender, RoutedEventArgs e)
    {
        if (BtnDetailMore.ContextMenu is not null)
        {
            BtnDetailMore.ContextMenu.PlacementTarget = BtnDetailMore;
            BtnDetailMore.ContextMenu.IsOpen = true;
        }
    }

    private async void OnMoreExternalTerminalClick(object sender, RoutedEventArgs e)
    {
        var h = CurrentInspectedHost ?? _hosts.FirstOrDefault(x => x.Id == _terminalView.ActiveSessionHostId);
        if (h is not null)
        {
            _terminalView.SetHost(h);
            await _terminalView.LaunchExternalTerminalAsync(h.Profile.WorkDir);
        }
    }

    private void OnMoreCopySshCommandClick(object sender, RoutedEventArgs e)
    {
        var h = CurrentInspectedHost;
        if (h is null) return;
        _snapshots.TryGetValue(h.Id, out var snap);
        string cmd = DisplayFormatters.FormatSshCommand(h, snap, _hosts);
        Clipboard.SetText(cmd);
        ShowToast($"已复制：{cmd}");
    }

    private void OnMorePortsClick(object sender, RoutedEventArgs e)
    {
        if (CurrentInspectedHost is null) return;
        _hostDetailTab = "tunnels";
        UpdateShellState();
        if (!_offlineDemoMode) _ = TunnelsView.RefreshAsync();
    }

    private void OnMoreAuthClick(object sender, RoutedEventArgs e) { if (CurrentInspectedHost is not null) OpenAuthAssistant(CurrentInspectedHost); }
    private async void OnMoreProbeEndpointsClick(object sender, RoutedEventArgs e) { if (CurrentInspectedHost is not null) await ProbeEndpointsAsync(CurrentInspectedHost); }
    private async void OnMoreDeleteHostClick(object sender, RoutedEventArgs e) { if (CurrentInspectedHost is not null) await ConfirmDeleteHostAsync(CurrentInspectedHost); }

    private void OnDetailTabOverviewChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressDetailTabEvent || !IsLoaded) return;
        _hostDetailTab = "overview";
        UpdateShellState();
    }

    private void OnDetailTabFilesChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressDetailTabEvent || !IsLoaded) return;
        _hostDetailTab = "files";
        UpdateShellState();
        if (!_offlineDemoMode) _ = FilesView.RefreshAsync();
    }

    private void OnDisplayModeCardChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressModeEvent || !IsLoaded) return;
        _prefs.FleetLayout = "grid";
        FleetView.SetLayoutMode("grid");
        SavePrefs();
    }

    private void OnDisplayModeListChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressModeEvent || !IsLoaded) return;
        _prefs.FleetLayout = "list";
        FleetView.SetLayoutMode("list");
        SavePrefs();
    }

    private void OnShrinkTerminalToDetailClick(object sender, RoutedEventArgs e)
    {
        string? hid = _terminalView.ActiveSessionHostId ?? _hosts.FirstOrDefault()?.Id;
        _fullScreenTerminalId = null;
        if (hid is not null)
        {
            _activeSection = "status";
            _inspectingHostId = hid;
            _dockedTerminalOpen = true;
        }
        UpdateShellState();
    }

    private void OnCloseFullTerminalClick(object sender, RoutedEventArgs e)
    {
        _fullScreenTerminalId = null;
        UpdateShellState();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_inspectingHostId is not null)
        {
            if (_hostDetailTab == "files") await FilesView.RefreshAsync();
            else if (_hostDetailTab == "tunnels") await TunnelsView.RefreshAsync();
            else await ProbeSingleHostAsync(_inspectingHostId);
            return;
        }
        if (_activeSection == "status" || _activeSection == "containers") await ProbeAllAsync();
        else if (_activeSection == "snippets") await CommandsView.RefreshAsync();
        else if (_activeSection == "ai") await AiCenterView.RefreshAsync(notifyPopup: false);
        else if (_activeSection == "vault") await VaultView.RefreshAsync();
        else if (_activeSection == "settings") await SettingsView.RefreshAsync();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _inspectingHostId is not null && _fullScreenTerminalId is null && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            CloseHostDetail();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F5) { OnRefreshClick(sender, e); e.Handled = true; return; }
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (!ctrl) return;

        if (alt && e.Key == Key.S) { SetSidebarOpen(!_prefs.SidebarOpen); e.Handled = true; return; }
        if (shift && e.Key == Key.F)
        {
            if (_fullScreenTerminalId is not null) OnShrinkTerminalToDetailClick(sender, e);
            else if (_dockedTerminalOpen && _terminalView.ActiveSessionId is not null) OpenFullScreenTerminal(_terminalView.ActiveSessionId);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.K: OpenQuickJump(); e.Handled = true; break;
            case Key.N: OpenHostForm(null); e.Handled = true; break;
            case Key.I: _ = ImportSshConfigAsync(); e.Handled = true; break;
            case Key.R: OnRefreshClick(sender, e); e.Handled = true; break;
            case Key.OemComma: SelectSection("settings"); e.Handled = true; break;
            case Key.T:
                var host = CurrentInspectedHost ?? _hosts.FirstOrDefault();
                if (host is not null) _ = OpenDockedTerminalForHostAsync(host);
                e.Handled = true;
                break;
        }
    }
}
