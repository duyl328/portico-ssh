using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Themes;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class MainWindow
{
    private Thickness? _defaultSearchTextBoxPadding;

    private void OnTitleSearchBoxLoaded(object sender, RoutedEventArgs e)
        => SyncSearchBoxHintClearance();

    private void OnTitleSearchContainerSizeChanged(object sender, SizeChangedEventArgs e)
        => SyncSearchBoxHintClearance();

    private void OnSearchShortcutHintVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        => SyncSearchBoxHintClearance();

    private void OnSearchShortcutHintSizeChanged(object sender, SizeChangedEventArgs e)
        => SyncSearchBoxHintClearance();

    internal void SyncSearchBoxHintClearance()
    {
        if (TitleSearchBox is null || SearchShortcutHint is null)
            return;

        TitleSearchBox.ApplyTemplate();
        if (TitleSearchBox.Template?.FindName("PART_TextBox", TitleSearchBox) is not System.Windows.Controls.TextBox innerTextBox)
            return;

        innerTextBox.ApplyTemplate();
        innerTextBox.SetResourceReference(Control.BackgroundProperty, "TitleSearchBgBrush");
        innerTextBox.SetResourceReference(Control.BorderBrushProperty, "TitleSearchBorderBrush");
        if (innerTextBox.Template?.FindName("ControlIconRight", innerTextBox) is UIElement rightSearchIcon)
            rightSearchIcon.Visibility = Visibility.Collapsed;
        _defaultSearchTextBoxPadding ??= innerTextBox.Padding;
        Thickness basePadding = _defaultSearchTextBoxPadding.Value;

        if (innerTextBox.Template?.FindName("PlaceholderTextBox", innerTextBox) is System.Windows.Controls.TextBlock placeholder)
        {
            placeholder.TextTrimming = TextTrimming.CharacterEllipsis;
        }

        if (SearchShortcutHint.Visibility == Visibility.Visible)
        {
            double hintWidth = SearchShortcutHint.ActualWidth;
            if (hintWidth <= 0)
            {
                SearchShortcutHint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                hintWidth = SearchShortcutHint.DesiredSize.Width;
            }
            if (hintWidth <= 0)
                hintWidth = 44.0;

            double rightIconWidth = 0.0;
            if (innerTextBox.Template?.FindName("ControlIconRight", innerTextBox) is FrameworkElement rightIcon
                && rightIcon.Visibility == Visibility.Visible && rightIcon.ActualWidth > 0)
            {
                rightIconWidth = rightIcon.ActualWidth + rightIcon.Margin.Left + rightIcon.Margin.Right;
            }

            double hintRightOffset = SearchShortcutHint.Margin.Right;
            double desiredLeft = Math.Max(basePadding.Left, 30.0);
            double desiredRightClearance = Math.Ceiling(
                Math.Max(basePadding.Right, (hintRightOffset + hintWidth + 10.0) - rightIconWidth));

            if (Math.Abs(innerTextBox.Padding.Left - desiredLeft) > 0.5
                || Math.Abs(innerTextBox.Padding.Right - desiredRightClearance) > 0.5)
            {
                innerTextBox.Padding = new Thickness(
                    desiredLeft,
                    basePadding.Top,
                    desiredRightClearance,
                    basePadding.Bottom);
            }
        }
        else
        {
            double desiredLeft = Math.Max(basePadding.Left, 30.0);
            if (Math.Abs(innerTextBox.Padding.Left - desiredLeft) > 0.5
                || Math.Abs(innerTextBox.Padding.Right - basePadding.Right) > 0.5)
            {
                innerTextBox.Padding = new Thickness(
                    desiredLeft,
                    basePadding.Top,
                    basePadding.Right,
                    basePadding.Bottom);
            }
        }
    }

    private void OnAdaptiveNavItemLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is NavigationViewItem item)
            ApplyAdaptiveNavItemStretch(item);
    }

    internal static void ApplyAdaptiveNavItemStretch(NavigationViewItem item)
    {
        item.ApplyTemplate();
        if (item.Template?.FindName("ElementContentPresenter", item) is ContentPresenter presenter)
        {
            presenter.HorizontalAlignment = HorizontalAlignment.Stretch;
            return;
        }

        var queue = new Queue<DependencyObject>();
        queue.Enqueue(item);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is ContentPresenter cp && ReferenceEquals(cp.Content, item.Content))
            {
                cp.HorizontalAlignment = HorizontalAlignment.Stretch;
                return;
            }
            int count = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < count; i++)
                queue.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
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
            _ => ("Portico", string.Empty)
        };

        bool showStatusTools = _activeSection == "status" && _hosts.Count > 0;
        DisplayModePill.Visibility = showStatusTools ? Visibility.Visible : Visibility.Collapsed;
        BtnHeaderImport.Visibility = _activeSection == "status" ? Visibility.Visible : Visibility.Collapsed;
        BtnAddHost.Visibility = _activeSection == "status" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateDetailHeader(HostItem host)
    {
        _snapshots.TryGetValue(host.Id, out var snap);
        DetailOsBadgeHost.Content = OsBadgeFactory.Create(snap?.System?.OsName ?? host.Profile.OsHint, 18);
        TxtDetailHostName.Text = host.Name;

        string epAddr = snap?.ActiveEndpoint?.Address ?? host.Endpoints.FirstOrDefault()?.Address ?? "-";
        int epPort = snap?.ActiveEndpoint?.Port ?? host.Endpoints.FirstOrDefault()?.Port ?? 22;
        string authLbl = host.Auth?.Type switch
        {
            "vault_secret" => "密钥库托管",
            "external_key_file" => "本地私钥",
            _ => "自动匹配"
        };
        TxtDetailSub.Text = $"{host.Username}@{epAddr}:{epPort} · {authLbl}";

        DetailTagsPanel.Children.Clear();
        var tierBadge = HostTierBadgeFactory.Create(host.EffectiveTier, compact: true);
        tierBadge.Margin = new Thickness(0, 0, 6, 0);
        DetailTagsPanel.Children.Add(tierBadge);

        string grp = DisplayFormatters.HostDisplayGroup(host);
        if (!string.IsNullOrWhiteSpace(grp) && !grp.Equals("General", StringComparison.OrdinalIgnoreCase))
            DetailTagsPanel.Children.Add(BuildSubtleTag(grp, isMonoMuted: false));

        foreach (var tag in host.Tags.Where(t => !t.Equals("ssh-config", StringComparison.OrdinalIgnoreCase)).Take(3))
            DetailTagsPanel.Children.Add(BuildSubtleTag($"#{tag}", isMonoMuted: true));
    }

    private static FrameworkElement BuildSubtleTag(string text, bool isMonoMuted)
    {
        if (isMonoMuted)
        {
            var tb = new System.Windows.Controls.TextBlock
            {
                Text = text,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            tb.SetResourceReference(FrameworkElement.StyleProperty, "FluentTabularCaptionMutedStyle");
            return tb;
        }

        var label = new System.Windows.Controls.TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");

        var pill = new Border
        {
            Margin = new Thickness(0, 0, 6, 0),
            Child = label
        };
        pill.SetResourceReference(FrameworkElement.StyleProperty, "FluentSubtleTag");
        return pill;
    }

    private void SyncDetailServicesButtonVisual()
    {
        if (BtnDetailServices is null) return;
        bool onOverview = _inspectingHostId is not null && _hostDetailTab == "overview";
        BtnDetailServices.Visibility = onOverview ? Visibility.Visible : Visibility.Collapsed;

        double shellWidth = ActualWidth > 0 ? ActualWidth : Width;
        bool active = onOverview && _servicesSplitOpen && !(_dockedTerminalOpen && shellWidth >= 920);
        BtnDetailServices.Appearance = ControlAppearance.Secondary;
        BtnDetailServices.SetResourceReference(
            Control.BorderBrushProperty,
            "ControlElevationBorderBrush");
        BtnDetailServices.SetResourceReference(
            Control.BackgroundProperty,
            active ? "SubtleFillColorTertiaryBrush" : "ControlFillColorDefaultBrush");

        if (DotDetailServicesAlert is not null)
            DotDetailServicesAlert.Visibility = HostDetailView.HasServiceOrContainerAlert ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDetailToggleServicesClick(object sender, RoutedEventArgs e)
    {
        double shellWidth = ActualWidth > 0 ? ActualWidth : Width;
        if (_hostDetailTab != "overview")
        {
            _hostDetailTab = "overview";
            _servicesSplitOpen = true;
            _dockedTerminalOpen = false;
        }
        else if (_dockedTerminalOpen && shellWidth >= 920)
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
    private void OnApprovalPillClick(object sender, RoutedEventArgs e) => SelectSection("ai");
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

    private void OnDetailTabTunnelsChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressDetailTabEvent || !IsLoaded) return;
        _hostDetailTab = "tunnels";
        UpdateShellState();
        if (!_offlineDemoMode) _ = TunnelsView.RefreshAsync();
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
}
