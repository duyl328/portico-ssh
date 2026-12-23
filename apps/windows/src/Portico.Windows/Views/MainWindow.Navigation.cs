using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Themes;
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

        SyncNavigationSelection(_activeSection, isFullTerm);
        SyncNavigationBadges(totalContainers, _pendingApprovalCount, _vaultUnlocked);
        Sidebar.SetPaneExpanded(RootNavigation.IsPaneOpen);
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

        // Smooth Fluent 2 entrance animation whenever the active page/tab changes
        string viewKey = isFullTerm
            ? $"term:{_fullScreenTerminalId}"
            : (isDetail ? $"detail:{_inspectingHostId}:{_hostDetailTab}" : $"sec:{_activeSection}");
        if (!string.Equals(_lastAnimatedViewKey, viewKey, StringComparison.Ordinal))
        {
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
            ViewTransitionHelper.AnimatePageEnter(targetToAnimate, offsetY: 8, durationMs: 175);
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
            DotAiOnline.Visibility = Visibility.Visible;
        }

        DotVaultStatus.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            vaultUnlocked ? "StatusOnlineBrush" : "ActionAmberBrush");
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

    private void SyncDetailServicesButtonVisual()
    {
        if (BtnDetailServices is null) return;
        bool active = _inspectingHostId is not null && _hostDetailTab == "overview" && _servicesSplitOpen && !(_dockedTerminalOpen && (ActualWidth >= 920 || Width >= 920));
        // Keep Secondary appearance so '打开终端' remains the sole Primary blue CTA; show subtle active border/tint instead.
        BtnDetailServices.Appearance = ControlAppearance.Secondary;
        BtnDetailServices.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty,
            active ? "NavAccentBarBrush" : "CardOutlineBrush");
        BtnDetailServices.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty,
            active ? "NavSelectedBgBrush" : "CardSurfaceBgBrush");
        if (DotDetailServicesAlert is not null)
            DotDetailServicesAlert.Visibility = HostDetailView.HasServiceOrContainerAlert ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDetailToggleServicesClick(object sender, RoutedEventArgs e)
    {
        if (_hostDetailTab != "overview")
        {
            _hostDetailTab = "overview";
            _servicesSplitOpen = true;
            _dockedTerminalOpen = false;
        }
        else if (_dockedTerminalOpen && (ActualWidth >= 1040 || Width >= 1040))
        {
            _dockedTerminalOpen = false;
            _servicesSplitOpen = true;
        }
        else
        {
            _servicesSplitOpen = !_servicesSplitOpen;
        }
        _prefs.DetailServicesSplitOpen = _servicesSplitOpen;
        SavePrefs();
        UpdateShellState();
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

    private void UpdateStandardHeader()
    {
        string statusSubtitle;
        if (_hosts.Count == 0)
        {
            statusSubtitle = "实时设备状态与连接入口";
        }
        else
        {
            int online = _hosts.Count(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable && string.IsNullOrWhiteSpace(s.Error));
            int authPending = _hosts.Count(h => _snapshots.TryGetValue(h.Id, out var s) && FleetView.IsAuthPending(s));
            int fpConflict = _hosts.Count(h => _snapshots.TryGetValue(h.Id, out var s) && !s.Reachable && FingerprintMismatchInfo.Parse(s.Error) is not null);

            var parts = new List<string> { $"{online}/{_hosts.Count} 在线" };
            if (authPending > 0) parts.Add($"{authPending} 待认证");
            if (fpConflict > 0) parts.Add($"{fpConflict} 指纹冲突");
            statusSubtitle = string.Join(" · ", parts);
        }

        (TxtHeaderTitle.Text, TxtHeaderSubtitle.Text) = _activeSection switch
        {
            "status" => ("主机状态", statusSubtitle),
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
        var tierBadge = HostTierBadgeFactory.Create(host.EffectiveTier, compact: true);
        tierBadge.Margin = new Thickness(0, 0, 5, 0);
        DetailTagsPanel.Children.Add(tierBadge);
        string grp = DisplayFormatters.HostDisplayGroup(host);
        if (!string.IsNullOrWhiteSpace(grp) && !grp.Equals("General", StringComparison.OrdinalIgnoreCase))
            DetailTagsPanel.Children.Add(BuildTagBadge(grp, isGroup: true));
        foreach (var tag in host.Tags.Where(t => !t.Equals("ssh-config", StringComparison.OrdinalIgnoreCase)).Take(3))
            DetailTagsPanel.Children.Add(BuildTagBadge($"#{tag}", isGroup: false));
    }

    private static Badge BuildTagBadge(string text, bool isGroup) => new()
    {
        Appearance = ControlAppearance.Secondary,
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(0, 0, 5, 0),
        Content = new Wpf.Ui.Controls.TextBlock
        {
            Text = text,
            FontTypography = FontTypography.Caption,
            FontSize = 11,
            Appearance = isGroup ? TextColor.Secondary : TextColor.Tertiary
        }
    };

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

    private void SyncSearchSuggestions()
    {
        _searchSuggestionMap.Clear();
        foreach (var h in _hosts)
        {
            string ep = DisplayFormatters.PrimaryEndpointLabel(h);
            string tags = h.Tags.Count > 0 ? $" · #{string.Join(" #", h.Tags.Take(2))}" : "";
            string label = $"{h.Name} ({ep}){tags}";
            _searchSuggestionMap[label] = h;
        }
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
        if (_prefs.SidebarOpen != open)
        {
            _prefs.SidebarOpen = open;
            SavePrefs();
        }
    }

    private void OnSearchFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        bool focused = SearchBoxShell.IsKeyboardFocusWithin;
        SearchFocusLine.Visibility = focused ? Visibility.Visible : Visibility.Collapsed;
        if (!focused)
            SearchSuggestionsPopup.IsOpen = false;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        string query = (TitleSearchBox.Text ?? "").Trim();
        TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;
        FleetView.SetSearchQuery(query);
        if (string.IsNullOrEmpty(query))
        {
            SearchSuggestionsPopup.IsOpen = false;
            return;
        }

        var matches = _hosts
            .Where(h => DisplayFormatters.HostMatchesQuery(h, query))
            .Take(8)
            .Select(h => $"{h.Name} ({DisplayFormatters.PrimaryEndpointLabel(h)})")
            .ToList();
        SearchSuggestionsList.ItemsSource = matches;
        SearchSuggestionsPopup.IsOpen = matches.Count > 0;
        if (matches.Count > 0)
            SearchSuggestionsList.SelectedIndex = 0;
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            TitleSearchBox.Text = "";
            SearchSuggestionsPopup.IsOpen = false;
            Keyboard.ClearFocus();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down && SearchSuggestionsPopup.IsOpen && SearchSuggestionsList.Items.Count > 0)
        {
            SearchSuggestionsList.SelectedIndex = (SearchSuggestionsList.SelectedIndex + 1) % SearchSuggestionsList.Items.Count;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up && SearchSuggestionsPopup.IsOpen && SearchSuggestionsList.Items.Count > 0)
        {
            SearchSuggestionsList.SelectedIndex = (SearchSuggestionsList.SelectedIndex - 1 + SearchSuggestionsList.Items.Count) % SearchSuggestionsList.Items.Count;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter)
        {
            CommitSearchSelection(openTerminal: Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            e.Handled = true;
        }
    }

    private void OnSearchSuggestionMouseUp(object sender, MouseButtonEventArgs e)
    {
        CommitSearchSelection(openTerminal: false);
    }

    private void CommitSearchSelection(bool openTerminal)
    {
        string query = (TitleSearchBox.Text ?? "").Trim();
        HostItem? matched = null;

        if (SearchSuggestionsPopup.IsOpen && SearchSuggestionsList.SelectedItem is string picked)
        {
            string hostName = picked.Split(" (")[0];
            matched = _hosts.FirstOrDefault(h => h.Name.Equals(hostName, StringComparison.OrdinalIgnoreCase));
        }
        matched ??= string.IsNullOrEmpty(query) ? null : _hosts.FirstOrDefault(h => DisplayFormatters.HostMatchesQuery(h, query));

        SearchSuggestionsPopup.IsOpen = false;
        TitleSearchBox.Text = "";
        Keyboard.ClearFocus();

        if (matched is not null)
        {
            if (openTerminal) _ = OpenDockedTerminalForHostAsync(matched);
            else OpenHostDetail(matched.Id, "overview");
        }
        else if (string.IsNullOrEmpty(query))
        {
            OpenQuickJump();
        }
        else
        {
            ShowToast($"未找到匹配「{query}」的主机");
        }
    }

    private void OnToggleSidebarClick(object sender, RoutedEventArgs e) => SetSidebarOpen(!RootNavigation.IsPaneOpen);

    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        string next = ThemeManager.Current == AppThemeMode.Dark ? "light" : "dark";
        _prefs.Appearance = next;
        ThemeManager.ApplyPreference(next);
        SavePrefs();
    }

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
