using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Reusable Fluent 2 command palette view supporting fuzzy host/group/tag search,
/// <c>&gt;</c> shortcut commands, and keyboard actions (Enter / Shift+Enter / Ctrl+F / Esc).
/// </summary>
public partial class QuickJumpContent : UserControl
{
    private readonly List<HostItem> _hosts;
    private readonly Dictionary<string, HostSnapshot> _snapshots;

    public QuickJumpResult? Result { get; private set; }

    public event Action<QuickJumpResult>? SelectionCommitted;
    public event Action? CancelRequested;
    public event Action<MouseButtonEventArgs>? HeaderDragRequested;

    public QuickJumpContent(List<HostItem> hosts, Dictionary<string, HostSnapshot>? snapshots = null)
    {
        InitializeComponent();
        _hosts = hosts ?? new List<HostItem>();
        _snapshots = snapshots ?? new Dictionary<string, HostSnapshot>(StringComparer.OrdinalIgnoreCase);
        RenderResults();
    }

    public void FocusSearchInput()
    {
        QueryBox.Focus();
    }

    public void SetQuery(string query)
    {
        QueryBox.Text = query ?? string.Empty;
    }

    public int ActionableItemCount =>
        ResultsList.Items.OfType<ListBoxItem>().Count(i => i.Tag is not null);

    public bool TryCommitCurrentSelection(QuickJumpAction hostAction)
    {
        if (ResultsList.SelectedItem is not ListBoxItem item || item.Tag is null)
            return false;

        if (item.Tag is HostItem host)
        {
            var resolved = hostAction == QuickJumpAction.Command ? QuickJumpAction.Terminal : hostAction;
            Result = new QuickJumpResult(host, resolved, null);
            SelectionCommitted?.Invoke(Result);
            return true;
        }

        if (item.Tag is PaletteCommand cmd)
        {
            Result = new QuickJumpResult(null, QuickJumpAction.Command, cmd.Id);
            SelectionCommitted?.Invoke(Result);
            return true;
        }

        return false;
    }

    public bool HandleShortcutKey(Key key, ModifierKeys modifiers)
    {
        if (key == Key.Escape)
        {
            CancelRequested?.Invoke();
            return true;
        }
        if (key == Key.Down)
        {
            MoveSelection(1);
            return true;
        }
        if (key == Key.Up)
        {
            MoveSelection(-1);
            return true;
        }
        if (key == Key.Enter)
        {
            var action = modifiers.HasFlag(ModifierKeys.Shift)
                ? QuickJumpAction.Detail
                : QuickJumpAction.Terminal;
            return TryCommitCurrentSelection(action);
        }
        if (key == Key.F && modifiers.HasFlag(ModifierKeys.Control))
        {
            if (ResultsList.SelectedItem is ListBoxItem item && item.Tag is HostItem)
                return TryCommitCurrentSelection(QuickJumpAction.Files);
        }
        return false;
    }

    private void RenderResults()
    {
        string rawQuery = (QueryBox.Text ?? string.Empty).Trim();
        bool commandOnly = rawQuery.StartsWith('>');
        string effectiveQuery = commandOnly ? rawQuery[1..].Trim() : rawQuery;

        List<HostItem> matchedHosts = commandOnly
            ? new List<HostItem>()
            : _hosts
                .Where(h => QuickJumpPaletteCatalog.MatchesHost(h, effectiveQuery))
                .OrderByDescending(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable && string.IsNullOrWhiteSpace(s.Error))
                .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

        List<PaletteCommand> matchedCommands = QuickJumpPaletteCatalog.GlobalCommands
            .Where(c => QuickJumpPaletteCatalog.MatchesCommand(c, effectiveQuery))
            .ToList();

        ResultsList.Items.Clear();

        if (matchedHosts.Count > 0)
        {
            ResultsList.Items.Add(BuildSectionHeader($"主机 ({matchedHosts.Count})"));
            foreach (var h in matchedHosts)
                ResultsList.Items.Add(BuildHostListItem(h));
        }

        if (matchedCommands.Count > 0)
        {
            ResultsList.Items.Add(BuildSectionHeader($"快捷命令 ({matchedCommands.Count})"));
            foreach (var cmd in matchedCommands)
                ResultsList.Items.Add(BuildCommandListItem(cmd));
        }

        if (matchedHosts.Count == 0 && matchedCommands.Count == 0)
        {
            var emptyText = new TextBlock
            {
                Text = commandOnly ? "未找到匹配的快捷命令" : "未找到匹配的主机或快捷命令",
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 28, 0, 28)
            };
            emptyText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
            ResultsList.Items.Add(new ListBoxItem
            {
                Content = emptyText,
                IsEnabled = false,
                Focusable = false,
                IsHitTestVisible = false
            });
        }

        TxtCount.Text = commandOnly
            ? $"{matchedCommands.Count} 条命令"
            : $"{matchedHosts.Count} 台主机 · {matchedCommands.Count} 条命令";

        SelectFirstActionableItem();
    }

    private static ListBoxItem BuildSectionHeader(string title)
    {
        var tb = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 6, 6, 2)
        };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");

        return new ListBoxItem
        {
            Content = tb,
            Padding = new Thickness(4, 2, 4, 2),
            IsEnabled = false,
            Focusable = false,
            IsHitTestVisible = false,
            Tag = null
        };
    }

    private ListBoxItem BuildHostListItem(HostItem h)
    {
        _snapshots.TryGetValue(h.Id, out var snap);
        bool connected = snap is { Reachable: true } && string.IsNullOrWhiteSpace(snap.Error);
        bool failed = snap is not null && !connected;

        var dp = new DockPanel();

        // Right: Phase 2 Quiet RTT / Status Pill
        var rightStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };

        if (connected && snap?.ActiveEndpoint is not null)
        {
            var ep = snap.ActiveEndpoint;
            if (ep.RttMs >= 300)
                rightStack.Children.Add(BuildPill($"{ep.RttMs} ms", "StatusDangerBgBrush", "StatusDangerBrush", "StatusDangerBorderBrush"));
            else if (ep.RttMs >= 80)
                rightStack.Children.Add(BuildPill($"{ep.RttMs} ms", "StatusWarnBgBrush", "StatusWarnBrush", "StatusWarnBorderBrush"));
            else
                rightStack.Children.Add(BuildPill($"{ep.RttMs} ms", "QuietLatencyBgBrush", "TextFillColorSecondaryBrush", "QuietTierBorderBrush"));
        }
        else if (failed)
        {
            rightStack.Children.Add(BuildPill("待处理", "StatusWarnBgBrush", "StatusWarnBrush", "StatusWarnBorderBrush"));
        }
        else
        {
            rightStack.Children.Add(BuildPill(DisplayFormatters.HostDisplayGroup(h), "QuietLatencyBgBrush", "TextFillColorSecondaryBrush", "QuietTierBorderBrush"));
        }

        DockPanel.SetDock(rightStack, Dock.Right);
        dp.Children.Add(rightStack);

        // Left: 6px Status Dot + OS Badge
        var leftIcons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };

        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        dot.SetResourceReference(
            Shape.FillProperty,
            snap is null ? "TextFillColorTertiaryBrush" : connected ? "StatusOnlineBrush" : "StatusWarnBrush");
        leftIcons.Children.Add(dot);
        leftIcons.Children.Add(OsBadgeFactory.Create(snap?.System?.OsName ?? h.Profile.OsHint, 15));

        DockPanel.SetDock(leftIcons, Dock.Left);
        dp.Children.Add(leftIcons);

        // Center: Name (BodyStrong 14) + Neutral Tier Badge + Subtitle (Tabular Caption 12)
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var nameText = new TextBlock
        {
            Text = h.Name,
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        titleRow.Children.Add(nameText);

        var tierBadge = HostTierBadgeFactory.Create(h.EffectiveTier, compact: true);
        tierBadge.Margin = new Thickness(6, 0, 0, 0);
        titleRow.Children.Add(tierBadge);

        if (h.EffectiveTransportMode.IsBastionShell)
        {
            var bastionPill = BuildPill("堡垒机", "HandoverSoftBrush", "HandoverBrush");
            bastionPill.Margin = new Thickness(5, 0, 0, 0);
            titleRow.Children.Add(bastionPill);
        }

        sp.Children.Add(titleRow);

        string activeAddr = connected && snap?.ActiveEndpoint is { } activeEp
            ? (activeEp.Port != 22 ? $"{activeEp.Address}:{activeEp.Port}" : activeEp.Address)
            : DisplayFormatters.PrimaryEndpointLabel(h);
        string groupText = DisplayFormatters.HostDisplayGroup(h);
        var subText = new TextBlock
        {
            Text = $"{h.Username}@{activeAddr}  ·  {groupText}",
            FontSize = 12,
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Typography.SetNumeralAlignment(subText, FontNumeralAlignment.Tabular);
        subText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        sp.Children.Add(subText);

        dp.Children.Add(sp);
        return new ListBoxItem { Content = dp, Tag = h };
    }

    private static ListBoxItem BuildCommandListItem(PaletteCommand cmd)
    {
        var dp = new DockPanel();

        var catPill = BuildPill(
            cmd.Category,
            cmd.IsDanger ? "StatusDangerBgBrush" : "QuietLatencyBgBrush",
            cmd.IsDanger ? "StatusDangerBrush" : "TextFillColorSecondaryBrush",
            cmd.IsDanger ? "StatusDangerBorderBrush" : "QuietTierBorderBrush");
        catPill.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(catPill, Dock.Right);
        dp.Children.Add(catPill);

        var icon = new WpfUi.SymbolIcon(cmd.Icon)
        {
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 10, 0)
        };
        icon.SetResourceReference(
            Control.ForegroundProperty,
            cmd.IsDanger ? "StatusDangerBrush" : "TextFillColorSecondaryBrush");
        DockPanel.SetDock(icon, Dock.Left);
        dp.Children.Add(icon);

        var titleText = new TextBlock
        {
            Text = cmd.Title,
            FontSize = 14,
            FontWeight = FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleText.SetResourceReference(
            TextBlock.ForegroundProperty,
            cmd.IsDanger ? "StatusDangerBrush" : "TextFillColorPrimaryBrush");
        dp.Children.Add(titleText);

        return new ListBoxItem { Content = dp, Tag = cmd };
    }

    private static Border BuildPill(string text, string bgKey, string fgKey, string? borderKey = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);

        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(borderKey is not null ? 1 : 0),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = tb
        };
        badge.SetResourceReference(Border.BackgroundProperty, bgKey);
        if (borderKey is not null)
            badge.SetResourceReference(Border.BorderBrushProperty, borderKey);
        return badge;
    }

    private void SelectFirstActionableItem()
    {
        for (int i = 0; i < ResultsList.Items.Count; i++)
        {
            if (ResultsList.Items[i] is ListBoxItem item && item.Tag is not null)
            {
                ResultsList.SelectedIndex = i;
                return;
            }
        }
        ResultsList.SelectedIndex = -1;
    }

    private void MoveSelection(int direction)
    {
        int count = ResultsList.Items.Count;
        if (count == 0) return;

        int next = ResultsList.SelectedIndex;
        for (int step = 0; step < count; step++)
        {
            next += direction;
            if (next < 0 || next >= count)
                return;
            if (ResultsList.Items[next] is ListBoxItem item && item.Tag is not null)
            {
                ResultsList.SelectedIndex = next;
                ResultsList.ScrollIntoView(item);
                return;
            }
        }
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        TxtPlaceholder.Visibility = string.IsNullOrEmpty(QueryBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RenderResults();
    }

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up && HandleShortcutKey(e.Key, Keyboard.Modifiers))
            e.Handled = true;
    }

    private void OnPalettePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up)
        {
            if (QueryBox.IsKeyboardFocusWithin && HandleShortcutKey(e.Key, Keyboard.Modifiers))
                e.Handled = true;
            return;
        }

        if (HandleShortcutKey(e.Key, Keyboard.Modifiers))
            e.Handled = true;
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e) =>
        TryCommitCurrentSelection(QuickJumpAction.Terminal);

    private void OnCloseClick(object sender, RoutedEventArgs e) =>
        CancelRequested?.Invoke();

    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not TextBox)
            HeaderDragRequested?.Invoke(e);
    }
}
