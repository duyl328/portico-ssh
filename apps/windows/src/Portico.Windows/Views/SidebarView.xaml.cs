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

public sealed record SidebarTerminalEntry(string Id, string Title, string HostId);

public partial class SidebarView : UserControl
{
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

    public void SetHostMenuCallbacks(HostMenuCallbacks callbacks)
    {
        _menuCallbacks = callbacks;
        if (_hosts.Count > 0) RenderQuickDevices();
    }

    public SidebarView()
    {
        InitializeComponent();
    }

    public void SetPaneExpanded(bool expanded)
    {
        Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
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
        TxtTerminalsHeader.Text = $"活跃会话（{_terminals.Count}）";

        foreach (var term in _terminals)
        {
            bool selected = term.Id == _activeFullScreenTermId;
            var row = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 6, 8, 6),
                Margin = new Thickness(0, 1, 0, 1),
                Cursor = Cursors.Hand
            };
            ApplyRowBackground(row, selected, hovered: false);

            var dock = new DockPanel();

            // Right side: online green dot (#10B981) at rest; close × button appears cleanly on hover
            var dot = new Ellipse
            {
                Width = 6.5,
                Height = 6.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 2, 0)
            };
            dot.SetResourceReference(Shape.FillProperty, "StatusOnlineBrush");

            var closeBtn = new Wpf.Ui.Controls.Button
            {
                Appearance = ControlAppearance.Transparent,
                BorderThickness = new Thickness(0),
                Width = 20,
                Height = 20,
                Padding = new Thickness(0),
                Icon = new SymbolIcon(SymbolRegular.Dismiss12),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                Visibility = Visibility.Collapsed,
                ToolTip = "关闭会话"
            };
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
            termIcon.SetResourceReference(Control.ForegroundProperty, selected ? "TextPrimaryBrush" : "TextSecondaryBrush");
            DockPanel.SetDock(termIcon, Dock.Left);
            dock.Children.Add(termIcon);

            var title = new System.Windows.Controls.TextBlock
            {
                Text = term.Title,
                FontSize = 12.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, selected ? "TextPrimaryBrush" : "TextBodyBrush");
            dock.Children.Add(title);

            row.Child = dock;
            var termCtx = new ContextMenu();
            var iconBrush = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray;
            var dangerBrush = TryFindResource("BadgeDangerFgBrush") as Brush ?? Brushes.Red;
            termCtx.Items.Add(HostContextMenuFactory.MakeItem("切换到此终端", "Terminal", iconBrush, () => TerminalSelected?.Invoke(term.Id)));
            var closeMi = HostContextMenuFactory.MakeItem("关闭终端", "Close", dangerBrush, () => TerminalCloseRequested?.Invoke(term.Id));
            closeMi.SetResourceReference(Control.ForegroundProperty, "BadgeDangerFgBrush");
            termCtx.Items.Add(closeMi);
            row.ContextMenu = termCtx;

            row.MouseEnter += (_, _) =>
            {
                if (!selected) ApplyRowBackground(row, false, hovered: true);
                dot.Visibility = Visibility.Collapsed;
                closeBtn.Visibility = Visibility.Visible;
            };
            row.MouseLeave += (_, _) =>
            {
                if (!selected) ApplyRowBackground(row, false, hovered: false);
                closeBtn.Visibility = Visibility.Collapsed;
                dot.Visibility = Visibility.Visible;
            };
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
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 6, 8, 6),
                Margin = new Thickness(0, 1, 0, 1),
                Cursor = Cursors.Hand,
                AllowDrop = true,
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent
            };
            ApplyRowBackground(row, selected, hovered: false);

            if (_menuCallbacks is not null)
                row.ContextMenu = HostContextMenuFactory.Build(this, host, _menuCallbacks);

            var dock = new DockPanel();
            if (snap?.ActiveEndpoint is not null && snap.Reachable)
            {
                string sev = DisplayFormatters.RttSeverity(snap.ActiveEndpoint.RttMs);
                string fgKey = sev switch
                {
                    "ok" => "BadgeSuccessFgBrush",
                    "warn" => "BadgeWarnFgBrush",
                    "danger" => "BadgeDangerFgBrush",
                    _ => "TextTertiaryBrush"
                };
                var rttText = new System.Windows.Controls.TextBlock
                {
                    Text = $"{snap.ActiveEndpoint.RttMs}ms",
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                Typography.SetNumeralAlignment(rttText, FontNumeralAlignment.Tabular);
                rttText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
                DockPanel.SetDock(rttText, Dock.Right);
                dock.Children.Add(rttText);
            }
            else if (snap is not null && !snap.Reachable)
            {
                var offText = new System.Windows.Controls.TextBlock
                {
                    Text = snap.AuthGuidance is not null ? "待认证" : "离线",
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                offText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "BadgeWarnFgBrush");
                DockPanel.SetDock(offText, Dock.Right);
                dock.Children.Add(offText);
            }

            string dotKey = snap is null
                ? "TextTertiaryBrush"
                : snap.Reachable
                    ? "StatusOnlineBrush"
                    : "ActionAmberBrush";

            var dot = new Ellipse
            {
                Width = 6.5,
                Height = 6.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            dot.SetResourceReference(Shape.FillProperty, dotKey);
            DockPanel.SetDock(dot, Dock.Left);
            dock.Children.Add(dot);

            var hostLabel = new System.Windows.Controls.TextBlock
            {
                Text = host.Name,
                FontSize = 12.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            hostLabel.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, selected ? "TextPrimaryBrush" : "TextBodyBrush");
            dock.Children.Add(hostLabel);

            row.Child = dock;
            row.MouseEnter += (_, _) => { if (!selected) ApplyRowBackground(row, false, hovered: true); };
            row.MouseLeave += (_, _) => { if (!selected) ApplyRowBackground(row, false, hovered: false); };
            row.MouseLeftButtonDown += (_, args) =>
            {
                if (args.ClickCount >= 2) HostActivated?.Invoke(host);
                else HostSelected?.Invoke(host.Id);
            };
            row.ToolTip = $"单击查看 {host.Name} 详情 · 双击直接打开终端 · 拖入文件直传";
            row.DragEnter += (_, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    e.Effects = DragDropEffects.Copy;
                    row.BorderThickness = new Thickness(1.5);
                    row.SetResourceReference(Border.BackgroundProperty, "NavSelectedBgBrush");
                    row.SetResourceReference(Border.BorderBrushProperty, "NavAccentBarBrush");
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

            DevicesPanel.Children.Add(row);
        }
    }

    private static void ApplyRowBackground(Border row, bool selected, bool hovered)
    {
        if (selected)
            row.SetResourceReference(Border.BackgroundProperty, "NavSelectedBgBrush");
        else if (hovered)
            row.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush");
        else
            row.Background = Brushes.Transparent;
    }

    private void OnBackOverviewClick(object sender, RoutedEventArgs e) => BackToOverviewRequested?.Invoke();
}
