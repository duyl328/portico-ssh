using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

internal sealed record HostContainerGroup(
    HostItem Host,
    HostSnapshot? Snapshot,
    List<ContainerSummary> Containers);

internal sealed record ContainerRowCallbacks(
    Action<string> OnToggleHostCollapse,
    Action<HostItem> OnOpenHostDetail,
    Action<string> OnRefreshSingleHost,
    Action<HostItem> OnOpenPortForward,
    Func<HostItem, ContainerSummary, Task> OnOpenShell,
    Func<HostItem, ContainerSummary, Task> OnOpenEmbeddedLogs,
    Func<HostItem, ContainerSummary, Task> OnOpenExternalLogs,
    Func<HostItem, ContainerSummary, Task> OnInspect,
    Func<HostItem, ContainerSummary, string, Task> OnRunAction,
    Action<string, string> OnCopyText);

/// <summary>
/// Builds collapsible per-host groups and independent Fluent 2 container surface cards
/// (<c>FluentSurfaceCard</c> / <c>ElevatedCardBgBrush</c>) with quiet healthy states,
/// tabular metric typography, max 1 frameless ghost primary button, hover-reveal subtle
/// secondary actions, and full ContextMenu coverage.
/// </summary>
internal static class ContainerRowBuilder
{
    public static Card BuildEmptyCard(int rawTotal)
    {
        var card = new Card { Padding = new Thickness(20, 24, 20, 24) };
        card.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");

        var text = FleetUiPrimitives.CreateCaptionText(
            rawTotal == 0 ? "当前在线主机未检测到 Docker 容器。" : "没有匹配筛选条件的容器。",
            muted: true);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        card.Content = text;
        return card;
    }

    public static UIElement BuildHostGroupSection(
        HostContainerGroup grp,
        bool collapsed,
        string? selectedContainerId,
        IReadOnlyDictionary<string, ulong> gpuMemoryByContainerId,
        ContainerRowCallbacks cb)
    {
        int running = grp.Containers.Count(IsRunning);
        int exited = grp.Containers.Count - running;
        bool allStopped = running == 0 && exited > 0;

        var section = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        AutomationProperties.SetAutomationId(section, $"DockerHostGroup_{grp.Host.Id}");

        section.Children.Add(BuildHostGroupHeader(grp, collapsed, running, exited, allStopped, cb));

        if (!collapsed)
        {
            var stack = new StackPanel();
            foreach (var c in grp.Containers)
            {
                bool isSelected = !string.IsNullOrWhiteSpace(selectedContainerId)
                                  && (string.Equals(selectedContainerId, c.Id, StringComparison.OrdinalIgnoreCase)
                                      || string.Equals(selectedContainerId, c.Name, StringComparison.OrdinalIgnoreCase));
                ulong? gpuMb = ResolveGpuMemoryMb(c, gpuMemoryByContainerId);
                stack.Children.Add(BuildContainerCard(grp.Host, c, isSelected, gpuMb, cb));
            }
            section.Children.Add(stack);
        }

        return section;
    }

    private static Border BuildHostGroupHeader(
        HostContainerGroup grp,
        bool collapsed,
        int running,
        int exited,
        bool allStopped,
        ContainerRowCallbacks cb)
    {
        var headerBorder = new Border
        {
            Padding = new Thickness(2, 4, 2, 7),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand
        };
        AutomationProperties.SetAutomationId(headerBorder, $"DockerHostHeader_{grp.Host.Id}");

        var header = new DockPanel();
        var rightBtns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var btnDetail = new UiButton
        {
            Content = "主机详情 →",
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 3, 8, 3),
            FontSize = 12,
            Margin = new Thickness(0, 0, 2, 0)
        };
        btnDetail.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
        AutomationProperties.SetAutomationId(btnDetail, $"BtnDockerHostDetail_{grp.Host.Id}");
        btnDetail.Click += (_, e) => { e.Handled = true; cb.OnOpenHostDetail(grp.Host); };
        rightBtns.Children.Add(btnDetail);

        var btnRefreshHost = FleetUiPrimitives.CreateSubtleIconButton(
            SymbolRegular.ArrowClockwise20,
            $"刷新 {grp.Host.Name} 容器列表");
        AutomationProperties.SetAutomationId(btnRefreshHost, $"BtnDockerHostRefresh_{grp.Host.Id}");
        btnRefreshHost.Click += (_, e) => { e.Handled = true; cb.OnRefreshSingleHost(grp.Host.Id); };
        rightBtns.Children.Add(btnRefreshHost);

        DockPanel.SetDock(rightBtns, Dock.Right);
        header.Children.Add(rightBtns);

        var leftGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chevron = new SymbolIcon(collapsed ? SymbolRegular.ChevronRight20 : SymbolRegular.ChevronDown20)
        {
            FontSize = 14,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        chevron.SetResourceReference(Control.ForegroundProperty, "TextFillColorTertiaryBrush");
        Grid.SetColumn(chevron, 0);
        leftGrid.Children.Add(chevron);

        var osBadge = OsBadgeFactory.Create(grp.Snapshot?.System?.OsName ?? grp.Host.Profile.OsHint, 16);
        osBadge.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(osBadge, 1);
        leftGrid.Children.Add(osBadge);

        var hostName = FleetUiPrimitives.CreateBodyStrongText(grp.Host.Name);
        hostName.TextTrimming = TextTrimming.CharacterEllipsis;
        hostName.Margin = new Thickness(7, 0, 4, 0);
        Grid.SetColumn(hostName, 2);
        leftGrid.Children.Add(hostName);

        var metaStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        metaStrip.Children.Add(FleetUiPrimitives.CreateSubtleTag(
            $"{running}/{grp.Containers.Count} 运行",
            bgKey: "QuietLatencyBgBrush",
            fgKey: "TextFillColorSecondaryBrush",
            dotBrushKey: running > 0 ? "StatusOnlineBrush" : "StatusMutedBrush",
            tabular: true));

        if (exited > 0)
        {
            metaStrip.Children.Add(FleetUiPrimitives.CreateSubtleTag(
                $"{exited} 停止",
                bgKey: allStopped ? "StatusDangerBgBrush" : "StatusWarnBgBrush",
                fgKey: allStopped ? "StatusDangerBrush" : "StatusWarnBrush",
                bold: true,
                tabular: true));
        }

        string ep = grp.Snapshot?.ActiveEndpoint?.Address ?? grp.Host.Endpoints.FirstOrDefault()?.Address ?? "";
        if (!string.IsNullOrWhiteSpace(ep))
        {
            var epBlock = FleetUiPrimitives.CreateCaptionText(ep, mono: false, muted: true, tabular: true);
            epBlock.Margin = new Thickness(8, 0, 0, 0);
            metaStrip.Children.Add(epBlock);
        }

        Grid.SetColumn(metaStrip, 3);
        leftGrid.Children.Add(metaStrip);

        header.Children.Add(leftGrid);
        headerBorder.Child = header;
        headerBorder.MouseLeftButtonUp += (_, e) =>
        {
            if (IsClickInsideButton(e.OriginalSource as DependencyObject)) return;
            cb.OnToggleHostCollapse(grp.Host.Id);
        };
        return headerBorder;
    }

    private static Card BuildContainerCard(
        HostItem host,
        ContainerSummary c,
        bool isSelected,
        ulong? gpuMemoryMb,
        ContainerRowCallbacks cb)
    {
        bool running = IsRunning(c);
        bool abnormal = IsAbnormalExit(c);

        var card = new Card
        {
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 6),
            MinHeight = 58,
            Cursor = Cursors.Hand,
            ContextMenu = BuildContainerContextMenu(host, c, running, cb)
        };
        card.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");
        AutomationProperties.SetAutomationId(card, $"DockerContainerCard_{c.Name}");

        if (isSelected)
            card.SetResourceReference(Control.BackgroundProperty, "ElevatedCardHoverBgBrush");

        card.MouseEnter += (_, _) =>
            card.SetResourceReference(Control.BackgroundProperty, "ElevatedCardHoverBgBrush");
        card.MouseLeave += (_, _) =>
            card.SetResourceReference(Control.BackgroundProperty,
                isSelected ? "ElevatedCardHoverBgBrush" : "ElevatedCardBgBrush");

        var shellGrid = new Grid();
        if (isSelected)
        {
            var accentStrip = new Border
            {
                Width = 3,
                CornerRadius = new CornerRadius(2, 0, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(0, 6, 0, 6)
            };
            accentStrip.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
            shellGrid.Children.Add(accentStrip);
        }

        var rowGrid = new Grid { Margin = new Thickness(14, 10, 12, 10) };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left info column + zero-footprint hover-reveal overlay for secondary actions
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 8, 0) };
        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var titleRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string dotKey = running ? "StatusOnlineBrush" : (abnormal ? "StatusDangerBrush" : "StatusWarnBrush");
        var dot = FleetUiPrimitives.CreateStatusDot(dotKey, new Thickness(0, 0, 8, 0));
        Grid.SetColumn(dot, 0);
        titleRow.Children.Add(dot);

        var nameText = FleetUiPrimitives.CreateBodyStrongText(c.Name);
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(nameText, 1);
        titleRow.Children.Add(nameText);

        var tags = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (gpuMemoryMb is > 0)
        {
            tags.Children.Add(FleetUiPrimitives.CreateSubtleTag(
                $"GPU {gpuMemoryMb} MiB",
                bgKey: "QuietTierBgBrush",
                fgKey: "TextFillColorSecondaryBrush",
                borderBrushKey: "QuietTierBorderBrush",
                tabular: true));
        }
        tags.Children.Add(BuildStateTag(running, abnormal));
        Grid.SetColumn(tags, 2);
        titleRow.Children.Add(tags);
        infoStack.Children.Add(titleRow);

        string details = BuildDetailsLine(c);
        var detailBlock = FleetUiPrimitives.CreateCaptionText(details, mono: false, muted: false, tabular: true);
        detailBlock.Margin = new Thickness(14, 2, 0, 0);
        detailBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        detailBlock.ToolTip = details;
        infoStack.Children.Add(detailBlock);

        headerGrid.Children.Add(infoStack);

        var hoverTools = BuildHoverTools(host, c, running, cb);
        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(overlay, $"ContainerHoverOverlay_{c.Name}");
        headerGrid.Children.Add(overlay);

        Grid.SetColumn(headerGrid, 0);
        rowGrid.Children.Add(headerGrid);

        // Right column: strictly max 1 lightweight frameless ghost button (Shell when running, 启动 when stopped)
        var primaryBtn = BuildPrimaryGhostButton(host, c, running, cb);
        Grid.SetColumn(primaryBtn, 1);
        rowGrid.Children.Add(primaryBtn);

        shellGrid.Children.Add(rowGrid);
        card.Content = shellGrid;

        card.MouseLeftButtonUp += (_, e) =>
        {
            if (IsClickInsideButton(e.OriginalSource as DependencyObject)) return;
            _ = cb.OnInspect(host, c);
        };
        return card;
    }

    private static Border BuildStateTag(bool running, bool abnormal)
    {
        if (running)
        {
            // Healthy State is Quiet: neutral muted gray pill, zero bright green fill
            return FleetUiPrimitives.CreateSubtleTag(
                "运行中",
                bgKey: "QuietTierBgBrush",
                fgKey: "TextFillColorSecondaryBrush",
                borderBrushKey: "QuietTierBorderBrush");
        }

        return FleetUiPrimitives.CreateSubtleTag(
            abnormal ? "异常退出" : "已停止",
            bgKey: abnormal ? "StatusDangerBgBrush" : "StatusWarnBgBrush",
            fgKey: abnormal ? "StatusDangerBrush" : "StatusWarnBrush",
            bold: true);
    }

    private static UiButton BuildPrimaryGhostButton(
        HostItem host,
        ContainerSummary c,
        bool running,
        ContainerRowCallbacks cb)
    {
        var btn = new UiButton
        {
            Content = running ? "Shell" : "启动",
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = running ? $"进入 {c.Name} 交互 Shell" : $"启动容器 {c.Name}"
        };
        btn.SetResourceReference(
            Control.ForegroundProperty,
            running ? "TextFillColorSecondaryBrush" : "AccentFillColorDefaultBrush");
        AutomationProperties.SetAutomationId(btn, $"BtnContainerPrimary_{c.Name}");
        btn.Click += async (_, e) =>
        {
            e.Handled = true;
            btn.IsEnabled = false;
            try
            {
                if (running) await cb.OnOpenShell(host, c);
                else await cb.OnRunAction(host, c, "start");
            }
            finally { btn.IsEnabled = true; }
        };
        return btn;
    }

    private static StackPanel BuildHoverTools(
        HostItem host,
        ContainerSummary c,
        bool running,
        ContainerRowCallbacks cb)
    {
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        tools.Children.Add(MakeHoverSubtleButton(
            "日志",
            $"查看 {c.Name} 实时日志",
            $"BtnContainerLogs_{c.Name}",
            danger: false,
            () => cb.OnOpenEmbeddedLogs(host, c)));

        if (running)
        {
            tools.Children.Add(MakeHoverSubtleButton(
                "重启",
                $"重启容器 {c.Name}",
                $"BtnContainerRestart_{c.Name}",
                danger: false,
                () => cb.OnRunAction(host, c, "restart")));
            tools.Children.Add(MakeHoverSubtleButton(
                "停止",
                $"停止容器 {c.Name}",
                $"BtnContainerStop_{c.Name}",
                danger: true,
                () => cb.OnRunAction(host, c, "stop")));
        }

        return tools;
    }

    private static UiButton MakeHoverSubtleButton(
        string label,
        string tooltip,
        string automationId,
        bool danger,
        Func<Task> handler)
    {
        var btn = new UiButton
        {
            Content = label,
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(7, 3, 7, 3),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tooltip
        };
        btn.SetResourceReference(
            Control.ForegroundProperty,
            danger ? "StatusDangerBrush" : "TextFillColorSecondaryBrush");
        AutomationProperties.SetAutomationId(btn, automationId);
        btn.Click += async (_, e) =>
        {
            e.Handled = true;
            btn.IsEnabled = false;
            try { await handler(); }
            finally { btn.IsEnabled = true; }
        };
        return btn;
    }

    private static ContextMenu BuildContainerContextMenu(
        HostItem host,
        ContainerSummary c,
        bool running,
        ContainerRowCallbacks cb)
    {
        var menu = new ContextMenu();
        if (running)
            menu.Items.Add(MakeMenuItem("进入容器交互 Shell (docker exec)", SymbolRegular.WindowConsole20, () => _ = cb.OnOpenShell(host, c)));
        menu.Items.Add(MakeMenuItem("内嵌终端查看实时日志", SymbolRegular.DocumentText20, () => _ = cb.OnOpenEmbeddedLogs(host, c)));
        menu.Items.Add(MakeMenuItem("外部终端查看日志", SymbolRegular.WindowConsole20, () => _ = cb.OnOpenExternalLogs(host, c)));
        menu.Items.Add(MakeMenuItem("查看容器详情 (Inspect)", SymbolRegular.Info20, () => _ = cb.OnInspect(host, c)));
        menu.Items.Add(MakeMenuItem("配置宿主机端口转发", SymbolRegular.Server20, () => cb.OnOpenPortForward(host)));
        menu.Items.Add(new Separator());

        if (running)
        {
            menu.Items.Add(MakeMenuItem("重启容器", SymbolRegular.ArrowClockwise20, () => _ = cb.OnRunAction(host, c, "restart")));
            menu.Items.Add(MakeMenuItem("停止容器", SymbolRegular.Dismiss16, () => _ = cb.OnRunAction(host, c, "stop"), "StatusDangerBrush", "StatusDangerBrush"));
        }
        else
        {
            menu.Items.Add(MakeMenuItem("启动容器", SymbolRegular.Add20, () => _ = cb.OnRunAction(host, c, "start"), "StatusOnlineBrush"));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("复制容器名称", SymbolRegular.Copy16, () => cb.OnCopyText(c.Name, $"已复制容器名 {c.Name}")));
        menu.Items.Add(MakeMenuItem("复制容器 ID", SymbolRegular.Copy16, () => cb.OnCopyText(c.Id, $"已复制 ID {c.Id}")));
        return menu;
    }

    private static MenuItem MakeMenuItem(
        string header,
        SymbolRegular symbol,
        Action onClick,
        string iconBrushKey = "TextFillColorSecondaryBrush",
        string? textBrushKey = null)
    {
        var icon = new SymbolIcon(symbol) { FontSize = 14 };
        icon.SetResourceReference(Control.ForegroundProperty, iconBrushKey);
        var mi = new MenuItem { Header = header, Icon = icon };
        if (textBrushKey is not null)
            mi.SetResourceReference(Control.ForegroundProperty, textBrushKey);
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private static string BuildDetailsLine(ContainerSummary c)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(c.Image)) parts.Add(c.Image);
        if (!string.IsNullOrWhiteSpace(c.Status)) parts.Add(c.Status);
        string? mem = c.EffectiveMemoryDisplay;
        if (c.CpuPercent is not null || !string.IsNullOrWhiteSpace(mem))
        {
            parts.Add($"CPU {c.CpuPercent ?? 0:F1}%");
            if (!string.IsNullOrWhiteSpace(mem)) parts.Add(mem);
        }
        if (!string.IsNullOrWhiteSpace(c.Ports)) parts.Add(c.Ports!);
        return string.Join(" · ", parts);
    }

    private static ulong? ResolveGpuMemoryMb(ContainerSummary c, IReadOnlyDictionary<string, ulong> map)
    {
        if (!string.IsNullOrWhiteSpace(c.Id) && map.TryGetValue(c.Id, out ulong byId)) return byId;
        if (!string.IsNullOrWhiteSpace(c.Name) && map.TryGetValue(c.Name, out ulong byName)) return byName;
        return null;
    }

    private static bool IsRunning(ContainerSummary c) =>
        c.State.Equals("running", StringComparison.OrdinalIgnoreCase);

    private static bool IsAbnormalExit(ContainerSummary c)
    {
        if (IsRunning(c)) return false;
        if (c.State.Equals("dead", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(c.Status)
            && c.Status.Contains("Exited (", StringComparison.OrdinalIgnoreCase)
            && !c.Status.Contains("Exited (0)", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool IsClickInsideButton(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is ButtonBase) return true;
            cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }
}
