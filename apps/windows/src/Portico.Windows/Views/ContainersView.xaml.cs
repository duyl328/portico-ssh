using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;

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

    public void FilterByHost(string hostName, bool exitedOnly = false)
    {
        if (exitedOnly)
        {
            _stateFilter = "stopped";
            if (RadExited is not null) RadExited.IsChecked = true;
        }
        else
        {
            _stateFilter = "all";
            if (RadAll is not null) RadAll.IsChecked = true;
        }
        if (FilterBox is not null)
            FilterBox.Text = hostName ?? "";
        RenderList();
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
            var emptyCard = CreateSurfaceCard(new Thickness(20, 24, 20, 24), new Thickness(0));
            var emptyText = new System.Windows.Controls.TextBlock
            {
                Text = rawTotal == 0 ? "当前在线主机未检测到 Docker 容器。" : "没有匹配筛选条件的容器。",
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            emptyText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
            emptyCard.Content = emptyText;
            ContainersPanel.Children.Add(emptyCard);
            return;
        }

        foreach (var grp in groups)
            ContainersPanel.Children.Add(BuildHostGroupCard(grp));
    }

    private Card BuildHostGroupCard(HostContainerGroup grp)
    {
        bool collapsed = _collapsedHostIds.Contains(grp.Host.Id);
        int running = grp.Containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase));
        int exited = grp.Containers.Count - running;

        var outer = CreateSurfaceCard(new Thickness(0), new Thickness(0, 0, 0, 12));
        var root = new StackPanel();

        var headerBorder = new Border
        {
            Padding = new Thickness(16, 12, 16, 12),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand
        };

        var header = new DockPanel();
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var btnDetail = new Wpf.Ui.Controls.Button
        {
            Content = "主机详情",
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 6, 0)
        };
        btnDetail.Click += (_, e) => { e.Handled = true; OpenHostDetailRequested?.Invoke(grp.Host); };
        rightBtns.Children.Add(btnDetail);

        var btnRefreshHost = new Wpf.Ui.Controls.Button
        {
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Icon = new SymbolIcon(SymbolRegular.ArrowClockwise20) { FontSize = 14 },
            ToolTip = $"刷新 {grp.Host.Name} 容器列表"
        };
        btnRefreshHost.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
        btnRefreshHost.Click += (_, e) => { e.Handled = true; RefreshSingleHostRequested?.Invoke(grp.Host.Id); };
        rightBtns.Children.Add(btnRefreshHost);

        DockPanel.SetDock(rightBtns, Dock.Right);
        header.Children.Add(rightBtns);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var chevron = new System.Windows.Controls.TextBlock
        {
            Text = collapsed ? "▸" : "▾",
            FontSize = 12,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        chevron.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
        left.Children.Add(chevron);

        left.Children.Add(OsBadgeFactory.Create(grp.Snapshot?.System?.OsName ?? grp.Host.Profile.OsHint, 16));

        var hostName = new System.Windows.Controls.TextBlock
        {
            Text = grp.Host.Name,
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Margin = new Thickness(7, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        hostName.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        left.Children.Add(hostName);

        left.Children.Add(BuildStatusDotPill($"{running}/{grp.Containers.Count} 运行", "LatencyPillBgBrush", "StatusOnlineBrush", "LatencyPillFgBrush"));
        if (exited > 0)
            left.Children.Add(BuildTintedPill($"{exited} 停止", "BadgeWarnBgBrush", "BadgeWarnFgBrush"));

        string ep = grp.Snapshot?.ActiveEndpoint?.Address ?? grp.Host.Endpoints.FirstOrDefault()?.Address ?? "";
        if (!string.IsNullOrWhiteSpace(ep))
        {
            var epBlock = new System.Windows.Controls.TextBlock
            {
                Text = ep,
                FontSize = 11.5,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(epBlock, FontNumeralAlignment.Tabular);
            epBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
            left.Children.Add(epBlock);
        }

        header.Children.Add(left);
        headerBorder.Child = header;
        headerBorder.MouseLeftButtonUp += (_, _) =>
        {
            if (_collapsedHostIds.Contains(grp.Host.Id)) _collapsedHostIds.Remove(grp.Host.Id);
            else _collapsedHostIds.Add(grp.Host.Id);
            RenderList();
        };
        root.Children.Add(headerBorder);

        if (!collapsed)
        {
            for (int i = 0; i < grp.Containers.Count; i++)
            {
                var sep = new Border { Height = 1 };
                sep.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
                root.Children.Add(sep);
                root.Children.Add(BuildRow(grp.Host, grp.Containers[i]));
            }
        }

        outer.Content = root;
        return outer;
    }

    private Border BuildRow(HostItem host, ContainerSummary c)
    {
        bool running = c.State.Equals("running", StringComparison.OrdinalIgnoreCase);
        var row = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(16, 10, 16, 10),
            ContextMenu = BuildContainerContextMenu(host, c, running)
        };
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;

        var dock = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (running)
            AddActionBtn(actions, "Shell", () => OpenContainerShellAsync(host, c));
        AddActionBtn(actions, "日志", () => OpenEmbeddedLogsAsync(host, c));
        AddActionBtn(actions, "详情", () => InspectContainerAsync(host, c));
        if (running)
        {
            AddActionBtn(actions, "重启", () => RunContainerActionAsync(host, c, "restart"));
            var stopBtn = AddActionBtn(actions, "停止", () => RunContainerActionAsync(host, c, "stop"), ControlAppearance.Secondary);
            stopBtn.SetResourceReference(Control.ForegroundProperty, "BadgeDangerFgBrush");
        }
        else
        {
            AddActionBtn(actions, "启动", () => RunContainerActionAsync(host, c, "start"), ControlAppearance.Primary);
        }
        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var info = new StackPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var nameText = new System.Windows.Controls.TextBlock
        {
            Text = c.Name,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        nameText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        titleRow.Children.Add(nameText);

        var statusPill = running
            ? BuildStatusDotPill("运行中", "LatencyPillBgBrush", "StatusOnlineBrush", "LatencyPillFgBrush")
            : BuildTintedPill("已停止", "BadgeWarnBgBrush", "BadgeWarnFgBrush");
        statusPill.Margin = new Thickness(8, 0, 0, 0);
        titleRow.Children.Add(statusPill);
        info.Children.Add(titleRow);

        string details = $"{c.Image} · {c.Status}";
        string? mem = c.EffectiveMemoryDisplay;
        if (c.CpuPercent is not null || !string.IsNullOrWhiteSpace(mem))
            details += $" · CPU {c.CpuPercent ?? 0:F1}%" + (string.IsNullOrWhiteSpace(mem) ? "" : $" · {mem}");

        var detailBlock = new System.Windows.Controls.TextBlock
        {
            Text = details,
            FontSize = 11.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = details
        };
        Typography.SetNumeralAlignment(detailBlock, FontNumeralAlignment.Tabular);
        detailBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        info.Children.Add(detailBlock);

        dock.Children.Add(info);
        row.Child = dock;
        return row;
    }

    private void RenderStructuredInspect(string rawJson)
    {
        InspectContentPanel.Children.Clear();
        ContainerInspectInfoModel? info = null;
        try { info = JsonSerializer.Deserialize<ContainerInspectInfoModel>(rawJson, PorticoJson.Options); }
        catch { }

        if (info is null || (string.IsNullOrWhiteSpace(info.Image) && info.Mounts.Count == 0 && info.PortBindings.Count == 0 && info.NetworkEndpoints.Count == 0 && info.GpuMemoryMb is null))
        {
            var rawBox = new System.Windows.Controls.TextBox
            {
                Text = rawJson,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11.5
            };
            rawBox.SetResourceReference(Control.ForegroundProperty, "TextBodyBrush");
            InspectContentPanel.Children.Add(rawBox);
            return;
        }

        var badges = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        if (!string.IsNullOrWhiteSpace(info.RestartPolicy))
            badges.Children.Add(BuildTintedPill($"重启策略: {info.RestartPolicy}", "LatencyPillBgBrush", "LatencyPillFgBrush"));
        if (!string.IsNullOrWhiteSpace(info.SizeDisplay))
            badges.Children.Add(BuildTintedPill($"磁盘: {info.SizeDisplay}", "LatencyPillBgBrush", "LatencyPillFgBrush"));
        if (info.GpuMemoryMb is > 0)
            badges.Children.Add(BuildStatusDotPill($"GPU 显存: {info.GpuMemoryMb} MiB", "LatencyPillBgBrush", "GpuAccentBrush", "LatencyPillFgBrush"));
        if (badges.Children.Count > 0)
            InspectContentPanel.Children.Add(badges);

        AddInspectSectionHeader("基础配置");
        if (!string.IsNullOrWhiteSpace(info.Image)) AddInspectKv("镜像", info.Image, mono: false);
        if (!string.IsNullOrWhiteSpace(info.FullId)) AddInspectKv("容器 ID", info.FullId.Length > 20 ? info.FullId[..20] : info.FullId, mono: true);
        if (!string.IsNullOrWhiteSpace(info.Command)) AddInspectKv("启动命令", info.Command, mono: true);
        if (!string.IsNullOrWhiteSpace(info.WorkingDir)) AddInspectKv("工作目录", info.WorkingDir, mono: true);
        if (!string.IsNullOrWhiteSpace(info.ComposeProject))
            AddInspectKv("Compose", string.IsNullOrWhiteSpace(info.ComposeDir) ? info.ComposeProject : $"{info.ComposeProject} ({info.ComposeDir})", mono: false);
        if (!string.IsNullOrWhiteSpace(info.ComposeDir) && _inspectHost is not null)
        {
            var hostRef = _inspectHost;
            string dir = info.ComposeDir;
            var btnComposeDir = new Wpf.Ui.Controls.Button
            {
                Content = "在编排目录打开终端",
                Appearance = ControlAppearance.Secondary,
                Icon = new SymbolIcon(SymbolRegular.WindowConsole20) { FontSize = 13 },
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 8)
            };
            btnComposeDir.Click += (_, _) => OpenContainerTerminalRequested?.Invoke(hostRef, $"cd '{dir.Replace("'", "'\\''")}' && exec \"${{SHELL:-/bin/sh}}\" -l", $"{hostRef.Name} · compose");
            InspectContentPanel.Children.Add(btnComposeDir);
        }
        if (!string.IsNullOrWhiteSpace(info.StartedAt)) AddInspectKv("启动时间", info.StartedAt, mono: false);

        if (info.PortBindings.Count > 0)
        {
            AddInspectSectionHeader($"端口映射 ({info.PortBindings.Count})");
            var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            foreach (var p in info.PortBindings)
            {
                string hostPart = string.IsNullOrWhiteSpace(p.HostIp) ? $"{p.HostPort}" : $"{p.HostIp}:{p.HostPort}";
                string text = $"{hostPart} → {p.ContainerPort}";
                wrap.Children.Add(BuildTintedPill(text, "LatencyPillBgBrush", "TextPrimaryBrush", clickableCopy: text));
            }
            InspectContentPanel.Children.Add(wrap);
            if (_inspectHost is not null)
            {
                var hostRef = _inspectHost;
                var btnFwd = new Wpf.Ui.Controls.Button
                {
                    Content = "配置端口转发…",
                    Appearance = ControlAppearance.Secondary,
                    Padding = new Thickness(9, 4, 9, 4),
                    FontSize = 11.5,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 2, 0, 8)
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
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                box.SetResourceReference(Border.BackgroundProperty, "CanvasSurfaceBgBrush");

                var sp = new StackPanel();
                var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
                top.Children.Add(m.ReadWrite
                    ? BuildTintedPill("RW", "LatencyPillBgBrush", "LatencyPillFgBrush")
                    : BuildTintedPill("RO", "BadgeWarnBgBrush", "BadgeWarnFgBrush"));

                var typeBlock = new System.Windows.Controls.TextBlock
                {
                    Text = m.MountType,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                typeBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
                top.Children.Add(typeBlock);
                sp.Children.Add(top);

                var pathBlock = new System.Windows.Controls.TextBlock
                {
                    Text = $"{m.Source}\n→ {m.Destination}",
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap
                };
                pathBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextBodyBrush");
                sp.Children.Add(pathBlock);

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
                    AddInspectKv(n.Network, $"{n.IpAddress}{gw}", mono: false);
                }
            }
            else
            {
                AddInspectKv("所属网络", string.Join(", ", info.Networks), mono: false);
            }
        }
    }

    private void AddInspectSectionHeader(string title)
    {
        var header = new System.Windows.Controls.TextBlock
        {
            Text = title,
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 10, 0, 6)
        };
        Typography.SetNumeralAlignment(header, FontNumeralAlignment.Tabular);
        header.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        InspectContentPanel.Children.Add(header);
    }

    private void AddInspectKv(string label, string value, bool mono)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
        var lblBlock = new System.Windows.Controls.TextBlock
        {
            Text = label,
            FontSize = 11
        };
        lblBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
        sp.Children.Add(lblBlock);

        var valBlock = new System.Windows.Controls.TextBlock
        {
            Text = value,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 1.5, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = "点击复制"
        };
        if (mono)
            valBlock.FontFamily = (FontFamily)FindResource("MonoFont");
        else
            Typography.SetNumeralAlignment(valBlock, FontNumeralAlignment.Tabular);
        valBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
        valBlock.MouseLeftButtonDown += (_, _) => { Clipboard.SetText(value); ToastRequested?.Invoke($"已复制 {label}"); };
        sp.Children.Add(valBlock);
        InspectContentPanel.Children.Add(sp);
    }

    private Border BuildStatusDotPill(string text, string bgKey, string dotKey, string fgKey)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 6, 2),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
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
            Text = text,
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

    private Border BuildTintedPill(string text, string bgKey, string fgKey, string? clickableCopy = null)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 6, 2),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = clickableCopy is not null ? Cursors.Hand : Cursors.Arrow,
            ToolTip = clickableCopy is not null ? "点击复制" : null
        };
        b.SetResourceReference(Border.BackgroundProperty, bgKey);

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(lbl, FontNumeralAlignment.Tabular);
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        b.Child = lbl;

        if (clickableCopy is not null)
            b.MouseLeftButtonDown += (_, _) => { Clipboard.SetText(clickableCopy); ToastRequested?.Invoke($"已复制 {clickableCopy}"); };
        return b;
    }

    private static Card CreateSurfaceCard(Thickness padding, Thickness margin)
    {
        var card = new Card
        {
            Padding = padding,
            Margin = margin,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        card.SetResourceReference(Control.BackgroundProperty, "CardSurfaceBgBrush");
        card.SetResourceReference(Control.BorderBrushProperty, "CardOutlineBrush");
        return card;
    }

    private static System.Windows.Controls.MenuItem MakeMenuItem(
        string header,
        SymbolRegular symbol,
        Action onClick,
        string iconBrushKey = "TextSecondaryBrush",
        string? textBrushKey = null)
    {
        var icon = new SymbolIcon(symbol) { FontSize = 14 };
        icon.SetResourceReference(Control.ForegroundProperty, iconBrushKey);
        var mi = new System.Windows.Controls.MenuItem
        {
            Header = header,
            Icon = icon
        };
        if (textBrushKey is not null)
            mi.SetResourceReference(Control.ForegroundProperty, textBrushKey);
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private ContextMenu BuildContainerContextMenu(HostItem host, ContainerSummary c, bool running)
    {
        var menu = new ContextMenu();
        if (running)
            menu.Items.Add(MakeMenuItem("进入容器交互 Shell (docker exec)", SymbolRegular.WindowConsole20, () => _ = OpenContainerShellAsync(host, c)));
        menu.Items.Add(MakeMenuItem("内嵌终端查看实时日志", SymbolRegular.Document20, () => _ = OpenEmbeddedLogsAsync(host, c)));
        menu.Items.Add(MakeMenuItem("外部终端查看日志", SymbolRegular.WindowConsole20, () => _ = OpenExternalLogsAsync(host, c)));
        menu.Items.Add(MakeMenuItem("查看容器详情 (Inspect)", SymbolRegular.Info20, () => _ = InspectContainerAsync(host, c)));
        menu.Items.Add(MakeMenuItem("配置宿主机端口转发", SymbolRegular.Server20, () => OpenPortForwardRequested?.Invoke(host)));
        menu.Items.Add(new Separator());
        if (running)
        {
            menu.Items.Add(MakeMenuItem("重启容器", SymbolRegular.ArrowClockwise20, () => _ = RunContainerActionAsync(host, c, "restart")));
            menu.Items.Add(MakeMenuItem("停止容器", SymbolRegular.Dismiss16, () => _ = RunContainerActionAsync(host, c, "stop"), "BadgeDangerFgBrush", "BadgeDangerFgBrush"));
        }
        else
        {
            menu.Items.Add(MakeMenuItem("启动容器", SymbolRegular.Add20, () => _ = RunContainerActionAsync(host, c, "start"), "StatusOnlineBrush"));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("复制容器名称", SymbolRegular.Copy16, () => { Clipboard.SetText(c.Name); ToastRequested?.Invoke($"已复制容器名 {c.Name}"); }));
        menu.Items.Add(MakeMenuItem("复制容器 ID", SymbolRegular.Copy16, () => { Clipboard.SetText(c.Id); ToastRequested?.Invoke($"已复制 ID {c.Id}"); }));
        return menu;
    }

    private Wpf.Ui.Controls.Button AddActionBtn(Panel panel, string label, Func<Task> handler, ControlAppearance appearance = ControlAppearance.Secondary)
    {
        var btn = new Wpf.Ui.Controls.Button
        {
            Content = label,
            Appearance = appearance,
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 11.5,
            Margin = new Thickness(6, 0, 0, 0)
        };
        btn.Click += async (_, _) =>
        {
            btn.IsEnabled = false;
            try { await handler(); }
            finally { btn.IsEnabled = true; }
        };
        panel.Children.Add(btn);
        return btn;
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
