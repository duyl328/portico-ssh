using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;

namespace Portico.Windows.Views;

public sealed record SidebarTerminalEntry(string Id, string Title, string HostId);

public partial class SidebarView : UserControl
{
    private List<HostItem> _hosts = new();
    private Dictionary<string, HostSnapshot> _snapshots = new();
    private List<SidebarTerminalEntry> _terminals = new();
    private string? _inspectingHostId;
    private string? _activeFullScreenTermId;
    private bool _showQuickDevices;
    private bool _suppressNavEvent;
    private HostMenuCallbacks? _menuCallbacks;

    public event Action<string>? SectionSelected;
    public event Action<string>? HostSelected;
    public event Action<HostItem>? HostActivated;
    public event Action<HostItem, string[]>? FilesDroppedOnHost;
    public event Action<string>? TerminalSelected;
    public event Action<string>? TerminalCloseRequested;
    public event Action? ToggleSidebarRequested;
    public event Action? BackToOverviewRequested;
    public event Action? AiActivityRequested;
    public event Action<MouseButtonEventArgs>? DragWindowRequested;

    public void SetHostMenuCallbacks(HostMenuCallbacks callbacks)
    {
        _menuCallbacks = callbacks;
        if (_hosts.Count > 0) RenderQuickDevices();
    }

    public SidebarView()
    {
        InitializeComponent();
    }

    public void SetActiveSection(string section, bool fullScreenTerminal)
    {
        _suppressNavEvent = true;
        try
        {
            NavStatus.IsChecked = !fullScreenTerminal && section == "status";
            NavContainers.IsChecked = !fullScreenTerminal && section == "containers";
            NavSnippets.IsChecked = !fullScreenTerminal && section == "snippets";
            NavAi.IsChecked = !fullScreenTerminal && section == "ai";
            NavVault.IsChecked = !fullScreenTerminal && section == "vault";
            NavSettings.IsChecked = !fullScreenTerminal && section == "settings";
        }
        finally
        {
            _suppressNavEvent = false;
        }
    }

    public void UpdateBadges(int totalContainers, int pendingApprovals, bool vaultUnlocked)
    {
        BadgeContainers.Visibility = totalContainers > 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtContainersBadge.Text = totalContainers.ToString();

        if (pendingApprovals > 0)
        {
            BadgeAiPending.Visibility = Visibility.Visible;
            TxtAiPending.Text = pendingApprovals.ToString();
            DotAiOnline.Visibility = Visibility.Collapsed;
        }
        else
        {
            BadgeAiPending.Visibility = Visibility.Collapsed;
            DotAiOnline.Visibility = Visibility.Visible;
        }

        DotVaultStatus.Fill = (Brush)FindResource(vaultUnlocked ? "SuccessBrush" : "WarningBrush");
    }

    public void UpdateData(
        List<HostItem> hosts,
        Dictionary<string, HostSnapshot> snapshots,
        string? inspectingHostId,
        bool showQuickDevices,
        List<SidebarTerminalEntry> terminals,
        string? activeFullScreenTermId)
    {
        _hosts = hosts;
        _snapshots = snapshots;
        _inspectingHostId = inspectingHostId;
        _showQuickDevices = showQuickDevices;
        _terminals = terminals;
        _activeFullScreenTermId = activeFullScreenTermId;

        RenderTerminals();
        RenderQuickDevices();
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
        TxtTerminalsHeader.Text = $"活跃终端（{_terminals.Count}）";

        foreach (var term in _terminals)
        {
            bool selected = term.Id == _activeFullScreenTermId;
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6.5, 8, 6.5),
                Margin = new Thickness(0, 1, 0, 1),
                Cursor = Cursors.Hand,
                Background = selected ? (Brush)FindResource("NavActiveBrush") : Brushes.Transparent
            };

            var dock = new DockPanel();
            var closeBtn = new TextBlock
            {
                Text = "×",
                FontSize = 13,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 2, 0),
                Cursor = Cursors.Hand,
                ToolTip = "关闭终端"
            };
            closeBtn.MouseLeftButtonDown += (_, ev) =>
            {
                ev.Handled = true;
                TerminalCloseRequested?.Invoke(term.Id);
            };
            DockPanel.SetDock(closeBtn, Dock.Right);
            dock.Children.Add(closeBtn);

            var dot = new Ellipse
            {
                Width = 6.5,
                Height = 6.5,
                Fill = (Brush)FindResource("SuccessBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            DockPanel.SetDock(dot, Dock.Left);
            dock.Children.Add(dot);

            dock.Children.Add(new TextBlock
            {
                Text = term.Title,
                FontSize = 12.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = (Brush)FindResource(selected ? "TextPrimaryBrush" : "TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            row.Child = dock;
            var termCtx = new ContextMenu();
            Brush iconBrush = (Brush)FindResource("TextSecondaryBrush");
            Brush dangerBrush = (Brush)FindResource("DangerBrush");
            termCtx.Items.Add(HostContextMenuFactory.MakeItem("切换到此终端", "Terminal", iconBrush, () => TerminalSelected?.Invoke(term.Id)));
            var closeMi = HostContextMenuFactory.MakeItem("关闭终端", "Close", dangerBrush, () => TerminalCloseRequested?.Invoke(term.Id));
            closeMi.Foreground = dangerBrush;
            termCtx.Items.Add(closeMi);
            row.ContextMenu = termCtx;
            row.MouseEnter += (_, _) => { if (!selected) row.Background = (Brush)FindResource("NavHoverBrush"); };
            row.MouseLeave += (_, _) => { if (!selected) row.Background = Brushes.Transparent; };
            row.MouseLeftButtonDown += (_, _) => TerminalSelected?.Invoke(term.Id);
            TerminalsPanel.Children.Add(row);
        }
    }

    private void RenderQuickDevices()
    {
        DevicesPanel.Children.Clear();
        if (!_showQuickDevices || _hosts.Count == 0)
        {
            DevicesSection.Visibility = Visibility.Collapsed;
            return;
        }

        DevicesSection.Visibility = Visibility.Visible;
        TxtDevicesHeader.Text = $"设备列表（{_hosts.Count}）";
        BtnBackOverview.Visibility = _inspectingHostId is not null ? Visibility.Visible : Visibility.Collapsed;

        var ordered = _hosts
            .OrderByDescending(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable)
            .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var host in ordered)
        {
            bool selected = _activeFullScreenTermId is null && host.Id == _inspectingHostId;
            _snapshots.TryGetValue(host.Id, out var snap);

            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6.5, 10, 6.5),
                Margin = new Thickness(0, 1, 0, 1),
                Cursor = Cursors.Hand,
                AllowDrop = true,
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Background = selected ? (Brush)FindResource("NavActiveBrush") : Brushes.Transparent
            };
            if (_menuCallbacks is not null)
                row.ContextMenu = HostContextMenuFactory.Build(this, host, _menuCallbacks);

            var dock = new DockPanel();
            if (snap?.ActiveEndpoint is not null && snap.Reachable)
            {
                string sev = DisplayFormatters.RttSeverity(snap.ActiveEndpoint.RttMs);
                string fgKey = sev switch { "ok" => "SuccessBrush", "warn" => "WarningBrush", "danger" => "DangerBrush", _ => "TextMutedBrush" };
                var rttText = new TextBlock
                {
                    Text = $"{snap.ActiveEndpoint.RttMs}ms",
                    FontSize = 10.5,
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    Foreground = (Brush)FindResource(fgKey),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                DockPanel.SetDock(rttText, Dock.Right);
                dock.Children.Add(rttText);
            }
            else if (snap is not null && !snap.Reachable)
            {
                var offText = new TextBlock
                {
                    Text = "离线",
                    FontSize = 10.5,
                    Foreground = (Brush)FindResource("WarningBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                DockPanel.SetDock(offText, Dock.Right);
                dock.Children.Add(offText);
            }

            Brush dotBrush = snap is null
                ? (Brush)FindResource("TextMutedBrush")
                : snap.Reachable
                    ? (Brush)FindResource("SuccessBrush")
                    : (Brush)FindResource("WarningBrush");

            var dot = new Ellipse
            {
                Width = 6.5,
                Height = 6.5,
                Fill = dotBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            DockPanel.SetDock(dot, Dock.Left);
            dock.Children.Add(dot);

            dock.Children.Add(new TextBlock
            {
                Text = host.Name,
                FontSize = 12.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = (Brush)FindResource(selected ? "TextPrimaryBrush" : "TextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            row.Child = dock;
            row.MouseEnter += (_, _) => { if (!selected) row.Background = (Brush)FindResource("NavHoverBrush"); };
            row.MouseLeave += (_, _) => { if (!selected) row.Background = Brushes.Transparent; };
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
                    row.Background = (Brush)FindResource("AccentSoftBrush");
                    row.BorderBrush = (Brush)FindResource("AccentBrush");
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
                row.Background = selected ? (Brush)FindResource("NavActiveBrush") : Brushes.Transparent;
                row.BorderBrush = Brushes.Transparent;
            };
            row.Drop += (_, e) =>
            {
                row.Background = selected ? (Brush)FindResource("NavActiveBrush") : Brushes.Transparent;
                row.BorderBrush = Brushes.Transparent;
                if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                {
                    e.Handled = true;
                    FilesDroppedOnHost?.Invoke(host, files);
                }
            };

            DevicesPanel.Children.Add(row);
        }
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressNavEvent) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
            SectionSelected?.Invoke(tag);
    }

    private void OnToggleSidebarClick(object sender, RoutedEventArgs e) => ToggleSidebarRequested?.Invoke();
    private void OnBackOverviewClick(object sender, RoutedEventArgs e) => BackToOverviewRequested?.Invoke();
    private void OnAiActivityClick(object sender, RoutedEventArgs e) => AiActivityRequested?.Invoke();
    private void OnTopDragMouseDown(object sender, MouseButtonEventArgs e) => DragWindowRequested?.Invoke(e);
}
