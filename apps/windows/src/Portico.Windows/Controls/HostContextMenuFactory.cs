using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Models;

namespace Portico.Windows.Controls;

public sealed class HostMenuCallbacks
{
    public Action<HostItem>? OpenDetail { get; init; }
    public Action<HostItem>? OpenTerminal { get; init; }
    public Action<HostItem>? OpenExternalTerminal { get; init; }
    public Action<HostItem>? OpenFiles { get; init; }
    public Action<HostItem>? OpenTunnels { get; init; }
    public Action<HostItem>? ProbeHost { get; init; }
    public Action<HostItem>? OpenAuth { get; init; }
    public Action<HostItem>? CopySshCommand { get; init; }
    public Action<HostItem>? CopyAddress { get; init; }
    public Action<HostItem>? EditHost { get; init; }
    public Action<HostItem>? EnrollKey { get; init; }
    public Action<HostItem, string>? ChangeTier { get; init; }
    public Func<IReadOnlyList<HostItem>>? GetAllHosts { get; init; }
    public Action<HostItem, HostItem>? MergeIntoHost { get; init; }
    public Action<HostItem>? DeleteHost { get; init; }
}

/// <summary>
/// Builds a consistent, native-styled right-click context menu for any Host item across
/// FleetView cards, FleetView compact list rows, and SidebarView quick device items.
/// </summary>
public static class HostContextMenuFactory
{
    public static ContextMenu Build(
        FrameworkElement resourceScope,
        HostItem host,
        HostMenuCallbacks cb,
        Action<string>? onEnrollKey = null,
        Action<string, string>? onChangeTier = null)
    {
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        Brush textPrimary = resourceScope.TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black;
        Brush iconBrush = resourceScope.TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray;
        Brush dangerBrush = resourceScope.TryFindResource("BadgeDangerFgBrush") as Brush ?? Brushes.Crimson;

        if (cb.OpenTerminal is not null)
            menu.Items.Add(MakeItem("打开内嵌终端", "Terminal", iconBrush, () => cb.OpenTerminal(host), textBrush: textPrimary));
        if (cb.OpenExternalTerminal is not null)
            menu.Items.Add(MakeItem("在 Windows Terminal 中打开", "Window", iconBrush, () => cb.OpenExternalTerminal(host), textBrush: textPrimary));
        if (cb.OpenFiles is not null)
            menu.Items.Add(MakeItem("浏览远程文件", "Folder", iconBrush, () => cb.OpenFiles(host), textBrush: textPrimary));
        if (cb.OpenTunnels is not null)
            menu.Items.Add(MakeItem("端口转发 / SOCKS5 (-D)", "Network", iconBrush, () => cb.OpenTunnels(host), textBrush: textPrimary));

        menu.Items.Add(new Separator());

        if (cb.CopySshCommand is not null)
            menu.Items.Add(MakeItem("复制 SSH 命令", "Copy", iconBrush, () => cb.CopySshCommand(host), textBrush: textPrimary));
        if (cb.CopyAddress is not null)
            menu.Items.Add(MakeItem("复制主机地址", "Link", iconBrush, () => cb.CopyAddress(host), textBrush: textPrimary));

        menu.Items.Add(new Separator());

        if (cb.ProbeHost is not null)
            menu.Items.Add(MakeItem("刷新探测与延迟", "Refresh", iconBrush, () => cb.ProbeHost(host), textBrush: textPrimary));
        if (cb.OpenAuth is not null)
            menu.Items.Add(MakeItem("认证助手 / 首次建钥", "Key", iconBrush, () => cb.OpenAuth(host), textBrush: textPrimary));

        Action? enrollAction = onEnrollKey is not null
            ? () => onEnrollKey(host.Id)
            : cb.EnrollKey is not null
                ? () => cb.EnrollKey(host)
                : null;
        if (enrollAction is not null)
            menu.Items.Add(MakeItem("一键部署专属密钥 (免密升级)", "Key", iconBrush, enrollAction, textBrush: textPrimary));

        if (cb.EditHost is not null)
            menu.Items.Add(MakeItem("编辑主机配置…", "Pencil", iconBrush, () => cb.EditHost(host), textBrush: textPrimary));

        Action<string>? tierAction = onChangeTier is not null
            ? tier => onChangeTier(host.Id, tier)
            : cb.ChangeTier is not null
                ? tier => cb.ChangeTier(host, tier)
                : null;
        if (tierAction is not null)
        {
            var tierMenu = new MenuItem
            {
                Header = "切换安全分级",
                Icon = CrispIcon.Create("Shield", 13.5, iconBrush)
            };
            tierMenu.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
            string currentTier = host.EffectiveTier;
            foreach (string tier in HostTierHelper.AllTiers)
            {
                string t = tier;
                var sub = new MenuItem
                {
                    Header = HostTierHelper.DisplayName(t),
                    IsCheckable = true,
                    IsChecked = string.Equals(currentTier, t, StringComparison.OrdinalIgnoreCase),
                    ToolTip = HostTierHelper.PresetSubtitle(t)
                };
                sub.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
                sub.Click += (_, _) => tierAction(t);
                tierMenu.Items.Add(sub);
            }
            menu.Items.Add(tierMenu);
        }

        if (cb.MergeIntoHost is not null && cb.GetAllHosts is not null)
        {
            var others = cb.GetAllHosts()
                .Where(other => !string.Equals(other.Id, host.Id, StringComparison.OrdinalIgnoreCase))
                .OrderBy(other => other.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (others.Count > 0)
            {
                var mergeMenu = new MenuItem { Header = "合并入口到…", Foreground = textPrimary, Icon = CrispIcon.Create("Link", 13.5, iconBrush) };
                foreach (var target in others)
                {
                    var t = target;
                    var sub = new MenuItem { Header = t.Name, Foreground = textPrimary };
                    sub.Click += (_, _) => cb.MergeIntoHost(t, host);
                    mergeMenu.Items.Add(sub);
                }
                menu.Items.Add(mergeMenu);
            }
        }

        if (cb.DeleteHost is not null)
        {
            menu.Items.Add(new Separator());
            var del = MakeItem("删除主机", "Close", dangerBrush, () => cb.DeleteHost(host), textBrush: dangerBrush);
            menu.Items.Add(del);
        }

        return menu;
    }

    public static MenuItem MakeItem(string header, string? iconKind, Brush iconBrush, Action onClick, string? shortcut = null, Brush? textBrush = null)
    {
        var mi = new MenuItem { Header = header };
        if (textBrush is not null)
            mi.Foreground = textBrush;
        if (!string.IsNullOrWhiteSpace(shortcut))
            mi.InputGestureText = shortcut;
        if (!string.IsNullOrWhiteSpace(iconKind))
            mi.Icon = CrispIcon.Create(iconKind, 13.5, iconBrush);
        mi.Click += (_, _) => onClick();
        return mi;
    }
}
