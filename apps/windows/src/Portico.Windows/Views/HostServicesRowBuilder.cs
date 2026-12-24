using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

internal sealed record HostServiceRowCallbacks(
    Func<HostServiceEntry, string> GetServiceKey,
    Func<string, string, string> FormatManagerLabel,
    Func<HostServiceEntry, string?> GetSuggestedLogCommand,
    Func<HostServiceEntry, string?> GetSuggestedErrorLogCommand,
    Func<HostServiceEntry, string, string> BuildFallbackSudoCommand,
    Func<string, bool> SupportsReload,
    Action<HostServiceEntry> OnToggleExpand,
    Action<HostServiceEntry> OnRefreshInspect,
    Action<HostServiceEntry, string, string> OnLifecycleAction,
    Action<string> OnOpenTerminalCommand,
    Action<string> OnDismissPrivilegePrompt,
    Action<string> OnToggleUnitFileExpanded,
    Action<string> OnStatusMessage);

internal sealed record HostServiceDrawerState(
    bool IsExpanded,
    ServiceInspectInfoModel? InspectInfo,
    bool IsInspecting,
    string? InspectError,
    bool IsBusy,
    ServiceActionResultModel? PrivilegePrompt,
    string? ActionError,
    bool IsUnitFileExpanded);

/// <summary>
/// Builds native Fluent 2 independent 56-64px <see cref="CardControl"/> service row cards
/// (4px vertical spacing, max 1 persistent right action button + zero-footprint hover overlay
/// + ContextMenu) and expandable inline diagnostic drawers for <see cref="HostServicesSectionControl"/>.
/// </summary>
internal static class HostServicesRowBuilder
{
    public static UIElement BuildServiceRowContainer(
        HostServiceEntry svc,
        HostServiceDrawerState state,
        HostServiceRowCallbacks cb)
    {
        var wrapper = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        string key = cb.GetServiceKey(svc);

        // Left: Status dot + Mono service name + manager tag + PID + description,
        // paired with a zero-footprint floating hover overlay on the header's right edge.
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 10, 0) };
        var leftStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var topLine = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = FleetUiPrimitives.CreateStatusDot(StateDotBrushKey(svc.State), new Thickness(0, 0, 8, 0));
        Grid.SetColumn(dot, 0);
        topLine.Children.Add(dot);

        var nameText = FleetUiPrimitives.CreateBodyStrongText(svc.Name);
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(nameText, 1);
        topLine.Children.Add(nameText);

        var trailing = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        trailing.Children.Add(FleetUiPrimitives.CreateSubtleTag(
            cb.FormatManagerLabel(svc.Manager, svc.Scope), "QuietTierBgBrush", "TextFillColorSecondaryBrush"));

        if (svc.Pid is not null)
        {
            var pidTxt = FleetUiPrimitives.CreateCaptionText($"PID {svc.Pid}", mono: false, muted: true, tabular: true);
            pidTxt.Margin = new Thickness(8, 0, 0, 0);
            trailing.Children.Add(pidTxt);
        }
        Grid.SetColumn(trailing, 2);
        topLine.Children.Add(trailing);
        leftStack.Children.Add(topLine);

        string? sub = svc.Description ?? svc.CommandOrPath;
        if (!string.IsNullOrWhiteSpace(sub))
        {
            var subTxt = FleetUiPrimitives.CreateCaptionText(sub, mono: false, muted: true);
            subTxt.TextTrimming = TextTrimming.CharacterEllipsis;
            subTxt.Margin = new Thickness(15, 2, 0, 0);
            leftStack.Children.Add(subTxt);
        }
        headerGrid.Children.Add(leftStack);

        // Right: Status badge + sole persistent high-frequency action button + expand chevron (zero dead gap!)
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(BuildStateBadge(svc));
        if (svc.IsAutoStartInactive)
            right.Children.Add(FleetUiPrimitives.CreateSubtleTag("自启未运行", "StatusWarnBgBrush", "StatusWarnBrush", bold: true));

        string? logCmd = cb.GetSuggestedLogCommand(svc);
        var primaryBtn = BuildPersistentActionButton(svc, state.IsBusy, logCmd, cb);
        if (primaryBtn is not null)
        {
            primaryBtn.Margin = new Thickness(8, 0, 0, 0);
            right.Children.Add(primaryBtn);
        }

        var chevron = new SymbolIcon(state.IsExpanded ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20)
        {
            FontSize = 14,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        chevron.SetResourceReference(Control.ForegroundProperty, "TextFillColorTertiaryBrush");
        right.Children.Add(chevron);

        var card = new CardControl
        {
            Header = headerGrid,
            Content = right,
            MinHeight = 58,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            ContextMenu = BuildServiceContextMenu(svc, state.IsBusy, cb)
        };
        AutomationProperties.SetAutomationId(card, $"ServiceCard_{svc.Name}");
        card.Click += (_, _) => cb.OnToggleExpand(svc);

        if (svc.SupportsLifecycleActions && logCmd is not null)
        {
            var hoverTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var btnLogIcon = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.WindowConsole20, $"查看 {svc.Name} 实时日志");
            btnLogIcon.Click += (_, e) => { e.Handled = true; cb.OnOpenTerminalCommand(logCmd); };
            hoverTools.Children.Add(btnLogIcon);
            var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
            overlay.VerticalAlignment = VerticalAlignment.Center;
            headerGrid.Children.Add(overlay);
        }

        wrapper.Children.Add(card);
        if (state.IsExpanded)
            wrapper.Children.Add(BuildDetailDrawer(svc, key, state, cb));
        return wrapper;
    }

    private static UiButton? BuildPersistentActionButton(
        HostServiceEntry svc, bool isBusy, string? logCmd, HostServiceRowCallbacks cb)
    {
        if (svc.SupportsLifecycleActions)
        {
            bool canRestart = svc.IsRunning || svc.IsStarting;
            string label = canRestart ? "重启" : "启动";
            string action = canRestart ? "restart" : "start";
            var btn = MakeSmallButton(label, canRestart ? ControlAppearance.Transparent : ControlAppearance.Primary, isEnabled: !isBusy);
            if (canRestart)
            {
                btn.BorderThickness = new Thickness(0);
                btn.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
            }
            AutomationProperties.SetAutomationId(btn, $"BtnSvcPrimary_{svc.Name}");
            btn.Click += (_, e) => { e.Handled = true; cb.OnLifecycleAction(svc, action, label); };
            return btn;
        }
        if (logCmd is not null)
        {
            var btn = MakeSmallButton("日志", ControlAppearance.Transparent);
            btn.BorderThickness = new Thickness(0);
            btn.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
            AutomationProperties.SetAutomationId(btn, $"BtnSvcPrimary_{svc.Name}");
            btn.Click += (_, e) => { e.Handled = true; cb.OnOpenTerminalCommand(logCmd); };
            return btn;
        }
        return null;
    }

    private static ContextMenu BuildServiceContextMenu(HostServiceEntry svc, bool isBusy, HostServiceRowCallbacks cb)
    {
        var menu = new ContextMenu();
        if (svc.SupportsLifecycleActions)
        {
            if (!svc.IsRunning && !svc.IsStarting)
                AddMenuItem(menu, "启动服务", !isBusy, () => cb.OnLifecycleAction(svc, "start", "启动"));
            if (svc.IsRunning || svc.IsStarting)
            {
                AddMenuItem(menu, "重启服务", !isBusy, () => cb.OnLifecycleAction(svc, "restart", "重启"));
                AddMenuItem(menu, "停止服务", !isBusy, () => cb.OnLifecycleAction(svc, "stop", "停止"));
            }
            if (cb.SupportsReload(svc.Manager) && svc.IsRunning)
                AddMenuItem(menu, "重载配置", !isBusy, () => cb.OnLifecycleAction(svc, "reload", "重载"));
            AddMenuItem(menu, svc.AutoStart ? "禁用开机自启" : "启用开机自启", !isBusy,
                () => cb.OnLifecycleAction(svc, svc.AutoStart ? "disable" : "enable", svc.AutoStart ? "禁自启" : "设自启"));
            if (svc.IsFailed)
                AddMenuItem(menu, "重置失败状态", !isBusy, () => cb.OnLifecycleAction(svc, "reset_failed", "重置失败"));
            menu.Items.Add(new Separator());
        }

        if (cb.GetSuggestedLogCommand(svc) is string logCmd)
            AddMenuItem(menu, "实时日志 (终端)", true, () => cb.OnOpenTerminalCommand(logCmd));
        if (cb.GetSuggestedErrorLogCommand(svc) is string errCmd)
            AddMenuItem(menu, "错误日志 (终端)", true, () => cb.OnOpenTerminalCommand(errCmd));
        AddMenuItem(menu, "展开/刷新诊断详情", true, () => cb.OnToggleExpand(svc));
        return menu;
    }

    private static UIElement BuildDetailDrawer(
        HostServiceEntry svc, string key, HostServiceDrawerState state, HostServiceRowCallbacks cb)
    {
        var drawer = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 4, 0, 2)
        };
        drawer.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorSecondaryBrush");
        drawer.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");

        var content = new StackPanel();
        content.Children.Add(BuildActionToolbar(svc, state.IsInspecting, state.IsBusy, cb));
        if (state.PrivilegePrompt is not null)
            content.Children.Add(BuildPrivilegeInfoBar(svc, key, state.PrivilegePrompt, cb));
        if (!string.IsNullOrWhiteSpace(state.ActionError))
            content.Children.Add(BuildInlineErrorInfoBar("操作失败", state.ActionError));

        if (state.IsInspecting && state.InspectInfo is null)
            content.Children.Add(FleetUiPrimitives.CreateCaptionText("正在拉取服务运行指标、启动命令、监听端口与最近错误…", muted: true));
        else if (!string.IsNullOrWhiteSpace(state.InspectError) && state.InspectInfo is null)
            content.Children.Add(BuildInlineErrorInfoBar("诊断信息获取失败", state.InspectError));
        else if (state.InspectInfo is not null)
            AppendDiagnostics(content, svc, key, state.InspectInfo, state.IsUnitFileExpanded, cb);

        drawer.Child = content;
        return drawer;
    }

    private static DockPanel BuildActionToolbar(HostServiceEntry svc, bool isInspecting, bool isBusy, HostServiceRowCallbacks cb)
    {
        var dock = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var refreshBtn = MakeSmallButton(isInspecting ? "读取中…" : "刷新详情", ControlAppearance.Secondary,
            SymbolRegular.ArrowClockwise20, isEnabled: !isInspecting && !isBusy);
        refreshBtn.Click += (_, _) => cb.OnRefreshInspect(svc);
        DockPanel.SetDock(refreshBtn, Dock.Right);
        dock.Children.Add(refreshBtn);

        var wrap = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (svc.SupportsLifecycleActions)
        {
            if (!svc.IsRunning && !svc.IsStarting)
                wrap.Children.Add(MakeLifecycleBtn("启动", "start", svc, isBusy, ControlAppearance.Primary, cb));
            if (svc.IsRunning || svc.IsStarting)
            {
                wrap.Children.Add(MakeLifecycleBtn("重启", "restart", svc, isBusy, ControlAppearance.Secondary, cb));
                wrap.Children.Add(MakeLifecycleBtn("停止", "stop", svc, isBusy, ControlAppearance.Secondary, cb));
            }
            if (cb.SupportsReload(svc.Manager) && svc.IsRunning)
                wrap.Children.Add(MakeLifecycleBtn("重载", "reload", svc, isBusy, ControlAppearance.Secondary, cb));
            wrap.Children.Add(MakeLifecycleBtn(svc.AutoStart ? "禁自启" : "设自启", svc.AutoStart ? "disable" : "enable",
                svc, isBusy, ControlAppearance.Secondary, cb));
            if (svc.IsFailed)
                wrap.Children.Add(MakeLifecycleBtn("重置失败", "reset_failed", svc, isBusy, ControlAppearance.Secondary, cb));
        }
        else
        {
            var ro = FleetUiPrimitives.CreateCaptionText("该服务管理器仅支持只读诊断与日志查看", muted: true);
            ro.Margin = new Thickness(0, 0, 8, 4);
            wrap.Children.Add(ro);
        }

        if (cb.GetSuggestedLogCommand(svc) is string logCmd)
        {
            var btnLog = MakeSmallButton("实时日志", ControlAppearance.Secondary, SymbolRegular.WindowConsole20, new Thickness(0, 0, 6, 4));
            btnLog.Click += (_, _) => cb.OnOpenTerminalCommand(logCmd);
            wrap.Children.Add(btnLog);
        }
        if (cb.GetSuggestedErrorLogCommand(svc) is string errCmd)
        {
            var btnErr = MakeSmallButton("错误日志", ControlAppearance.Secondary, SymbolRegular.Warning20, new Thickness(0, 0, 6, 4));
            btnErr.Click += (_, _) => cb.OnOpenTerminalCommand(errCmd);
            wrap.Children.Add(btnErr);
        }

        dock.Children.Add(wrap);
        return dock;
    }

    private static UIElement BuildPrivilegeInfoBar(
        HostServiceEntry svc, string key, ServiceActionResultModel privPrompt, HostServiceRowCallbacks cb)
    {
        string sudoCmd = !string.IsNullOrWhiteSpace(privPrompt.SuggestedTerminalCommand)
            ? privPrompt.SuggestedTerminalCommand
            : cb.BuildFallbackSudoCommand(svc, privPrompt.Action);

        var surface = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 8)
        };
        surface.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
        surface.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        var host = new Grid();
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var bar = new InfoBar
        {
            Title = "需要管理员权限",
            Message = string.IsNullOrWhiteSpace(privPrompt.Message) ? "此服务操作需要管理员权限（sudo）。" : privPrompt.Message,
            Severity = InfoBarSeverity.Warning,
            BorderThickness = new Thickness(0),
            FontSize = 12,
            IsOpen = true,
            IsClosable = false
        };
        bar.Resources["SystemFillColorCautionBackgroundBrush"] = System.Windows.Media.Brushes.Transparent;
        Grid.SetColumn(bar, 0);
        host.Children.Add(bar);

        var sudoBtn = MakeSmallButton("在终端使用 sudo 执行", ControlAppearance.Secondary, SymbolRegular.WindowConsole20, new Thickness(0, 0, 10, 0));
        sudoBtn.VerticalAlignment = VerticalAlignment.Center;
        sudoBtn.Click += (_, _) => { cb.OnDismissPrivilegePrompt(key); cb.OnOpenTerminalCommand(sudoCmd); };
        Grid.SetColumn(sudoBtn, 1);
        host.Children.Add(sudoBtn);

        surface.Child = host;
        return surface;
    }

    private static InfoBar BuildInlineErrorInfoBar(string title, string message) => new()
    {
        Title = title,
        Message = message,
        Severity = InfoBarSeverity.Error,
        FontSize = 12,
        Padding = new Thickness(10, 6, 10, 6),
        Margin = new Thickness(0, 0, 0, 8),
        IsOpen = true,
        IsClosable = false
    };

    private static void AppendDiagnostics(
        StackPanel content, HostServiceEntry svc, string key, ServiceInspectInfoModel info, bool isUnitExpanded, HostServiceRowCallbacks cb)
    {
        var metricsWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-6, 0, 0, 8) };
        string stateSummary = FormatInspectStates(info);
        if (!string.IsNullOrEmpty(stateSummary))
            metricsWrap.Children.Add(FleetUiPrimitives.CreateSubtleTag($"状态 {stateSummary}", "SubtleFillColorSecondaryBrush", "TextFillColorSecondaryBrush"));
        if ((info.MainPid ?? svc.Pid) is uint pid)
            metricsWrap.Children.Add(FleetUiPrimitives.CreateSubtleTag($"PID {pid}", "QuietTierBgBrush", "TextFillColorSecondaryBrush", tabular: true));
        if (info.MemoryBytes is > 0)
            metricsWrap.Children.Add(FleetUiPrimitives.CreateSubtleTag($"内存 {DisplayFormatters.FormatBytes(info.MemoryBytes)}", "QuietTierBgBrush", "TextFillColorSecondaryBrush", tabular: true));
        if (info.TasksCurrent is > 0)
            metricsWrap.Children.Add(FleetUiPrimitives.CreateSubtleTag($"任务 {info.TasksCurrent}", "QuietTierBgBrush", "TextFillColorSecondaryBrush", tabular: true));
        if (info.StartupDurationMs is > 0)
        {
            string dur = info.StartupDurationMs.Value >= 1000 ? $"启动 {info.StartupDurationMs.Value / 1000.0:F2}s" : $"启动 {info.StartupDurationMs.Value}ms";
            metricsWrap.Children.Add(FleetUiPrimitives.CreateSubtleTag(dur, "QuietTierBgBrush",
                info.StartupDurationMs.Value >= 3000 ? "StatusWarnBrush" : "TextFillColorSecondaryBrush", tabular: true));
        }
        if (!string.IsNullOrWhiteSpace(info.ExitCode))
            metricsWrap.Children.Add(FleetUiPrimitives.CreateSubtleTag($"退出码 {info.ExitCode}", "StatusDangerBgBrush", "StatusDangerBrush", bold: true, tabular: true));
        if (metricsWrap.Children.Count > 0) content.Children.Add(metricsWrap);

        if (!string.IsNullOrWhiteSpace(info.ActiveEnterTimestamp))
            content.Children.Add(BuildMetaRow("状态变更", info.ActiveEnterTimestamp, mono: false, copyable: false, cb.OnStatusMessage));
        if (!string.IsNullOrWhiteSpace(info.WorkingDir))
            content.Children.Add(BuildMetaRow("工作目录", info.WorkingDir, mono: false, copyable: true, cb.OnStatusMessage));
        if (!string.IsNullOrWhiteSpace(info.UnitFilePath))
            content.Children.Add(BuildMetaRow("配置文件", info.UnitFilePath, mono: false, copyable: true, cb.OnStatusMessage));
        string? execStart = !string.IsNullOrWhiteSpace(info.ExecStart) ? info.ExecStart : svc.CommandOrPath;
        if (!string.IsNullOrWhiteSpace(execStart))
            content.Children.Add(BuildMetaRow("启动命令", execStart, mono: true, copyable: true, cb.OnStatusMessage));

        if (info.ListeningPorts.Count > 0)
        {
            var portsDock = new DockPanel { Margin = new Thickness(0, 4, 0, 8) };
            var lbl = FleetUiPrimitives.CreateCaptionText("监听端口", muted: true);
            lbl.Width = 68;
            DockPanel.SetDock(lbl, Dock.Left);
            portsDock.Children.Add(lbl);
            var portsWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-6, 0, 0, 0) };
            foreach (ushort port in info.ListeningPorts.Distinct().OrderBy(p => p))
                portsWrap.Children.Add(FleetUiPrimitives.CreateSubtleTag($":{port}", "QuietLatencyBgBrush", "TextFillColorSecondaryBrush", dotBrushKey: "StatusOnlineBrush", tabular: true));
            portsDock.Children.Add(portsWrap);
            content.Children.Add(portsDock);
        }

        if (info.RecentErrors.Count > 0)
        {
            var errHeader = FleetUiPrimitives.CreateCaptionText($"最近错误 / 警告 ({info.RecentErrors.Count} 条)", mono: true, muted: false);
            errHeader.FontWeight = FontWeights.SemiBold;
            errHeader.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
            errHeader.Margin = new Thickness(0, 4, 0, 4);
            content.Children.Add(errHeader);

            var errBox = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 8) };
            errBox.SetResourceReference(Border.BackgroundProperty, "StatusDangerBgBrush");
            var errLines = new StackPanel();
            foreach (var line in info.RecentErrors.Take(8))
            {
                var lineTxt = FleetUiPrimitives.CreateCaptionText(line, mono: true, muted: false);
                lineTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                lineTxt.TextWrapping = TextWrapping.Wrap;
                lineTxt.Margin = new Thickness(0, 0, 0, 2);
                errLines.Children.Add(lineTxt);
            }
            errBox.Child = errLines;
            content.Children.Add(errBox);
        }

        if (!string.IsNullOrWhiteSpace(info.UnitFileContent))
        {
            var unitBar = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
            if (isUnitExpanded)
            {
                var copyBtn = MakeSmallButton("复制全文", ControlAppearance.Transparent, SymbolRegular.Copy16);
                copyBtn.BorderThickness = new Thickness(0);
                copyBtn.Click += (_, _) => { Clipboard.SetText(info.UnitFileContent); cb.OnStatusMessage($"已复制 {svc.Name} Unit 配置内容"); };
                DockPanel.SetDock(copyBtn, Dock.Right);
                unitBar.Children.Add(copyBtn);
            }
            var toggleBtn = MakeSmallButton(isUnitExpanded ? "收起配置 / Unit 文件" : "查看配置 / Unit 文件",
                ControlAppearance.Transparent, isUnitExpanded ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20);
            toggleBtn.BorderThickness = new Thickness(0);
            toggleBtn.HorizontalAlignment = HorizontalAlignment.Left;
            toggleBtn.Click += (_, _) => cb.OnToggleUnitFileExpanded(key);
            unitBar.Children.Add(toggleBtn);
            content.Children.Add(unitBar);

            if (isUnitExpanded)
            {
                var unitViewer = new TextBox
                {
                    Text = info.UnitFileContent, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 180,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 12,
                    Padding = new Thickness(10, 8, 10, 8), BorderThickness = new Thickness(1)
                };
                unitViewer.SetResourceReference(Control.FontFamilyProperty, "MonoFont");
                unitViewer.SetResourceReference(Control.BackgroundProperty, "InsetSurfaceBgBrush");
                unitViewer.SetResourceReference(Control.ForegroundProperty, "TextFillColorSecondaryBrush");
                unitViewer.SetResourceReference(Control.BorderBrushProperty, "CardStrokeColorDefaultBrush");
                content.Children.Add(unitViewer);
            }
        }
    }

    private static UIElement BuildMetaRow(string label, string value, bool mono, bool copyable, Action<string> notifyStatus)
    {
        var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var k = FleetUiPrimitives.CreateCaptionText(label, muted: true);
        k.Width = 68;
        k.VerticalAlignment = VerticalAlignment.Top;
        k.Margin = new Thickness(0, 2, 0, 0);
        DockPanel.SetDock(k, Dock.Left);
        dp.Children.Add(k);

        if (copyable)
        {
            var copyBtn = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Copy16, $"复制{label}");
            copyBtn.Click += (_, _) => { Clipboard.SetText(value); notifyStatus($"已复制{label}"); };
            DockPanel.SetDock(copyBtn, Dock.Right);
            dp.Children.Add(copyBtn);
        }

        var v = FleetUiPrimitives.CreateCaptionText(value, mono: mono, muted: false);
        v.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        v.TextWrapping = TextWrapping.Wrap;
        dp.Children.Add(v);
        return dp;
    }

    private static UIElement BuildStateBadge(HostServiceEntry svc) => svc.State switch
    {
        "running" => FleetUiPrimitives.CreateSubtleTag(svc.StateLabel, "QuietLatencyBgBrush", "TextFillColorSecondaryBrush", dotBrushKey: "StatusOnlineBrush"),
        "starting" or "stopping" => FleetUiPrimitives.CreateSubtleTag(svc.StateLabel, "StatusWarnBgBrush", "StatusWarnBrush", bold: true),
        "failed" => FleetUiPrimitives.CreateSubtleTag(svc.StateLabel, "StatusDangerBgBrush", "StatusDangerBrush", bold: true),
        _ => FleetUiPrimitives.CreateSubtleTag(svc.StateLabel, "SubtleFillColorSecondaryBrush", "TextFillColorTertiaryBrush")
    };

    private static UiButton MakeLifecycleBtn(
        string label, string action, HostServiceEntry svc, bool isBusy, ControlAppearance appearance, HostServiceRowCallbacks cb)
    {
        var btn = MakeSmallButton(label, appearance, margin: new Thickness(0, 0, 6, 4), isEnabled: !isBusy);
        btn.Click += (_, _) => cb.OnLifecycleAction(svc, action, label);
        return btn;
    }

    private static UiButton MakeSmallButton(
        string label, ControlAppearance appearance, SymbolRegular? symbol = null, Thickness? margin = null, bool isEnabled = true)
    {
        var btn = new UiButton
        {
            Content = label, Appearance = appearance, Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12, Margin = margin ?? new Thickness(0), IsEnabled = isEnabled, VerticalAlignment = VerticalAlignment.Center
        };
        if (symbol.HasValue) btn.Icon = new SymbolIcon(symbol.Value) { FontSize = 13 };
        return btn;
    }

    private static void AddMenuItem(ContextMenu menu, string header, bool enabled, Action onClick)
    {
        var mi = new MenuItem { Header = header, IsEnabled = enabled };
        mi.Click += (_, _) => onClick();
        menu.Items.Add(mi);
    }

    private static string StateDotBrushKey(string state) => state switch
    {
        "running" => "StatusOnlineBrush",
        "starting" or "stopping" => "StatusWarnBrush",
        "failed" => "StatusDangerBrush",
        "exited" => "GpuAccentBrush",
        _ => "StatusMutedBrush"
    };

    private static string FormatInspectStates(ServiceInspectInfoModel info)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(info.LoadState)) parts.Add(info.LoadState);
        if (!string.IsNullOrWhiteSpace(info.ActiveState)) parts.Add(info.ActiveState);
        string baseStr = string.Join(" / ", parts);
        return string.IsNullOrWhiteSpace(info.SubState)
            ? baseStr
            : (string.IsNullOrEmpty(baseStr) ? info.SubState : $"{baseStr} ({info.SubState})");
    }
}
