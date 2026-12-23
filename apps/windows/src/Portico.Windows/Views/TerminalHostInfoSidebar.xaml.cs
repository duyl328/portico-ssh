using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;

namespace Portico.Windows.Views;

public partial class TerminalHostInfoSidebar : UserControl
{
    private static readonly (string Tier, string Label)[] QuickTiers =
    [
        (HostTierHelper.Dev, "DEV"),
        (HostTierHelper.Staging, "STG"),
        (HostTierHelper.Prod, "PROD"),
        (HostTierHelper.ReadOnly, "RO")
    ];

    private HostItem? _host;
    private HostSnapshot? _snapshot;
    private IReadOnlyList<PortForwardRuleStatusModel>? _forwards;

    public event Action<string, string>? QuickTierChangeRequested;
    public event Action<string>? OpenFilesRequested;
    public event Action<string>? OpenDetailRequested;
    public event Action<string, string>? OpenContainerShellRequested;
    public event Action? CollapseRequested;

    public TerminalHostInfoSidebar()
    {
        InitializeComponent();
        RenderEmptyState();
    }

    public void SetHostContext(HostItem? host, HostSnapshot? snapshot, IReadOnlyList<PortForwardRuleStatusModel>? forwards = null)
    {
        _host = host;
        _snapshot = snapshot;
        _forwards = forwards;
        RefreshVisuals();
    }

    public void SetCompactHorizontalMode(bool horizontal)
    {
        VerticalPanel.Visibility = horizontal ? Visibility.Collapsed : Visibility.Visible;
        HorizontalBar.Visibility = horizontal ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderEmptyState()
    {
        TxtHostName.Text = "未选择主机";
        TxtCompactHostName.Text = "未选择主机";
        TierBadgeHost.Content = null;
        CompactTierBadgeHost.Content = null;
        TxtEndpointRtt.Text = "--";
        TxtCompactRtt.Text = "--";
        TxtOnlineState.Text = "离线";
        DotOnline.SetResourceReference(Shape.FillProperty, "StatusMutedBrush");
        TxtCpuVal.Text = "--";
        TxtRamVal.Text = "--";
        TxtDiskVal.Text = "--";
        TxtCompactCpu.Text = "--";
        TxtCompactRam.Text = "--";
        TxtCompactDisk.Text = "--";
        BarCpu.Value = 0;
        BarRam.Value = 0;
        BarDisk.Value = 0;
        BarGpu.Value = 0;
        BarGpuVram.Value = 0;
        GpuSection.Visibility = Visibility.Collapsed;
        GpuVramSection.Visibility = Visibility.Collapsed;
        CompactGpuPanel.Visibility = Visibility.Collapsed;
        ForwardsListPanel.Children.Clear();
        ContainersListPanel.Children.Clear();
        TierChipsGrid.Children.Clear();
        TxtForwardsCount.Text = "0";
        TxtContainersCount.Text = "0/0";
    }

    private void RefreshVisuals()
    {
        if (_host is null)
        {
            RenderEmptyState();
            return;
        }

        string? osHint = _snapshot?.System?.OsName ?? _host.Profile.OsHint;
        string tier = _host.EffectiveTier;

        OsBadgeHost.Content = OsBadgeFactory.Create(osHint, 16);
        CompactOsBadgeHost.Content = OsBadgeFactory.Create(osHint, 14);

        TxtHostName.Text = _host.Name;
        TxtCompactHostName.Text = _host.Name;

        TierBadgeHost.Content = FleetUiPrimitives.CreateTierTag(tier);
        CompactTierBadgeHost.Content = FleetUiPrimitives.CreateTierTag(tier);

        if (_snapshot?.ActiveEndpoint is { } ep)
        {
            TxtEndpointRtt.Text = $"{ep.Address} · {ep.RttMs}ms";
            TxtCompactRtt.Text = $"{ep.Label} · {ep.RttMs}ms";
        }
        else if (_host.Endpoints.FirstOrDefault() is { } first)
        {
            TxtEndpointRtt.Text = $"{first.Address}:{first.Port}";
            TxtCompactRtt.Text = $"{first.Label} · --";
        }
        else
        {
            TxtEndpointRtt.Text = _host.Username;
            TxtCompactRtt.Text = "--";
        }

        RenderTierChips(tier);
        RenderTelemetry();
        RenderForwards();
        RenderContainers();
    }

    private void RenderTierChips(string activeTier)
    {
        TxtAiTierActive.Text = FormatTierSummary(activeTier);
        TierChipsGrid.Children.Clear();

        string hostId = _host?.Id ?? "";
        var mono = ResolveMonoFont();
        foreach (var (tier, label) in QuickTiers)
        {
            bool selected = string.Equals(activeTier, tier, StringComparison.OrdinalIgnoreCase)
                || (tier == HostTierHelper.Prod && activeTier == HostTierHelper.Hardware);

            var tb = new TextBlock
            {
                Text = label,
                FontSize = 12,
                FontFamily = mono,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, selected ? GetTierForegroundKey(tier) : "TextFillColorSecondaryBrush");

            var chip = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(2, 3, 2, 3),
                Margin = new Thickness(1, 0, 1, 0),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                ToolTip = $"{HostTierHelper.DisplayName(tier)} · {HostTierHelper.PresetSubtitle(tier)}",
                Child = tb
            };
            AutomationProperties.SetAutomationId(chip, $"SidebarTierChip_{tier}");

            if (selected)
            {
                chip.SetResourceReference(Border.BackgroundProperty, GetTierBackgroundKey(tier));
                chip.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
            }
            else
            {
                chip.Background = Brushes.Transparent;
                chip.BorderBrush = Brushes.Transparent;
                chip.MouseEnter += (_, _) => chip.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
                chip.MouseLeave += (_, _) => chip.Background = Brushes.Transparent;
            }

            string targetTier = tier;
            chip.MouseLeftButtonDown += (_, ev) =>
            {
                ev.Handled = true;
                if (!string.IsNullOrEmpty(hostId) && !string.Equals(activeTier, targetTier, StringComparison.OrdinalIgnoreCase))
                    QuickTierChangeRequested?.Invoke(hostId, targetTier);
            };
            TierChipsGrid.Children.Add(chip);
        }
    }

    private void RenderTelemetry()
    {
        bool online = _snapshot is { Reachable: true };
        DotOnline.SetResourceReference(Shape.FillProperty, online ? "StatusOnlineBrush" : "StatusMutedBrush");
        TxtOnlineState.Text = online
            ? (_snapshot?.System?.OsName ?? _host?.Profile.OsHint ?? "在线")
            : "等待探测";

        if (!online || _snapshot is null)
        {
            TxtCpuVal.Text = TxtCompactCpu.Text = "--";
            TxtRamVal.Text = TxtCompactRam.Text = "--";
            TxtDiskVal.Text = TxtCompactDisk.Text = "--";
            BarCpu.Value = BarRam.Value = BarDisk.Value = BarGpu.Value = BarGpuVram.Value = 0;
            GpuSection.Visibility = Visibility.Collapsed;
            GpuVramSection.Visibility = Visibility.Collapsed;
            CompactGpuPanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (_snapshot.CpuPercent is { } cpu)
        {
            double clamped = Math.Clamp(cpu, 0, 100);
            string text = $"{Math.Round(clamped):0}%";
            TxtCpuVal.Text = TxtCompactCpu.Text = text;
            BarCpu.Value = clamped;
            BarCpu.SetResourceReference(ProgressBar.ForegroundProperty, MetricBrushKey(clamped));
        }
        else
        {
            TxtCpuVal.Text = TxtCompactCpu.Text = "--";
            BarCpu.Value = 0;
        }

        if (_snapshot.Memory is { TotalBytes: > 0 } mem)
        {
            double pct = Math.Clamp(mem.Percent, 0, 100);
            string text = $"{Math.Round(pct):0}%";
            TxtRamVal.Text = TxtCompactRam.Text = text;
            BarRam.Value = pct;
            BarRam.SetResourceReference(ProgressBar.ForegroundProperty, MetricBrushKey(pct));
        }
        else
        {
            TxtRamVal.Text = TxtCompactRam.Text = "--";
            BarRam.Value = 0;
        }

        var rootDisk = _snapshot.Disks.FirstOrDefault(d => d.Mount == "/") ?? _snapshot.Disks.FirstOrDefault();
        if (rootDisk is { TotalBytes: > 0 })
        {
            double pct = Math.Clamp(rootDisk.Percent, 0, 100);
            string text = $"{Math.Round(pct):0}%";
            TxtDiskVal.Text = TxtCompactDisk.Text = text;
            BarDisk.Value = pct;
            BarDisk.SetResourceReference(ProgressBar.ForegroundProperty, MetricBrushKey(pct));
        }
        else
        {
            TxtDiskVal.Text = TxtCompactDisk.Text = "--";
            BarDisk.Value = 0;
        }

        RenderGpuTelemetry(_snapshot.Gpus.FirstOrDefault());
    }

    private void RenderGpuTelemetry(GpuUsage? gpu)
    {
        if (gpu is null)
        {
            GpuSection.Visibility = Visibility.Collapsed;
            GpuVramSection.Visibility = Visibility.Collapsed;
            CompactGpuPanel.Visibility = Visibility.Collapsed;
            return;
        }

        GpuSection.Visibility = Visibility.Visible;
        TxtGpuLabel.Text = string.IsNullOrWhiteSpace(gpu.Name) ? "GPU" : ShortGpuName(gpu.Name);

        double util = Math.Clamp(gpu.UtilizationPercent ?? 0, 0, 100);
        string tempPart = gpu.TemperatureC is { } t ? $" · {Math.Round(t):0}°C" : "";
        string utilText = $"{Math.Round(util):0}%{tempPart}";
        TxtGpuVal.Text = utilText;
        BarGpu.Value = util;
        BarGpu.SetResourceReference(ProgressBar.ForegroundProperty, util >= 90 ? "StatusDangerBrush" : "GpuAccentBrush");

        CompactGpuPanel.Visibility = Visibility.Visible;
        TxtCompactGpu.Text = utilText;

        if (gpu.MemoryUsedMb is { } used && gpu.MemoryTotalMb is { } total && total > 0)
        {
            double vramPct = Math.Clamp(used * 100.0 / total, 0, 100);
            TxtGpuVram.Text = $"{used / 1024.0:0.0} / {total / 1024.0:0.0} GiB";
            BarGpuVram.Value = vramPct;
            BarGpuVram.SetResourceReference(ProgressBar.ForegroundProperty, vramPct >= 92 ? "StatusWarnBrush" : "GpuAccentBrush");
            GpuVramSection.Visibility = Visibility.Visible;
        }
        else
        {
            BarGpuVram.Value = 0;
            GpuVramSection.Visibility = Visibility.Collapsed;
        }
    }

    private FontFamily ResolveMonoFont()
        => TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Cascadia Mono, Consolas, Courier New");

    private void RenderForwards()
    {
        ForwardsListPanel.Children.Clear();
        string hostId = _host?.Id ?? "";
        var active = (_forwards ?? Array.Empty<PortForwardRuleStatusModel>())
            .Where(f => f.Active && string.Equals(f.Rule.HostId, hostId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        TxtForwardsCount.Text = active.Count.ToString();
        if (active.Count == 0)
        {
            ForwardsListPanel.Children.Add(BuildMutedPlaceholder("暂无活跃端口转发"));
            return;
        }

        var mono = ResolveMonoFont();
        foreach (var item in active.Take(4))
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            dot.SetResourceReference(Shape.FillProperty, "StatusOnlineBrush");
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);

            var badge = new TextBlock
            {
                Text = item.Rule.KindFlag,
                FontSize = 12,
                FontFamily = mono,
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
            DockPanel.SetDock(badge, Dock.Right);
            row.Children.Add(badge);

            string route = item.Rule.Kind == "dynamic_socks5"
                ? $"SOCKS5 :{item.Rule.LocalPort}"
                : $":{item.Rule.LocalPort} → :{item.Rule.RemotePort}";
            var txt = new TextBlock
            {
                Text = route,
                FontSize = 12,
                FontFamily = mono,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(txt, FontNumeralAlignment.Tabular);
            txt.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            row.Children.Add(txt);
            ForwardsListPanel.Children.Add(row);
        }
    }

    private void RenderContainers()
    {
        ContainersListPanel.Children.Clear();
        var containers = _snapshot?.Containers ?? new List<ContainerSummary>();
        int running = containers.Count(c => string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase));
        TxtContainersCount.Text = $"{running}/{containers.Count}";

        if (containers.Count == 0)
        {
            ContainersListPanel.Children.Add(BuildMutedPlaceholder("暂无 Docker 容器"));
            return;
        }

        string hostId = _host?.Id ?? "";
        var mono = ResolveMonoFont();
        var ordered = containers
            .OrderByDescending(c => string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase))
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Take(6);

        foreach (var ctr in ordered)
        {
            bool isRunning = string.Equals(ctr.State, "running", StringComparison.OrdinalIgnoreCase);
            var row = new DockPanel { LastChildFill = true };

            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            dot.SetResourceReference(Shape.FillProperty, isRunning ? "StatusOnlineBrush" : "StatusWarnBrush");
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);

            var stateLbl = new TextBlock
            {
                Text = isRunning ? "运行" : ctr.State,
                FontSize = 12,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            stateLbl.SetResourceReference(TextBlock.ForegroundProperty, isRunning ? "TextFillColorTertiaryBrush" : "StatusWarnBrush");
            DockPanel.SetDock(stateLbl, Dock.Right);
            row.Children.Add(stateLbl);

            var nameLbl = new TextBlock
            {
                Text = ctr.Name,
                FontSize = 12,
                FontFamily = mono,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            nameLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            row.Children.Add(nameLbl);

            var containerRow = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(-6, 1, -6, 1),
                Background = Brushes.Transparent,
                Cursor = isRunning ? Cursors.Hand : Cursors.Arrow,
                ToolTip = isRunning ? $"点击打开容器 {ctr.Name} Shell" : $"{ctr.Name} ({ctr.Status})",
                Child = row
            };
            AutomationProperties.SetAutomationId(containerRow, $"SidebarContainerRow_{ctr.Name}");

            if (isRunning && !string.IsNullOrEmpty(hostId))
            {
                string cid = string.IsNullOrWhiteSpace(ctr.Id) ? ctr.Name : ctr.Id;
                containerRow.MouseEnter += (_, _) => containerRow.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
                containerRow.MouseLeave += (_, _) => containerRow.Background = Brushes.Transparent;
                containerRow.MouseLeftButtonDown += (_, ev) =>
                {
                    ev.Handled = true;
                    OpenContainerShellRequested?.Invoke(hostId, cid);
                };
            }

            ContainersListPanel.Children.Add(containerRow);
        }
    }

    private static TextBlock BuildMutedPlaceholder(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 12 };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
        return tb;
    }

    private static string MetricBrushKey(double pct)
        => pct >= 88 ? "StatusDangerBrush" : pct >= 75 ? "StatusWarnBrush" : "StatusOnlineBrush";

    private static string FormatTierSummary(string tier) => HostTierHelper.Normalize(tier) switch
    {
        HostTierHelper.Staging => "平衡 STG",
        HostTierHelper.Prod => "严格 PROD",
        HostTierHelper.Hardware => "真机 HW",
        HostTierHelper.ReadOnly => "只读 RO",
        _ => "宽松 DEV"
    };

    private static string GetTierBackgroundKey(string tier) => tier switch
    {
        HostTierHelper.Staging => "AccentSubtleBgBrush",
        HostTierHelper.Prod => "StatusWarnBgBrush",
        HostTierHelper.Hardware => "HandoverSoftBrush",
        HostTierHelper.ReadOnly => "StatusDangerBgBrush",
        _ => "StatusOnlineBgBrush"
    };

    private static string GetTierForegroundKey(string tier) => tier switch
    {
        HostTierHelper.Staging => "GpuAccentBrush",
        HostTierHelper.Prod => "StatusWarnBrush",
        HostTierHelper.Hardware => "HandoverBrush",
        HostTierHelper.ReadOnly => "StatusDangerBrush",
        _ => "StatusOnlineBrush"
    };

    private static string ShortGpuName(string name)
    {
        string trimmed = name
            .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("NVIDIA ", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        return string.IsNullOrEmpty(trimmed) ? "GPU" : trimmed;
    }

    private void OnOpenFilesClick(object sender, RoutedEventArgs e)
    {
        if (_host is not null) OpenFilesRequested?.Invoke(_host.Id);
    }

    private void OnOpenDetailClick(object sender, RoutedEventArgs e)
    {
        if (_host is not null) OpenDetailRequested?.Invoke(_host.Id);
    }

    private void OnCollapseClick(object sender, RoutedEventArgs e) => CollapseRequested?.Invoke();
}
