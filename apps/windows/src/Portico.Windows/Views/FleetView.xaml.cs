using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class FleetView : UserControl
{
    private const double CardMinWidth = 320.0;
    private const double CardGap = 12.0;

    private enum FleetFilterKind { All, Group, Tag, Tier, Alert }

    private List<HostItem> _hosts = new();
    private Dictionary<string, HostSnapshot> _snapshots = new();
    private bool _listMode;
    private HostMenuCallbacks? _menuCallbacks;
    private string _searchQuery = "";
    private FleetFilterKind _activeFilterKind = FleetFilterKind.All;
    private string _activeFilterValue = "";
    private string _dismissedMergeSignature = "";
    private bool _tagsExpanded;

    public event Action<string>? HostSelected;
    public event Action<HostItem>? FilesRequested;
    public event Action<HostItem>? TerminalRequested;
    public event Action<HostItem>? AuthRequested;
    public event Action<HostItem, string[]>? FilesDroppedOnHost;
    public event Action? AddHostRequested;
    public event Action? ImportSshRequested;
    public event Action? ManageVaultRequested;
    public event Action<HostItem, HostItem>? MergeHostsRequested;
    public event Action? MergeAllCandidatesRequested;
    public event Action<string>? HostContainersRequested;
    public event Action<string>? HostEnrollKeyRequested;
    public event Action<string, string>? HostTierChangeRequested;

    public static bool IsAuthPending(HostSnapshot? snap)
    {
        if (snap is null || (snap.Reachable && string.IsNullOrWhiteSpace(snap.Error)))
            return false;
        if (FingerprintMismatchInfo.Parse(snap.Error) is not null)
            return false;
        if (snap.AuthGuidance is not null)
            return true;
        if (string.IsNullOrWhiteSpace(snap.Error))
            return false;
        return snap.Error.Contains("认证", StringComparison.OrdinalIgnoreCase)
               || snap.Error.Contains("凭证", StringComparison.OrdinalIgnoreCase)
               || snap.Error.Contains("permission denied", StringComparison.OrdinalIgnoreCase)
               || snap.Error.Contains("authentication", StringComparison.OrdinalIgnoreCase);
    }

    public void SetHostMenuCallbacks(HostMenuCallbacks callbacks)
    {
        _menuCallbacks = callbacks;
        if (_hosts.Count > 0) RenderHosts();
    }

    public FleetView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateGridColumns();
        Loaded += (_, _) => UpdateGridColumns();
        DetectLocalSshConfigForOnboarding();
    }

    public void SetLayoutMode(string mode)
    {
        _listMode = string.Equals(mode, "list", StringComparison.OrdinalIgnoreCase);
        RenderHosts();
    }

    public void UpdateData(List<HostItem> hosts, Dictionary<string, HostSnapshot> snapshots)
    {
        _hosts = hosts;
        _snapshots = snapshots;
        RenderHosts();
    }

    public void SetSearchQuery(string? query)
    {
        string normalized = (query ?? "").Trim();
        if (string.Equals(_searchQuery, normalized, StringComparison.Ordinal))
            return;
        _searchQuery = normalized;
        if (_hosts.Count > 0)
            RenderHosts();
    }

    private void UpdateGridColumns()
    {
        if (ActualWidth <= 0)
            return;

        // Dynamically calculate N columns (min card width 320px) and stretch 100% across viewport
        // so the rightmost card edge aligns pixel-exact with the header "导入 SSH Config" button.
        double available = Math.Max(CardMinWidth, ActualWidth - 38.0);
        int cols = Math.Max(1, (int)Math.Floor((available + CardGap) / (CardMinWidth + CardGap)));
        CardsGrid.Columns = cols;
        CardsGrid.MaxWidth = double.PositiveInfinity;
        CardsGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    private void DetectLocalSshConfigForOnboarding()
    {
        try
        {
            string path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
            if (File.Exists(path))
            {
                int hostCount = File.ReadLines(path)
                    .Count(l => l.TrimStart().StartsWith("Host ", StringComparison.OrdinalIgnoreCase) && !l.Contains('*'));
                TxtOnboardingSshTitle.Text = hostCount > 0
                    ? $"已自动识别本机 ~/.ssh/config（约 {hostCount} 台主机）"
                    : "已检测到本机 ~/.ssh/config";
            }
        }
        catch { }
    }

    private void RenderHosts()
    {
        CardsGrid.Children.Clear();
        ListPanel.Children.Clear();

        if (_hosts.Count == 0)
        {
            EmptyOnboardingPanel.Visibility = Visibility.Visible;
            PopulatedPanel.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyOnboardingPanel.Visibility = Visibility.Collapsed;
        PopulatedPanel.Visibility = Visibility.Visible;
        RenderFilterBar();
        RenderMergeSuggestions();

        var ordered = _hosts
            .Where(h => MatchesActiveFilters(h, _snapshots.TryGetValue(h.Id, out var s) ? s : null))
            .OrderByDescending(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable)
            .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool isEmptyFiltered = ordered.Count == 0;
        FilterEmptyCard.Visibility = isEmptyFiltered ? Visibility.Visible : Visibility.Collapsed;
        if (isEmptyFiltered)
        {
            TxtFilterEmpty.Text = string.IsNullOrWhiteSpace(_searchQuery)
                ? "没有符合当前筛选条件的主机"
                : $"未找到匹配「{_searchQuery}」的主机";
            CardsGrid.Visibility = Visibility.Collapsed;
            ListCard.Visibility = Visibility.Collapsed;
            return;
        }

        CardsGrid.Visibility = _listMode ? Visibility.Collapsed : Visibility.Visible;
        ListCard.Visibility = _listMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateGridColumns();

        for (int i = 0; i < ordered.Count; i++)
        {
            var host = ordered[i];
            _snapshots.TryGetValue(host.Id, out var snap);
            if (_listMode)
            {
                if (i > 0)
                {
                    var sep = new Border { Height = 1 };
                    sep.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
                    ListPanel.Children.Add(sep);
                }
                ListPanel.Children.Add(BuildCompactRow(host, snap));
            }
            else
            {
                CardsGrid.Children.Add(BuildHostCard(host, snap));
            }
        }
    }

    private bool IsHostAlertState(HostSnapshot? snap) =>
        snap is not null && (!snap.Reachable || !string.IsNullOrWhiteSpace(snap.Error) || IsAuthPending(snap));

    private bool MatchesActiveFilters(HostItem host, HostSnapshot? snap)
    {
        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            bool textHit = DisplayFormatters.HostMatchesQuery(host, _searchQuery)
                || HostTierHelper.ShortBadge(host.EffectiveTier).Contains(_searchQuery, StringComparison.OrdinalIgnoreCase)
                || HostTierHelper.DisplayName(host.EffectiveTier).Contains(_searchQuery, StringComparison.OrdinalIgnoreCase)
                || (host.EffectiveTransportMode.IsBastionShell && "堡垒机 bastion".Contains(_searchQuery, StringComparison.OrdinalIgnoreCase));
            if (!textHit)
                return false;
        }

        return _activeFilterKind switch
        {
            FleetFilterKind.Group => string.Equals(DisplayFormatters.HostDisplayGroup(host), _activeFilterValue, StringComparison.OrdinalIgnoreCase),
            FleetFilterKind.Tag => host.Tags.Any(t => string.Equals((t ?? "").Trim(), _activeFilterValue, StringComparison.OrdinalIgnoreCase)),
            FleetFilterKind.Tier => string.Equals(host.EffectiveTier, _activeFilterValue, StringComparison.OrdinalIgnoreCase),
            FleetFilterKind.Alert => IsHostAlertState(snap),
            _ => true
        };
    }

    private void RenderFilterBar()
    {
        FilterChipsPanel.Children.Clear();
        var distinctGroups = _hosts.Select(DisplayFormatters.HostDisplayGroup).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList();
        var distinctTags = _hosts.SelectMany(h => h.Tags).Select(t => (t ?? "").Trim()).Where(t => !string.IsNullOrEmpty(t)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        var activeNonDevTiers = _hosts.Select(h => h.EffectiveTier).Where(t => !string.Equals(t, HostTierHelper.Dev, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => Array.IndexOf(HostTierHelper.AllTiers, t)).ToList();
        int alertCount = _hosts.Count(h => _snapshots.TryGetValue(h.Id, out var s) && IsHostAlertState(s));

        if ((_activeFilterKind == FleetFilterKind.Group && !distinctGroups.Contains(_activeFilterValue, StringComparer.OrdinalIgnoreCase))
            || (_activeFilterKind == FleetFilterKind.Tag && !distinctTags.Contains(_activeFilterValue, StringComparer.OrdinalIgnoreCase))
            || (_activeFilterKind == FleetFilterKind.Tier && !activeNonDevTiers.Contains(_activeFilterValue, StringComparer.OrdinalIgnoreCase)))
        {
            (_activeFilterKind, _activeFilterValue) = (FleetFilterKind.All, "");
        }

        bool hasQuery = !string.IsNullOrWhiteSpace(_searchQuery);
        bool hasChipFilter = _activeFilterKind != FleetFilterKind.All;
        if (!(distinctGroups.Count > 1 || distinctTags.Count > 0 || activeNonDevTiers.Count > 0 || hasQuery || hasChipFilter))
        {
            FilterBarContainer.Visibility = Visibility.Collapsed;
            return;
        }

        FilterBarContainer.Visibility = Visibility.Visible;
        BtnClearFilter.Visibility = (hasQuery || hasChipFilter) ? Visibility.Visible : Visibility.Collapsed;

        FilterChipsPanel.Children.Add(BuildFilterChip($"全部 ({_hosts.Count})", FleetFilterKind.All, ""));
        if (distinctGroups.Count > 1)
            foreach (string grp in distinctGroups)
                FilterChipsPanel.Children.Add(BuildFilterChip(grp, FleetFilterKind.Group, grp));
        foreach (string tier in activeNonDevTiers)
            FilterChipsPanel.Children.Add(BuildFilterChip(HostTierHelper.ShortBadge(tier), FleetFilterKind.Tier, tier,
                tooltip: $"{HostTierHelper.DisplayName(tier)} · {HostTierHelper.PresetSubtitle(tier)}"));
        if (alertCount > 0 || _activeFilterKind == FleetFilterKind.Alert)
            FilterChipsPanel.Children.Add(BuildFilterChip(alertCount > 0 ? $"异常/待认证 ({alertCount})" : "异常/待认证",
                FleetFilterKind.Alert, "alert", dotBrushKey: alertCount > 0 ? "ActionAmberBrush" : null));

        if (distinctTags.Count > 0)
        {
            bool showAllTags = _tagsExpanded || distinctTags.Count <= 3;
            if (showAllTags)
            {
                foreach (string tag in distinctTags)
                    FilterChipsPanel.Children.Add(BuildFilterChip($"#{tag}", FleetFilterKind.Tag, tag));
                if (distinctTags.Count > 3)
                    FilterChipsPanel.Children.Add(BuildTagToggleChip("收起标签"));
            }
            else
            {
                if (_activeFilterKind == FleetFilterKind.Tag && !string.IsNullOrWhiteSpace(_activeFilterValue))
                    FilterChipsPanel.Children.Add(BuildFilterChip($"#{_activeFilterValue}", FleetFilterKind.Tag, _activeFilterValue));
                FilterChipsPanel.Children.Add(BuildTagToggleChip($"标签 ({distinctTags.Count}) ▾"));
            }
        }
    }

    private Border BuildTagToggleChip(string label)
    {
        var chip = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 4), BorderThickness = new Thickness(1), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center };
        chip.SetResourceReference(Border.BackgroundProperty, "CardSurfaceBgBrush");
        chip.SetResourceReference(Border.BorderBrushProperty, "CardOutlineBrush");
        var tb = new System.Windows.Controls.TextBlock { Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        chip.Child = tb;
        chip.MouseEnter += (_, _) => { chip.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush"); tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush"); };
        chip.MouseLeave += (_, _) => { chip.SetResourceReference(Border.BackgroundProperty, "CardSurfaceBgBrush"); tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush"); };
        chip.MouseLeftButtonDown += (_, ev) => { ev.Handled = true; _tagsExpanded = !_tagsExpanded; RenderFilterBar(); };
        return chip;
    }

    private Border BuildFilterChip(string label, FleetFilterKind kind, string value, string? dotBrushKey = null, string? tooltip = null)
    {
        bool selected = _activeFilterKind == kind && (kind is FleetFilterKind.All or FleetFilterKind.Alert || string.Equals(_activeFilterValue, value, StringComparison.OrdinalIgnoreCase));
        var chip = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 4), BorderThickness = new Thickness(1), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, ToolTip = tooltip };
        chip.SetResourceReference(Border.BackgroundProperty, selected ? "NavSelectedBgBrush" : "CardSurfaceBgBrush");
        chip.SetResourceReference(Border.BorderBrushProperty, selected ? "CardOutlineHoverBrush" : "CardOutlineBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(dotBrushKey))
        {
            var dot = new Ellipse { Width = 5, Height = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) };
            dot.SetResourceReference(Shape.FillProperty, dotBrushKey);
            row.Children.Add(dot);
        }

        var tb = new System.Windows.Controls.TextBlock { Text = label, FontSize = 11.5, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, selected ? "TextPrimaryBrush" : "TextSecondaryBrush");
        row.Children.Add(tb);
        chip.Child = row;

        if (!selected)
        {
            chip.MouseEnter += (_, _) => { chip.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush"); tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush"); };
            chip.MouseLeave += (_, _) => { chip.SetResourceReference(Border.BackgroundProperty, "CardSurfaceBgBrush"); tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush"); };
        }
        chip.MouseLeftButtonDown += (_, ev) =>
        {
            ev.Handled = true;
            (_activeFilterKind, _activeFilterValue) = (selected && kind != FleetFilterKind.All) ? (FleetFilterKind.All, "") : (kind, value);
            RenderHosts();
        };
        return chip;
    }

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        _searchQuery = "";
        (_activeFilterKind, _activeFilterValue) = (FleetFilterKind.All, "");
        RenderHosts();
    }

    private void RenderMergeSuggestions()
    {
        MergeSuggestionsPanel.Children.Clear();
        var suggestions = Services.HostMergeHelper.DetectMergeSuggestions(_hosts);
        if (suggestions.Count == 0) { MergeSuggestionsPanel.Visibility = Visibility.Collapsed; return; }

        string signature = string.Join("|", suggestions.Select(s => $"{s.Primary.Id}:{s.Secondary.Id}"));
        if (string.Equals(signature, _dismissedMergeSignature, StringComparison.Ordinal)) { MergeSuggestionsPanel.Visibility = Visibility.Collapsed; return; }

        MergeSuggestionsPanel.Visibility = Visibility.Visible;
        var banner = new Card { Style = (Style)FindResource("HostMonitorCard"), Cursor = Cursors.Arrow, Padding = new Thickness(14, 10, 12, 10) };
        var stack = new StackPanel();
        var headerDock = new DockPanel();
        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var btnMergeAll = new Wpf.Ui.Controls.Button { Content = suggestions.Count > 1 ? $"一键合并全部 ({suggestions.Count})" : "一键合并全部", Appearance = ControlAppearance.Primary, Padding = new Thickness(10, 4, 10, 4), FontSize = 11.5, Margin = new Thickness(10, 0, 4, 0) };
        btnMergeAll.Click += (_, _) =>
        {
            if (MergeAllCandidatesRequested is not null) MergeAllCandidatesRequested.Invoke();
            else if (suggestions.Count > 0) MergeHostsRequested?.Invoke(suggestions[0].Primary, suggestions[0].Secondary);
        };
        rightControls.Children.Add(btnMergeAll);

        var btnDismiss = new Wpf.Ui.Controls.Button { Appearance = ControlAppearance.Transparent, BorderThickness = new Thickness(0), Width = 26, Height = 26, Padding = new Thickness(0), Icon = new SymbolIcon(SymbolRegular.Dismiss16) { FontSize = 13 }, ToolTip = "忽略当前合并建议" };
        btnDismiss.SetResourceReference(Control.ForegroundProperty, "TextTertiaryBrush");
        btnDismiss.Click += (_, _) => { _dismissedMergeSignature = signature; RenderMergeSuggestions(); };
        rightControls.Children.Add(btnDismiss);

        DockPanel.SetDock(rightControls, Dock.Right);
        headerDock.Children.Add(rightControls);

        var titleText = new System.Windows.Controls.TextBlock { Text = $"发现 {suggestions.Count} 组同机多入口，合并后可自动按延迟选路", FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        Typography.SetNumeralAlignment(titleText, FontNumeralAlignment.Tabular);
        titleText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        headerDock.Children.Add(titleText);
        stack.Children.Add(headerDock);

        foreach (var s in suggestions.Take(4))
        {
            var sep = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8) };
            sep.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
            stack.Children.Add(sep);

            var itemDock = new DockPanel();
            var btn = new Wpf.Ui.Controls.Button { Content = "一键合并入口", Appearance = ControlAppearance.Secondary, Padding = new Thickness(9, 3, 9, 3), FontSize = 11.5, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var (primary, secondary) = (s.Primary, s.Secondary);
            btn.Click += (_, _) => MergeHostsRequested?.Invoke(primary, secondary);
            DockPanel.SetDock(btn, Dock.Right);
            itemDock.Children.Add(btn);

            var msg = new System.Windows.Controls.TextBlock { Text = $"{s.Reason} — 将「{secondary.Name}」的入口合并至「{primary.Name}」", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            msg.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            itemDock.Children.Add(msg);
            stack.Children.Add(itemDock);
        }

        banner.Content = stack;
        MergeSuggestionsPanel.Children.Add(banner);
    }

    private ContextMenu? BuildHostContextMenu(HostItem host) =>
        _menuCallbacks is null ? null : HostContextMenuFactory.Build(
            this, host, _menuCallbacks,
            onEnrollKey: HostEnrollKeyRequested is not null ? id => HostEnrollKeyRequested?.Invoke(id) : null,
            onChangeTier: HostTierChangeRequested is not null ? (id, tier) => HostTierChangeRequested?.Invoke(id, tier) : null);

    private Card BuildHostCard(HostItem host, HostSnapshot? snap)
    {
        bool connected = snap is { Reachable: true } && string.IsNullOrWhiteSpace(snap.Error);
        bool failed = snap is not null && (!snap.Reachable || !string.IsNullOrWhiteSpace(snap.Error));
        bool isFpConflict = failed && FingerprintMismatchInfo.Parse(snap?.Error) is not null;
        bool needsAuth = IsAuthPending(snap);

        // Unified pure-white card (Light) / crisp dark card (Dark) — NO gray footer tray
        var card = new Card
        {
            Style = (Style)FindResource("HostMonitorCard"),
            Margin = new Thickness(0, 0, CardGap, CardGap),
            AllowDrop = true,
            ToolTip = $"点击查看 {host.Name} 详情与系统服务 · 拖入本地文件可直传"
        };
        if (_menuCallbacks is not null)
            card.ContextMenu = BuildHostContextMenu(host);

        var cardSurfaceGrid = new Grid();
        var root = new StackPanel { Margin = new Thickness(16, 14, 16, 12) };
        var dropOverlay = BuildCardDropOverlay(host.Name);
        AttachCardFileDrop(card, host, dropOverlay);

        // Top Row: Brand OS Icon + Name + Restrained Pill | Subtle Files & Terminal Buttons
        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };

        var rightActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        var btnFiles = BuildSubtleIconButton(SymbolRegular.Folder20,
            connected ? $"浏览 {host.Name} 远程文件" : "主机未连接或待认证，暂不可浏览远程文件");
        btnFiles.Margin = new Thickness(0, 0, 2, 0);
        if (!connected)
        {
            btnFiles.IsEnabled = false;
            btnFiles.Opacity = 0.35;
        }
        else
        {
            btnFiles.Click += (_, ev) => { ev.Handled = true; FilesRequested?.Invoke(host); };
        }
        rightActions.Children.Add(btnFiles);

        var btnTerm = BuildSubtleIconButton(SymbolRegular.WindowConsole20, $"在内嵌终端连接 {host.Name}");
        btnTerm.Click += (_, ev) => { ev.Handled = true; TerminalRequested?.Invoke(host); };
        rightActions.Children.Add(btnTerm);

        DockPanel.SetDock(rightActions, Dock.Right);
        topDock.Children.Add(rightActions);

        var leftHeader = new StackPanel();
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(OsBadgeFactory.Create(snap?.System?.OsName ?? host.Profile.OsHint, 16));

        var nameText = new System.Windows.Controls.TextBlock
        {
            Text = host.Name,
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        titleRow.Children.Add(nameText);

        if (!string.Equals(host.EffectiveTier, HostTierHelper.Dev, StringComparison.OrdinalIgnoreCase))
        {
            var tierBadge = HostTierBadgeFactory.Create(host.EffectiveTier, compact: true);
            tierBadge.Margin = new Thickness(6, 0, 0, 0);
            titleRow.Children.Add(tierBadge);
        }
        if (host.EffectiveTransportMode.IsBastionShell)
        {
            var bastionPill = BuildTintedPill("堡垒机", "HandoverSoftBrush", "HandoverBrush");
            bastionPill.ToolTip = "堡垒机交互式通道 (Bastion Shell)";
            titleRow.Children.Add(bastionPill);
        }

        if (connected && snap?.ActiveEndpoint is not null)
        {
            titleRow.Children.Add(BuildLatencyPill(snap.ActiveEndpoint));
        }
        else if (failed)
        {
            string alertText = isFpConflict ? "指纹冲突" : (needsAuth ? "需要认证" : "连接失败");
            var pill = BuildTintedPill(alertText,
                bgKey: (!isFpConflict && !needsAuth) ? "BadgeDangerBgBrush" : "BadgeWarnBgBrush",
                fgKey: (!isFpConflict && !needsAuth) ? "BadgeDangerFgBrush" : "BadgeWarnFgBrush");
            pill.ToolTip = snap?.AuthGuidance?.Summary ?? snap?.Error;
            titleRow.Children.Add(pill);
        }
        else if (snap is null)
        {
            titleRow.Children.Add(BuildTintedPill("待探测", "LatencyPillBgBrush", "TextSecondaryBrush"));
        }

        leftHeader.Children.Add(titleRow);

        // Secondary subtitle: avoid repeating raw IP when host has no alias (host.Name == endpoint IP)
        string addrLine = BuildHostSubtitle(host, snap, connected);
        var subText = new System.Windows.Controls.TextBlock
        {
            Text = addrLine,
            FontSize = 12,
            Margin = new Thickness(0, 3, 6, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = addrLine
        };
        Typography.SetNumeralAlignment(subText, FontNumeralAlignment.Tabular);
        subText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        leftHeader.Children.Add(subText);

        topDock.Children.Add(leftHeader);
        root.Children.Add(topDock);

        // 4-Column Telemetry Matrix: 2 Modern Rings (centered) + 2x2 Left-Aligned Metrics
        var telemetryGrid = new Grid();
        telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
        telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
        telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
        telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });

        var firstGpu = snap?.Gpus.FirstOrDefault();
        double? cpuRatio = snap?.CpuPercent is not null ? snap.CpuPercent.Value / 100.0 : null;
        double? gpuRatio = firstGpu?.UtilizationPercent is not null ? firstGpu.UtilizationPercent.Value / 100.0 : null;
        double? ramRatio = snap?.Memory is { TotalBytes: > 0 } m ? (double)m.UsedBytes / m.TotalBytes : null;
        double? vramRatio = firstGpu is { MemoryUsedMb: not null, MemoryTotalMb: > 0 }
            ? (double)firstGpu.MemoryUsedMb.Value / firstGpu.MemoryTotalMb.Value
            : null;

        var col0 = BuildRingColumn(cpuRatio, gpuRatio, gpuRatio.HasValue ? "CPU/GPU" : "负载", BuildComputeTooltip(snap, firstGpu));
        Grid.SetColumn(col0, 0);
        telemetryGrid.Children.Add(col0);

        var col1 = BuildRingColumn(ramRatio, vramRatio, vramRatio.HasValue ? "内存/显存" : "内存", BuildMemoryTooltip(snap, firstGpu));
        Grid.SetColumn(col1, 1);
        telemetryGrid.Children.Add(col1);

        var col2 = BuildDiskStackedColumn(snap);
        Grid.SetColumn(col2, 2);
        telemetryGrid.Children.Add(col2);

        var col3 = BuildContainerAndUptimeStackedColumn(host, snap);
        Grid.SetColumn(col3, 3);
        telemetryGrid.Children.Add(col3);

        root.Children.Add(telemetryGrid);

        // Pure-white integrated bottom row separated ONLY by a 1px ultra-light hairline
        var divider = new Border { Height = 1, Margin = new Thickness(0, 12, 0, 10) };
        divider.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
        root.Children.Add(divider);
        root.Children.Add(BuildIntegratedFooterRow(host, snap, connected, failed, isFpConflict, needsAuth));

        cardSurfaceGrid.Children.Add(root);
        cardSurfaceGrid.Children.Add(dropOverlay);
        card.Content = cardSurfaceGrid;
        card.MouseLeftButtonDown += (_, _) =>
        {
            card.Opacity = 0.94;
            HostSelected?.Invoke(host.Id);
        };
        card.MouseLeftButtonUp += (_, _) => card.Opacity = 1.0;
        card.MouseLeave += (_, _) => card.Opacity = 1.0;
        return card;
    }

    private static string BuildHostSubtitle(HostItem host, HostSnapshot? snap, bool connected)
    {
        var primaryEp = host.Endpoints.OrderBy(e => e.Priority).FirstOrDefault();
        string epAddr = (connected ? snap?.ActiveEndpoint?.Address : null) ?? primaryEp?.Address ?? "";
        int epPort = (connected ? snap?.ActiveEndpoint?.Port : null) ?? primaryEp?.Port ?? 22;

        bool nameMatchesIp = !string.IsNullOrWhiteSpace(epAddr) &&
                             string.Equals(host.Name.Trim(), epAddr.Trim(), StringComparison.OrdinalIgnoreCase);

        string addrLine = nameMatchesIp
            ? $"{host.Username} · 端口 {epPort}"
            : $"{host.Username}@{epAddr}{(epPort == 22 ? "" : $":{epPort}")}";

        if (!string.IsNullOrWhiteSpace(host.ProxyJump))
            addrLine += $" · 跳板 {host.ProxyJump}";
        if (!string.IsNullOrWhiteSpace(host.Profile.Hardware))
            addrLine += $" · {host.Profile.Hardware.Split('·')[0].Trim()}";

        return addrLine;
    }

    private FrameworkElement BuildIntegratedFooterRow(
        HostItem host,
        HostSnapshot? snap,
        bool connected,
        bool failed,
        bool isFpConflict,
        bool needsAuth)
    {
        if (connected && snap?.Network is not null)
        {
            var net = snap.Network;
            var netGrid = new Grid();
            netGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            netGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var speedText = new System.Windows.Controls.TextBlock
            {
                Text = $"↓ {FormatCompactSpeed(net.RxBytesPerSec)}   ↑ {FormatCompactSpeed(net.TxBytesPerSec)}",
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = $"实时下行 {DisplayFormatters.FormatNetworkSpeed(net.RxBytesPerSec)} · 实时上行 {DisplayFormatters.FormatNetworkSpeed(net.TxBytesPerSec)}"
            };
            Typography.SetNumeralAlignment(speedText, FontNumeralAlignment.Tabular);
            speedText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextBodyBrush");
            Grid.SetColumn(speedText, 0);
            netGrid.Children.Add(speedText);

            var totalText = new System.Windows.Controls.TextBlock
            {
                Text = $"累计 ↓{DisplayFormatters.FormatBytes(net.RxBytesTotal)}  ↑{DisplayFormatters.FormatBytes(net.TxBytesTotal)}",
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = $"累计流量：↓{DisplayFormatters.FormatBytes(net.RxBytesTotal)}  ↑{DisplayFormatters.FormatBytes(net.TxBytesTotal)}"
            };
            Typography.SetNumeralAlignment(totalText, FontNumeralAlignment.Tabular);
            totalText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
            Grid.SetColumn(totalText, 1);
            netGrid.Children.Add(totalText);

            return netGrid;
        }

        string prompt = needsAuth
            ? "需要身份验证 · 点击认证 →"
            : isFpConflict
                ? "SSH 指纹已变更 · 点击核验 →"
                : failed
                    ? "无法连接 · 点击查看诊断 →"
                    : "等待首次探测 · 点击查看详情 →";

        var promptText = new System.Windows.Controls.TextBlock
        {
            Text = prompt,
            FontSize = 12,
            FontWeight = (needsAuth || isFpConflict) ? FontWeights.Medium : FontWeights.Normal,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand
        };
        promptText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            (needsAuth || isFpConflict) ? "ActionAmberBrush" : "TextTertiaryBrush");

        if (needsAuth)
        {
            promptText.MouseLeftButtonDown += (_, ev) =>
            {
                ev.Handled = true;
                AuthRequested?.Invoke(host);
            };
        }

        return promptText;
    }

    /// <summary>
    /// Restrained latency pill: neutral #F1F5F9 + 5px emerald dot + #475569 text under 80ms;
    /// shifts dot and text to amber at >=80ms and crimson at >=300ms.
    /// </summary>
    private static Border BuildLatencyPill(EndpointHit ep)
    {
        string routePrefix = ep.Label.Equals("default", StringComparison.OrdinalIgnoreCase)
            ? ""
            : $"{ep.Label} ";

        string bgKey = ep.RttMs >= 300 ? "BadgeDangerBgBrush" : ep.RttMs >= 80 ? "BadgeWarnBgBrush" : "LatencyPillBgBrush";
        string dotKey = ep.RttMs >= 300 ? "RingDangerBrush" : ep.RttMs >= 80 ? "RingWarnBrush" : "StatusOnlineBrush";
        string fgKey = ep.RttMs >= 300 ? "BadgeDangerFgBrush" : ep.RttMs >= 80 ? "BadgeWarnFgBrush" : "LatencyPillFgBrush";

        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(6, 0, 0, 0),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"当前路由：{ep.Label} ({ep.Address}:{ep.Port}) · RTT {ep.RttMs}ms"
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse
        {
            Width = 5,
            Height = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4.5, 0)
        };
        dot.SetResourceReference(Shape.FillProperty, dotKey);
        row.Children.Add(dot);

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = $"{routePrefix}{ep.RttMs}ms",
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(lbl, FontNumeralAlignment.Tabular);
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        row.Children.Add(lbl);

        pill.Child = row;
        return pill;
    }

    private static Border BuildTintedPill(string text, string bgKey, string fgKey)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(6, 0, 0, 0),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(lbl, FontNumeralAlignment.Tabular);
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        pill.Child = lbl;
        return pill;
    }

    private StackPanel BuildRingColumn(double? primary, double? secondary, string caption, string tooltip)
    {
        var sp = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tooltip
        };
        sp.Children.Add(new MetricRingControl
        {
            PrimaryProgress = primary,
            SecondaryProgress = secondary,
            RingSize = 50,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = caption,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 5, 0, 0)
        };
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        sp.Children.Add(lbl);
        return sp;
    }

    private StackPanel BuildDiskStackedColumn(HostSnapshot? snap)
    {
        var disks = (snap?.Disks ?? []).Where(d => !d.Mount.StartsWith("/boot/efi", StringComparison.OrdinalIgnoreCase)).ToList();
        ulong total = disks.Aggregate(0UL, (acc, d) => acc + d.TotalBytes);
        ulong used = disks.Aggregate(0UL, (acc, d) => acc + d.UsedBytes);
        ulong free = total > used ? total - used : 0UL;
        bool highDisk = disks.Any(d => d.Percent >= 90);
        var (uVal, uUnit) = total > 0 ? SplitBytes(used) : ("—", "");
        var (fVal, fUnit) = total > 0 ? SplitBytes(free) : ("—", "");
        string usedLbl = disks.Count > 1 ? $"已用盘({disks.Count})" : "已用盘";

        var col = BuildLeftAlignedStackedMetric(
            uVal, uUnit, usedLbl,
            fVal, fUnit, "可用盘",
            topBrushKey: total == 0 ? "RingEmptyDashBrush" : (highDisk ? "BadgeWarnFgBrush" : "TextPrimaryBrush"),
            botBrushKey: total == 0 ? "RingEmptyDashBrush" : "TextPrimaryBrush");

        if (disks.Count > 0)
        {
            var lines = new List<string> { $"总容量：{DisplayFormatters.FormatBytes(total)}（已用 {DisplayFormatters.FormatBytes(used)} / 可用 {DisplayFormatters.FormatBytes(free)}）" };
            lines.AddRange(disks.Take(4).Select(d => $"{d.Mount}: {DisplayFormatters.FormatBytes(d.UsedBytes)} / {DisplayFormatters.FormatBytes(d.TotalBytes)} ({d.Percent:F0}%)"));
            col.ToolTip = string.Join("\n", lines);
        }

        return col;
    }

    private StackPanel BuildContainerAndUptimeStackedColumn(HostItem host, HostSnapshot? snap)
    {
        int total = snap?.Containers.Count ?? 0;
        int running = snap?.Containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase)) ?? 0;
        int exitedCount = total - running;
        var (upVal, upUnit) = SplitCompactUptime(snap?.System?.UptimeSecs);
        bool hasUptime = upVal != "—";

        var gpu = snap?.Gpus.FirstOrDefault();
        if (gpu?.TemperatureC is not null && total == 0)
        {
            return BuildLeftAlignedStackedMetric(
                $"{gpu.TemperatureC:F0}", "°C", "GPU 温度",
                upVal, upUnit, "运行时长",
                topBrushKey: gpu.TemperatureC >= 80 ? "BadgeWarnFgBrush" : "TextPrimaryBrush",
                botBrushKey: hasUptime ? "TextPrimaryBrush" : "RingEmptyDashBrush");
        }

        string containerVal = total > 0 ? $"{running}/{total}" : "—";
        string containerBrush = total == 0
            ? "RingEmptyDashBrush"
            : (exitedCount > 0 ? "ActionAmberBrush" : "TextPrimaryBrush");

        if (exitedCount > 0)
        {
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            var topBlock = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand, ToolTip = "点击查看异常容器" };
            var valBlock = new System.Windows.Controls.TextBlock { Text = containerVal, FontSize = 15, FontWeight = FontWeights.SemiBold, FontFamily = (FontFamily)FindResource("DisplayFont"), VerticalAlignment = VerticalAlignment.Bottom };
            Typography.SetNumeralAlignment(valBlock, FontNumeralAlignment.Tabular);
            valBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, containerBrush);
            topBlock.Children.Add(valBlock);

            var exitedPill = BuildClickableExitedContainerPill(host.Id, exitedCount, running == 0);
            exitedPill.Margin = new Thickness(0, 2, 0, 0);
            exitedPill.HorizontalAlignment = HorizontalAlignment.Left;
            topBlock.Children.Add(exitedPill);
            topBlock.MouseLeftButtonDown += (_, ev) => { ev.Handled = true; HostContainersRequested?.Invoke(host.Id); };
            sp.Children.Add(topBlock);

            var bot = BuildMetricLine(upVal, upUnit, "运行时长", hasUptime ? "TextPrimaryBrush" : "RingEmptyDashBrush");
            bot.Margin = new Thickness(0, 6, 0, 0);
            sp.Children.Add(bot);
            return sp;
        }

        return BuildLeftAlignedStackedMetric(containerVal, "", "容器", upVal, upUnit, "运行时长",
            topBrushKey: containerBrush, botBrushKey: hasUptime ? "TextPrimaryBrush" : "RingEmptyDashBrush");
    }

    private Border BuildClickableExitedContainerPill(string hostId, int exitedCount, bool allStopped)
    {
        var pill = BuildTintedPill($"{exitedCount} 容器退出", allStopped ? "BadgeDangerBgBrush" : "BadgeWarnBgBrush", allStopped ? "BadgeDangerFgBrush" : "BadgeWarnFgBrush");
        pill.Padding = new Thickness(5, 1, 5, 1);
        pill.Cursor = Cursors.Hand;
        pill.ToolTip = "点击查看异常容器";
        pill.MouseLeftButtonDown += (_, ev) => { ev.Handled = true; HostContainersRequested?.Invoke(hostId); };
        return pill;
    }

    private StackPanel BuildLeftAlignedStackedMetric(
        string topVal, string topUnit, string topLbl,
        string botVal, string botUnit, string botLbl,
        string topBrushKey, string botBrushKey)
    {
        var sp = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        sp.Children.Add(BuildMetricLine(topVal, topUnit, topLbl, topBrushKey));
        var bot = BuildMetricLine(botVal, botUnit, botLbl, botBrushKey);
        bot.Margin = new Thickness(0, 7, 0, 0);
        sp.Children.Add(bot);
        return sp;
    }

    /// <summary>
    /// Refined value/unit typography: 15px Display SemiBold value + smaller 12px Regular #64748B unit with tiny kerning gap.
    /// </summary>
    private StackPanel BuildMetricLine(string val, string unit, string label, string valBrushKey)
    {
        var block = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };

        var valBlock = new System.Windows.Controls.TextBlock
        {
            Text = val,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        Typography.SetNumeralAlignment(valBlock, FontNumeralAlignment.Tabular);
        valBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, valBrushKey);
        row.Children.Add(valBlock);

        if (!string.IsNullOrEmpty(unit))
        {
            var unitBlock = new System.Windows.Controls.TextBlock
            {
                Text = unit,
                FontSize = 12,
                FontWeight = FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(2, 0, 0, 1)
            };
            unitBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            row.Children.Add(unitBlock);
        }

        block.Children.Add(row);

        var lblBlock = new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 1, 0, 0)
        };
        lblBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        block.Children.Add(lblBlock);
        return block;
    }

    private Border BuildCompactRow(HostItem host, HostSnapshot? snap)
    {
        bool connected = snap is { Reachable: true } && string.IsNullOrWhiteSpace(snap.Error);
        bool needsAuth = IsAuthPending(snap);
        bool isFp = snap is not null && !connected && FingerprintMismatchInfo.Parse(snap.Error) is not null;

        var row = new Border
        {
            Padding = new Thickness(16, 11, 16, 11),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Cursor = Cursors.Hand,
            AllowDrop = true
        };
        if (_menuCallbacks is not null)
            row.ContextMenu = BuildHostContextMenu(host);
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        AttachRowFileDrop(row, host);

        var dock = new DockPanel();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (needsAuth)
        {
            var btnAuth = new Wpf.Ui.Controls.Button
            {
                Content = "去认证",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 4, 0)
            };
            btnAuth.Click += (_, ev) => { ev.Handled = true; AuthRequested?.Invoke(host); };
            actions.Children.Add(btnAuth);
        }
        var btnFiles = BuildSubtleIconButton(SymbolRegular.Folder20,
            connected ? $"浏览 {host.Name} 远程文件" : "主机未连接或待认证，暂不可浏览远程文件");
        btnFiles.Margin = new Thickness(0, 0, 2, 0);
        if (!connected)
        {
            btnFiles.IsEnabled = false;
            btnFiles.Opacity = 0.35;
        }
        else
        {
            btnFiles.Click += (_, ev) => { ev.Handled = true; FilesRequested?.Invoke(host); };
        }
        actions.Children.Add(btnFiles);

        var btnTerm = BuildSubtleIconButton(SymbolRegular.WindowConsole20, $"连接 {host.Name}");
        btnTerm.Click += (_, ev) => { ev.Handled = true; TerminalRequested?.Invoke(host); };
        actions.Children.Add(btnTerm);

        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var metrics = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        if (connected && snap is not null)
        {
            if (snap.CpuPercent is not null)
                metrics.Children.Add(InlineMetric($"CPU {snap.CpuPercent:F0}%", UsageBrushKey(snap.CpuPercent.Value / 100.0)));
            if (snap.Memory is not null)
                metrics.Children.Add(InlineMetric($"内存 {snap.Memory.Percent:F0}%", UsageBrushKey(snap.Memory.Percent / 100.0)));

            var disks = snap.Disks.Where(d => !d.Mount.StartsWith("/boot/efi", StringComparison.OrdinalIgnoreCase)).ToList();
            ulong diskTotal = disks.Aggregate(0UL, (acc, d) => acc + d.TotalBytes);
            if (diskTotal > 0)
            {
                ulong diskUsed = disks.Aggregate(0UL, (acc, d) => acc + d.UsedBytes);
                double diskRatio = (double)diskUsed / diskTotal;
                var diskTb = InlineMetric($"磁盘 {diskRatio * 100.0:F0}%", UsageBrushKey(diskRatio));
                diskTb.ToolTip = $"已用 {DisplayFormatters.FormatBytes(diskUsed)} / 总计 {DisplayFormatters.FormatBytes(diskTotal)}";
                metrics.Children.Add(diskTb);
            }

            if (snap.Containers.Count > 0)
            {
                int totalC = snap.Containers.Count;
                int runningC = snap.Containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase));
                int exitedC = totalC - runningC;
                var containerTb = InlineMetric($"容器 {runningC}/{totalC}", exitedC > 0 ? "ActionAmberBrush" : "TextSecondaryBrush");
                containerTb.Cursor = Cursors.Hand;
                containerTb.ToolTip = exitedC > 0 ? $"运行中 {runningC} / 异常退出 {exitedC} · 点击查看容器" : $"运行中 {runningC}/{totalC} · 点击查看容器";
                containerTb.MouseLeftButtonDown += (_, ev) =>
                {
                    ev.Handled = true;
                    HostContainersRequested?.Invoke(host.Id);
                };
                metrics.Children.Add(containerTb);
                if (exitedC > 0)
                    metrics.Children.Add(BuildClickableExitedContainerPill(host.Id, exitedC, runningC == 0));
            }

            if (snap.Network is not null && (snap.Network.RxBytesPerSec is not null || snap.Network.TxBytesPerSec is not null))
                metrics.Children.Add(InlineMetric($"↓{FormatCompactSpeed(snap.Network.RxBytesPerSec)} ↑{FormatCompactSpeed(snap.Network.TxBytesPerSec)}", "TextBodyBrush"));
            if (snap.System?.UptimeSecs is not null)
            {
                var (uv, uu) = SplitCompactUptime(snap.System.UptimeSecs);
                metrics.Children.Add(InlineMetric($"运行 {uv}{uu}", "TextSecondaryBrush"));
            }
            if (snap.ActiveEndpoint is not null)
                metrics.Children.Add(BuildLatencyPill(snap.ActiveEndpoint));
        }
        else if (snap is not null)
        {
            metrics.Children.Add(BuildTintedPill(isFp ? "指纹冲突" : (needsAuth ? "需要认证" : "离线"), "BadgeWarnBgBrush", "BadgeWarnFgBrush"));
        }
        DockPanel.SetDock(metrics, Dock.Right);
        dock.Children.Add(metrics);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var statusDot = new Ellipse { Width = 6.5, Height = 6.5, Margin = new Thickness(0, 0, 10, 0) };
        statusDot.SetResourceReference(Shape.FillProperty,
            snap is null ? "TextTertiaryBrush" : connected ? "StatusOnlineBrush" : "ActionAmberBrush");
        left.Children.Add(statusDot);

        var info = new StackPanel();
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nameRow.Children.Add(OsBadgeFactory.Create(snap?.System?.OsName ?? host.Profile.OsHint, 15));
        var rowName = new System.Windows.Controls.TextBlock
        {
            Text = host.Name,
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        rowName.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        nameRow.Children.Add(rowName);
        nameRow.Children.Add(HostTierBadgeFactory.Create(host.EffectiveTier, compact: true));
        if (host.EffectiveTransportMode.IsBastionShell)
        {
            var bastionPill = BuildTintedPill("堡垒机", "HandoverSoftBrush", "HandoverBrush");
            bastionPill.ToolTip = "堡垒机交互式通道 (Bastion Shell)";
            nameRow.Children.Add(bastionPill);
        }
        nameRow.Children.Add(BuildTintedPill(DisplayFormatters.HostDisplayGroup(host), "LatencyPillBgBrush", "TextSecondaryBrush"));
        info.Children.Add(nameRow);

        var addrBlock = new System.Windows.Controls.TextBlock
        {
            Text = BuildHostSubtitle(host, snap, connected),
            FontSize = 11.5,
            Margin = new Thickness(0, 2, 0, 0)
        };
        Typography.SetNumeralAlignment(addrBlock, FontNumeralAlignment.Tabular);
        addrBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        info.Children.Add(addrBlock);

        left.Children.Add(info);
        dock.Children.Add(left);

        row.Child = dock;
        row.MouseLeftButtonDown += (_, _) => HostSelected?.Invoke(host.Id);
        return row;
    }

    private static Wpf.Ui.Controls.Button BuildSubtleIconButton(SymbolRegular symbol, string tooltip)
    {
        var btn = new Wpf.Ui.Controls.Button
        {
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Icon = new SymbolIcon(symbol) { FontSize = 15 },
            ToolTip = tooltip
        };
        btn.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        return btn;
    }

    private static System.Windows.Controls.TextBlock InlineMetric(string text, string brushKey)
    {
        var tb = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontSize = 12,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, brushKey);
        return tb;
    }

    private static string BuildComputeTooltip(HostSnapshot? snap, GpuUsage? gpu)
    {
        var lines = new List<string>();
        if (snap?.CpuPercent is not null)
        {
            string cores = snap.System?.CpuCores is not null ? $" ({snap.System.CpuCores} 核)" : "";
            lines.Add($"内环 CPU 负载：{snap.CpuPercent:F1}%{cores}");
        }
        if (gpu?.UtilizationPercent is not null)
        {
            string temp = gpu.TemperatureC is not null ? $" · {gpu.TemperatureC:F0}°C" : "";
            lines.Add($"外环 GPU 利用率：{gpu.UtilizationPercent:F0}%{temp} ({gpu.Name})");
        }
        return lines.Count > 0 ? string.Join("\n", lines) : "暂无实时负载数据";
    }

    private static string BuildMemoryTooltip(HostSnapshot? snap, GpuUsage? gpu)
    {
        var lines = new List<string>();
        if (snap?.Memory is { TotalBytes: > 0 } m)
            lines.Add($"内环 内存：{DisplayFormatters.FormatBytes(m.UsedBytes)} / {DisplayFormatters.FormatBytes(m.TotalBytes)} ({m.Percent:F0}%)");
        if (gpu is { MemoryUsedMb: not null, MemoryTotalMb: > 0 })
        {
            double pct = gpu.MemoryUsedMb.Value * 100.0 / gpu.MemoryTotalMb.Value;
            lines.Add($"外环 显存：{gpu.MemoryUsedMb.Value / 1024.0:F1} GiB / {gpu.MemoryTotalMb.Value / 1024.0:F1} GiB ({pct:F0}%)");
        }
        return lines.Count > 0 ? string.Join("\n", lines) : "暂无实时内存数据";
    }

    private static string UsageBrushKey(double ratio)
        => ratio >= 0.92 ? "RingDangerTextBrush" : ratio >= 0.80 ? "RingWarnTextBrush" : "TextPrimaryBrush";

    private static string FormatCompactSpeed(double? bytesPerSec)
    {
        if (bytesPerSec is null || double.IsNaN(bytesPerSec.Value) || bytesPerSec.Value < 0)
            return "—";
        double bps = bytesPerSec.Value;
        if (bps >= 1024.0 * 1024 * 1024) return $"{bps / (1024.0 * 1024 * 1024):F1} GB/s";
        if (bps >= 1024.0 * 1024) return $"{bps / (1024.0 * 1024):F1} MB/s";
        if (bps >= 1024.0) return $"{bps / 1024.0:F1} KB/s";
        return $"{bps:F0} B/s";
    }

    private static (string Val, string Unit) SplitBytes(ulong bytes)
    {
        const double tib = 1024d * 1024 * 1024 * 1024;
        const double gib = 1024d * 1024 * 1024;
        const double mib = 1024d * 1024;
        if (bytes >= tib) return ($"{bytes / tib:F1}", "T");
        if (bytes >= gib) return ($"{bytes / gib:F0}", "G");
        return ($"{bytes / mib:F0}", "M");
    }

    private static (string Val, string Unit) SplitCompactUptime(long? seconds)
    {
        if (seconds is null || seconds < 0)
            return ("—", "");
        long s = seconds.Value;
        long days = s / 86400;
        long hours = (s % 86400) / 3600;
        long mins = (s % 3600) / 60;
        if (days >= 1) return ($"{days}", "d");
        if (hours >= 1) return ($"{hours}", "h");
        return ($"{mins}", "m");
    }

    private static Border BuildCardDropOverlay(string hostName)
    {
        var overlay = new Border
        {
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(4),
            IsHitTestVisible = false
        };
        overlay.SetResourceReference(Border.BackgroundProperty, "CardSurfaceBgBrush");
        overlay.Opacity = 0.94;

        var grid = new Grid();
        var dashedRect = new Rectangle
        {
            RadiusX = 6,
            RadiusY = 6,
            StrokeThickness = 1.5,
            StrokeDashArray = [4, 3],
            Fill = Brushes.Transparent
        };
        dashedRect.SetResourceReference(Shape.StrokeProperty, "NavAccentBarBrush");
        grid.Children.Add(dashedRect);

        var center = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var icon = new SymbolIcon(SymbolRegular.ArrowUpload24)
        {
            FontSize = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6)
        };
        icon.SetResourceReference(Control.ForegroundProperty, "NavAccentBarBrush");
        center.Children.Add(icon);

        var title = new System.Windows.Controls.TextBlock
        {
            Text = $"松开鼠标，上传文件到 {hostName}",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        center.Children.Add(title);

        grid.Children.Add(center);
        overlay.Child = grid;
        return overlay;
    }

    private void AttachCardFileDrop(Card target, HostItem host, Border dropOverlay) => AttachFileDrop(target, host,
        () =>
        {
            target.SetResourceReference(Control.BorderBrushProperty, "NavAccentBarBrush");
            dropOverlay.Visibility = Visibility.Visible;
        },
        () =>
        {
            target.ClearValue(Control.BorderBrushProperty);
            dropOverlay.Visibility = Visibility.Collapsed;
        });

    private void AttachRowFileDrop(Border target, HostItem host) => AttachFileDrop(target, host,
        () => { target.SetResourceReference(Border.BackgroundProperty, "NavSelectedBgBrush"); target.SetResourceReference(Border.BorderBrushProperty, "NavAccentBarBrush"); },
        () => { target.Background = Brushes.Transparent; target.BorderBrush = Brushes.Transparent; });

    private void AttachFileDrop(UIElement target, HostItem host, Action onEnterVisual, Action onResetVisual)
    {
        target.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; onEnterVisual(); e.Handled = true; }
            else e.Effects = DragDropEffects.None;
        };
        target.DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        target.DragLeave += (_, _) => onResetVisual();
        target.Drop += (_, e) =>
        {
            onResetVisual();
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                e.Handled = true;
                FilesDroppedOnHost?.Invoke(host, files);
            }
        };
    }

    private void OnAddHostClick(object sender, RoutedEventArgs e) => AddHostRequested?.Invoke();
    private void OnImportSshClick(object sender, RoutedEventArgs e) => ImportSshRequested?.Invoke();
    private void OnManageVaultClick(object sender, RoutedEventArgs e) => ManageVaultRequested?.Invoke();
}
