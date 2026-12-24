using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;
using MenuItem = System.Windows.Controls.MenuItem;

namespace Portico.Windows.Views;

/// <summary>
/// Renders Device Profile (human + AI shared context, one-click workspace terminal launch,
/// official ui:InfoBar AI safety guardrails), Multi-Endpoint Smart Routing rows, and
/// Right-Pane Docker Container CardControl row stacks for <see cref="HostDetailView"/>.
/// </summary>
internal static class HostDetailSectionsBuilder
{
    public static void RenderProfileAndWorkspaces(
        Panel profilePanel,
        Panel workspacesPanel,
        HostItem host,
        Action<HostItem, string?> onLaunchWorkspaceTerminal,
        Action<HostItem, string> onRemoveWorkspace)
    {
        profilePanel.Children.Clear();
        if (!string.IsNullOrWhiteSpace(host.ProxyJump)) AddKeyValue(profilePanel, "跳板机", host.ProxyJump, mono: true);
        if (!string.IsNullOrWhiteSpace(host.Profile.Hardware)) AddKeyValue(profilePanel, "硬件", host.Profile.Hardware, mono: false);
        if (!string.IsNullOrWhiteSpace(host.Profile.Purpose)) AddKeyValue(profilePanel, "定位", host.Profile.Purpose, mono: false);
        if (!string.IsNullOrWhiteSpace(host.Profile.WorkDir)) AddKeyValue(profilePanel, "工作目录", host.Profile.WorkDir, mono: true);
        if (host.Profile.KeyServices.Count > 0) AddKeyValue(profilePanel, "关键服务", string.Join(", ", host.Profile.KeyServices), mono: false);
        if (!string.IsNullOrWhiteSpace(host.Profile.Notes)) AddKeyValue(profilePanel, "备注", host.Profile.Notes, mono: false);

        if (!string.IsNullOrWhiteSpace(host.Profile.Architecture))
        {
            var archTitle = FleetUiPrimitives.CreateCaptionText("架构链路与设计备忘", muted: true);
            archTitle.FontWeight = FontWeights.SemiBold;
            archTitle.Margin = new Thickness(0, 8, 0, 4);
            profilePanel.Children.Add(archTitle);

            var archBody = FleetUiPrimitives.CreateCaptionText(host.Profile.Architecture);
            archBody.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
            archBody.TextWrapping = TextWrapping.Wrap;
            profilePanel.Children.Add(archBody);
        }

        if (!string.IsNullOrWhiteSpace(host.Profile.DossierUpdatedBy))
        {
            string sourceLabel = host.Profile.DossierUpdatedBy == "human"
                ? "人工维护"
                : host.Profile.DossierUpdatedBy.StartsWith("agent:", StringComparison.OrdinalIgnoreCase)
                    ? $"AI 维护 · {host.Profile.DossierUpdatedBy["agent:".Length..]}"
                    : "AI 维护";
            var srcTxt = FleetUiPrimitives.CreateCaptionText($"档案来源：{sourceLabel}", muted: true);
            srcTxt.Margin = new Thickness(0, 6, 0, 0);
            profilePanel.Children.Add(srcTxt);
        }

        if (profilePanel.Children.Count == 0)
        {
            var hint = FleetUiPrimitives.CreateCaptionText(
                "AI 在探索或变更这台主机时会自动沉淀定位、架构链路、项目路径与硬件红线；也可点顶部「编辑主机」手动设定。",
                mono: false,
                muted: true);
            hint.TextWrapping = TextWrapping.Wrap;
            profilePanel.Children.Add(hint);
        }

        workspacesPanel.Children.Clear();

        // Workspaces: 1-click direct terminal launch button + hover-reveal remove icon & ContextMenu
        if (host.Profile.Workspaces.Count > 0)
        {
            var wsHeader = FleetUiPrimitives.CreateCaptionText("工作区（点击直达终端目录）", mono: false, muted: true);
            wsHeader.Margin = new Thickness(0, 6, 0, 6);
            workspacesPanel.Children.Add(wsHeader);

            foreach (var ws in host.Profile.Workspaces)
                workspacesPanel.Children.Add(BuildWorkspaceRowCard(host, ws, onLaunchWorkspaceTerminal, onRemoveWorkspace));
        }

        // AI Safety Cautions Guardrails -> Official WPF-UI InfoBar
        for (int i = 0; i < host.Profile.Cautions.Count; i++)
        {
            string caution = host.Profile.Cautions[i];
            if (string.IsNullOrWhiteSpace(caution)) continue;
            var bar = new InfoBar
            {
                Title = "AI 安全禁忌",
                Message = caution,
                Severity = InfoBarSeverity.Warning,
                FontSize = 12,
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 8, 0, 0),
                IsOpen = true,
                IsClosable = false
            };
            AutomationProperties.SetAutomationId(bar, $"HostCautionInfoBar_{i}");
            workspacesPanel.Children.Add(bar);
        }
    }

    public static void RenderEndpoints(
        TextBlock txtHostFingerprint,
        Panel endpointsPanel,
        HostItem host,
        HostSnapshot? snap,
        List<HostItem> allHosts,
        Action<HostItem, string> onLockEndpoint,
        Action<string> notifyToast)
    {
        bool hasFp = !string.IsNullOrWhiteSpace(host.Fingerprint);
        txtHostFingerprint.Text = hasFp ? host.Fingerprint! : "";
        txtHostFingerprint.Visibility = hasFp ? Visibility.Visible : Visibility.Collapsed;
        endpointsPanel.Children.Clear();

        var ordered = host.Endpoints.OrderBy(e => e.Priority).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            var ep = ordered[i];
            bool active = snap?.ActiveEndpoint?.Label == ep.Label && snap?.ActiveEndpoint?.Address == ep.Address;
            endpointsPanel.Children.Add(BuildEndpointRowCard(host, snap, allHosts, ep, active, onLockEndpoint, notifyToast));
        }
    }

    public static void RenderRightContainers(
        TextBlock txtRightTabContainers,
        TextBlock txtRightContainersSummary,
        Panel rightContainersPanel,
        HostItem host,
        HostSnapshot? snap,
        Action<string, string> onOpenTerminalCommand)
    {
        rightContainersPanel.Children.Clear();
        var containers = snap?.Containers ?? [];
        int running = containers.Count(c => string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase));
        int exited = containers.Count - running;

        txtRightTabContainers.Text = containers.Count > 0 ? $"Docker 容器 ({containers.Count})" : "Docker 容器";
        txtRightContainersSummary.Text = containers.Count > 0
            ? $"共 {containers.Count} 个容器 · 运行中 {running}{(exited > 0 ? $" · 已停止 {exited}" : "")}"
            : (!string.IsNullOrWhiteSpace(snap?.DockerError) ? $"Docker 提示：{snap!.DockerError}" : "此主机当前未检测到 Docker 容器");

        foreach (var c in containers)
            rightContainersPanel.Children.Add(BuildContainerRowCard(host, c, onOpenTerminalCommand));
    }

    private static CardControl BuildWorkspaceRowCard(
        HostItem host,
        HostWorkspace ws,
        Action<HostItem, string?> onLaunchWorkspaceTerminal,
        Action<HostItem, string> onRemoveWorkspace)
    {
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 8, 0) };
        var header = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var folderIcon = new SymbolIcon(SymbolRegular.Folder20) { FontSize = 14, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        folderIcon.SetResourceReference(Control.ForegroundProperty, "AccentFillColorDefaultBrush");
        Grid.SetColumn(folderIcon, 0);
        titleRow.Children.Add(folderIcon);

        var nameTxt = FleetUiPrimitives.CreateBodyStrongText(ws.Name);
        nameTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(nameTxt, 1);
        titleRow.Children.Add(nameTxt);
        header.Children.Add(titleRow);

        var rootTxt = FleetUiPrimitives.CreateCaptionText(ws.Root, mono: false, muted: true, tabular: true);
        rootTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        rootTxt.Margin = new Thickness(20, 2, 0, 0);
        header.Children.Add(rootTxt);
        headerGrid.Children.Add(header);

        var btnRemove = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Delete20, $"移除工作区 {ws.Name}");
        AutomationProperties.SetAutomationId(btnRemove, $"BtnRemoveWorkspace_{ws.Name}");
        btnRemove.Click += (_, e) => { e.Handled = true; onRemoveWorkspace(host, ws.Name); };

        var btnTerm = new UiButton
        {
            Content = "终端",
            Icon = new SymbolIcon(SymbolRegular.WindowConsole20) { FontSize = 13 },
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            ToolTip = $"在分屏终端打开 {ws.Root}"
        };
        AutomationProperties.SetAutomationId(btnTerm, $"BtnLaunchWorkspace_{ws.Name}");
        btnTerm.Click += (_, e) => { e.Handled = true; onLaunchWorkspaceTerminal(host, ws.Root); };

        var menu = new ContextMenu();
        var miOpen = new MenuItem { Header = $"在终端打开 ({ws.Root})" };
        miOpen.Click += (_, _) => onLaunchWorkspaceTerminal(host, ws.Root);
        var miRemove = new MenuItem { Header = "移除工作区" };
        miRemove.Click += (_, _) => onRemoveWorkspace(host, ws.Name);
        menu.Items.Add(miOpen);
        menu.Items.Add(miRemove);

        var card = new CardControl
        {
            Header = headerGrid,
            Content = btnTerm,
            MinHeight = 56,
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 4),
            CornerRadius = new CornerRadius(6),
            ContextMenu = menu
        };
        AutomationProperties.SetAutomationId(card, $"WorkspaceCard_{ws.Name}");
        card.Click += (_, _) => onLaunchWorkspaceTerminal(host, ws.Root);
        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, btnRemove);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        headerGrid.Children.Add(overlay);
        return card;
    }

    private static CardControl BuildEndpointRowCard(
        HostItem host,
        HostSnapshot? snap,
        List<HostItem> allHosts,
        HostEndpoint ep,
        bool active,
        Action<HostItem, string> onLockEndpoint,
        Action<string> notifyToast)
    {
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 8, 0) };
        var header = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var topLine = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = FleetUiPrimitives.CreateStatusDot(active ? "StatusOnlineBrush" : "StatusMutedBrush", new Thickness(0, 0, 7, 0));
        Grid.SetColumn(dot, 0);
        topLine.Children.Add(dot);

        var lbl = FleetUiPrimitives.CreateBodyStrongText(ep.Label);
        lbl.TextTrimming = TextTrimming.CharacterEllipsis;
        lbl.Margin = new Thickness(0, 0, 2, 0);
        Grid.SetColumn(lbl, 1);
        topLine.Children.Add(lbl);

        if ((active && snap?.ActiveEndpoint is not null) || ep.Locked)
        {
            var pills = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (active && snap?.ActiveEndpoint is not null)
                pills.Children.Add(BuildEndpointHitPill(snap.ActiveEndpoint.RttMs));
            if (ep.Locked)
                pills.Children.Add(FleetUiPrimitives.CreateSubtleTag("已锁定", "StatusWarnBgBrush", "StatusWarnBrush", bold: true));
            Grid.SetColumn(pills, 2);
            topLine.Children.Add(pills);
        }

        header.Children.Add(topLine);

        var addr = FleetUiPrimitives.CreateCaptionText($"{ep.Address}:{ep.Port}", mono: false, muted: false, tabular: true);
        addr.Margin = new Thickness(14, 2, 0, 0);
        addr.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Children.Add(addr);
        headerGrid.Children.Add(header);

        // 1 persistent button (copy SSH) + zero-footprint hover-reveal lock/unlock icon + ContextMenu
        var btnLock = FleetUiPrimitives.CreateSubtleIconButton(
            ep.Locked ? SymbolRegular.LockOpen20 : SymbolRegular.LockClosed20,
            ep.Locked ? "解锁该入口" : "锁定优先使用该入口");
        btnLock.Click += (_, e) => { e.Handled = true; onLockEndpoint(host, ep.Label); };

        var btnCopySsh = new UiButton
        {
            Content = "SSH",
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            ToolTip = "复制该入口的 SSH 命令（多入口/同 IP 自动隔离 known_hosts）"
        };
        btnCopySsh.Click += (_, e) =>
        {
            e.Handled = true;
            string cmd = DisplayFormatters.FormatSshCommand(host, snap, allHosts, ep);
            Clipboard.SetText(cmd);
            notifyToast($"已复制：{cmd}");
        };

        var menu = new ContextMenu();
        var miCopy = new MenuItem { Header = "复制 SSH 命令" };
        miCopy.Click += (_, _) =>
        {
            string cmd = DisplayFormatters.FormatSshCommand(host, snap, allHosts, ep);
            Clipboard.SetText(cmd);
            notifyToast($"已复制：{cmd}");
        };
        var miLock = new MenuItem { Header = ep.Locked ? "解锁入口" : "锁定此入口" };
        miLock.Click += (_, _) => onLockEndpoint(host, ep.Label);
        menu.Items.Add(miCopy);
        menu.Items.Add(miLock);

        var card = new CardControl
        {
            Header = headerGrid,
            Content = btnCopySsh,
            MinHeight = 56,
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 4),
            CornerRadius = new CornerRadius(6),
            ContextMenu = menu
        };
        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, btnLock);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        headerGrid.Children.Add(overlay);
        return card;
    }

    private static CardControl BuildContainerRowCard(
        HostItem host,
        ContainerSummary c,
        Action<string, string> onOpenTerminalCommand)
    {
        bool isRunning = string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase);

        var headerGrid = new Grid { Margin = new Thickness(0, 0, 8, 0) };
        var header = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = FleetUiPrimitives.CreateStatusDot(isRunning ? "StatusOnlineBrush" : "StatusWarnBrush", new Thickness(0, 0, 7, 0));
        Grid.SetColumn(dot, 0);
        titleRow.Children.Add(dot);

        var nameTxt = FleetUiPrimitives.CreateBodyStrongText(c.Name);
        nameTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(nameTxt, 1);
        titleRow.Children.Add(nameTxt);
        header.Children.Add(titleRow);

        var subParts = new List<string> { c.Image };
        if (!string.IsNullOrWhiteSpace(c.Status)) subParts.Add(c.Status);
        if (c.CpuPercent is not null) subParts.Add($"CPU {c.CpuPercent:F1}%");
        if (!string.IsNullOrWhiteSpace(c.EffectiveMemoryDisplay)) subParts.Add(c.EffectiveMemoryDisplay!);
        var subTxt = FleetUiPrimitives.CreateCaptionText(string.Join(" · ", subParts), mono: false, muted: false, tabular: true);
        subTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        subTxt.Margin = new Thickness(14, 2, 0, 0);
        header.Children.Add(subTxt);
        headerGrid.Children.Add(header);

        // Max 1 persistent button on right (Shell if running, Logs if stopped); secondary Logs button in zero-footprint hover overlay
        UiButton persistentBtn;
        UIElement? hoverSecondary = null;
        if (isRunning)
        {
            var btnLogsHover = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.DocumentText20, $"查看 {c.Name} 日志");
            btnLogsHover.Click += (_, e) => { e.Handled = true; onOpenTerminalCommand(host.Id, ContainersView.BuildDockerLogsCommand(c.Name)); };
            hoverSecondary = btnLogsHover;

            persistentBtn = new UiButton
            {
                Content = "Shell",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12
            };
            persistentBtn.Click += (_, e) => { e.Handled = true; onOpenTerminalCommand(host.Id, ContainersView.BuildDockerExecCommand(c.Name)); };
        }
        else
        {
            persistentBtn = new UiButton
            {
                Content = "日志",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12
            };
            persistentBtn.Click += (_, e) => { e.Handled = true; onOpenTerminalCommand(host.Id, ContainersView.BuildDockerLogsCommand(c.Name)); };
        }

        var menu = new ContextMenu();
        if (isRunning)
        {
            var miShell = new MenuItem { Header = "进入容器 Shell" };
            miShell.Click += (_, _) => onOpenTerminalCommand(host.Id, ContainersView.BuildDockerExecCommand(c.Name));
            menu.Items.Add(miShell);
        }
        var miLogs = new MenuItem { Header = "查看容器日志" };
        miLogs.Click += (_, _) => onOpenTerminalCommand(host.Id, ContainersView.BuildDockerLogsCommand(c.Name));
        menu.Items.Add(miLogs);

        var card = new CardControl
        {
            Header = headerGrid,
            Content = persistentBtn,
            MinHeight = 58,
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 4),
            CornerRadius = new CornerRadius(6),
            ContextMenu = menu
        };
        AutomationProperties.SetAutomationId(card, $"HostContainerCard_{c.Name}");
        if (hoverSecondary is not null)
        {
            var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverSecondary);
            overlay.VerticalAlignment = VerticalAlignment.Center;
            headerGrid.Children.Add(overlay);
        }
        return card;
    }

    private static Border BuildEndpointHitPill(int rttMs)
    {
        (string bgKey, string fgKey, string dotKey) = rttMs >= 300
            ? ("StatusDangerBgBrush", "StatusDangerBrush", "StatusDangerBrush")
            : rttMs >= 150
                ? ("StatusWarnBgBrush", "StatusWarnBrush", "StatusWarnBrush")
                : ("QuietLatencyBgBrush", "TextFillColorSecondaryBrush", "StatusOnlineBrush");
        return FleetUiPrimitives.CreateSubtleTag($"已命中 · {rttMs}ms", bgKey, fgKey, mono: false, bold: false, dotBrushKey: dotKey, tabular: true);
    }

    private static void AddKeyValue(Panel panel, string key, string value, bool mono)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var k = FleetUiPrimitives.CreateCaptionText(key, mono: false, muted: true);
        k.VerticalAlignment = VerticalAlignment.Top;
        k.Margin = new Thickness(0, 2, 0, 0);
        Grid.SetColumn(k, 0);
        grid.Children.Add(k);

        var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        v.SetResourceReference(FrameworkElement.StyleProperty, mono ? "FluentTabularBodyStyle" : "FluentBodyStyle");
        Grid.SetColumn(v, 1);
        grid.Children.Add(v);
        panel.Children.Add(grid);
    }
}
