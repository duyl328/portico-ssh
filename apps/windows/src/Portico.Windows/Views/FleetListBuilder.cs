using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

/// <summary>
/// Builds Fluent 2 independent Card-Stack rows for the Fleet List View.
/// Uses aligned slim 3px ProgressBars, Tertiary 12px labels x Primary 14px SemiBold Mono values,
/// native ui:InfoBar alert banners for fingerprint/2FA hosts, and 1 persistent primary button
/// with hover-revealed Subtle secondary icons.
/// </summary>
internal static class FleetListBuilder
{
    public static Card Build(HostItem host, HostSnapshot? snap, FleetItemCallbacks cb)
    {
        bool connected = snap is { Reachable: true } && string.IsNullOrWhiteSpace(snap.Error);
        bool failed = snap is not null && (!snap.Reachable || !string.IsNullOrWhiteSpace(snap.Error));
        bool isFpConflict = failed && FingerprintMismatchInfo.Parse(snap?.Error) is not null;
        bool needsAuth = FleetView.IsAuthPending(snap);

        var rowCard = new Card
        {
            Style = (Style)cb.FindResource("HostMonitorCard"),
            Padding = new Thickness(16, 11, 16, 11),
            Margin = new Thickness(0, 0, 0, 4),
            AllowDrop = true,
            ToolTip = $"点击查看 {host.Name} 详情 · 拖入本地文件可直传"
        };
        AutomationProperties.SetAutomationId(rowCard, $"FleetRow_{host.Id}");

        var ctx = cb.BuildContextMenu(host);
        if (ctx is not null)
            rowCard.ContextMenu = ctx;

        FleetUiPrimitives.AttachRowFileDrop(rowCard, host, cb.OnFilesDropped);

        rowCard.Content = connected
            ? BuildOnlineRowGrid(rowCard, host, snap!, cb)
            : BuildAlertRowGrid(rowCard, host, snap, failed, isFpConflict, needsAuth, cb);

        rowCard.MouseLeftButtonDown += (_, _) => cb.OnSelectHost(host.Id);
        return rowCard;
    }

    private static Grid BuildOnlineRowGrid(Card rowCard, HostItem host, HostSnapshot snap, FleetItemCallbacks cb)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star), MinWidth = 160 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.65, GridUnitType.Star), MinWidth = 58 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.65, GridUnitType.Star), MinWidth = 58 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.65, GridUnitType.Star), MinWidth = 58 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star), MinWidth = 64 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star), MinWidth = 90 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Col 0: Host Identity (OS vector icon leads, no duplicate leading dot)
        var identity = BuildIdentityColumn(host, snap, connected: true);
        Grid.SetColumn(identity, 0);
        grid.Children.Add(identity);

        var gpu = snap.Gpus.FirstOrDefault();

        // Col 2: CPU (+ GPU tooltip)
        var cpuCol = BuildCompactBarColumn(
            "CPU",
            snap.CpuPercent,
            tooltip: FleetUiPrimitives.BuildComputeTooltip(snap, gpu));
        Grid.SetColumn(cpuCol, 2);
        grid.Children.Add(cpuCol);

        // Col 4: Memory (+ VRAM tooltip)
        double? memPct = snap.Memory is { TotalBytes: > 0 } m ? (double)m.UsedBytes * 100.0 / m.TotalBytes : null;
        var memCol = BuildCompactBarColumn(
            "内存",
            memPct,
            tooltip: FleetUiPrimitives.BuildMemoryTooltip(snap, gpu));
        Grid.SetColumn(memCol, 4);
        grid.Children.Add(memCol);

        // Col 6: Disk
        var disk = FleetUiPrimitives.BuildDiskSummary(snap);
        var diskCol = BuildCompactBarColumn(
            "磁盘",
            disk.UsedPercent,
            tooltip: disk.Tooltip);
        Grid.SetColumn(diskCol, 6);
        grid.Children.Add(diskCol);

        // Col 8: Containers / GPU Temp
        var containersCol = BuildContainersColumn(host, snap, gpu, cb);
        Grid.SetColumn(containersCol, 8);
        grid.Children.Add(containersCol);

        // Col 10: Live Throughput + Route Latency & Uptime
        var netCol = BuildNetworkAndRouteColumn(snap);
        Grid.SetColumn(netCol, 10);
        grid.Children.Add(netCol);

        // Col 12: Hover-reveal secondary Subtle icons + borderless ghost Terminal button
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var hoverTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(hoverTools, $"FleetRowHoverTools_{host.Id}");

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
        hoverTools.Children.Add(btnFiles);

        if (rowCard.ContextMenu is not null)
        {
            var btnMore = FleetUiPrimitives.CreateOverflowMenuButton(rowCard, host);
            btnMore.Margin = new Thickness(0, 0, 4, 0);
            hoverTools.Children.Add(btnMore);
        }

        FleetUiPrimitives.AttachHoverReveal(rowCard, hoverTools);
        actions.Children.Add(hoverTools);

        var btnTerm = new Wpf.Ui.Controls.Button
        {
            Content = "终端",
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 12,
            Padding = new Thickness(9, 4, 9, 4),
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
        actions.Children.Add(btnTerm);

        Grid.SetColumn(actions, 12);
        grid.Children.Add(actions);

        return grid;
    }

    private static Grid BuildAlertRowGrid(
        Card rowCard,
        HostItem host,
        HostSnapshot? snap,
        bool failed,
        bool isFpConflict,
        bool needsAuth,
        FleetItemCallbacks cb)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star), MinWidth = 180 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star), MinWidth = 180 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var identity = BuildIdentityColumn(host, snap, connected: false);
        Grid.SetColumn(identity, 0);
        grid.Children.Add(identity);

        var infoBar = FleetUiPrimitives.CreateAlertInfoBar(host, snap, isFpConflict, needsAuth, failed, compact: true);
        infoBar.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(infoBar, 2);
        grid.Children.Add(infoBar);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (rowCard.ContextMenu is not null)
        {
            var hoverTools = new StackPanel { Orientation = Orientation.Horizontal };
            var btnMore = FleetUiPrimitives.CreateOverflowMenuButton(rowCard, host);
            btnMore.Margin = new Thickness(0, 0, 4, 0);
            hoverTools.Children.Add(btnMore);
            FleetUiPrimitives.AttachHoverReveal(rowCard, hoverTools);
            actions.Children.Add(hoverTools);
        }

        var (btnLabel, btnAction, _, _) = FleetUiPrimitives.ResolveAlertAction(host, isFpConflict, needsAuth, failed, cb);
        var btnRepair = new Wpf.Ui.Controls.Button
        {
            Content = btnLabel,
            Appearance = ControlAppearance.Secondary,
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 28
        };
        AutomationProperties.SetAutomationId(btnRepair, $"BtnFleetRepair_{host.Id}");
        btnRepair.Click += (_, ev) =>
        {
            ev.Handled = true;
            btnAction();
        };
        actions.Children.Add(btnRepair);

        Grid.SetColumn(actions, 4);
        grid.Children.Add(actions);

        return grid;
    }

    private static StackPanel BuildIdentityColumn(HostItem host, HostSnapshot? snap, bool connected)
    {
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(titleGrid, $"FleetRowTitle_{host.Id}");
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var osIcon = OsBadgeFactory.Create(snap?.System?.OsName ?? host.Profile.OsHint, 16);
        osIcon.Margin = new Thickness(0, 0, 7, 0);
        Grid.SetColumn(osIcon, 0);
        titleGrid.Children.Add(osIcon);

        var nameTb = FleetUiPrimitives.CreateBodyStrongText(host.Name);
        nameTb.TextTrimming = TextTrimming.CharacterEllipsis;
        nameTb.ToolTip = host.Name;
        Grid.SetColumn(nameTb, 1);
        titleGrid.Children.Add(nameTb);

        var trailingBadges = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        trailingBadges.Children.Add(FleetUiPrimitives.CreateTierTag(host.EffectiveTier));

        if (host.EffectiveTransportMode.IsBastionShell)
        {
            trailingBadges.Children.Add(FleetUiPrimitives.CreateSubtleTag(
                "堡垒机", "QuietTierBgBrush", "TextFillColorSecondaryBrush", bold: true,
                tooltip: "堡垒机交互式通道 (Bastion Shell)", borderBrushKey: "QuietTierBorderBrush"));
        }

        var groupTb = FleetUiPrimitives.CreateCaptionText(DisplayFormatters.HostDisplayGroup(host), mono: false, muted: true);
        groupTb.Margin = new Thickness(7, 0, 0, 0);
        groupTb.MaxWidth = 88;
        groupTb.TextTrimming = TextTrimming.CharacterEllipsis;
        trailingBadges.Children.Add(groupTb);

        Grid.SetColumn(trailingBadges, 2);
        titleGrid.Children.Add(trailingBadges);
        info.Children.Add(titleGrid);

        string subtitle = FleetUiPrimitives.BuildHostSubtitle(host, snap, connected);
        var subTb = FleetUiPrimitives.CreateCaptionText(subtitle, mono: false, muted: false, tabular: true);
        subTb.Margin = new Thickness(0, 2, 0, 0);
        subTb.TextTrimming = TextTrimming.CharacterEllipsis;
        subTb.ToolTip = subtitle;
        info.Children.Add(subTb);

        return info;
    }

    private static StackPanel BuildCompactBarColumn(string label, double? percent, string tooltip)
    {
        var col = new StackPanel { VerticalAlignment = VerticalAlignment.Center, ToolTip = tooltip };

        var header = new DockPanel();
        var valTb = FleetUiPrimitives.CreateBodyStrongText(percent.HasValue ? $"{percent.Value:F0}%" : "—", mono: false, tabular: true);
        valTb.Margin = new Thickness(6, 0, 0, 0);
        valTb.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            FleetUiPrimitives.ResolveUsageTextBrushKey(percent));
        DockPanel.SetDock(valTb, Dock.Right);
        header.Children.Add(valTb);

        var lblTb = FleetUiPrimitives.CreateCaptionText(label, mono: false, muted: true);
        header.Children.Add(lblTb);
        col.Children.Add(header);

        col.Children.Add(FleetUiPrimitives.CreateMetricBar(percent, height: 4.0));
        return col;
    }

    private static StackPanel BuildContainersColumn(HostItem host, HostSnapshot snap, GpuUsage? gpu, FleetItemCallbacks cb)
    {
        int total = snap.Containers.Count;
        int running = snap.Containers.Count(c => c.State.Equals("running", StringComparison.OrdinalIgnoreCase));
        int exited = total - running;

        var col = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (gpu?.TemperatureC is not null && total == 0)
        {
            col.Children.Add(FleetUiPrimitives.CreateCaptionText("GPU 温度", mono: false, muted: true));
            var tempTb = FleetUiPrimitives.CreateBodyStrongText($"{gpu.TemperatureC.Value:F0}°C", mono: false, tabular: true);
            tempTb.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                gpu.TemperatureC.Value >= 80 ? "StatusWarnBrush" : "TextFillColorPrimaryBrush");
            col.Children.Add(tempTb);
            return col;
        }

        col.Children.Add(FleetUiPrimitives.CreateCaptionText("容器", mono: false, muted: true));
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var ratioTb = FleetUiPrimitives.CreateBodyStrongText(total > 0 ? $"{running}/{total}" : "—", mono: false, tabular: true);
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
        row.Children.Add(ratioTb);

        if (exited > 0)
            row.Children.Add(FleetUiPrimitives.CreateExitedContainerPill(host.Id, exited, running == 0, cb.OnHostContainers));

        col.Children.Add(row);
        return col;
    }

    private static StackPanel BuildNetworkAndRouteColumn(HostSnapshot snap)
    {
        var col = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        if (snap.Network is not null)
        {
            string live = $"↓ {FleetUiPrimitives.FormatCompactSpeed(snap.Network.RxBytesPerSec)}  ↑ {FleetUiPrimitives.FormatCompactSpeed(snap.Network.TxBytesPerSec)}";
            var liveTb = FleetUiPrimitives.CreateCaptionText(live, mono: false, muted: false, tabular: true);
            liveTb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            liveTb.TextTrimming = TextTrimming.CharacterEllipsis;
            liveTb.ToolTip = $"实时 {live} · 累计 ↓ {DisplayFormatters.FormatBytes(snap.Network.RxBytesTotal)}  ↑ {DisplayFormatters.FormatBytes(snap.Network.TxBytesTotal)}";
            col.Children.Add(liveTb);
        }
        else
        {
            col.Children.Add(FleetUiPrimitives.CreateCaptionText("↓ —  ↑ —", mono: false, muted: true, tabular: true));
        }

        var metaRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0)
        };
        if (snap.ActiveEndpoint is not null)
        {
            string dotKey = snap.ActiveEndpoint.RttMs >= 300
                ? "StatusDangerBrush"
                : snap.ActiveEndpoint.RttMs >= 150
                    ? "StatusWarnBrush"
                    : "StatusOnlineBrush";
            metaRow.Children.Add(FleetUiPrimitives.CreateStatusDot(dotKey, new Thickness(0, 0, 5, 0)));
        }

        var parts = new List<string>();
        if (snap.ActiveEndpoint is not null)
        {
            string prefix = snap.ActiveEndpoint.Label.Equals("default", StringComparison.OrdinalIgnoreCase)
                ? ""
                : $"{snap.ActiveEndpoint.Label} ";
            parts.Add($"{prefix}{snap.ActiveEndpoint.RttMs}ms");
        }
        if (snap.System?.UptimeSecs is not null)
            parts.Add(FleetUiPrimitives.FormatCompactUptime(snap.System.UptimeSecs));

        string metaStr = parts.Count > 0 ? string.Join(" · ", parts) : "—";
        var metaTb = FleetUiPrimitives.CreateCaptionText(metaStr, mono: false, muted: true, tabular: true);
        metaTb.TextTrimming = TextTrimming.CharacterEllipsis;
        if (snap.ActiveEndpoint is not null && snap.ActiveEndpoint.RttMs >= 150)
        {
            metaTb.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                snap.ActiveEndpoint.RttMs >= 300 ? "StatusDangerBrush" : "StatusWarnBrush");
        }
        metaRow.Children.Add(metaTb);
        col.Children.Add(metaRow);
        return col;
    }
}
