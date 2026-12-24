using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

/// <summary>
/// Builds Fluent 2 host cards for the responsive Fleet Card Wall.
/// Replaces legacy MetricRingControl donuts with 3px slim ProgressBars,
/// strict 5-level typography, Tertiary-muted cumulative traffic, native ui:InfoBar
/// alert diagnostics, and at most 1 persistent action button with hover-revealed secondary tools.
/// </summary>
internal static class FleetCardBuilder
{
    private const double CardGap = 12.0;

    public static Card Build(HostItem host, HostSnapshot? snap, FleetItemCallbacks cb)
    {
        bool connected = snap is { Reachable: true } && string.IsNullOrWhiteSpace(snap.Error);
        bool failed = snap is not null && (!snap.Reachable || !string.IsNullOrWhiteSpace(snap.Error));
        bool isFpConflict = failed && FingerprintMismatchInfo.Parse(snap?.Error) is not null;
        bool needsAuth = FleetView.IsAuthPending(snap);

        var card = new Card
        {
            Style = (Style)cb.FindResource("HostMonitorCard"),
            Margin = new Thickness(0, 0, CardGap, CardGap),
            AllowDrop = true,
            ToolTip = $"点击查看 {host.Name} 详情与系统服务 · 拖入本地文件可直传"
        };
        AutomationProperties.SetAutomationId(card, $"FleetCard_{host.Id}");

        var ctx = cb.BuildContextMenu(host);
        if (ctx is not null)
            card.ContextMenu = ctx;

        var surfaceGrid = new Grid();
        var dropOverlay = FleetUiPrimitives.BuildCardDropOverlay(host.Name);
        FleetUiPrimitives.AttachCardFileDrop(card, host, dropOverlay, cb.OnFilesDropped);

        FrameworkElement body = connected
            ? BuildOnlineCardContent(card, host, snap!, cb)
            : BuildAlertCardContent(card, host, snap, failed, isFpConflict, needsAuth, cb);

        surfaceGrid.Children.Add(body);
        surfaceGrid.Children.Add(dropOverlay);
        card.Content = surfaceGrid;

        card.MouseLeftButtonDown += (_, _) =>
        {
            card.Opacity = 0.94;
            cb.OnSelectHost(host.Id);
        };
        card.MouseLeftButtonUp += (_, _) => card.Opacity = 1.0;
        card.MouseLeave += (_, _) => card.Opacity = 1.0;
        return card;
    }

    private static Grid BuildOnlineCardContent(Card card, HostItem host, HostSnapshot snap, FleetItemCallbacks cb)
    {
        var layout = new Grid { Margin = new Thickness(16, 14, 16, 12) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: Identity + Quiet Tier + Quiet Route RTT | Borderless Ghost Action Group (SFTP + Terminal) + hover overflow
        var hoverTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(hoverTools, $"FleetCardHoverTools_{host.Id}");

        if (card.ContextMenu is not null)
            hoverTools.Children.Add(FleetUiPrimitives.CreateOverflowMenuButton(card, host));

        var rightGhostGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var btnFiles = FleetUiPrimitives.CreateSubtleIconButton(
            SymbolRegular.Folder20,
            $"浏览 {host.Name} 远程文件");
        AutomationProperties.SetAutomationId(btnFiles, $"BtnFleetFiles_{host.Id}");
        btnFiles.Margin = new Thickness(0, 0, 2, 0);
        btnFiles.Click += (_, ev) =>
        {
            ev.Handled = true;
            cb.OnFiles(host);
        };
        rightGhostGroup.Children.Add(btnFiles);

        var btnTerm = new Wpf.Ui.Controls.Button
        {
            Content = "终端",
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 12,
            Padding = new Thickness(8, 4, 8, 4),
            MinHeight = 28,
            Icon = new SymbolIcon(SymbolRegular.WindowConsole20) { FontSize = 14 },
            ToolTip = $"在内嵌终端连接 {host.Name}"
        };
        btnTerm.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
        AutomationProperties.SetAutomationId(btnTerm, $"BtnFleetTerm_{host.Id}");
        btnTerm.Click += (_, ev) =>
        {
            ev.Handled = true;
            cb.OnTerminal(host);
        };
        rightGhostGroup.Children.Add(btnTerm);

        var badges = new List<FrameworkElement>();
        if (!string.Equals(host.EffectiveTier, HostTierHelper.Dev, StringComparison.OrdinalIgnoreCase))
            badges.Add(FleetUiPrimitives.CreateTierTag(host.EffectiveTier));
        if (host.EffectiveTransportMode.IsBastionShell)
        {
            badges.Add(FleetUiPrimitives.CreateSubtleTag(
                "堡垒机", "QuietTierBgBrush", "TextFillColorSecondaryBrush", bold: true,
                tooltip: "堡垒机交互式通道 (Bastion Shell)", borderBrushKey: "QuietTierBorderBrush"));
        }
        if (snap.ActiveEndpoint is not null)
            badges.Add(FleetUiPrimitives.CreateLatencyPill(snap.ActiveEndpoint));

        var headerStack = BuildCardHeader(
            host, snap, connected: true,
            rightPersistent: rightGhostGroup,
            hoverOverlay: hoverTools.Children.Count > 0 ? FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools) : null,
            badges: badges);
        Grid.SetRow(headerStack, 0);
        layout.Children.Add(headerStack);

        // Row 1: 2x2 Fluent Telemetry Matrix (Single-track 4px Accent ProgressBars + Tabular Sans values)
        var telemetryGrid = BuildTelemetryMatrix(host, snap, cb);
        Grid.SetRow(telemetryGrid, 1);
        layout.Children.Add(telemetryGrid);

        // Row 2: Hairline + Live Throughput & Cumulative Traffic (Tabular Sans with arrow spacing)
        var footerStack = new StackPanel();
        var divider = new Border { Height = 1, Margin = new Thickness(0, 12, 0, 9) };
        divider.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
        footerStack.Children.Add(divider);
        footerStack.Children.Add(BuildOnlineNetworkFooter(snap.Network));

        Grid.SetRow(footerStack, 2);
        layout.Children.Add(footerStack);

        return layout;
    }

    private static Grid BuildTelemetryMatrix(HostItem host, HostSnapshot snap, FleetItemCallbacks cb)
    {
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var gpu = snap.Gpus.FirstOrDefault();
        double? cpuPct = snap.CpuPercent;
        double? gpuPct = gpu?.UtilizationPercent;
        double? memPct = snap.Memory is { TotalBytes: > 0 } m ? (double)m.UsedBytes * 100.0 / m.TotalBytes : null;
        double? vramPct = gpu is { MemoryUsedMb: not null, MemoryTotalMb: > 0 }
            ? (double)gpu.MemoryUsedMb.Value * 100.0 / gpu.MemoryTotalMb.Value
            : null;

        // Cell (0,0): CPU / GPU — ALWAYS 1 single 4px track using Math.Max(CPU, GPU)
        string computeLabel = gpuPct.HasValue ? "CPU / GPU" : "CPU 负载";
        string computeVal = (cpuPct, gpuPct) switch
        {
            (double c, double g) => $"{c:F0}% · {g:F0}%",
            (double c, null) => $"{c:F0}%",
            (null, double g) => $"— · {g:F0}%",
            _ => "—"
        };
        double? computeMax = (cpuPct, gpuPct) switch
        {
            (double c, double g) => Math.Max(c, g),
            (double c, null) => c,
            (null, double g) => g,
            _ => null
        };
        var computeCell = BuildBarMetricCell(
            computeLabel,
            computeVal,
            computeMax,
            valueBrushKey: FleetUiPrimitives.ResolveUsageTextBrushKey(computeMax),
            tooltip: FleetUiPrimitives.BuildComputeTooltip(snap, gpu));
        Grid.SetRow(computeCell, 0);
        Grid.SetColumn(computeCell, 0);
        grid.Children.Add(computeCell);

        // Cell (0,2): Memory / VRAM — ALWAYS 1 single 4px track using Math.Max(RAM, VRAM)
        string memLabel = vramPct.HasValue ? "内存 / 显存" : "内存";
        string memVal = (memPct, vramPct) switch
        {
            (double mp, double vp) => $"{mp:F0}% · {vp:F0}%",
            (double mp, null) => $"{mp:F0}%",
            (null, double vp) => $"— · {vp:F0}%",
            _ => "—"
        };
        double? memMax = (memPct, vramPct) switch
        {
            (double mp, double vp) => Math.Max(mp, vp),
            (double mp, null) => mp,
            (null, double vp) => vp,
            _ => null
        };
        var memCell = BuildBarMetricCell(
            memLabel,
            memVal,
            memMax,
            valueBrushKey: FleetUiPrimitives.ResolveUsageTextBrushKey(memMax),
            tooltip: FleetUiPrimitives.BuildMemoryTooltip(snap, gpu));
        Grid.SetRow(memCell, 0);
        Grid.SetColumn(memCell, 2);
        grid.Children.Add(memCell);

        // Cell (2,0): Disk Used / Free (number and unit share identical font size!)
        var diskCell = BuildDiskCell(snap);
        Grid.SetRow(diskCell, 2);
        Grid.SetColumn(diskCell, 0);
        grid.Children.Add(diskCell);

        // Cell (2,2): Containers & Uptime
        var opsCell = BuildContainersAndUptimeCell(host, snap, gpu, cb);
        Grid.SetRow(opsCell, 2);
        Grid.SetColumn(opsCell, 2);
        grid.Children.Add(opsCell);

        return grid;
    }

    private static StackPanel BuildBarMetricCell(
        string label,
        string valueText,
        double? barPercent,
        string valueBrushKey,
        string tooltip)
    {
        var cell = new StackPanel { ToolTip = tooltip };

        var header = new DockPanel();
        var valTb = FleetUiPrimitives.CreateBodyStrongText(valueText, mono: false, tabular: true);
        valTb.Margin = new Thickness(6, 0, 0, 0);
        valTb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, valueBrushKey);
        DockPanel.SetDock(valTb, Dock.Right);
        header.Children.Add(valTb);

        var lblTb = FleetUiPrimitives.CreateCaptionText(label, mono: false, muted: true);
        lblTb.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Children.Add(lblTb);
        cell.Children.Add(header);

        // Strictly 1 single 4px ProgressBar per metric slot (unified brand accent < 75%)
        cell.Children.Add(FleetUiPrimitives.CreateMetricBar(barPercent, height: 4.0));
        return cell;
    }

    private static StackPanel BuildDiskCell(HostSnapshot snap)
    {
        var disk = FleetUiPrimitives.BuildDiskSummary(snap);
        var cell = new StackPanel { ToolTip = disk.Tooltip };

        string diskLabel = disk.DiskCount > 1 ? $"存储 ({disk.DiskCount}盘)" : "存储";
        cell.Children.Add(FleetUiPrimitives.CreateCaptionText(diskLabel, mono: false, muted: true));

        var valRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Bottom
        };

        var usedTb = FleetUiPrimitives.CreateBodyStrongText(disk.UsedText, mono: false, tabular: true);
        usedTb.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            disk.TotalBytes == 0 ? "TextFillColorTertiaryBrush" : disk.HighUsage ? "StatusWarnBrush" : "TextFillColorPrimaryBrush");
        valRow.Children.Add(usedTb);

        if (disk.TotalBytes > 0)
        {
            var freeTb = FleetUiPrimitives.CreateCaptionText($" / 余 {disk.FreeText}", mono: false, muted: true, tabular: true);
            freeTb.VerticalAlignment = VerticalAlignment.Bottom;
            freeTb.Margin = new Thickness(0, 0, 0, 1);
            valRow.Children.Add(freeTb);
        }

        cell.Children.Add(valRow);
        return cell;
    }

    private static StackPanel BuildContainersAndUptimeCell(HostItem host, HostSnapshot snap, GpuUsage? gpu, FleetItemCallbacks cb)
    {
        int total = snap.Containers.Count;
        int running = snap.Containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase));
        int exited = total - running;
        string uptimeText = FleetUiPrimitives.FormatCompactUptime(snap.System?.UptimeSecs);

        var cell = new StackPanel();
        if (gpu?.TemperatureC is not null && total == 0)
        {
            cell.Children.Add(FleetUiPrimitives.CreateCaptionText("GPU 温度 · 运行", mono: false, muted: true));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
            var tempTb = FleetUiPrimitives.CreateBodyStrongText($"{gpu.TemperatureC.Value:F0}°C", mono: false, tabular: true);
            tempTb.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                gpu.TemperatureC.Value >= 80 ? "StatusWarnBrush" : "TextFillColorPrimaryBrush");
            row.Children.Add(tempTb);

            var upTb = FleetUiPrimitives.CreateCaptionText(uptimeText, mono: false, muted: true, tabular: true);
            upTb.Margin = new Thickness(8, 0, 0, 1);
            upTb.VerticalAlignment = VerticalAlignment.Bottom;
            row.Children.Add(upTb);
            cell.Children.Add(row);
            return cell;
        }

        cell.Children.Add(FleetUiPrimitives.CreateCaptionText("容器与运行", mono: false, muted: true));
        var opsRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };

        string ratioText = total > 0 ? $"{running}/{total}" : "—";
        var ratioTb = FleetUiPrimitives.CreateBodyStrongText(ratioText, mono: false, tabular: true);
        ratioTb.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            total == 0 ? "TextFillColorTertiaryBrush" : exited > 0 ? "StatusWarnBrush" : "TextFillColorPrimaryBrush");
        if (total > 0)
        {
            ratioTb.Cursor = Cursors.Hand;
            ratioTb.ToolTip = exited > 0
                ? $"运行中 {running} / 异常退出 {exited} · 点击查看容器"
                : $"运行中 {running}/{total} · 点击查看容器";
            ratioTb.MouseLeftButtonDown += (_, ev) =>
            {
                ev.Handled = true;
                cb.OnHostContainers(host.Id);
            };
        }
        opsRow.Children.Add(ratioTb);

        if (exited > 0)
        {
            var exitedPill = FleetUiPrimitives.CreateExitedContainerPill(host.Id, exited, running == 0, cb.OnHostContainers);
            opsRow.Children.Add(exitedPill);
        }

        var uptimeTb = FleetUiPrimitives.CreateCaptionText(uptimeText, mono: false, muted: true, tabular: true);
        uptimeTb.Margin = new Thickness(6, 0, 0, 1);
        uptimeTb.VerticalAlignment = VerticalAlignment.Bottom;
        uptimeTb.ToolTip = snap.System?.UptimeSecs is not null
            ? $"运行时长：{DisplayFormatters.FormatUptime(snap.System.UptimeSecs)}"
            : "暂无运行时长数据";
        opsRow.Children.Add(uptimeTb);

        cell.Children.Add(opsRow);
        return cell;
    }

    private static Grid BuildOnlineNetworkFooter(NetworkThroughput? net)
    {
        var netGrid = new Grid();
        netGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        netGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        string liveText = net is not null
            ? $"↓ {FleetUiPrimitives.FormatCompactSpeed(net.RxBytesPerSec)}  ↑ {FleetUiPrimitives.FormatCompactSpeed(net.TxBytesPerSec)}"
            : "↓ —  ↑ —";
        var speedTb = FleetUiPrimitives.CreateCaptionText(liveText, mono: false, muted: false, tabular: true);
        speedTb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        speedTb.Margin = new Thickness(0, 0, 8, 0);
        if (net is not null)
        {
            speedTb.ToolTip = $"实时下行 {DisplayFormatters.FormatNetworkSpeed(net.RxBytesPerSec)} · 实时上行 {DisplayFormatters.FormatNetworkSpeed(net.TxBytesPerSec)}";
        }
        Grid.SetColumn(speedTb, 0);
        netGrid.Children.Add(speedTb);

        if (net is not null)
        {
            string compactTotal = $"累计 ↓ {FleetUiPrimitives.FormatCompactTraffic(net.RxBytesTotal)}  ↑ {FleetUiPrimitives.FormatCompactTraffic(net.TxBytesTotal)}";
            string fullTotal = $"累计流量：↓ {DisplayFormatters.FormatBytes(net.RxBytesTotal)}  ↑ {DisplayFormatters.FormatBytes(net.TxBytesTotal)}";
            var totalTb = FleetUiPrimitives.CreateCaptionText(compactTotal, mono: false, muted: true, tabular: true);
            totalTb.HorizontalAlignment = HorizontalAlignment.Right;
            totalTb.TextTrimming = TextTrimming.CharacterEllipsis;
            totalTb.ToolTip = fullTotal;
            Grid.SetColumn(totalTb, 1);
            netGrid.Children.Add(totalTb);
        }

        return netGrid;
    }

    private static Grid BuildAlertCardContent(
        Card card,
        HostItem host,
        HostSnapshot? snap,
        bool failed,
        bool isFpConflict,
        bool needsAuth,
        FleetItemCallbacks cb)
    {
        var layout = new Grid { Margin = new Thickness(16, 14, 16, 12) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Row 0: Alert identity + status pill | group caption + hover overflow + full-width subtitle
        Border? hoverOverlay = null;
        if (card.ContextMenu is not null)
        {
            var hoverTools = new StackPanel { Orientation = Orientation.Horizontal };
            hoverTools.Children.Add(FleetUiPrimitives.CreateOverflowMenuButton(card, host));
            hoverOverlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
        }

        var groupTb = FleetUiPrimitives.CreateCaptionText(DisplayFormatters.HostDisplayGroup(host), mono: false, muted: true);
        groupTb.VerticalAlignment = VerticalAlignment.Top;
        groupTb.Margin = new Thickness(0, 2, 0, 0);

        var badges = new List<FrameworkElement>();
        if (!string.Equals(host.EffectiveTier, HostTierHelper.Dev, StringComparison.OrdinalIgnoreCase))
            badges.Add(FleetUiPrimitives.CreateTierTag(host.EffectiveTier));
        if (host.EffectiveTransportMode.IsBastionShell)
        {
            badges.Add(FleetUiPrimitives.CreateSubtleTag(
                "堡垒机", "QuietTierBgBrush", "TextFillColorSecondaryBrush", bold: true,
                tooltip: "堡垒机交互式通道 (Bastion Shell)", borderBrushKey: "QuietTierBorderBrush"));
        }

        string statusLabel = isFpConflict ? "指纹冲突" : needsAuth ? "需要认证" : failed ? "连接失败" : "待探测";
        (string tagBg, string tagFg) = isFpConflict || needsAuth
            ? ("StatusWarnBgBrush", "StatusWarnBrush")
            : failed
                ? ("StatusDangerBgBrush", "StatusDangerBrush")
                : ("SubtleFillColorSecondaryBrush", "TextFillColorSecondaryBrush");
        badges.Add(FleetUiPrimitives.CreateSubtleTag(statusLabel, tagBg, tagFg, bold: true));

        var headerStack = BuildCardHeader(
            host, snap, connected: false,
            rightPersistent: groupTb, hoverOverlay: hoverOverlay, badges: badges);
        Grid.SetRow(headerStack, 0);
        layout.Children.Add(headerStack);

        // Row 1: Single concise native WPF-UI InfoBar + strictly non-overlapping right action column
        // (WPF-UI 4.3.0 InfoBar ignores Padding & Content, so host InfoBar in Col 0 and button in Col 1 inside one tinted Border)
        var (btnLabel, btnAction, _, _) = FleetUiPrimitives.ResolveAlertAction(
            host, isFpConflict, needsAuth, failed, cb);

        var infoSurface = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        (string surfBg, string surfBorder) = isFpConflict || needsAuth
            ? ("SystemFillColorCautionBackgroundBrush", "CardStrokeColorDefaultBrush")
            : failed
                ? ("SystemFillColorCriticalBackgroundBrush", "CardStrokeColorDefaultBrush")
                : ("SystemFillColorAttentionBackgroundBrush", "CardStrokeColorDefaultBrush");
        infoSurface.SetResourceReference(Border.BackgroundProperty, surfBg);
        infoSurface.SetResourceReference(Border.BorderBrushProperty, surfBorder);

        var infoHost = new Grid();
        infoHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoHost.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoBar = FleetUiPrimitives.CreateAlertInfoBar(
            host, snap, isFpConflict, needsAuth, failed, compact: false);
        infoBar.Resources["SystemFillColorCautionBackgroundBrush"] = System.Windows.Media.Brushes.Transparent;
        infoBar.Resources["SystemFillColorCriticalBackgroundBrush"] = System.Windows.Media.Brushes.Transparent;
        infoBar.Resources["SystemFillColorAttentionBackgroundBrush"] = System.Windows.Media.Brushes.Transparent;
        infoBar.BorderThickness = new Thickness(0);
        Grid.SetColumn(infoBar, 0);
        infoHost.Children.Add(infoBar);

        var btnRepair = new Wpf.Ui.Controls.Button
        {
            Content = btnLabel,
            Appearance = ControlAppearance.Secondary,
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 28,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        AutomationProperties.SetAutomationId(btnRepair, $"BtnFleetRepair_{host.Id}");
        btnRepair.Click += (_, ev) =>
        {
            ev.Handled = true;
            btnAction();
        };
        Grid.SetColumn(btnRepair, 1);
        infoHost.Children.Add(btnRepair);

        infoSurface.Child = infoHost;
        Grid.SetRow(infoSurface, 1);
        layout.Children.Add(infoSurface);

        return layout;
    }

    private static StackPanel BuildCardHeader(
        HostItem host,
        HostSnapshot? snap,
        bool connected,
        FrameworkElement rightPersistent,
        Border? hoverOverlay,
        List<FrameworkElement> badges)
    {
        var headerStack = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };

        // 2-column Grid (1* titleWrap + zero-footprint hover overlay | Auto right action group)
        var topGrid = new Grid();
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, -6, -4)
        };

        var nameCluster = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 4)
        };
        // Clean OS vector icon leads the card title (no duplicate leading green status dot)
        nameCluster.Children.Add(OsBadgeFactory.Create(snap?.System?.OsName ?? host.Profile.OsHint, 16));

        var nameText = FleetUiPrimitives.CreateBodyStrongText(host.Name);
        nameText.Margin = new Thickness(7, 0, 0, 0);
        nameText.MaxWidth = 190;
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        nameCluster.Children.Add(nameText);
        titleWrap.Children.Add(nameCluster);

        foreach (var badge in badges)
        {
            badge.Margin = new Thickness(0, 0, 6, 4);
            titleWrap.Children.Add(badge);
        }

        Grid.SetColumn(titleWrap, 0);
        topGrid.Children.Add(titleWrap);

        if (hoverOverlay is not null)
        {
            Grid.SetColumn(hoverOverlay, 0);
            topGrid.Children.Add(hoverOverlay);
        }

        rightPersistent.VerticalAlignment = VerticalAlignment.Top;
        rightPersistent.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(rightPersistent, 1);
        topGrid.Children.Add(rightPersistent);
        headerStack.Children.Add(topGrid);

        // Full-width subtitle in Segoe UI Variable Text + Tabular numerals (never Consolas)
        string addrLine = FleetUiPrimitives.BuildHostSubtitle(host, snap, connected);
        var subText = FleetUiPrimitives.CreateCaptionText(addrLine, mono: false, muted: false, tabular: true);
        AutomationProperties.SetAutomationId(subText, $"FleetCardSub_{host.Id}");
        subText.Margin = new Thickness(0, 4, 0, 0);
        subText.TextTrimming = TextTrimming.CharacterEllipsis;
        subText.ToolTip = addrLine;
        headerStack.Children.Add(subText);

        return headerStack;
    }
}
