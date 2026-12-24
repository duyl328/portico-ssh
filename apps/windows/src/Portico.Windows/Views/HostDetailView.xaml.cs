using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class HostDetailView : UserControl
{
    private DaemonClient? _client;
    private IFluentDialogService? _dialogService;
    private SecurityPolicyService? _policyService;
    private HostItem? _host;
    private HostSnapshot? _lastSnap;
    private string? _lastHostId;
    private List<HostItem> _allHosts = new();
    private IReadOnlyList<PolicyRuleItem>? _policyRules;
    private FingerprintMismatchInfo? _mismatch;
    private HostItem? _matchedSibling;
    private bool _servicesSplitRequested = true;
    private bool _forceSingleColumn;
    private bool _servicesSplitActive;
    private double _preferredLeftWidth = 390.0;
    private readonly Dictionary<string, HostServicesReport> _servicesCache = new();
    private readonly HashSet<string> _servicesLoading = new();
    private readonly Dictionary<string, string> _servicesErrors = new();

    public bool IsServicesSplitEffective => _servicesSplitActive;
    public bool HasServiceOrContainerAlert =>
        (_host is not null && _servicesCache.TryGetValue(_host.Id, out var r) &&
         (r.Summary.Failed > 0 || r.Summary.Starting > 0 || r.Summary.AutoStartInactive > 0)) ||
        (_lastSnap?.Containers.Any(c => !string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase)) ?? false);

    public event Action<HostItem>? AuthRequested;
    public event Action<HostItem>? AuthResolvedRequested;
    public event Action<HostItem>? VaultUnlockRequested;
    public event Action<HostItem>? ProbeEndpointsRequested;
    public event Action<HostItem, string>? LockEndpointRequested;
    public event Action<HostItem, string, string>? CloneForFingerprintRequested;
    public event Action<HostItem, string>? TrustFingerprintRequested;
    public event Action<string>? SwitchHostRequested;
    public event Action<HostItem, string, string>? AddWorkspaceRequested;
    public event Action<HostItem, string>? RemoveWorkspaceRequested;
    public event Action<HostItem, string?>? LaunchWorkspaceTerminalRequested;
    public event Action<HostItem>? HostUpdated;
    public event Action? PolicyRulesChanged;
    public event Action<string, string>? OpenTerminalCommandRequested;
    public event Action<double>? LeftWidthChanged;
    public event Action? CloseServicesInspectorRequested;
    public event Action? AlertStateChanged;
    public event Action<string>? ToastRequested;

    public HostDetailView()
    {
        InitializeComponent();

        SecurityPolicySection.HostUpdated += updated => HostUpdated?.Invoke(updated);
        SecurityPolicySection.PolicyRulesChanged += () => PolicyRulesChanged?.Invoke();
        SecurityPolicySection.StatusMessage += msg => ToastRequested?.Invoke(msg);

        ServicesSection.RefreshRequested += () => { if (_host is not null) _ = FetchHostServicesAsync(_host, silent: false); };
        ServicesSection.OpenTerminalCommandRequested += (hostId, cmd) => OpenTerminalCommandRequested?.Invoke(hostId, cmd);
        ServicesSection.StatusMessage += msg => ToastRequested?.Invoke(msg);

        SizeChanged += (_, _) => ApplyResponsiveSplitLayout(animate: false);
    }

    public void SetSplitInspectorState(bool open, double leftWidth, bool forceSingleColumn = false, bool animate = true)
    {
        _servicesSplitRequested = open;
        _preferredLeftWidth = Math.Clamp(leftWidth, 300.0, 540.0);
        _forceSingleColumn = forceSingleColumn;
        ApplyResponsiveSplitLayout(animate);
    }

    private void ApplyResponsiveSplitLayout(bool animate)
    {
        double width = ActualWidth > 0 ? ActualWidth : 1040;
        bool shouldSplit = _servicesSplitRequested && !_forceSingleColumn && width >= 680;
        bool compactLeft = shouldSplit || _forceSingleColumn || width < 720;

        bool changed = shouldSplit != _servicesSplitActive;
        _servicesSplitActive = shouldSplit;

        if (shouldSplit)
        {
            double maxLeft = Math.Clamp(width - 360, 280, 480);
            double targetLeft = Math.Clamp(_preferredLeftWidth, 280, maxLeft);
            LeftDetailColumn.Width = new GridLength(targetLeft, GridUnitType.Pixel);
            LeftDetailColumn.MinWidth = 280;
            LeftDetailColumn.MaxWidth = maxLeft;
            DetailSplitterColumn.Width = new GridLength(9, GridUnitType.Pixel);
            RightInspectorColumn.Width = new GridLength(1, GridUnitType.Star);
            DetailSplitGrip.Visibility = Visibility.Visible;
            RightInspectorPane.Visibility = Visibility.Visible;
            RootPanel.MaxWidth = double.PositiveInfinity;
            RootPanel.Margin = new Thickness(14, 14, 12, 24);

            if (InlineServicesHost.Content == ServicesSection)
            {
                InlineServicesHost.Content = null;
                RightServicesHost.Content = ServicesSection;
            }
            InlineServicesHost.Visibility = Visibility.Collapsed;

            if (changed && animate)
                Controls.ViewTransitionHelper.AnimateDrawerSlideIn(RightInspectorPane, 16, 185);
        }
        else
        {
            LeftDetailColumn.MinWidth = 0;
            LeftDetailColumn.MaxWidth = double.PositiveInfinity;
            LeftDetailColumn.Width = new GridLength(1, GridUnitType.Star);
            DetailSplitterColumn.Width = new GridLength(0, GridUnitType.Pixel);
            RightInspectorColumn.Width = new GridLength(0, GridUnitType.Pixel);
            DetailSplitGrip.Visibility = Visibility.Collapsed;
            RightInspectorPane.Visibility = Visibility.Collapsed;
            RootPanel.MaxWidth = _forceSingleColumn ? double.PositiveInfinity : 960;
            RootPanel.Margin = _forceSingleColumn ? new Thickness(14, 14, 12, 24) : new Thickness(20, 16, 20, 28);

            if (RightServicesHost.Content == ServicesSection)
            {
                RightServicesHost.Content = null;
                InlineServicesHost.Content = ServicesSection;
            }
            InlineServicesHost.Visibility = Visibility.Visible;
        }

        // Adapt 3 telemetry cards & lower details grid to left-pane width
        TelemetryCardsGrid.Columns = compactLeft ? 1 : 3;
        CardCompute.Margin = compactLeft ? new Thickness(0, 0, 0, 10) : new Thickness(0, 0, 10, 0);
        CardMemory.Margin = compactLeft ? new Thickness(0, 0, 0, 10) : new Thickness(0, 0, 10, 0);

        if (compactLeft)
        {
            LowerGapCol.Width = new GridLength(0);
            LowerRightCol.Width = new GridLength(0);
            Grid.SetRow(EndpointsCard, 1);
            Grid.SetColumn(EndpointsCard, 0);
            EndpointsCard.Margin = new Thickness(0, 12, 0, 0);
        }
        else
        {
            LowerGapCol.Width = new GridLength(12);
            LowerRightCol.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(EndpointsCard, 0);
            Grid.SetColumn(EndpointsCard, 2);
            EndpointsCard.Margin = new Thickness(0);
        }
    }

    private void OnDetailSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_servicesSplitActive) return;
        _preferredLeftWidth = Math.Clamp(LeftDetailColumn.ActualWidth, 300.0, 540.0);
        LeftWidthChanged?.Invoke(_preferredLeftWidth);
    }

    private void OnDetailSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_servicesSplitActive) return;
        _preferredLeftWidth = 390.0;
        ApplyResponsiveSplitLayout(animate: false);
        LeftWidthChanged?.Invoke(_preferredLeftWidth);
        ToastRequested?.Invoke("已恢复详情页默认左右栏宽度");
    }

    private void OnCloseRightInspectorClick(object sender, RoutedEventArgs e)
        => CloseServicesInspectorRequested?.Invoke();

    private void OnSwitchToSplitTerminalClick(object sender, RoutedEventArgs e)
    {
        if (_host is not null)
            LaunchWorkspaceTerminalRequested?.Invoke(_host, null);
    }

    private void OnRightInspectorTabChanged(object sender, RoutedEventArgs e)
    {
        if (RightServicesHost is null || RightContainersHost is null) return;
        bool showContainers = RightTabContainers.IsChecked == true;
        RightServicesHost.Visibility = showContainers ? Visibility.Collapsed : Visibility.Visible;
        RightContainersHost.Visibility = showContainers ? Visibility.Visible : Visibility.Collapsed;
        Controls.ViewTransitionHelper.AnimatePageEnter(showContainers ? RightContainersHost : RightServicesHost, 5, 140);
    }

    public void Attach(DaemonClient client, IFluentDialogService? dialogService = null)
    {
        _client = client;
        _dialogService = dialogService;
        _policyService = new SecurityPolicyService(client);
        SecurityPolicySection.Initialize(_policyService);
        ServicesSection.Initialize(_policyService);
    }

    private IFluentDialogService? ResolveDialogService() =>
        _dialogService ?? (Window.GetWindow(this) as MainWindow)?.DialogService;

    public void SetPolicyRules(IReadOnlyList<PolicyRuleItem> rules)
    {
        _policyRules = rules;
        if (_host is not null)
            SecurityPolicySection.SetHost(_host, _policyRules);
    }

    public void LoadQaServicesReport(HostItem host, HostServicesReport report)
    {
        _servicesCache[host.Id] = report;
        ServicesSection.SetHost(host);
        ServicesSection.SetReport(report, null, false);
        if (TxtRightTabServices is not null)
            TxtRightTabServices.Text = $"系统服务 ({report.Summary.Running}/{report.Summary.Total})";
        AlertStateChanged?.Invoke();
    }

    public void UpdateHost(HostItem? host, HostSnapshot? snap, List<HostItem>? allHosts = null)
    {
        bool switchedHost = host is not null && !string.Equals(_lastHostId, host.Id, StringComparison.OrdinalIgnoreCase);
        _host = host;
        _lastSnap = snap;
        _lastHostId = host?.Id;
        if (allHosts is not null) _allHosts = allHosts;
        if (host is null) return;

        if (switchedHost)
        {
            GuidancePasswordBox.Clear();
            TxtGuidanceInlineError.Text = "";
            TxtGuidanceInlineError.Visibility = Visibility.Collapsed;
            SpecsExpander.IsExpanded = false;
        }

        RenderAlerts(host, snap);
        HostDetailTelemetryBuilder.RenderSpecs(
            SpecsExpander, TxtSpecSummary, TxtSpecUptime, SpecsRowsPanel, host, snap,
            msg => ToastRequested?.Invoke(msg));
        HostDetailTelemetryBuilder.RenderTelemetryCards(
            snap,
            TxtComputeLabel, TxtComputeKpi, ComputeBarsPanel, TxtComputeDetail,
            TxtMemoryLabel, TxtMemoryKpi, MemoryBarsPanel, TxtMemoryDetail,
            TxtStorageLabel, TxtStorageKpi, StorageBarsPanel, TxtStorageDetail,
            MultiGpuSection, TxtMultiGpuHeader, MultiGpuPanel,
            TelemetryNetStrip, TxtNetSpeeds, TxtNetTotals);
        HostDetailTelemetryBuilder.RenderDisks(snap, DisksSection, TxtDisksHeader, DisksPanel);
        HostDetailSectionsBuilder.RenderProfileAndWorkspaces(
            ProfilePanel, WorkspacesPanel, host,
            (h, dir) => LaunchWorkspaceTerminalRequested?.Invoke(h, dir),
            (h, name) => RemoveWorkspaceRequested?.Invoke(h, name));
        HostDetailSectionsBuilder.RenderEndpoints(
            TxtHostFingerprint, EndpointsPanel, host, snap, _allHosts,
            (h, lbl) => LockEndpointRequested?.Invoke(h, lbl),
            msg => ToastRequested?.Invoke(msg));
        HostDetailSectionsBuilder.RenderRightContainers(
            TxtRightTabContainers, TxtRightContainersSummary, RightContainersPanel, host, snap,
            (hid, cmd) => OpenTerminalCommandRequested?.Invoke(hid, cmd));

        SecurityPolicySection.SetHost(host, _policyRules);
        ServicesSection.SetHost(host);
        SyncServicesSection(host);
        ApplyResponsiveSplitLayout(animate: false);
        AlertStateChanged?.Invoke();

        if (snap?.Reachable == true && !_servicesCache.ContainsKey(host.Id) && !_servicesLoading.Contains(host.Id))
            _ = FetchHostServicesAsync(host, silent: true);
    }

    private void RenderAlerts(HostItem host, HostSnapshot? snap)
    {
        _mismatch = FingerprintMismatchInfo.Parse(snap?.Error);

        if (snap?.AuthGuidance is not null)
        {
            var g = snap.AuthGuidance;
            SetInfoBarOpen(FingerprintInfoBar, false);
            SetInfoBarOpen(ErrorInfoBar, false);

            string target = $"{host.Username}@{DisplayFormatters.PrimaryEndpointLabel(host)}";
            AuthGuidanceInfoBar.Title = g.VaultLocked ? "密钥库已锁定，解锁后可自动连接" : $"需要验证身份 · {target}";
            AuthGuidanceInfoBar.Message = DisplayFormatters.FormatAuthGuidanceSummary(g);
            BtnGuidanceUnlockVault.Visibility = g.VaultLocked ? Visibility.Visible : Visibility.Collapsed;
            BtnGuidanceOnePassword.Visibility = g.OnePasswordAgentAvailable ? Visibility.Visible : Visibility.Collapsed;
            DotGuidanceOpMatched.Visibility = g.OnePasswordKeyMatched ? Visibility.Visible : Visibility.Collapsed;
            TxtGuidanceOnePassword.Text = g.OnePasswordKeyMatched
                ? "使用 1Password 匹配密钥授权连接"
                : "使用 1Password SSH Agent 授权连接";
            SetInfoBarOpen(AuthGuidanceInfoBar, true);
            return;
        }

        SetInfoBarOpen(AuthGuidanceInfoBar, false);

        if (_mismatch is not null)
        {
            SetInfoBarOpen(ErrorInfoBar, false);
            _matchedSibling = _allHosts.FirstOrDefault(h =>
                h.Id != host.Id &&
                string.Equals(h.Fingerprint, _mismatch.Actual, StringComparison.OrdinalIgnoreCase));

            if (_matchedSibling is not null)
            {
                FingerprintInfoBar.Title = $"此 IP 当前对应已登记设备「{_matchedSibling.Name}」";
                FingerprintInfoBar.Message = $"远端指纹与「{_matchedSibling.Name}」一致，两台设备按 SSH 指纹隔离互不干扰。";
                TxtFpValues.Text = $"当前指纹: {_mismatch.Actual}";
                BtnSwitchSibling.Content = $"切换到 {_matchedSibling.Name}";
                BtnSwitchSibling.Visibility = Visibility.Visible;
                FpActionBar.Visibility = Visibility.Collapsed;
            }
            else
            {
                FingerprintInfoBar.Title = $"检测到同 IP 不同设备 ({DisplayFormatters.PrimaryEndpointLabel(host)})";
                FingerprintInfoBar.Message = "可另存为独立设备以兼容多地点同网段场景；如刚重装系统则可信任新指纹。";
                TxtFpValues.Text = $"预期指纹: {_mismatch.Expected}\r\n实际指纹: {_mismatch.Actual}";
                FpNewNameBox.Text = $"{host.Name}-2";
                BtnSwitchSibling.Visibility = Visibility.Collapsed;
                FpActionBar.Visibility = Visibility.Visible;
            }
            SetInfoBarOpen(FingerprintInfoBar, true);
            return;
        }

        SetInfoBarOpen(FingerprintInfoBar, false);
        bool hasError = !string.IsNullOrWhiteSpace(snap?.Error);
        ErrorInfoBar.Message = snap?.Error ?? "";
        SetInfoBarOpen(ErrorInfoBar, hasError);
    }

    private static void SetInfoBarOpen(Wpf.Ui.Controls.InfoBar bar, bool open)
    {
        bar.IsOpen = open;
        bar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAuthClick(object sender, RoutedEventArgs e) { if (_host is not null) AuthRequested?.Invoke(_host); }
    private void OnGuidanceRetryClick(object sender, RoutedEventArgs e) { if (_host is not null) AuthResolvedRequested?.Invoke(_host); }
    private void OnGuidanceUnlockVaultClick(object sender, RoutedEventArgs e) { if (_host is not null) VaultUnlockRequested?.Invoke(_host); }
    private void OnProbeEndpointsClick(object sender, RoutedEventArgs e) { if (_host is not null) ProbeEndpointsRequested?.Invoke(_host); }
    private void OnSwitchSiblingClick(object sender, RoutedEventArgs e) { if (_matchedSibling is not null) SwitchHostRequested?.Invoke(_matchedSibling.Id); }

    private void OnGuidancePasswordChanged(object sender, RoutedEventArgs e)
    {
        string pw = GuidancePasswordBox.Password;
        bool edge = pw.Length > 0 && (char.IsWhiteSpace(pw[0]) || char.IsWhiteSpace(pw[^1]));
        TxtGuidanceWhitespaceWarn.Visibility = edge ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnGuidancePasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnGuidancePasswordConnectClick(sender, e);
    }

    private async void OnGuidancePasswordConnectClick(object sender, RoutedEventArgs e)
    {
        if (_host is null || _client is null) return;
        string pwd = GuidancePasswordBox.Password;
        if (string.IsNullOrEmpty(pwd))
        {
            TxtGuidanceInlineError.Text = "请输入登录密码";
            TxtGuidanceInlineError.Visibility = Visibility.Visible;
            return;
        }
        BtnGuidanceLogin.IsEnabled = false;
        BtnGuidanceLogin.Content = "连接中…";
        TxtGuidanceInlineError.Visibility = Visibility.Collapsed;
        try
        {
            await _client.CallRawAsync("host.connect_with_password", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["password"] = pwd,
                ["save_mode"] = ChkGuidanceEnrollKey.IsChecked == true ? "enroll_key" : "save_password"
            }, TimeSpan.FromSeconds(35));
            GuidancePasswordBox.Clear();
            TxtGuidanceWhitespaceWarn.Visibility = Visibility.Collapsed;
            ToastRequested?.Invoke($"已通过身份验证并连接「{_host.Name}」");
            AuthResolvedRequested?.Invoke(_host);
        }
        catch (Exception ex)
        {
            TxtGuidanceInlineError.Text = ex.Message;
            TxtGuidanceInlineError.Visibility = Visibility.Visible;
        }
        finally
        {
            BtnGuidanceLogin.IsEnabled = true;
            BtnGuidanceLogin.Content = "验证并连接";
        }
    }

    private async void OnGuidanceOnePasswordClick(object sender, RoutedEventArgs e)
    {
        if (_host is null || _client is null) return;
        BtnGuidanceOnePassword.IsEnabled = false;
        TxtGuidanceOnePassword.Text = "正在等待 1Password 授权…";
        TxtGuidanceInlineError.Visibility = Visibility.Collapsed;
        try
        {
            var res = await _client.CallRawAsync("host.auto_auth", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["allow_interactive_agent"] = true,
                ["auto_bind"] = true,
                ["enroll_dedicated_key"] = ChkGuidanceEnrollKey.IsChecked == true,
                ["trust_new_fingerprint"] = true
            }, TimeSpan.FromSeconds(60));
            bool ok = res?["authenticated"]?.GetValue<bool>() == true;
            if (ok)
            {
                ToastRequested?.Invoke($"已通过 1Password 验证并连接「{_host.Name}」");
                AuthResolvedRequested?.Invoke(_host);
            }
            else
            {
                TxtGuidanceInlineError.Text = res?["error"]?.GetValue<string>()
                    ?? res?["guidance"]?["summary"]?.GetValue<string>()
                    ?? "1Password 授权未匹配或已取消";
                TxtGuidanceInlineError.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            TxtGuidanceInlineError.Text = ex.Message;
            TxtGuidanceInlineError.Visibility = Visibility.Visible;
        }
        finally
        {
            BtnGuidanceOnePassword.IsEnabled = true;
            TxtGuidanceOnePassword.Text = "使用 1Password 授权连接";
        }
    }

    private void OnCloneFingerprintClick(object sender, RoutedEventArgs e)
    {
        if (_host is null || _mismatch is null) return;
        string name = FpNewNameBox.Text.Trim();
        if (!string.IsNullOrEmpty(name)) CloneForFingerprintRequested?.Invoke(_host, name, _mismatch.Actual);
    }

    private void OnTrustFingerprintClick(object sender, RoutedEventArgs e)
    {
        if (_host is not null && _mismatch is not null) TrustFingerprintRequested?.Invoke(_host, _mismatch.Actual);
    }

    private async void OnAddWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if (_host is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        var host = _host;
        try
        {
            var result = await Dialogs.WorkspaceFormDialog.ShowAsync(
                dialogService,
                host.Name,
                defaultRoot: host.Profile.WorkDir ?? "/home/dev/app");
            if (result is not null)
                AddWorkspaceRequested?.Invoke(host, result.Name, result.RootPath);
        }
        catch (OperationCanceledException) { }
    }

    private async Task FetchHostServicesAsync(HostItem host, bool silent)
    {
        if (_client is null || _servicesLoading.Contains(host.Id)) return;
        _servicesLoading.Add(host.Id);
        _servicesErrors.Remove(host.Id);
        if (_host?.Id == host.Id) SyncServicesSection(host);

        try
        {
            var report = await _client.CallAsync<HostServicesReport>("host.services", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["mode"] = "all",
                ["include_system"] = true
            }, TimeSpan.FromSeconds(25));
            _servicesCache[host.Id] = report;
        }
        catch (Exception ex)
        {
            _servicesErrors[host.Id] = ex.Message;
            if (!silent) ToastRequested?.Invoke($"服务检测失败：{ex.Message}");
        }
        finally
        {
            _servicesLoading.Remove(host.Id);
            if (_host?.Id == host.Id) SyncServicesSection(host);
        }
    }

    private void SyncServicesSection(HostItem host)
    {
        _servicesCache.TryGetValue(host.Id, out var report);
        _servicesErrors.TryGetValue(host.Id, out var err);
        bool isLoading = _servicesLoading.Contains(host.Id);
        ServicesSection.SetReport(report, err, isLoading);
        if (TxtRightTabServices is not null)
        {
            TxtRightTabServices.Text = report is not null
                ? $"系统服务 ({report.Summary.Running}/{report.Summary.Total})"
                : "系统服务";
        }
        AlertStateChanged?.Invoke();
    }
}
