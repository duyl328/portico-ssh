using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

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

    public void OpenFullScreenTerminal(string sessionId)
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

        // Compact rail auto-collapse in full-screen terminal cockpit, auto-restoring on exit.
        ApplyFullScreenPaneAutoCollapse(isFullTerm);

        // Context-aware device switcher: hidden on Hosts Overview to avoid fleet duplication,
        // revealed smoothly when drilling into Host Detail / Files / Port Forwarding.
        bool showQuickDevices = _hosts.Count > 0 && isDetail;
        int totalContainers = _snapshots.Values.Sum(s => s.Containers.Count);

        SyncNavigationSelection(_activeSection, isFullTerm);
        SyncNavigationBadges(totalContainers, _pendingApprovalCount, _vaultUnlocked);
        Sidebar.SetPaneExpanded(RootNavigation.IsPaneOpen);
        Sidebar.UpdateData(
            _hosts,
            _snapshots,
            _inspectingHostId,
            showQuickDevices: Sidebar.IsContextDeviceSwitcherVisible,
            _terminalView.GetSidebarEntries(),
            _fullScreenTerminalId);
        Sidebar.SetContextDeviceSwitcherVisible(showQuickDevices);

        HeaderStandardBar.Visibility = (!isDetail && !isFullTerm) ? Visibility.Visible : Visibility.Collapsed;
        HeaderDetailBar.Visibility = isDetail ? Visibility.Visible : Visibility.Collapsed;
        HeaderTerminalBar.Visibility = isFullTerm ? Visibility.Visible : Visibility.Collapsed;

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
            DetailTabTunnels.IsChecked = _hostDetailTab == "tunnels";
            _suppressDetailTabEvent = false;
        }

        double shellWidth = ActualWidth > 0 ? ActualWidth : Width;
        bool dockTerminalOnRight = isDetail
            && _dockedTerminalOpen
            && _hostDetailTab == "overview"
            && shellWidth >= 920;

        if (isDetail && _hostDetailTab == "overview")
        {
            bool effectiveServicesSplit = _servicesSplitOpen && !dockTerminalOnRight;
            HostDetailView.SetSplitInspectorState(
                open: effectiveServicesSplit,
                leftWidth: _prefs.DetailLeftWidth,
                forceSingleColumn: dockTerminalOnRight,
                animate: !_offlineDemoMode);
        }
        SyncDetailServicesButtonVisual();

        UpdateTerminalSlotPlacement(isFullTerm, isDetail, dockTerminalOnRight, shellWidth);
        TriggerActiveViewTransition(isFullTerm, isDetail);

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

    private void ApplyFullScreenPaneAutoCollapse(bool isFullTerm)
    {
        if (isFullTerm && !_wasFullScreenTerminal)
        {
            _paneOpenBeforeFullScreen = RootNavigation.IsPaneOpen;
            _wasFullScreenTerminal = true;
            _suppressPaneTogglePrefSave = true;
            try
            {
                RootNavigation.IsPaneOpen = false;
                Sidebar.SetPaneExpanded(false);
            }
            finally
            {
                _suppressPaneTogglePrefSave = false;
            }
        }
        else if (!isFullTerm && _wasFullScreenTerminal)
        {
            _wasFullScreenTerminal = false;
            bool restoreOpen = _paneOpenBeforeFullScreen ?? _prefs.SidebarOpen;
            _paneOpenBeforeFullScreen = null;
            _suppressPaneTogglePrefSave = true;
            try
            {
                RootNavigation.IsPaneOpen = restoreOpen;
                Sidebar.SetPaneExpanded(restoreOpen);
            }
            finally
            {
                _suppressPaneTogglePrefSave = false;
            }
        }
    }

    private void UpdateTerminalSlotPlacement(bool isFullTerm, bool isDetail, bool dockTerminalOnRight, double shellWidth)
    {
        if (isFullTerm)
        {
            DetachTerminalView();
            _terminalView.SetDrawerMode(isDockedDrawer: false);
            FullScreenTerminalContainer.Child = _terminalView;
            CollapseRightTerminalSlot();
            CollapseBottomTerminalSlot();
            BtnDetailTerminal.Content = "打开终端";
        }
        else if (dockTerminalOnRight)
        {
            bool newlyShown = RightTerminalContainer.Visibility != Visibility.Visible;
            DetachTerminalView();
            CollapseBottomTerminalSlot();
            _terminalView.SetDrawerMode(isDockedDrawer: true);
            RightTerminalContainer.Child = _terminalView;
            RightTermSplitter.Visibility = Visibility.Visible;
            RightTerminalContainer.Visibility = Visibility.Visible;
            RightTermSplitterCol.Width = new GridLength(9);
            double desiredW = Math.Clamp(_prefs.DetailTerminalWidth, 380, Math.Max(420, shellWidth - 520));
            if (RightTermCol.Width.Value < 320)
                RightTermCol.Width = new GridLength(desiredW);
            RightTermCol.MinWidth = 340;
            BtnDetailTerminal.Content = "收起终端";
            if (newlyShown)
                ViewTransitionHelper.AnimateDrawerSlideIn(RightTerminalContainer, 18, 185);
        }
        else if (isDetail && _dockedTerminalOpen)
        {
            bool newlyShown = DockedTerminalContainer.Visibility != Visibility.Visible;
            DetachTerminalView();
            CollapseRightTerminalSlot();
            _terminalView.SetDrawerMode(isDockedDrawer: true);
            DockedTerminalContainer.Child = _terminalView;
            DockedTermSplitter.Visibility = Visibility.Visible;
            DockedTerminalContainer.Visibility = Visibility.Visible;
            DockedTermSplitterRow.Height = new GridLength(9);
            if (DockedTermRow.Height.Value < 140)
                DockedTermRow.Height = new GridLength(Math.Clamp(_prefs.DetailTerminalHeight, 180, 480));
            DockedTermRow.MinHeight = 140;
            BtnDetailTerminal.Content = "收起终端";
            if (newlyShown)
                ViewTransitionHelper.AnimatePageEnter(DockedTerminalContainer, 14, 180);
        }
        else
        {
            CollapseRightTerminalSlot();
            CollapseBottomTerminalSlot();
            BtnDetailTerminal.Content = "打开终端";
        }
    }

    private void TriggerActiveViewTransition(bool isFullTerm, bool isDetail)
    {
        string viewKey = isFullTerm
            ? $"term:{_fullScreenTerminalId}"
            : (isDetail ? $"detail:{_inspectingHostId}:{_hostDetailTab}" : $"sec:{_activeSection}");
        if (string.Equals(_lastAnimatedViewKey, viewKey, StringComparison.Ordinal))
            return;

        _lastAnimatedViewKey = viewKey;
        FrameworkElement? targetToAnimate = isFullTerm
            ? FullScreenTerminalContainer
            : isDetail
                ? (_hostDetailTab switch
                {
                    "files" => FilesView,
                    "tunnels" => TunnelsView,
                    _ => HostDetailView
                })
                : (_activeSection switch
                {
                    "containers" => ContainersView,
                    "snippets" => CommandsView,
                    "ai" => AiCenterView,
                    "vault" => VaultView,
                    "settings" => SettingsView,
                    _ => FleetView
                });

        if (!ViewTransitionHelper.AnimateNativeTransition(targetToAnimate, RootNavigation.Transition, durationMs: 175))
            ViewTransitionHelper.AnimatePageEnter(targetToAnimate, offsetY: 8, durationMs: 175);
    }

    private void SyncNavigationSelection(string section, bool fullScreenTerminal)
    {
        NavStatus.IsActive = !fullScreenTerminal && section == "status";
        NavContainers.IsActive = !fullScreenTerminal && section == "containers";
        NavSnippets.IsActive = !fullScreenTerminal && section == "snippets";
        NavAi.IsActive = !fullScreenTerminal && section == "ai";
        NavVault.IsActive = !fullScreenTerminal && section == "vault";
        NavSettings.IsActive = !fullScreenTerminal && section == "settings";
    }

    private void SyncNavigationBadges(int totalContainers, int pendingApprovals, bool vaultUnlocked)
    {
        TxtContainersBadge.Text = totalContainers.ToString();
        BadgeContainers.Visibility = totalContainers > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (pendingApprovals > 0)
        {
            TxtAiPending.Text = pendingApprovals.ToString();
            BadgeAiPending.Visibility = Visibility.Visible;
            DotAiOnline.Visibility = Visibility.Collapsed;
        }
        else
        {
            BadgeAiPending.Visibility = Visibility.Collapsed;
            DotAiOnline.Visibility = Visibility.Collapsed;
        }

        // Healthy State is Quiet: Vault unlocked is default, never show a bright green dot;
        // locked state is communicated quietly via the closed lock icon.
        DotVaultStatus.Visibility = Visibility.Collapsed;
        NavVault.Icon = new SymbolIcon(vaultUnlocked ? SymbolRegular.LockOpen20 : SymbolRegular.LockClosed20);
    }

    private void SyncDisplayModeButtons()
    {
        bool listMode = string.Equals(_prefs.FleetLayout, "list", StringComparison.OrdinalIgnoreCase);
        _suppressModeEvent = true;
        BtnModeCard.IsChecked = !listMode;
        BtnModeList.IsChecked = listMode;
        _suppressModeEvent = false;
    }

    private void DetachTerminalView()
    {
        if (DockedTerminalContainer.Child == _terminalView) DockedTerminalContainer.Child = null;
        if (RightTerminalContainer.Child == _terminalView) RightTerminalContainer.Child = null;
        if (FullScreenTerminalContainer.Child == _terminalView) FullScreenTerminalContainer.Child = null;
    }

    private void CollapseRightTerminalSlot()
    {
        RightTermSplitter.Visibility = Visibility.Collapsed;
        RightTerminalContainer.Visibility = Visibility.Collapsed;
        RightTermSplitterCol.Width = new GridLength(0);
        RightTermCol.MinWidth = 0;
        RightTermCol.Width = new GridLength(0);
    }

    private void CollapseBottomTerminalSlot()
    {
        DockedTermSplitter.Visibility = Visibility.Collapsed;
        DockedTerminalContainer.Visibility = Visibility.Collapsed;
        DockedTermSplitterRow.Height = new GridLength(0);
        DockedTermRow.MinHeight = 0;
        DockedTermRow.Height = new GridLength(0);
    }

    private void SyncAllViews()
    {
        var active = CurrentInspectedHost ?? _hosts.FirstOrDefault();
        HostSnapshot? snap = active is not null && _snapshots.TryGetValue(active.Id, out var s) ? s : null;

        SyncSearchSuggestions();
        FleetView.UpdateData(_hosts, _snapshots);
        HostDetailView.UpdateHost(CurrentInspectedHost, snap, _hosts);
        _terminalView.SetHost(active);
        _terminalView.UpdateHostTelemetry(_hosts.ToDictionary(h => h.Id, h => h), _snapshots);
        ContainersView.UpdateData(_hosts, _snapshots);
        FilesView.SetHost(active, _hosts);
        TunnelsView.SetHost(active);
        CommandsView.SetHosts(_hosts, active);
        VaultView.SetHosts(_hosts);
        SyncTrayCompanionStatus();
    }

    private void OnNavigationItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is NavigationViewItem item && !string.IsNullOrWhiteSpace(item.TargetPageTag))
        {
            SelectSection(item.TargetPageTag);
            e.Handled = true;
        }
    }

    private void OnNavigationItemInvoked(NavigationView sender, RoutedEventArgs args)
    {
        var item = args.OriginalSource as NavigationViewItem ?? sender.SelectedItem as NavigationViewItem;
        if (item is not null && !string.IsNullOrWhiteSpace(item.TargetPageTag))
        {
            if (_activeSection != item.TargetPageTag || _fullScreenTerminalId is not null || _inspectingHostId is not null)
                SelectSection(item.TargetPageTag);
            args.Handled = true;
        }
    }

    private void OnNavigationPaneToggled(NavigationView sender, RoutedEventArgs args)
    {
        bool open = sender.IsPaneOpen;
        Sidebar.SetPaneExpanded(open);
        if (!_suppressPaneTogglePrefSave && !_wasFullScreenTerminal && _prefs.SidebarOpen != open)
        {
            _prefs.SidebarOpen = open;
            SavePrefs();
        }
    }

    private void OnRightTermSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (RightTerminalContainer.Visibility != Visibility.Visible) return;
        _prefs.DetailTerminalWidth = Math.Clamp(RightTermCol.ActualWidth, 340, 820);
        SavePrefs();
    }

    private void OnRightTermSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _prefs.DetailTerminalWidth = 520.0;
        RightTermCol.Width = new GridLength(520.0);
        SavePrefs();
        ShowToast("已恢复右侧终端默认宽度");
    }

    private void OnBottomTermSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (DockedTerminalContainer.Visibility != Visibility.Visible) return;
        _prefs.DetailTerminalHeight = Math.Clamp(DockedTermRow.ActualHeight, 160, 560);
        SavePrefs();
    }

    private void OnBottomTermSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _prefs.DetailTerminalHeight = 270.0;
        DockedTermRow.Height = new GridLength(270.0);
        SavePrefs();
        ShowToast("已恢复底部终端默认高度");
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

        if (alt && e.Key == Key.S) { SetSidebarOpen(!RootNavigation.IsPaneOpen); e.Handled = true; return; }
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
            case Key.K:
                OpenQuickJump();
                e.Handled = true;
                break;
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
