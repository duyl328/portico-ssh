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
    private sealed record HostContainerGroup(HostItem Host, HostSnapshot? Snapshot, List<ContainerSummary> Containers);

    private DaemonClient? _client;
    private List<HostItem> _hosts = new();
    private Dictionary<string, HostSnapshot> _snapshots = new();
    private readonly HashSet<string> _collapsedHostIds = new();
    private string _stateFilter = "all";
    private string? _lastInspectRawJson;
    private HostItem? _inspectHost;

    public event Action? RefreshHostRequested;
    public event Action<string>? RefreshSingleHostRequested;
    public event Action<string>? ToastRequested;
    public event Action<HostItem, string, string>? OpenContainerTerminalRequested;
    public event Action<HostItem>? OpenHostDetailRequested;
    public event Action<HostItem>? OpenPortForwardRequested;

    public ContainersView()
    {
        InitializeComponent();
    }

    public void Attach(DaemonClient client) => _client = client;

    public void UpdateData(IReadOnlyList<HostItem> hosts, IReadOnlyDictionary<string, HostSnapshot> snapshots)
    {
        _hosts = hosts.ToList();
        _snapshots = new Dictionary<string, HostSnapshot>(snapshots);

        int totalContainers = 0;
        int runningContainers = 0;
        int dockerHostCount = 0;
        foreach (var h in _hosts)
        {
            if (_snapshots.TryGetValue(h.Id, out var snap) && snap.Containers.Count > 0)
            {
                dockerHostCount++;
                totalContainers += snap.Containers.Count;
                runningContainers += snap.Containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase));
            }
        }

        TxtHeader.Text = "Docker 容器";
        TxtSub.Text = dockerHostCount > 0
            ? $"跨 {dockerHostCount} 台主机聚合 · 运行中 {runningContainers} / 共 {totalContainers} 个容器"
            : "跨主机 Docker 聚合控制面（支持一键进入 Shell、实时日志与详情检查）";
        RenderList();
    }

    public void UpdateData(HostItem? host, HostSnapshot? snap)
    {
        if (host is null)
        {
            UpdateData(Array.Empty<HostItem>(), new Dictionary<string, HostSnapshot>());
            return;
        }
        var map = new Dictionary<string, HostSnapshot>();
        if (snap is not null) map[host.Id] = snap;
        UpdateData([host], map);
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

        var groups = new List<HostContainerGroup>();
        int rawTotal = 0;

        foreach (var h in _hosts)
        {
            _snapshots.TryGetValue(h.Id, out var snap);
            var list = snap?.Containers ?? [];
            rawTotal += list.Count;
            if (list.Count == 0) continue;

            bool hostMatched = !string.IsNullOrEmpty(q) && (
                h.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.Endpoints.Any(e => e.Address.Contains(q, StringComparison.OrdinalIgnoreCase)));

            var filtered = list.Where(c =>
            {
                bool running = c.State.Equals("running", StringComparison.OrdinalIgnoreCase);
                if (_stateFilter == "running" && !running) return false;
                if (_stateFilter == "stopped" && running) return false;
                if (string.IsNullOrEmpty(q) || hostMatched) return true;
                return c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || c.Image.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || c.State.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || c.Status.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || c.Id.Contains(q, StringComparison.OrdinalIgnoreCase);
            })
            .OrderByDescending(x => x.State.Equals("running", StringComparison.OrdinalIgnoreCase))
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

            if (filtered.Count > 0)
                groups.Add(new HostContainerGroup(h, snap, filtered));
        }

        if (groups.Count == 0)
        {
            ContainersPanel.Children.Add(new Border
            {
                Style = (Style)FindResource("CardBorder"),
                Child = new TextBlock
                {
                    Text = rawTotal == 0 ? "当前在线主机未检测到 Docker 容器。" : "没有匹配筛选条件的容器。",
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    FontSize = 12.5
                }
            });
            return;
        }

        foreach (var grp in groups)
            ContainersPanel.Children.Add(BuildHostGroupCard(grp));
    }

    private Border BuildHostGroupCard(HostContainerGroup grp)
    {
        bool collapsed = _collapsedHostIds.Contains(grp.Host.Id);
        int running = grp.Containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase));
        int exited = grp.Containers.Count - running;

        var outer = new Border
        {
            Style = (Style)FindResource("CardBorder"),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10)
        };

        var root = new StackPanel();
        var header = new DockPanel { Cursor = Cursors.Hand };

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnDetail = new Button
        {
            Content = "主机详情",
            Style = (Style)FindResource("SecondaryButton"),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            FontSize = 11,
            Margin = new Thickness(0, 0, 6, 0)
        };
        btnDetail.Click += (s, e) => { e.Handled = true; OpenHostDetailRequested?.Invoke(grp.Host); };
        rightBtns.Children.Add(btnDetail);

        var btnRefreshHost = new Button
        {
            Content = "刷新",
            Style = (Style)FindResource("SecondaryButton"),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            FontSize = 11
        };
        btnRefreshHost.Click += (s, e) => { e.Handled = true; RefreshSingleHostRequested?.Invoke(grp.Host.Id); };
        rightBtns.Children.Add(btnRefreshHost);
        DockPanel.SetDock(rightBtns, Dock.Right);
        header.Children.Add(rightBtns);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock
        {
            Text = collapsed ? "▸" : "▾",
            FontSize = 12,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        left.Children.Add(OsBadgeFactory.Create(grp.Snapshot?.System?.OsName ?? grp.Host.Profile.OsHint, 16));
        left.Children.Add(new TextBlock
        {
            Text = grp.Host.Name,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            Margin = new Thickness(7, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        left.Children.Add(BuildInspectPill($"{running}/{grp.Containers.Count} 运行", "SuccessSoftBrush", "SuccessBrush"));
        if (exited > 0)
            left.Children.Add(BuildInspectPill($"{exited} 停止", "WarningSoftBrush", "WarningBrush"));
        string ep = grp.Snapshot?.ActiveEndpoint?.Address ?? grp.Host.Endpoints.FirstOrDefault()?.Address ?? "";
        if (!string.IsNullOrWhiteSpace(ep))
        {
            left.Children.Add(new TextBlock
            {
                Text = ep,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        header.Children.Add(left);
        header.MouseLeftButtonUp += (_, _) =>
        {
            if (_collapsedHostIds.Contains(grp.Host.Id)) _collapsedHostIds.Remove(grp.Host.Id);
            else _collapsedHostIds.Add(grp.Host.Id);
            RenderList();
        };
        root.Children.Add(header);

        if (!collapsed)
        {
            root.Children.Add(new Border
            {
                Height = 1,
                Background = (Brush)FindResource("BorderSubtleBrush"),
                Margin = new Thickness(0, 9, 0, 8)
            });
            foreach (var c in grp.Containers)
                root.Children.Add(BuildRow(grp.Host, c));
        }

        outer.Child = root;
        return outer;
    }

    private Border BuildRow(HostItem host, ContainerSummary c)
    {
        bool running = c.State.Equals("running", StringComparison.OrdinalIgnoreCase);
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)FindResource("BorderSubtleBrush"),
            Background = (Brush)FindResource("SurfaceAltBgBrush"),
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(12, 8.5, 12, 8.5),
            ContextMenu = BuildContainerContextMenu(host, c, running)
        };
        card.MouseEnter += (_, _) =>
        {
            card.Background = (Brush)FindResource("SurfaceHoverBrush");
            card.BorderBrush = (Brush)FindResource("BorderStrongBrush");
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = (Brush)FindResource("SurfaceAltBgBrush");
            card.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
        };

        var dock = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (running)
            AddActionBtn(actions, "Shell", () => OpenContainerShellAsync(host, c));
        AddActionBtn(actions, "日志", () => OpenEmbeddedLogsAsync(host, c));
        AddActionBtn(actions, "详情", () => InspectContainerAsync(host, c));
        if (running)
        {
            AddActionBtn(actions, "重启", () => RunContainerActionAsync(host, c, "restart"));
            AddActionBtn(actions, "停止", () => RunContainerActionAsync(host, c, "stop"));
        }
        else
        {
            AddActionBtn(actions, "启动", () => RunContainerActionAsync(host, c, "start"));
        }
        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var info = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = c.Name, FontWeight = FontWeights.SemiBold, FontSize = 13,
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
        if (!string.IsNullOrWhiteSpace(info.ComposeDir) && _inspectHost is not null)
        {
            var hostRef = _inspectHost;
            string dir = info.ComposeDir;
            var btnComposeDir = new Button
            {
                Content = "在编排目录打开终端",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 8)
            };
            btnComposeDir.Click += (_, _) => OpenContainerTerminalRequested?.Invoke(hostRef, $"cd '{dir.Replace("'", "'\\''")}' && exec \"${{SHELL:-/bin/sh}}\" -l", $"{hostRef.Name} · compose");
            InspectContentPanel.Children.Add(btnComposeDir);
        }
        if (!string.IsNullOrWhiteSpace(info.StartedAt)) AddInspectKv("启动时间", info.StartedAt);

        if (info.PortBindings.Count > 0)
        {
            AddInspectSectionHeader($"端口映射 ({info.PortBindings.Count})");
            var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            foreach (var p in info.PortBindings)
            {
                string hostPart = string.IsNullOrWhiteSpace(p.HostIp) ? $"{p.HostPort}" : $"{p.HostIp}:{p.HostPort}";
                string text = $"{hostPart} → {p.ContainerPort}";
                wrap.Children.Add(BuildInspectPill(text, "SurfaceAltBgBrush", "TextPrimaryBrush", clickableCopy: text));
            }
            InspectContentPanel.Children.Add(wrap);
            if (_inspectHost is not null)
            {
                var hostRef = _inspectHost;
                var btnFwd = new Button
                {
                    Content = "配置端口转发…",
                    Style = (Style)FindResource("SecondaryButton"),
                    Padding = new Thickness(9, 3, 9, 3),
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                btnFwd.Click += (_, _) => OpenPortForwardRequested?.Invoke(hostRef);
                InspectContentPanel.Children.Add(btnFwd);
            }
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
            Margin = new Thickness(0, 0, 5, 0), Background = (Brush)FindResource(bgKey),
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

    private ContextMenu BuildContainerContextMenu(HostItem host, ContainerSummary c, bool running)
    {
        var menu = new ContextMenu();
        Brush iconBrush = (Brush)FindResource("TextSecondaryBrush");
        if (running)
            menu.Items.Add(HostContextMenuFactory.MakeItem("进入容器交互 Shell (docker exec)", "Terminal", iconBrush, () => _ = OpenContainerShellAsync(host, c)));
        menu.Items.Add(HostContextMenuFactory.MakeItem("内嵌终端查看实时日志", "Terminal", iconBrush, () => _ = OpenEmbeddedLogsAsync(host, c)));
        menu.Items.Add(HostContextMenuFactory.MakeItem("外部终端查看日志", "External", iconBrush, () => _ = OpenExternalLogsAsync(host, c)));
        menu.Items.Add(HostContextMenuFactory.MakeItem("查看容器详情 (Inspect)", "Eye", iconBrush, () => _ = InspectContainerAsync(host, c)));
        menu.Items.Add(HostContextMenuFactory.MakeItem("配置宿主机端口转发", "Link", iconBrush, () => OpenPortForwardRequested?.Invoke(host)));
        menu.Items.Add(new Separator());
        if (running)
        {
            menu.Items.Add(HostContextMenuFactory.MakeItem("重启容器", "Refresh", iconBrush, () => _ = RunContainerActionAsync(host, c, "restart")));
            menu.Items.Add(HostContextMenuFactory.MakeItem("停止容器", "Close", (Brush)FindResource("DangerBrush"), () => _ = RunContainerActionAsync(host, c, "stop")));
        }
        else
        {
            menu.Items.Add(HostContextMenuFactory.MakeItem("启动容器", "Plus", (Brush)FindResource("SuccessBrush"), () => _ = RunContainerActionAsync(host, c, "start")));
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

    private static string ShellSingleQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    public static string BuildDockerExecCommand(string containerName) =>
        $"docker exec -it {ShellSingleQuote(containerName)} sh -c 'command -v bash >/dev/null 2>&1 && exec bash || exec sh'";

    public static string BuildDockerLogsCommand(string containerName) =>
        $"docker logs --tail 100 -f {ShellSingleQuote(containerName)}";

    private Task OpenContainerShellAsync(HostItem host, ContainerSummary c)
    {
        OpenContainerTerminalRequested?.Invoke(host, BuildDockerExecCommand(c.Name), $"{c.Name} · shell");
        return Task.CompletedTask;
    }

    private Task OpenEmbeddedLogsAsync(HostItem host, ContainerSummary c)
    {
        OpenContainerTerminalRequested?.Invoke(host, BuildDockerLogsCommand(c.Name), $"{c.Name} · logs");
        return Task.CompletedTask;
    }

    private async Task InspectContainerAsync(HostItem host, ContainerSummary c)
    {
        if (_client is null) return;
        try
        {
            JsonNode? res = await _client.CallRawAsync("docker.inspect", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["container_id"] = string.IsNullOrWhiteSpace(c.Id) ? c.Name : c.Id
            });
            string raw = res?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}";
            _inspectHost = host;
            TxtInspectTitle.Text = $"容器详情 · {c.Name} ({host.Name})";
            _lastInspectRawJson = raw;
            RenderStructuredInspect(raw);
            InspectDrawer.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { ToastRequested?.Invoke($"获取容器详情失败: {ex.Message}"); }
    }

    private async Task RunContainerActionAsync(HostItem host, ContainerSummary c, string action)
    {
        if (_client is null) return;
        string verbCn = action switch { "start" => "启动", "stop" => "停止", "restart" => "重启", _ => action };
        try
        {
            await _client.CallRawAsync("docker.action", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["container_id"] = string.IsNullOrWhiteSpace(c.Id) ? c.Name : c.Id,
                ["action"] = action
            });
            ToastRequested?.Invoke($"[{host.Name}] 容器「{c.Name}」已{verbCn}");
            RefreshSingleHostRequested?.Invoke(host.Id);
        }
        catch (Exception ex) { ToastRequested?.Invoke($"容器{verbCn}失败: {ex.Message}"); }
    }

    private async Task OpenExternalLogsAsync(HostItem host, ContainerSummary c)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("host.launch_terminal", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["terminal"] = "windows_terminal",
                ["remote_command"] = BuildDockerLogsCommand(c.Name)
            });
            ToastRequested?.Invoke($"已在外部终端打开 {c.Name} 实时日志");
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
