using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class ContainersView : UserControl
{
    private DaemonClient? _client;
    private HostItem? _host;
    private List<ContainerSummary> _containers = new();
    private string _stateFilter = "all";
    private string? _lastInspectRawJson;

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
        TxtHeader.Text = host is null ? "Docker 容器" : $"Docker 容器 · {host.Name}";
        TxtSub.Text = $"运行中 {running} / 共 {_containers.Count} 个容器";
        RenderList();
    }

    public void LoadQaInspect(string title, string rawJson)
    {
        TxtInspectTitle.Text = title;
        _lastInspectRawJson = rawJson;
        RenderStructuredInspect(rawJson);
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
                    Text = _containers.Count == 0 ? "当前主机未检测到 Docker 容器。" : "没有匹配筛选条件的容器。",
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
            Padding = new Thickness(14, 10, 14, 10),
            ContextMenu = BuildContainerContextMenu(c, running)
        };
        card.MouseEnter += (_, _) =>
        {
            card.Background = (Brush)FindResource("SurfaceHoverBrush");
            card.BorderBrush = (Brush)FindResource("BorderStrongBrush");
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = (Brush)FindResource("SurfaceBgBrush");
            card.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
        };

        var dock = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        AddActionBtn(actions, "详情", () => InspectContainerAsync(c));
        if (running)
        {
            AddActionBtn(actions, "重启", () => RunContainerActionAsync(c, "restart"));
            AddActionBtn(actions, "停止", () => RunContainerActionAsync(c, "stop"));
        }
        else
        {
            AddActionBtn(actions, "启动", () => RunContainerActionAsync(c, "start"));
        }
        AddActionBtn(actions, "日志", () => OpenLogsAsync(c));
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
                Text = running ? "运行中" : "已停止", FontSize = 10, FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource(running ? "SuccessBrush" : "WarningBrush")
            }
        });
        info.Children.Add(titleRow);

        string details = $"{c.Image} · {c.Status}";
        string? mem = c.EffectiveMemoryDisplay;
        if (c.CpuPercent is not null || !string.IsNullOrWhiteSpace(mem))
            details += $" · CPU {c.CpuPercent ?? 0:F1}%" + (string.IsNullOrWhiteSpace(mem) ? "" : $" · {mem}");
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

    private void RenderStructuredInspect(string rawJson)
    {
        InspectContentPanel.Children.Clear();
        ContainerInspectInfoModel? info = null;
        try { info = JsonSerializer.Deserialize<ContainerInspectInfoModel>(rawJson, PorticoJson.Options); }
        catch { }

        if (info is null || (string.IsNullOrWhiteSpace(info.Image) && info.Mounts.Count == 0 && info.PortBindings.Count == 0 && info.NetworkEndpoints.Count == 0 && info.GpuMemoryMb is null))
        {
            InspectContentPanel.Children.Add(new TextBox
            {
                Text = rawJson, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Foreground = (Brush)FindResource("TextSecondaryBrush"),
                FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 11.5
            });
            return;
        }

        // Top badges (Restart policy, Size, GPU VRAM)
        var badges = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        if (!string.IsNullOrWhiteSpace(info.RestartPolicy))
            badges.Children.Add(BuildInspectPill($"重启策略: {info.RestartPolicy}", "SurfaceAltBgBrush", "TextSecondaryBrush"));
        if (!string.IsNullOrWhiteSpace(info.SizeDisplay))
            badges.Children.Add(BuildInspectPill($"磁盘: {info.SizeDisplay}", "SurfaceAltBgBrush", "TextSecondaryBrush"));
        if (info.GpuMemoryMb is > 0)
            badges.Children.Add(BuildInspectPill($"GPU 显存: {info.GpuMemoryMb} MiB", "SuccessSoftBrush", "GpuAccentBrush"));
        if (badges.Children.Count > 0)
            InspectContentPanel.Children.Add(badges);

        AddInspectSectionHeader("基础配置");
        if (!string.IsNullOrWhiteSpace(info.Image)) AddInspectKv("镜像", info.Image);
        if (!string.IsNullOrWhiteSpace(info.FullId)) AddInspectKv("容器 ID", info.FullId.Length > 20 ? info.FullId[..20] : info.FullId);
        if (!string.IsNullOrWhiteSpace(info.Command)) AddInspectKv("启动命令", info.Command);
        if (!string.IsNullOrWhiteSpace(info.WorkingDir)) AddInspectKv("工作目录", info.WorkingDir);
        if (!string.IsNullOrWhiteSpace(info.ComposeProject))
            AddInspectKv("Compose", string.IsNullOrWhiteSpace(info.ComposeDir) ? info.ComposeProject : $"{info.ComposeProject} ({info.ComposeDir})");
        if (!string.IsNullOrWhiteSpace(info.StartedAt)) AddInspectKv("启动时间", info.StartedAt);

        if (info.PortBindings.Count > 0)
        {
            AddInspectSectionHeader($"端口映射 ({info.PortBindings.Count})");
            var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            foreach (var p in info.PortBindings)
            {
                string hostPart = string.IsNullOrWhiteSpace(p.HostIp) ? $"{p.HostPort}" : $"{p.HostIp}:{p.HostPort}";
                string text = $"{hostPart} → {p.ContainerPort}";
                var pill = BuildInspectPill(text, "SurfaceAltBgBrush", "TextPrimaryBrush", clickableCopy: text);
                wrap.Children.Add(pill);
            }
            InspectContentPanel.Children.Add(wrap);
        }

        if (info.Mounts.Count > 0)
        {
            AddInspectSectionHeader($"挂载卷 ({info.Mounts.Count})");
            foreach (var m in info.Mounts)
            {
                var box = new Border
                {
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(9, 7, 9, 7),
                    Margin = new Thickness(0, 0, 0, 6),
                    Background = (Brush)FindResource("SurfaceAltBgBrush")
                };
                var sp = new StackPanel();
                var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 3) };
                top.Children.Add(BuildInspectPill(m.ReadWrite ? "RW" : "RO", m.ReadWrite ? "SuccessSoftBrush" : "WarningSoftBrush", m.ReadWrite ? "SuccessBrush" : "WarningBrush"));
                top.Children.Add(new TextBlock
                {
                    Text = m.MountType, FontSize = 10.5, FontFamily = (FontFamily)FindResource("MonoFont"),
                    Foreground = (Brush)FindResource("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center
                });
                sp.Children.Add(top);
                sp.Children.Add(new TextBlock
                {
                    Text = $"{m.Source}\n→ {m.Destination}",
                    FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 11,
                    Foreground = (Brush)FindResource("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap
                });
                box.Child = sp;
                InspectContentPanel.Children.Add(box);
            }
        }

        if (info.NetworkEndpoints.Count > 0 || info.Networks.Count > 0)
        {
            AddInspectSectionHeader("网络配置");
            if (info.NetworkEndpoints.Count > 0)
            {
                foreach (var n in info.NetworkEndpoints)
                {
                    string gw = string.IsNullOrWhiteSpace(n.Gateway) ? "" : $" · 网关 {n.Gateway}";
                    AddInspectKv(n.Network, $"{n.IpAddress}{gw}");
                }
            }
            else
            {
                AddInspectKv("所属网络", string.Join(", ", info.Networks));
            }
        }
    }

    private void AddInspectSectionHeader(string title)
    {
        InspectContentPanel.Children.Add(new TextBlock
        {
            Text = title, FontSize = 11.5, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextSecondaryBrush"), Margin = new Thickness(0, 8, 0, 6)
        });
    }

    private void AddInspectKv(string label, string value)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 10.5, Foreground = (Brush)FindResource("TextMutedBrush") });
        var valBlock = new TextBlock
        {
            Text = value, FontSize = 11.5, FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 1.5, 0, 0), Cursor = Cursors.Hand, ToolTip = "点击复制"
        };
        valBlock.MouseLeftButtonDown += (_, _) => { Clipboard.SetText(value); ToastRequested?.Invoke($"已复制 {label}"); };
        sp.Children.Add(valBlock);
        InspectContentPanel.Children.Add(sp);
    }

    private Border BuildInspectPill(string text, string bgKey, string fgKey, string? clickableCopy = null)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(7), Padding = new Thickness(7, 2.5, 7, 2.5),
            Margin = new Thickness(0, 0, 5, 5), Background = (Brush)FindResource(bgKey),
            Cursor = clickableCopy is not null ? Cursors.Hand : Cursors.Arrow,
            ToolTip = clickableCopy is not null ? "点击复制" : null,
            Child = new TextBlock
            {
                Text = text, FontSize = 10.5, FontWeight = FontWeights.Medium,
                FontFamily = (FontFamily)FindResource("MonoFont"), Foreground = (Brush)FindResource(fgKey)
            }
        };
        if (clickableCopy is not null)
            b.MouseLeftButtonDown += (_, _) => { Clipboard.SetText(clickableCopy); ToastRequested?.Invoke($"已复制 {clickableCopy}"); };
        return b;
    }

    private ContextMenu BuildContainerContextMenu(ContainerSummary c, bool running)
    {
        var menu = new ContextMenu();
        Brush iconBrush = (Brush)FindResource("TextSecondaryBrush");
        menu.Items.Add(HostContextMenuFactory.MakeItem("查看容器详情 (Inspect)", "Eye", iconBrush, () => _ = InspectContainerAsync(c)));
        menu.Items.Add(HostContextMenuFactory.MakeItem("打开终端查看日志", "Terminal", iconBrush, () => _ = OpenLogsAsync(c)));
        menu.Items.Add(new Separator());
        if (running)
        {
            menu.Items.Add(HostContextMenuFactory.MakeItem("重启容器", "Refresh", iconBrush, () => _ = RunContainerActionAsync(c, "restart")));
            menu.Items.Add(HostContextMenuFactory.MakeItem("停止容器", "Close", (Brush)FindResource("DangerBrush"), () => _ = RunContainerActionAsync(c, "stop")));
        }
        else
        {
            menu.Items.Add(HostContextMenuFactory.MakeItem("启动容器", "Plus", (Brush)FindResource("SuccessBrush"), () => _ = RunContainerActionAsync(c, "start")));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(HostContextMenuFactory.MakeItem("复制容器名称", "Copy", iconBrush, () => { Clipboard.SetText(c.Name); ToastRequested?.Invoke($"已复制容器名 {c.Name}"); }));
        menu.Items.Add(HostContextMenuFactory.MakeItem("复制容器 ID", "Link", iconBrush, () => { Clipboard.SetText(c.Id); ToastRequested?.Invoke($"已复制 ID {c.Id}"); }));
        return menu;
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
            string raw = res?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}";
            TxtInspectTitle.Text = $"容器详情 · {c.Name}";
            _lastInspectRawJson = raw;
            RenderStructuredInspect(raw);
            InspectDrawer.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { ToastRequested?.Invoke($"获取容器详情失败: {ex.Message}"); }
    }

    private async Task RunContainerActionAsync(ContainerSummary c, string action)
    {
        if (_client is null || _host is null) return;
        string verbCn = action switch { "start" => "启动", "stop" => "停止", "restart" => "重启", _ => action };
        try
        {
            await _client.CallRawAsync("docker.action", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["container_id"] = string.IsNullOrWhiteSpace(c.Id) ? c.Name : c.Id,
                ["action"] = action
            });
            ToastRequested?.Invoke($"容器「{c.Name}」已{verbCn}");
            RefreshHostRequested?.Invoke();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"容器{verbCn}失败: {ex.Message}"); }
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
            ToastRequested?.Invoke($"已在终端打开 {c.Name} 实时日志");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"打开容器日志失败: {ex.Message}"); }
    }

    private void OnCopyInspectJsonClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastInspectRawJson))
        {
            Clipboard.SetText(_lastInspectRawJson);
            ToastRequested?.Invoke("已复制容器 Inspect JSON");
        }
    }

    private void OnCloseInspectClick(object sender, RoutedEventArgs e) => InspectDrawer.Visibility = Visibility.Collapsed;
    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshHostRequested?.Invoke();
}
