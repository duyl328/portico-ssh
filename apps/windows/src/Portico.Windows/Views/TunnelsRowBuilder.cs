using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

internal sealed record TunnelRuleCallbacks(
    Action<string, bool> OnToggleActive,
    Action<string, bool> OnToggleAutoStart,
    Action<string> OnCopyAddress,
    Action<string> OnDelete);

internal sealed record EphemeralTunnelCallbacks(
    Action<int> OnOpenInBrowser,
    Action<string> OnCopyAddress,
    Action<string> OnClose);

internal sealed record RemotePortCallbacks(
    Action<bool> OnToggleShowSystemPorts,
    Action<int, int, string?> OnQuickMapLocal,
    Action<int, int, string?> OnPrefillForm);

/// <summary>
/// Builds native Fluent 2 independent <see cref="CardControl"/> row stacks for
/// <see cref="TunnelsView"/>: Persistent Forwarding Rules (with <see cref="ToggleSwitch"/>),
/// Ephemeral Loopback Tunnels (with TTL &amp; '浏览器打开'), and Auto-Sniffed Remote Listening Ports.
/// </summary>
internal static class TunnelsRowBuilder
{
    private static readonly HashSet<int> SystemPorts = [22, 53, 68, 111, 135, 139, 445, 631, 5353];

    public static void PopulatePersistentRules(
        Panel panel,
        IReadOnlyList<PortForwardRuleStatusModel> rules,
        TunnelRuleCallbacks cb)
    {
        if (rules.Count == 0)
        {
            panel.Children.Add(BuildEmptyCard("暂无持久转发规则。勾选「保存为持久规则」后，重启 Portico 或休眠唤醒均可自动恢复。"));
            return;
        }

        foreach (var item in rules)
            panel.Children.Add(BuildPersistentRuleCard(item, cb));
    }

    public static void PopulateEphemeralTunnels(
        Panel panel,
        IReadOnlyList<TunnelInfo> tunnels,
        EphemeralTunnelCallbacks cb)
    {
        if (tunnels.Count == 0)
        {
            panel.Children.Add(BuildEmptyCard("当前无临时回环隧道。取消勾选「保存为持久规则」或使用 AI 临时隧道时将在此显示。"));
            return;
        }

        foreach (var t in tunnels)
            panel.Children.Add(BuildEphemeralTunnelCard(t, cb));
    }

    public static void PopulateRemotePorts(
        Panel panel,
        IReadOnlyList<ListeningPort> ports,
        bool hasHost,
        bool showSystemPorts,
        RemotePortCallbacks cb)
    {
        if (ports.Count == 0)
        {
            panel.Children.Add(BuildEmptyCard(hasHost ? "未探测到远端 TCP 监听端口。" : "请先选择主机以自动嗅探远端监听端口。"));
            return;
        }

        int hiddenCount = ports.Count(IsSystemPort);
        var visible = showSystemPorts
            ? ports.ToList()
            : ports.Where(p => !IsSystemPort(p)).ToList();

        if (hiddenCount > 0)
        {
            var chk = new CheckBox
            {
                Content = showSystemPorts
                    ? $"已显示系统端口（含 {hiddenCount} 个系统/SSH 端口）"
                    : $"显示被隐藏的 {hiddenCount} 个系统端口（22/53/5353 等）",
                IsChecked = showSystemPorts,
                FontSize = 12,
                Margin = new Thickness(2, 0, 0, 8)
            };
            chk.SetResourceReference(CheckBox.ForegroundProperty, "TextFillColorSecondaryBrush");
            chk.Checked += (_, _) => cb.OnToggleShowSystemPorts(true);
            chk.Unchecked += (_, _) => cb.OnToggleShowSystemPorts(false);
            panel.Children.Add(chk);
        }

        foreach (var p in visible.OrderBy(x => x.Port))
            panel.Children.Add(BuildRemotePortCard(p, cb));
    }

    private static CardControl BuildPersistentRuleCard(PortForwardRuleStatusModel item, TunnelRuleCallbacks cb)
    {
        var r = item.Rule;
        string copyVal = string.IsNullOrWhiteSpace(item.AccessUrl) ? r.RouteDescription : item.AccessUrl;

        var headerGrid = new Grid { Margin = new Thickness(0, 0, 12, 0) };
        var leftStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var titleRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = FleetUiPrimitives.CreateStatusDot(
            item.Active ? "StatusOnlineBrush" : "StatusMutedBrush", new Thickness(0, 0, 8, 0));
        Grid.SetColumn(dot, 0);
        titleRow.Children.Add(dot);

        var nameTxt = FleetUiPrimitives.CreateBodyStrongText(string.IsNullOrWhiteSpace(r.Label) ? r.KindLabel : r.Label);
        nameTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(nameTxt, 1);
        titleRow.Children.Add(nameTxt);

        var trailing = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        trailing.Children.Add(FleetUiPrimitives.CreateSubtleTag(
            r.KindFlag, "QuietTierBgBrush", "TextFillColorSecondaryBrush", bold: true, borderBrushKey: "QuietTierBorderBrush", tabular: true));

        if (r.AutoStart)
        {
            var autoTxt = FleetUiPrimitives.CreateCaptionText("自动恢复", muted: true);
            autoTxt.Margin = new Thickness(8, 0, 0, 0);
            trailing.Children.Add(autoTxt);
        }
        Grid.SetColumn(trailing, 2);
        titleRow.Children.Add(trailing);
        leftStack.Children.Add(titleRow);

        string sub = r.RouteDescription + (item.Active && item.ActiveConnections > 0 ? $" · {item.ActiveConnections} 活跃连接" : "");
        var subTxt = FleetUiPrimitives.CreateCaptionText(sub, mono: false, muted: false, tabular: true);
        subTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        subTxt.Margin = new Thickness(15, 2, 0, 0);
        leftStack.Children.Add(subTxt);

        if (!string.IsNullOrWhiteSpace(item.LastError))
        {
            var errTxt = FleetUiPrimitives.CreateCaptionText(item.LastError!, muted: false);
            errTxt.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
            errTxt.TextWrapping = TextWrapping.Wrap;
            errTxt.Margin = new Thickness(15, 3, 0, 0);
            leftStack.Children.Add(errTxt);
        }

        headerGrid.Children.Add(leftStack);

        var toggle = new ToggleSwitch
        {
            IsChecked = item.Active,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = item.Active ? "停止此转发规则" : "启动此转发规则"
        };
        AutomationProperties.SetAutomationId(toggle, $"TunnelRuleToggle_{r.Id}");
        toggle.Click += (_, _) => cb.OnToggleActive(r.Id, item.Active);

        var card = new CardControl
        {
            Header = headerGrid,
            Content = toggle,
            MinHeight = 60,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 4),
            ContextMenu = BuildRuleContextMenu(item, copyVal, cb)
        };
        AutomationProperties.SetAutomationId(card, $"TunnelRuleCard_{r.Id}");

        // Zero-footprint floating hover overlay for secondary actions (copy / auto-start / delete)
        var hoverTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnCopy = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Copy16, "复制映射地址");
        btnCopy.Click += (_, e) => { e.Handled = true; cb.OnCopyAddress(copyVal); };
        hoverTools.Children.Add(btnCopy);

        var btnAuto = FleetUiPrimitives.CreateSubtleIconButton(
            r.AutoStart ? SymbolRegular.ArrowSync20 : SymbolRegular.ArrowSyncOff20,
            r.AutoStart ? "关闭唤醒自动恢复" : "开启唤醒自动恢复");
        btnAuto.Click += (_, e) => { e.Handled = true; cb.OnToggleAutoStart(r.Id, !r.AutoStart); };
        hoverTools.Children.Add(btnAuto);

        var btnDel = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Delete20, "删除持久规则");
        btnDel.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        btnDel.Click += (_, e) => { e.Handled = true; cb.OnDelete(r.Id); };
        hoverTools.Children.Add(btnDel);

        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        headerGrid.Children.Add(overlay);

        return card;
    }

    private static CardControl BuildEphemeralTunnelCard(TunnelInfo t, EphemeralTunnelCallbacks cb)
    {
        string localAddr = $"http://127.0.0.1:{t.LocalPort}";
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 10, 0) };
        var leftStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var specTxt = FleetUiPrimitives.CreateBodyStrongText(
            $"127.0.0.1:{t.LocalPort} → {t.HostName} ({t.RemoteHost}:{t.RemotePort})", mono: false, tabular: true);
        specTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        leftStack.Children.Add(specTxt);

        string metaText = t.TtlSecs is not null ? $"TTL {t.TtlSecs}s · id {t.Id}" : $"id {t.Id}";
        var metaTxt = FleetUiPrimitives.CreateCaptionText(metaText, mono: false, muted: true, tabular: true);
        metaTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        metaTxt.Margin = new Thickness(0, 2, 0, 0);
        leftStack.Children.Add(metaTxt);
        headerGrid.Children.Add(leftStack);

        var btnOpen = MakeRowButton("浏览器打开", $"BtnOpenBrowser_{t.Id}", () => cb.OnOpenInBrowser(t.LocalPort));

        var card = new CardControl
        {
            Header = headerGrid,
            Content = btnOpen,
            MinHeight = 56,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 4),
            ContextMenu = BuildEphemeralContextMenu(t, localAddr, cb)
        };
        AutomationProperties.SetAutomationId(card, $"EphemeralTunnelCard_{t.Id}");

        var hoverTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var btnClose = FleetUiPrimitives.CreateSubtleIconButton(SymbolRegular.Dismiss16, "关闭临时隧道");
        btnClose.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        AutomationProperties.SetAutomationId(btnClose, $"BtnCloseTunnel_{t.Id}");
        btnClose.Click += (_, e) => { e.Handled = true; cb.OnClose(t.Id); };
        hoverTools.Children.Add(btnClose);

        var overlay = FleetUiPrimitives.CreateCardHeaderOverlay(card, hoverTools);
        overlay.VerticalAlignment = VerticalAlignment.Center;
        headerGrid.Children.Add(overlay);

        return card;
    }

    private static CardControl BuildRemotePortCard(ListeningPort p, RemotePortCallbacks cb)
    {
        bool localBusy = !HostMergeHelper.IsLocalPortAvailable(p.Port);
        int suggestedPort = localBusy ? HostMergeHelper.SuggestAvailableLocalPort(p.Port) : p.Port;
        string? svcName = p.Container ?? p.Process;

        var leftStack = new StackPanel { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string label = $":{p.Port} ({p.Proto})";
        if (!string.IsNullOrWhiteSpace(p.Container)) label += $" · docker:{p.Container}";
        else if (!string.IsNullOrWhiteSpace(p.Process)) label += $" · {p.Process}";

        var portTxt = FleetUiPrimitives.CreateBodyStrongText(label, mono: false, tabular: true);
        portTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(portTxt, 0);
        titleRow.Children.Add(portTxt);

        if (localBusy)
        {
            var busyTag = FleetUiPrimitives.CreateSubtleTag("本机占用", "StatusWarnBgBrush", "StatusWarnBrush", bold: true);
            Grid.SetColumn(busyTag, 1);
            titleRow.Children.Add(busyTag);
        }

        leftStack.Children.Add(titleRow);

        var bindTxt = FleetUiPrimitives.CreateCaptionText(
            $"监听 {p.BindAddress}" + (p.Pid is not null ? $" · pid {p.Pid}" : ""), mono: false, muted: true, tabular: true);
        bindTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        bindTxt.Margin = new Thickness(0, 2, 0, 0);
        leftStack.Children.Add(bindTxt);

        var btnFwd = MakeRowButton(
            localBusy ? $"换 :{suggestedPort} 映射" : "映射 (-L)",
            $"BtnMapPort_{p.Port}",
            () => cb.OnQuickMapLocal(suggestedPort, p.Port, svcName));
        btnFwd.ToolTip = localBusy
            ? $"本机 :{p.Port} 已被占用，将自动改用空闲端口 :{suggestedPort}"
            : $"一键映射到本机 :{p.Port}";

        var menu = new ContextMenu();
        AddMenuItem(menu, $"一键映射到本机 :{suggestedPort}", () => cb.OnQuickMapLocal(suggestedPort, p.Port, svcName));
        AddMenuItem(menu, "填入上方表单微调", () => cb.OnPrefillForm(suggestedPort, p.Port, svcName));

        var card = new CardControl
        {
            Header = leftStack,
            Content = btnFwd,
            MinHeight = 56,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 4),
            ContextMenu = menu
        };
        AutomationProperties.SetAutomationId(card, $"RemotePortCard_{p.Port}");
        return card;
    }

    private static ContextMenu BuildRuleContextMenu(PortForwardRuleStatusModel item, string copyVal, TunnelRuleCallbacks cb)
    {
        var r = item.Rule;
        var menu = new ContextMenu();
        AddMenuItem(menu, item.Active ? "停止转发规则" : "启动转发规则", () => cb.OnToggleActive(r.Id, item.Active));
        AddMenuItem(menu, "复制映射地址", () => cb.OnCopyAddress(copyVal));
        AddMenuItem(menu, r.AutoStart ? "关闭唤醒自动恢复" : "开启唤醒自动恢复", () => cb.OnToggleAutoStart(r.Id, !r.AutoStart));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "删除持久规则", () => cb.OnDelete(r.Id), danger: true);
        return menu;
    }

    private static ContextMenu BuildEphemeralContextMenu(TunnelInfo t, string localAddr, EphemeralTunnelCallbacks cb)
    {
        var menu = new ContextMenu();
        AddMenuItem(menu, "在系统浏览器打开", () => cb.OnOpenInBrowser(t.LocalPort));
        AddMenuItem(menu, "复制本地地址", () => cb.OnCopyAddress(localAddr));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "关闭临时隧道", () => cb.OnClose(t.Id), danger: true);
        return menu;
    }

    private static Card BuildEmptyCard(string message)
    {
        var tb = FleetUiPrimitives.CreateCaptionText(message, muted: true);
        tb.TextWrapping = TextWrapping.Wrap;
        var card = new Card
        {
            Padding = new Thickness(14, 12, 14, 12),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = tb
        };
        card.SetResourceReference(FrameworkElement.StyleProperty, "FluentSurfaceCard");
        return card;
    }

    private static UiButton MakeRowButton(string label, string automationId, Action onClick)
    {
        var btn = new UiButton
        {
            Content = label,
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(btn, automationId);
        btn.Click += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    private static void AddMenuItem(ContextMenu menu, string header, Action onClick, bool danger = false)
    {
        var mi = new MenuItem { Header = header };
        if (danger) mi.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        mi.Click += (_, _) => onClick();
        menu.Items.Add(mi);
    }

    private static bool IsSystemPort(ListeningPort p)
        => SystemPorts.Contains(p.Port) || string.Equals(p.Process, "sshd", StringComparison.OrdinalIgnoreCase);
}
