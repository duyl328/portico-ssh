using System.IO;
using System.Windows;
using System.Windows.Controls;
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
    private const double CardMinWidth = 304.0;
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
        _hosts = hosts ?? new List<HostItem>();
        _snapshots = snapshots ?? new Dictionary<string, HostSnapshot>();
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
        catch
        {
            // Ignore unreadable ~/.ssh/config during startup onboarding detection.
        }
    }

    private FleetItemCallbacks BuildItemCallbacks() => new(
        FindResource: key => FindResource(key),
        BuildContextMenu: BuildHostContextMenu,
        OnSelectHost: id => HostSelected?.Invoke(id),
        OnFiles: host => FilesRequested?.Invoke(host),
        OnTerminal: host => TerminalRequested?.Invoke(host),
        OnAuth: host => AuthRequested?.Invoke(host),
        OnFilesDropped: (host, files) => FilesDroppedOnHost?.Invoke(host, files),
        OnHostContainers: id => HostContainersRequested?.Invoke(id));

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
            .OrderByDescending(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable && string.IsNullOrWhiteSpace(s.Error))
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

        var callbacks = BuildItemCallbacks();
        foreach (var host in ordered)
        {
            _snapshots.TryGetValue(host.Id, out var snap);
            if (_listMode)
                ListPanel.Children.Add(FleetListBuilder.Build(host, snap, callbacks));
            else
                CardsGrid.Children.Add(FleetCardBuilder.Build(host, snap, callbacks));
        }
    }

    private static bool IsHostAlertState(HostSnapshot? snap) =>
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
        var distinctGroups = _hosts
            .Select(DisplayFormatters.HostDisplayGroup)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var distinctTags = _hosts
            .SelectMany(h => h.Tags)
            .Select(t => (t ?? "").Trim())
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var activeNonDevTiers = _hosts
            .Select(h => h.EffectiveTier)
            .Where(t => !string.Equals(t, HostTierHelper.Dev, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => Array.IndexOf(HostTierHelper.AllTiers, t))
            .ToList();
        int alertCount = _hosts.Count(h => _snapshots.TryGetValue(h.Id, out var s) && IsHostAlertState(s));

        if ((_activeFilterKind == FleetFilterKind.Group && !distinctGroups.Any(g => string.Equals(g, _activeFilterValue, StringComparison.OrdinalIgnoreCase)))
            || (_activeFilterKind == FleetFilterKind.Tag && !distinctTags.Any(t => string.Equals(t, _activeFilterValue, StringComparison.OrdinalIgnoreCase)))
            || (_activeFilterKind == FleetFilterKind.Tier && !activeNonDevTiers.Any(t => string.Equals(t, _activeFilterValue, StringComparison.OrdinalIgnoreCase))))
        {
            (_activeFilterKind, _activeFilterValue) = (FleetFilterKind.All, "");
        }

        bool hasQuery = !string.IsNullOrWhiteSpace(_searchQuery);
        bool hasChipFilter = _activeFilterKind != FleetFilterKind.All;
        if (!(distinctGroups.Count > 1 || distinctTags.Count > 0 || activeNonDevTiers.Count > 0 || alertCount > 0 || hasQuery || hasChipFilter))
        {
            FilterBarContainer.Visibility = Visibility.Collapsed;
            return;
        }

        FilterBarContainer.Visibility = Visibility.Visible;
        BtnClearFilter.Visibility = (hasQuery || hasChipFilter) ? Visibility.Visible : Visibility.Collapsed;

        FilterChipsPanel.Children.Add(BuildFilterChip($"全部 ({_hosts.Count})", FleetFilterKind.All, ""));
        if (distinctGroups.Count > 1)
        {
            foreach (string grp in distinctGroups)
                FilterChipsPanel.Children.Add(BuildFilterChip(grp, FleetFilterKind.Group, grp));
        }
        foreach (string tier in activeNonDevTiers)
        {
            FilterChipsPanel.Children.Add(BuildFilterChip(
                HostTierHelper.ShortBadge(tier),
                FleetFilterKind.Tier,
                tier,
                tooltip: $"{HostTierHelper.DisplayName(tier)} · {HostTierHelper.PresetSubtitle(tier)}"));
        }
        if (alertCount > 0 || _activeFilterKind == FleetFilterKind.Alert)
        {
            FilterChipsPanel.Children.Add(BuildFilterChip(
                alertCount > 0 ? $"异常/待认证 ({alertCount})" : "异常/待认证",
                FleetFilterKind.Alert,
                "alert",
                dotBrushKey: alertCount > 0 ? "StatusWarnBrush" : null));
        }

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
        var chip = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(2, 0, 0, 0),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            MinHeight = 26,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        var tb = FleetUiPrimitives.CreateCaptionText(label, mono: false, muted: false);
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        chip.Child = tb;

        chip.MouseEnter += (_, _) =>
        {
            chip.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        };
        chip.MouseLeave += (_, _) =>
        {
            chip.Background = Brushes.Transparent;
            tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        };
        chip.MouseLeftButtonDown += (_, ev) =>
        {
            ev.Handled = true;
            _tagsExpanded = !_tagsExpanded;
            RenderFilterBar();
        };
        return chip;
    }

    private Border BuildFilterChip(string label, FleetFilterKind kind, string value, string? dotBrushKey = null, string? tooltip = null)
    {
        bool selected = _activeFilterKind == kind
            && (kind is FleetFilterKind.All or FleetFilterKind.Alert || string.Equals(_activeFilterValue, value, StringComparison.OrdinalIgnoreCase));

        var chip = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 2, 0),
            BorderThickness = new Thickness(1),
            MinHeight = 26,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tooltip,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        if (selected)
        {
            chip.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
            chip.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
        }
        else
        {
            chip.Background = Brushes.Transparent;
            chip.BorderBrush = Brushes.Transparent;
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(dotBrushKey))
        {
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            dot.SetResourceReference(Shape.FillProperty, dotBrushKey);
            row.Children.Add(dot);
        }

        var tb = FleetUiPrimitives.CreateCaptionText(label, mono: false, muted: false);
        tb.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            selected ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        row.Children.Add(tb);
        chip.Child = row;

        if (!selected)
        {
            chip.MouseEnter += (_, _) =>
            {
                chip.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
                tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            };
            chip.MouseLeave += (_, _) =>
            {
                chip.Background = Brushes.Transparent;
                tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            };
        }

        chip.MouseLeftButtonDown += (_, ev) =>
        {
            ev.Handled = true;
            (_activeFilterKind, _activeFilterValue) = (selected && kind != FleetFilterKind.All)
                ? (FleetFilterKind.All, "")
                : (kind, value);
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
        if (suggestions.Count == 0)
        {
            MergeSuggestionsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        string signature = string.Join("|", suggestions.Select(s => $"{s.Primary.Id}:{s.Secondary.Id}"));
        if (string.Equals(signature, _dismissedMergeSignature, StringComparison.Ordinal))
        {
            MergeSuggestionsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        MergeSuggestionsPanel.Visibility = Visibility.Visible;
        var banner = new Card
        {
            Style = (Style)FindResource("FluentSurfaceCard"),
            Padding = new Thickness(14, 10, 12, 10)
        };
        var stack = new StackPanel();
        var headerDock = new DockPanel();
        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var btnMergeAll = new Wpf.Ui.Controls.Button
        {
            Content = suggestions.Count > 1 ? $"一键合并全部 ({suggestions.Count})" : "一键合并全部",
            Appearance = ControlAppearance.Primary,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            Margin = new Thickness(10, 0, 4, 0)
        };
        btnMergeAll.Click += (_, _) =>
        {
            if (MergeAllCandidatesRequested is not null) MergeAllCandidatesRequested.Invoke();
            else if (suggestions.Count > 0) MergeHostsRequested?.Invoke(suggestions[0].Primary, suggestions[0].Secondary);
        };
        rightControls.Children.Add(btnMergeAll);

        var btnDismiss = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Dismiss16, "忽略当前合并建议");
        btnDismiss.Click += (_, _) =>
        {
            _dismissedMergeSignature = signature;
            RenderMergeSuggestions();
        };
        rightControls.Children.Add(btnDismiss);

        DockPanel.SetDock(rightControls, Dock.Right);
        headerDock.Children.Add(rightControls);

        var titleText = FleetUiPrimitives.CreateBodyStrongText(
            $"发现 {suggestions.Count} 组同机多入口，合并后可自动按延迟选路");
        titleText.TextWrapping = TextWrapping.Wrap;
        Typography.SetNumeralAlignment(titleText, FontNumeralAlignment.Tabular);
        headerDock.Children.Add(titleText);
        stack.Children.Add(headerDock);

        foreach (var s in suggestions.Take(4))
        {
            var sep = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8) };
            sep.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
            stack.Children.Add(sep);

            var itemDock = new DockPanel();
            var btn = new Wpf.Ui.Controls.Button
            {
                Content = "一键合并入口",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var (primary, secondary) = (s.Primary, s.Secondary);
            btn.Click += (_, _) => MergeHostsRequested?.Invoke(primary, secondary);
            DockPanel.SetDock(btn, Dock.Right);
            itemDock.Children.Add(btn);

            var msg = FleetUiPrimitives.CreateCaptionText(
                $"{s.Reason} — 将「{secondary.Name}」的入口合并至「{primary.Name}」");
            msg.TextWrapping = TextWrapping.Wrap;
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

    private void OnAddHostClick(object sender, RoutedEventArgs e) => AddHostRequested?.Invoke();
    private void OnImportSshClick(object sender, RoutedEventArgs e) => ImportSshRequested?.Invoke();
    private void OnManageVaultClick(object sender, RoutedEventArgs e) => ManageVaultRequested?.Invoke();
}
