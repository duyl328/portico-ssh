using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Themes;

namespace Portico.Windows.Views;

public partial class MainWindow
{
    public void SelectSection(string section)
    {
        _fullScreenTerminalId = null;
        if (section == "status")
        {
            _inspectingHostId = null;
            _dockedTerminalOpen = false;
        }
        _activeSection = section;
        if (!_offlineDemoMode)
            _telemetry.Logger.Debug("ui", "nav.section", $"section={section}");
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
        if (!_offlineDemoMode)
        {
            string? hostName = _hosts.FirstOrDefault(h => h.Id == hostId)?.Name ?? hostId;
            _telemetry.Logger.Debug("ui", "nav.host_detail", $"tab={detailTab}", host: hostName);
        }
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
        if (!_offlineDemoMode)
            _telemetry.Logger.Debug("ui", "nav.fullscreen_terminal", $"session={sessionId}", host: _terminalView.ActiveSessionTitle);
        UpdateShellState();
    }

    private void UpdateShellState()
    {
        bool isFullTerm = _fullScreenTerminalId is not null;
        var inspected = (!isFullTerm && _activeSection == "status") ? CurrentInspectedHost : null;
        bool isDetail = inspected is not null;

        bool showQuickDevices = _hosts.Count > 0 && (isFullTerm || _activeSection != "status" || isDetail);
        int totalContainers = _snapshots.Values.Sum(s => s.Containers.Count);
        Sidebar.SetActiveSection(_activeSection, isFullTerm);
        Sidebar.UpdateBadges(totalContainers, _pendingApprovalCount, _vaultUnlocked);
        Sidebar.UpdateData(_hosts, _snapshots, _inspectingHostId, showQuickDevices, _terminalView.GetSidebarEntries(), _fullScreenTerminalId);

        HeaderStandardLeft.Visibility = (!isDetail && !isFullTerm) ? Visibility.Visible : Visibility.Collapsed;
        HeaderStandardActions.Visibility = (!isDetail && !isFullTerm) ? Visibility.Visible : Visibility.Collapsed;
        HeaderDetailLeft.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        HeaderDetailActions.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        HeaderTerminalLeft.Visibility = isFullTerm ? Visibility.Visible : Visibility.Collapsed;
        HeaderTerminalActions.Visibility = isFullTerm ? Visibility.Visible : Visibility.Collapsed;

        if (isFullTerm)
            TxtFullTermTitle.Text = _terminalView.ActiveSessionTitle;
        else if (isDetail && inspected is not null)
            UpdateDetailHeader(inspected);
        else
            UpdateStandardHeader();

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

        RootSnackbarPresenter.Margin = (isFullTerm || (isDetail && _dockedTerminalOpen))
            ? new Thickness(0, 0, 18, 56)
            : new Thickness(0, 0, 18, 16);
        if (_pendingApprovalCount > 0)
        {
            ApprovalPill.Visibility = Visibility.Visible;
            TxtApprovalPill.Text = $"待审批 AI ({_pendingApprovalCount})";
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
            "settings" => ("设置", "原生 ConPTY + xterm.js 终端与本地守护进程"),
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
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = (Brush)FindResource(isGroup ? "TextSecondaryBrush" : "TextMutedBrush")
        }
    };

    private void SyncAllViews()
    {
        var active = CurrentInspectedHost ?? _hosts.FirstOrDefault();
        HostSnapshot? snap = active is not null && _snapshots.TryGetValue(active.Id, out var s) ? s : null;

        FleetView.UpdateData(_hosts, _snapshots);
        HostDetailView.UpdateHost(CurrentInspectedHost, snap, _hosts);
        _terminalView.SetHost(active);
        ContainersView.UpdateData(_hosts, _snapshots);
        FilesView.SetHost(active, _hosts);
        TunnelsView.SetHost(active);
        CommandsView.SetHosts(_hosts, active);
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
        if (e.OriginalSource is FrameworkElement fe && (fe is ButtonBase || fe is TextBox)) return;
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
    private void OnMaximizeWindowClick(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnCloseWindowClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        WindowOuterGrid.Margin = maximized ? new Thickness(6) : new Thickness(0);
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
        string addr = (_snapshots.TryGetValue(h.Id, out var s) ? s.ActiveEndpoint?.Address : null) ?? h.Endpoints.FirstOrDefault()?.Address ?? "";
        if (!string.IsNullOrEmpty(addr)) { Clipboard.SetText(addr); ShowToast($"已复制地址 {addr}"); }
    }

    private async void OnDetailToggleTerminalClick(object sender, RoutedEventArgs e)
    {
        var h = CurrentInspectedHost;
        if (h is null) return;
        if (_dockedTerminalOpen) { _dockedTerminalOpen = false; UpdateShellState(); }
        else await OpenDockedTerminalForHostAsync(h);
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
        if (h is not null) { _terminalView.SetHost(h); await _terminalView.LaunchExternalTerminalAsync(h.Profile.WorkDir); }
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
        if (e.Key == Key.Escape && _inspectingHostId is not null && _fullScreenTerminalId is null && Keyboard.FocusedElement is not TextBox)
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
            case Key.D0: CloseHostDetail(); SelectSection("status"); e.Handled = true; break;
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
