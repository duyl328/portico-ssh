using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class ContainersView : UserControl
{
    private DaemonClient? _client;
    private HostItem? _host;
    private List<ContainerSummary> _containers = new();
    private string _stateFilter = "all";

    public event Action? RefreshHostRequested;
    public event Action<string>? ToastRequested;

    public ContainersView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client) => _client = client;

    public void UpdateData(HostItem? host, HostSnapshot? snap)
    {
        _host = host;
        _containers = snap?.Containers ?? new List<ContainerSummary>();
        int running = _containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase));
        TxtHeader.Text = host is null ? "Docker Containers" : $"Docker · {host.Name}";
        TxtSub.Text = $"{running} running / {_containers.Count} total";
        RenderList();
    }

    public void LoadQaInspect(string title, string details)
    {
        TxtInspectTitle.Text = title;
        InspectBody.Text = details;
        InspectDrawer.Visibility = Visibility.Visible;
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        FilterHint.Visibility = string.IsNullOrEmpty(FilterBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RenderList();
    }

    private void OnStateFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _stateFilter = tag;
            RenderList();
        }
    }

    private void RenderList()
    {
        ContainersPanel.Children.Clear();
        string q = (FilterBox.Text ?? "").Trim();
        var items = _containers.Where(c =>
        {
            bool running = c.State.Equals("running", StringComparison.OrdinalIgnoreCase);
            if (_stateFilter == "running" && !running) return false;
            if (_stateFilter == "stopped" && running) return false;
            if (string.IsNullOrEmpty(q)) return true;
            return c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || c.Image.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || c.State.Contains(q, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        if (items.Count == 0)
        {
            ContainersPanel.Children.Add(new Border
            {
                Style = (Style)FindResource("CardBorder"),
                Child = new TextBlock
                {
                    Text = _containers.Count == 0 ? "No Docker containers detected on this host." : "No containers match your filter.",
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    FontSize = 12.5
                }
            });
            return;
        }

        foreach (var c in items.OrderByDescending(x => x.State.Equals("running", StringComparison.OrdinalIgnoreCase))
                               .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            ContainersPanel.Children.Add(BuildRow(c));
        }
    }

    private Border BuildRow(ContainerSummary c)
    {
        bool running = c.State.Equals("running", StringComparison.OrdinalIgnoreCase);
        var card = new Border
        {
            Style = (Style)FindResource("CardBorder"),
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(14, 10, 14, 10)
        };

        var dock = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        AddActionBtn(actions, "Inspect", () => InspectContainerAsync(c));
        if (running)
        {
            AddActionBtn(actions, "Restart", () => RunContainerActionAsync(c, "restart"));
            AddActionBtn(actions, "Stop", () => RunContainerActionAsync(c, "stop"));
        }
        else
        {
            AddActionBtn(actions, "Start", () => RunContainerActionAsync(c, "start"));
        }
        AddActionBtn(actions, "Logs", () => OpenLogsAsync(c));
        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var info = new StackPanel();
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = c.Name, FontWeight = FontWeights.SemiBold, FontSize = 13.5,
            Foreground = (Brush)FindResource("TextPrimaryBrush")
        });
        titleRow.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(7, 1, 7, 1), Margin = new Thickness(8, 0, 0, 0),
            Background = (Brush)FindResource(running ? "SuccessSoftBrush" : "WarningSoftBrush"),
            Child = new TextBlock
            {
                Text = c.State.ToUpperInvariant(), FontSize = 10, FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource(running ? "SuccessBrush" : "WarningBrush")
            }
        });
        info.Children.Add(titleRow);

        string details = $"{c.Image} · {c.Status}";
        if (c.CpuPercent is not null || !string.IsNullOrWhiteSpace(c.MemoryUsage))
            details += $" · CPU {c.CpuPercent ?? 0:F1}% · {c.MemoryUsage ?? ""}";
        info.Children.Add(new TextBlock
        {
            Text = details, FontSize = 11.5, FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("TextMutedBrush"), Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        dock.Children.Add(info);

        card.Child = dock;
        return card;
    }

    private void AddActionBtn(Panel panel, string label, Func<Task> handler)
    {
        var btn = new Button
        {
            Content = label, Style = (Style)FindResource("SecondaryButton"),
            Padding = new Thickness(8, 3.5, 8, 3.5), FontSize = 11, Margin = new Thickness(5, 0, 0, 0)
        };
        btn.Click += async (_, _) =>
        {
            btn.IsEnabled = false;
            try { await handler(); }
            finally { btn.IsEnabled = true; }
        };
        panel.Children.Add(btn);
    }

    private async Task InspectContainerAsync(ContainerSummary c)
    {
        if (_client is null || _host is null) return;
        try
        {
            JsonNode? res = await _client.CallRawAsync("docker.inspect", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["container_id"] = string.IsNullOrWhiteSpace(c.Id) ? c.Name : c.Id
            });
            TxtInspectTitle.Text = $"Inspect · {c.Name}";
            InspectBody.Text = res?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "No inspect data";
            InspectDrawer.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Inspect failed: {ex.Message}"); }
    }

    private async Task RunContainerActionAsync(ContainerSummary c, string action)
    {
        if (_client is null || _host is null) return;
        try
        {
            await _client.CallRawAsync("docker.action", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["container_id"] = string.IsNullOrWhiteSpace(c.Id) ? c.Name : c.Id,
                ["action"] = action
            });
            ToastRequested?.Invoke($"Container '{c.Name}': {action} succeeded");
            RefreshHostRequested?.Invoke();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Container {action} failed: {ex.Message}"); }
    }

    private async Task OpenLogsAsync(ContainerSummary c)
    {
        if (_client is null || _host is null) return;
        try
        {
            await _client.CallRawAsync("host.launch_terminal", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["terminal"] = "windows_terminal",
                ["remote_command"] = $"docker logs --tail 100 -f {c.Name}"
            });
            ToastRequested?.Invoke($"Opened logs for {c.Name}");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"Open logs failed: {ex.Message}"); }
    }

    private void OnCloseInspectClick(object sender, RoutedEventArgs e) => InspectDrawer.Visibility = Visibility.Collapsed;
    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshHostRequested?.Invoke();
}
