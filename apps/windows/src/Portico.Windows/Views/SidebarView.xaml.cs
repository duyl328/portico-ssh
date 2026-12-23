using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public sealed record SidebarTerminalEntry(string Id, string Title, string HostId);

public partial class SidebarView : UserControl
{
    private const double StatusDotSize = 7.0;

    private List<HostItem> _hosts = new();
    private Dictionary<string, HostSnapshot> _snapshots = new();
    private List<SidebarTerminalEntry> _terminals = new();
    private string? _inspectingHostId;
    private string? _activeFullScreenTermId;
    private bool _showQuickDevices;
    private HostMenuCallbacks? _menuCallbacks;

    public event Action<string>? HostSelected;
    public event Action<HostItem>? HostActivated;
    public event Action<HostItem, string[]>? FilesDroppedOnHost;
    public event Action<string>? TerminalSelected;
    public event Action<string>? TerminalCloseRequested;
    public event Action? BackToOverviewRequested;

    public bool IsContextDeviceSwitcherVisible => _showQuickDevices;

    public bool IsPaneExpanded => Visibility == Visibility.Visible;

    public SidebarView()
    {
        InitializeComponent();
    }

    public void SetHostMenuCallbacks(HostMenuCallbacks callbacks)
    {
        _menuCallbacks = callbacks;
        if (_showQuickDevices && _hosts.Count > 0)
            RenderQuickDevices(animateReveal: false);
    }

    public void SetPaneExpanded(bool expanded)
    {
        Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Controls visibility of the context-aware quick device switcher block.
    /// Hidden on the Hosts Overview page to avoid duplicating the fleet wall, and
    /// smoothly revealed when entering Host Detail / Files / Port Forwarding subviews.
    /// </summary>
    public void SetContextDeviceSwitcherVisible(bool visible)
    {
        bool wasVisible = DevicesSection.Visibility == Visibility.Visible;
        _showQuickDevices = visible;
        RenderQuickDevices(animateReveal: visible && !wasVisible);
    }

    public void UpdateData(
        List<HostItem> hosts,
        Dictionary<string, HostSnapshot> snapshots,
        string? inspectingHostId,
        bool showQuickDevices,
        List<SidebarTerminalEntry> terminals,
        string? activeFullScreenTermId)
    {
        bool wasDevicesVisible = DevicesSection.Visibility == Visibility.Visible;

        _hosts = hosts ?? new List<HostItem>();
        _snapshots = snapshots ?? new Dictionary<string, HostSnapshot>();
        _inspectingHostId = inspectingHostId;
        _showQuickDevices = showQuickDevices;
        _terminals = terminals ?? new List<SidebarTerminalEntry>();
        _activeFullScreenTermId = activeFullScreenTermId;

        RenderTerminals();
        RenderQuickDevices(animateReveal: showQuickDevices && !wasDevicesVisible);
    }

    private void RenderTerminals()
    {
        TerminalsPanel.Children.Clear();
        if (_terminals.Count == 0)
        {
            TerminalsSection.Visibility = Visibility.Collapsed;
            return;
        }

        TerminalsSection.Visibility = Visibility.Visible;
        TxtTerminalsHeader.Text = $"活跃会话（{_terminals.Count}）";

        foreach (var term in _terminals)
            TerminalsPanel.Children.Add(BuildTerminalRow(term));
    }

    private Border BuildTerminalRow(SidebarTerminalEntry term)
    {
        bool selected = term.Id == _activeFullScreenTermId;
        var row = CreateNavRowContainer(selected, allowDrop: false);
        AutomationProperties.SetAutomationId(row, $"SidebarTerm_{term.Id}");

        var rootGrid = new Grid();
        rootGrid.Children.Add(CreateSelectionPill(selected));

        var dock = new DockPanel { Margin = new Thickness(10, 0, 0, 0) };

        // Right slot: 7px semantic online dot at rest; subtle close icon revealed on hover
        var dot = CreateStatusDot("StatusOnlineBrush", new Thickness(6, 0, 2, 0));

        var closeBtn = new Wpf.Ui.Controls.Button
        {
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Width = 20,
            Height = 20,
            Padding = new Thickness(0),
            Icon = new SymbolIcon(SymbolRegular.Dismiss12) { FontSize = 12 },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Visibility = Visibility.Collapsed,
            ToolTip = "关闭会话"
        };
        closeBtn.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
        closeBtn.Click += (_, ev) =>
        {
            ev.Handled = true;
            TerminalCloseRequested?.Invoke(term.Id);
        };

        var rightHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
        rightHost.Children.Add(dot);
        rightHost.Children.Add(closeBtn);
        DockPanel.SetDock(rightHost, Dock.Right);
        dock.Children.Add(rightHost);

        var termIcon = new SymbolIcon(SymbolRegular.WindowConsole20)
        {
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        termIcon.SetResourceReference(
            Control.ForegroundProperty,
            selected ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        DockPanel.SetDock(termIcon, Dock.Left);
        dock.Children.Add(termIcon);

        var title = new System.Windows.Controls.TextBlock
        {
            Text = term.Title,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");
        title.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            selected ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        dock.Children.Add(title);

        rootGrid.Children.Add(dock);
        row.Child = rootGrid;
        row.ContextMenu = BuildTerminalContextMenu(term);

        row.MouseEnter += (_, _) =>
        {
            if (!selected)
            {
                ApplyRowBackground(row, selected: false, hovered: true);
                title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                termIcon.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
            }
            dot.Visibility = Visibility.Collapsed;
            closeBtn.Visibility = Visibility.Visible;
        };
        row.MouseLeave += (_, _) =>
        {
            if (!selected)
            {
                ApplyRowBackground(row, selected: false, hovered: false);
                title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                termIcon.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
            }
            closeBtn.Visibility = Visibility.Collapsed;
            dot.Visibility = Visibility.Visible;
        };
        row.MouseLeftButtonDown += (_, _) => TerminalSelected?.Invoke(term.Id);
        return row;
    }

    private ContextMenu BuildTerminalContextMenu(SidebarTerminalEntry term)
    {
        var termCtx = new ContextMenu();
        var primaryBrush = TryFindResource("TextFillColorPrimaryBrush") as Brush ?? SystemColors.ControlTextBrush;
        var secondaryBrush = TryFindResource("TextFillColorSecondaryBrush") as Brush ?? SystemColors.GrayTextBrush;
        var dangerBrush = TryFindResource("StatusDangerBrush") as Brush ?? SystemColors.ControlTextBrush;

        var switchMi = HostContextMenuFactory.MakeItem(
            "切换到此终端",
            "Terminal",
            secondaryBrush,
            () => TerminalSelected?.Invoke(term.Id),
            textBrush: primaryBrush);
        switchMi.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        termCtx.Items.Add(switchMi);

        var closeMi = HostContextMenuFactory.MakeItem(
            "关闭终端",
            "Close",
            dangerBrush,
            () => TerminalCloseRequested?.Invoke(term.Id),
            textBrush: dangerBrush);
        closeMi.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        termCtx.Items.Add(closeMi);
        return termCtx;
    }

    private void RenderQuickDevices(bool animateReveal)
    {
        DevicesPanel.Children.Clear();
        if (!_showQuickDevices || _hosts.Count == 0)
        {
            DevicesSection.Visibility = Visibility.Collapsed;
            BtnBackOverview.Visibility = Visibility.Collapsed;
            ViewTransitionHelper.Reset(DevicesSection);
            return;
        }

        DevicesSection.Visibility = Visibility.Visible;
        TxtDevicesHeader.Text = $"设备快速切换（{_hosts.Count}）";
        BtnBackOverview.Visibility = Visibility.Visible;

        var ordered = _hosts
            .OrderByDescending(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable)
            .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var host in ordered)
            DevicesPanel.Children.Add(BuildDeviceRow(host));

        if (animateReveal)
            ViewTransitionHelper.AnimateSectionReveal(DevicesSection);
    }

    private Border BuildDeviceRow(HostItem host)
    {
        bool selected = _activeFullScreenTermId is null && host.Id == _inspectingHostId;
        _snapshots.TryGetValue(host.Id, out var snap);

        var row = CreateNavRowContainer(selected, allowDrop: true);
        AutomationProperties.SetAutomationId(row, $"SidebarDevice_{host.Id}");

        if (_menuCallbacks is not null)
            row.ContextMenu = HostContextMenuFactory.Build(this, host, _menuCallbacks);

        var rootGrid = new Grid();
        rootGrid.Children.Add(CreateSelectionPill(selected));

        var dock = new DockPanel { Margin = new Thickness(10, 0, 0, 0) };

        var (statusText, statusBrushKey) = ResolveDeviceStatusBadge(snap);
        if (!string.IsNullOrEmpty(statusText))
        {
            var metaText = new System.Windows.Controls.TextBlock
            {
                Text = statusText,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            metaText.SetResourceReference(FrameworkElement.StyleProperty, "FluentMonoCaptionMutedStyle");
            metaText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, statusBrushKey);
            DockPanel.SetDock(metaText, Dock.Right);
            dock.Children.Add(metaText);
        }

        var dot = CreateStatusDot(ResolveDeviceDotBrushKey(snap), new Thickness(0, 0, 8, 0));
        DockPanel.SetDock(dot, Dock.Left);
        dock.Children.Add(dot);

        var hostLabel = new System.Windows.Controls.TextBlock
        {
            Text = host.Name,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        hostLabel.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionStyle");
        hostLabel.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            selected ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        dock.Children.Add(hostLabel);

        rootGrid.Children.Add(dock);
        row.Child = rootGrid;
        row.ToolTip = $"单击查看 {host.Name} 详情 · 双击直接打开终端 · 拖入文件直传";

        row.MouseEnter += (_, _) =>
        {
            if (!selected)
            {
                ApplyRowBackground(row, selected: false, hovered: true);
                hostLabel.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            }
        };
        row.MouseLeave += (_, _) =>
        {
            if (!selected)
            {
                ApplyRowBackground(row, selected: false, hovered: false);
                hostLabel.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            }
        };
        row.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount >= 2) HostActivated?.Invoke(host);
            else HostSelected?.Invoke(host.Id);
        };
        row.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                row.BorderThickness = new Thickness(1.5);
                row.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorTertiaryBrush");
                row.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
                e.Handled = true;
            }
        };
        row.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        row.DragLeave += (_, _) =>
        {
            ApplyRowBackground(row, selected, hovered: false);
            row.BorderThickness = new Thickness(1);
            row.BorderBrush = Brushes.Transparent;
        };
        row.Drop += (_, e) =>
        {
            ApplyRowBackground(row, selected, hovered: false);
            row.BorderThickness = new Thickness(1);
            row.BorderBrush = Brushes.Transparent;
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                e.Handled = true;
                FilesDroppedOnHost?.Invoke(host, files);
            }
        };

        return row;
    }

    private static (string Text, string BrushKey) ResolveDeviceStatusBadge(HostSnapshot? snap)
    {
        if (snap is null)
            return (string.Empty, "TextFillColorTertiaryBrush");

        if (snap.Reachable && snap.ActiveEndpoint is not null)
        {
            string sev = DisplayFormatters.RttSeverity(snap.ActiveEndpoint.RttMs);
            string fgKey = sev switch
            {
                "ok" => "StatusOnlineBrush",
                "warn" => "StatusWarnBrush",
                "danger" => "StatusDangerBrush",
                _ => "TextFillColorTertiaryBrush"
            };
            return ($"{snap.ActiveEndpoint.RttMs}ms", fgKey);
        }

        if (!snap.Reachable)
        {
            if (FingerprintMismatchInfo.Parse(snap.Error) is not null)
                return ("指纹冲突", "StatusDangerBrush");

            return (snap.AuthGuidance is not null ? "待认证" : "离线", "StatusWarnBrush");
        }

        return (string.Empty, "TextFillColorTertiaryBrush");
    }

    private static string ResolveDeviceDotBrushKey(HostSnapshot? snap)
    {
        if (snap is null)
            return "StatusMutedBrush";
        if (snap.Reachable)
            return "StatusOnlineBrush";
        if (FingerprintMismatchInfo.Parse(snap.Error) is not null)
            return "StatusDangerBrush";
        return "StatusWarnBrush";
    }

    private static Border CreateNavRowContainer(bool selected, bool allowDrop)
    {
        var row = new Border
        {
            CornerRadius = new CornerRadius(6),
            MinHeight = 30,
            Padding = new Thickness(0, 4, 8, 4),
            Margin = new Thickness(0, 1, 0, 1),
            Cursor = Cursors.Hand,
            AllowDrop = allowDrop,
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        ApplyRowBackground(row, selected, hovered: false);
        return row;
    }

    private static Border CreateSelectionPill(bool selected)
    {
        var pill = new Border
        {
            Width = 3,
            Height = 14,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = selected ? Visibility.Visible : Visibility.Collapsed,
            IsHitTestVisible = false
        };
        pill.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
        return pill;
    }

    private static Ellipse CreateStatusDot(string brushResourceKey, Thickness margin)
    {
        var dot = new Ellipse
        {
            Width = StatusDotSize,
            Height = StatusDotSize,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin,
            SnapsToDevicePixels = true
        };
        dot.SetResourceReference(Shape.FillProperty, brushResourceKey);
        return dot;
    }

    private static void ApplyRowBackground(Border row, bool selected, bool hovered)
    {
        if (selected)
            row.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorTertiaryBrush");
        else if (hovered)
            row.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        else
            row.Background = Brushes.Transparent;
    }

    private void OnBackOverviewClick(object sender, RoutedEventArgs e) => BackToOverviewRequested?.Invoke();
}
