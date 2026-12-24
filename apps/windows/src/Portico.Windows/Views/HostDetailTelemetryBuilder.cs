using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Portico.Windows.Views;

/// <summary>
/// Renders the collapsible server specs CardExpander content, 3 Fluent 2 slim ProgressBar
/// resource cards (CPU/GPU with temperature, RAM/VRAM, Total Storage), multi-GPU details,
/// and per-mount disk progress bars for <see cref="HostDetailView"/>.
/// </summary>
internal static class HostDetailTelemetryBuilder
{
    public static void RenderSpecs(
        CardExpander specsExpander,
        TextBlock txtSpecSummary,
        TextBlock txtSpecUptime,
        Panel specsRowsPanel,
        HostItem host,
        HostSnapshot? snap,
        Action<string> notifyToast)
    {
        var sys = snap?.System;
        var gpus = snap?.Gpus ?? [];
        var memTotal = snap?.Memory?.TotalBytes;

        var chips = new List<string>();
        if (!string.IsNullOrWhiteSpace(sys?.OsName)) chips.Add(sys.OsName);
        else if (!string.IsNullOrWhiteSpace(host.Profile.OsHint)) chips.Add(host.Profile.OsHint);
        if (sys?.CpuCores is not null) chips.Add($"{sys.CpuCores} 核");
        if (memTotal is > 0) chips.Add($"{DisplayFormatters.FormatBytes(memTotal.Value)} 内存");
        if (gpus.Count > 0) chips.Add(gpus[0].Name);

        bool hasSpecs = chips.Count > 0 || host.Endpoints.Count > 0;
        specsExpander.Visibility = hasSpecs ? Visibility.Visible : Visibility.Collapsed;
        txtSpecSummary.Text = chips.Count > 0 ? string.Join(" · ", chips) : host.Username;
        txtSpecUptime.Text = sys?.UptimeSecs is not null ? $"已运行 {DisplayFormatters.FormatUptime(sys.UptimeSecs)}" : "";

        specsRowsPanel.Children.Clear();
        if (!string.IsNullOrWhiteSpace(sys?.OsName) || !string.IsNullOrWhiteSpace(sys?.Kernel))
        {
            string osKernel = string.Join(" · ",
                new[] { sys?.OsName, sys?.Arch, sys?.Kernel }.Where(s => !string.IsNullOrWhiteSpace(s)));
            AddCopyableSpecRow(specsRowsPanel, "内核版本", osKernel, mono: true, notifyToast);
        }
        else if (!string.IsNullOrWhiteSpace(host.Profile.OsHint))
        {
            AddCopyableSpecRow(specsRowsPanel, "系统版本", host.Profile.OsHint, mono: false, notifyToast);
        }

        if (!string.IsNullOrWhiteSpace(sys?.CpuModel) || sys?.CpuCores is not null)
        {
            string cpuText = !string.IsNullOrWhiteSpace(sys?.CpuModel)
                ? $"{sys.CpuModel}{(sys.CpuCores is not null ? $" · {sys.CpuCores} 核" : "")}"
                : $"{sys!.CpuCores} 核";
            AddCopyableSpecRow(specsRowsPanel, "处理器", cpuText, mono: false, notifyToast);
        }

        if (gpus.Count > 0)
        {
            string gpuDesc = string.Join(" / ", gpus.Select(g =>
                g.MemoryTotalMb is > 0 ? $"{g.Name} ({g.MemoryTotalMb.Value / 1024.0:F1}G 显存)" : g.Name));
            AddCopyableSpecRow(specsRowsPanel, "显卡", gpuDesc, mono: false, notifyToast);
        }

        if (memTotal is > 0)
            AddCopyableSpecRow(specsRowsPanel, "物理内存", DisplayFormatters.FormatBytes(memTotal.Value), mono: true, notifyToast);

        if (host.Endpoints.Count > 0)
        {
            var epSummary = string.Join(" / ", host.Endpoints.OrderBy(e => e.Priority).Select(ep =>
            {
                bool active = snap?.ActiveEndpoint?.Label == ep.Label && snap?.ActiveEndpoint?.Address == ep.Address;
                string rtt = active && snap?.ActiveEndpoint is not null ? $" · {snap.ActiveEndpoint.RttMs}ms" : "";
                return $"{ep.Label} ({ep.Address}:{ep.Port}{rtt})";
            }));
            AddCopyableSpecRow(specsRowsPanel, "多网络入口", epSummary, mono: true, notifyToast);
        }

        string authText = FormatAuthHostingLabel(host);
        AddCopyableSpecRow(specsRowsPanel, "认证托管", authText, mono: false, notifyToast);
    }

    public static void RenderTelemetryCards(
        HostSnapshot? snap,
        TextBlock txtComputeLabel,
        TextBlock txtComputeKpi,
        Panel computeBarsPanel,
        TextBlock txtComputeDetail,
        TextBlock txtMemoryLabel,
        TextBlock txtMemoryKpi,
        Panel memoryBarsPanel,
        TextBlock txtMemoryDetail,
        TextBlock txtStorageLabel,
        TextBlock txtStorageKpi,
        Panel storageBarsPanel,
        TextBlock txtStorageDetail,
        FrameworkElement multiGpuSection,
        TextBlock txtMultiGpuHeader,
        Panel multiGpuPanel,
        FrameworkElement telemetryNetStrip,
        TextBlock txtNetSpeeds,
        TextBlock txtNetTotals)
    {
        var gpu = snap?.Gpus.FirstOrDefault();

        // Card 1: CPU / GPU (with temperature) — strictly 1 single-track 4px ProgressBar
        double? cpuPct = snap?.CpuPercent;
        double? gpuPct = gpu?.UtilizationPercent;
        double? computeMax = (cpuPct, gpuPct) switch
        {
            (double c, double g) => Math.Max(c, g),
            (double c, null) => c,
            (null, double g) => g,
            _ => null
        };
        txtComputeLabel.Text = gpu is not null ? "CPU / GPU" : "CPU 负载";
        txtComputeKpi.Text = cpuPct.HasValue ? $"{cpuPct.Value:F0}%" : "—";
        txtComputeKpi.SetResourceReference(TextBlock.ForegroundProperty, FleetUiPrimitives.ResolveUsageTextBrushKey(computeMax));

        computeBarsPanel.Children.Clear();
        computeBarsPanel.Children.Add(FleetUiPrimitives.CreateMetricBar(computeMax, height: 4.0));

        string cpuPart = cpuPct.HasValue
            ? $"CPU {cpuPct.Value:F1}%{(gpu is null && snap?.System?.CpuCores is not null ? $" · {snap.System.CpuCores} 核" : "")}"
            : "CPU —";
        if (gpu is not null)
        {
            string util = gpuPct.HasValue ? $"{gpuPct.Value:F0}%" : "—";
            string temp = gpu.TemperatureC.HasValue ? $" ({gpu.TemperatureC.Value:F0}°C)" : "";
            txtComputeDetail.Text = $"{cpuPart} · GPU {util}{temp}";
        }
        else
        {
            txtComputeDetail.Text = cpuPart;
        }
        txtComputeDetail.ToolTip = FleetUiPrimitives.BuildComputeTooltip(snap, gpu);

        // Card 2: RAM / VRAM — strictly 1 single-track 4px ProgressBar
        double? ramPct = snap?.Memory is { TotalBytes: > 0 } m ? m.Percent : null;
        double? vramPct = gpu is { MemoryUsedMb: not null, MemoryTotalMb: > 0 }
            ? gpu.MemoryUsedMb.Value * 100.0 / gpu.MemoryTotalMb.Value
            : null;
        double? memMax = (ramPct, vramPct) switch
        {
            (double mp, double vp) => Math.Max(mp, vp),
            (double mp, null) => mp,
            (null, double vp) => vp,
            _ => null
        };

        txtMemoryLabel.Text = vramPct.HasValue ? "内存 / 显存" : "内存";
        txtMemoryKpi.Text = ramPct.HasValue ? $"{ramPct.Value:F0}%" : "—";
        txtMemoryKpi.SetResourceReference(TextBlock.ForegroundProperty, FleetUiPrimitives.ResolveUsageTextBrushKey(memMax));

        memoryBarsPanel.Children.Clear();
        memoryBarsPanel.Children.Add(FleetUiPrimitives.CreateMetricBar(memMax, height: 4.0));

        string ramDetail = snap?.Memory is { TotalBytes: > 0 } mem
            ? $"{FleetUiPrimitives.FormatCompactBytes(mem.UsedBytes)} / {FleetUiPrimitives.FormatCompactBytes(mem.TotalBytes)}"
            : "内存 —";
        if (gpu is { MemoryUsedMb: not null, MemoryTotalMb: > 0 })
        {
            string vramText = $"VRAM {gpu.MemoryUsedMb.Value / 1024.0:F1} / {gpu.MemoryTotalMb.Value / 1024.0:F1} GiB";
            txtMemoryDetail.Text = $"{ramDetail} · {vramText}";
        }
        else
        {
            txtMemoryDetail.Text = ramDetail;
        }
        txtMemoryDetail.ToolTip = FleetUiPrimitives.BuildMemoryTooltip(snap, gpu);

        // Card 3: Total Storage — single-track 4px ProgressBar with unified brand accent
        var diskSummary = FleetUiPrimitives.BuildDiskSummary(snap);
        txtStorageLabel.Text = diskSummary.DiskCount > 1 ? $"总存储 ({diskSummary.DiskCount} 盘)" : "存储空间";
        txtStorageKpi.Text = diskSummary.UsedPercent.HasValue ? $"{diskSummary.UsedPercent.Value:F0}%" : "—";
        txtStorageKpi.SetResourceReference(TextBlock.ForegroundProperty, FleetUiPrimitives.ResolveUsageTextBrushKey(diskSummary.UsedPercent));

        storageBarsPanel.Children.Clear();
        storageBarsPanel.Children.Add(FleetUiPrimitives.CreateMetricBar(diskSummary.UsedPercent, height: 4.0));
        txtStorageDetail.Text = diskSummary.TotalBytes > 0
            ? $"已用 {diskSummary.UsedText} · 可用 {diskSummary.FreeText}"
            : "磁盘 —";
        txtStorageDetail.ToolTip = diskSummary.Tooltip;

        // Multi-GPU breakdown (shown when >= 2 GPUs detected)
        RenderMultiGpuSection(snap, multiGpuSection, txtMultiGpuHeader, multiGpuPanel);

        // Live network speed & cumulative traffic strip (space after ↓ / ↑)
        if (snap?.Network is not null)
        {
            telemetryNetStrip.Visibility = Visibility.Visible;
            string rx = FleetUiPrimitives.FormatCompactSpeed(snap.Network.RxBytesPerSec);
            string tx = FleetUiPrimitives.FormatCompactSpeed(snap.Network.TxBytesPerSec);
            txtNetSpeeds.Text = $"↓ {rx}  ↑ {tx}";
            txtNetTotals.Text = $"累计 ↓ {FleetUiPrimitives.FormatCompactTraffic(snap.Network.RxBytesTotal)}  ↑ {FleetUiPrimitives.FormatCompactTraffic(snap.Network.TxBytesTotal)}";
            txtNetTotals.ToolTip = $"累计下载 {DisplayFormatters.FormatBytes(snap.Network.RxBytesTotal)} · 累计上传 {DisplayFormatters.FormatBytes(snap.Network.TxBytesTotal)}";
        }
        else
        {
            telemetryNetStrip.Visibility = Visibility.Collapsed;
        }
    }

    public static void RenderDisks(HostSnapshot? snap, FrameworkElement disksSection, TextBlock txtDisksHeader, Panel disksPanel)
    {
        disksPanel.Children.Clear();
        var disks = (snap?.Disks ?? [])
            .Where(d => !d.Mount.StartsWith("/boot/efi", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (disks.Count == 0)
        {
            disksSection.Visibility = Visibility.Collapsed;
            return;
        }

        disksSection.Visibility = Visibility.Visible;
        txtDisksHeader.Text = $"磁盘与外置存储 ({disks.Count})";

        for (int i = 0; i < disks.Count; i++)
        {
            var d = disks[i];
            ulong free = d.TotalBytes > d.UsedBytes ? d.TotalBytes - d.UsedBytes : 0UL;
            var item = new StackPanel { Margin = new Thickness(0, 0, 0, i == disks.Count - 1 ? 0 : 12) };

            var top = new DockPanel();
            var right = FleetUiPrimitives.CreateCaptionText(
                $"{DisplayFormatters.FormatBytes(d.UsedBytes)} / {DisplayFormatters.FormatBytes(d.TotalBytes)} · 可用 {DisplayFormatters.FormatBytes(free)} ({d.Percent:F0}%)",
                mono: false,
                muted: false,
                tabular: true);
            if (d.Percent >= 90)
                right.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
            else if (d.Percent >= 75)
                right.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarnBrush");
            DockPanel.SetDock(right, Dock.Right);
            top.Children.Add(right);

            var mount = FleetUiPrimitives.CreateBodyStrongText(d.Mount, mono: false, tabular: true);
            mount.TextTrimming = TextTrimming.CharacterEllipsis;
            mount.Margin = new Thickness(0, 0, 10, 0);
            top.Children.Add(mount);
            item.Children.Add(top);

            var bar = FleetUiPrimitives.CreateMetricBar(d.Percent, height: 4.0);
            AutomationProperties.SetAutomationId(bar, $"HostDiskBar_{i}");
            item.Children.Add(bar);
            disksPanel.Children.Add(item);
        }
    }

    private static void RenderMultiGpuSection(
        HostSnapshot? snap,
        FrameworkElement multiGpuSection,
        TextBlock txtMultiGpuHeader,
        Panel multiGpuPanel)
    {
        multiGpuPanel.Children.Clear();
        if (snap?.Gpus is not { Count: >= 2 } multiGpus)
        {
            multiGpuSection.Visibility = Visibility.Collapsed;
            return;
        }

        multiGpuSection.Visibility = Visibility.Visible;
        txtMultiGpuHeader.Text = $"多卡 GPU 明细 ({multiGpus.Count} 张)";

        for (int gi = 0; gi < multiGpus.Count; gi++)
        {
            if (gi > 0)
            {
                var sep = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8) };
                sep.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
                multiGpuPanel.Children.Add(sep);
            }

            var g = multiGpus[gi];
            double? gVramPct = g is { MemoryUsedMb: not null, MemoryTotalMb: > 0 }
                ? g.MemoryUsedMb.Value * 100.0 / g.MemoryTotalMb.Value
                : null;

            var stack = new StackPanel();
            var row = new DockPanel();
            string utilStr = g.UtilizationPercent.HasValue ? $"{g.UtilizationPercent:F0}%" : "—";
            string vramStr = gVramPct.HasValue ? $"{g.MemoryUsedMb / 1024.0:F1}/{g.MemoryTotalMb / 1024.0:F1}G" : "—";
            string tempStr = g.TemperatureC.HasValue ? $"{g.TemperatureC:F0}°C" : "—";

            var metrics = FleetUiPrimitives.CreateCaptionText($"利用 {utilStr} · 显存 {vramStr} · {tempStr}", mono: false, muted: false, tabular: true);
            DockPanel.SetDock(metrics, Dock.Right);
            row.Children.Add(metrics);

            var name = FleetUiPrimitives.CreateBodyStrongText($"GPU #{gi} · {g.Name}");
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.Margin = new Thickness(0, 0, 10, 0);
            row.Children.Add(name);
            stack.Children.Add(row);

            stack.Children.Add(FleetUiPrimitives.CreateMetricBar(g.UtilizationPercent, height: 4.0));
            multiGpuPanel.Children.Add(stack);
        }
    }

    private static void AddCopyableSpecRow(Panel hostPanel, string label, string value, bool mono, Action<string> notifyToast)
    {
        var row = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lbl = FleetUiPrimitives.CreateCaptionText(label, mono: false, muted: true);
        Grid.SetColumn(lbl, 0);
        grid.Children.Add(lbl);

        var val = FleetUiPrimitives.CreateCaptionText(value, mono: false, muted: false, tabular: mono);
        val.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        val.TextTrimming = TextTrimming.CharacterEllipsis;
        val.ToolTip = $"{value}\n点击复制";
        Grid.SetColumn(val, 1);
        grid.Children.Add(val);

        row.Child = grid;
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonDown += (_, _) =>
        {
            Clipboard.SetText(value);
            notifyToast($"已复制{label}");
        };
        hostPanel.Children.Add(row);
    }

    private static string FormatAuthHostingLabel(HostItem host)
    {
        string mode = host.Auth?.Type switch
        {
            "vault_secret" => "密钥库 Vault 托管",
            "external_key_file" => string.IsNullOrWhiteSpace(host.Auth.Path) ? "本地私钥" : $"本地私钥 ({host.Auth.Path})",
            _ => "SSH Agent / 自动匹配"
        };
        string jump = !string.IsNullOrWhiteSpace(host.ProxyJump) ? $" · 跳板 {host.ProxyJump}" : "";
        return $"{mode} · IdentitiesOnly yes{jump}";
    }
}
