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
    private const string TextPrimaryBrushKey = "TextFillColorPrimaryBrush";
    private const string TextSecondaryBrushKey = "TextFillColorSecondaryBrush";
    private const string DangerBrushKey = "StatusDangerBrush";

    public static ContextMenu Build(
        FrameworkElement resourceScope,
        HostItem host,
        HostMenuCallbacks cb,
        Action<string>? onEnrollKey = null,
        Action<string, string>? onChangeTier = null)
    {
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.ForegroundProperty, TextPrimaryBrushKey);

        if (cb.OpenTerminal is not null)
            menu.Items.Add(MakeDynamicItem("打开内嵌终端", "Terminal", TextSecondaryBrushKey, () => cb.OpenTerminal(host)));
        if (cb.OpenExternalTerminal is not null)
            menu.Items.Add(MakeDynamicItem("在 Windows Terminal 中打开", "Window", TextSecondaryBrushKey, () => cb.OpenExternalTerminal(host)));
        if (cb.OpenFiles is not null)
            menu.Items.Add(MakeDynamicItem("浏览远程文件", "Folder", TextSecondaryBrushKey, () => cb.OpenFiles(host)));
        if (cb.OpenTunnels is not null)
            menu.Items.Add(MakeDynamicItem("端口转发 / SOCKS5 (-D)", "Network", TextSecondaryBrushKey, () => cb.OpenTunnels(host)));

        menu.Items.Add(new Separator());

        if (cb.CopySshCommand is not null)
            menu.Items.Add(MakeDynamicItem("复制 SSH 命令", "Copy", TextSecondaryBrushKey, () => cb.CopySshCommand(host)));
        if (cb.CopyAddress is not null)
            menu.Items.Add(MakeDynamicItem("复制主机地址", "Link", TextSecondaryBrushKey, () => cb.CopyAddress(host)));

        menu.Items.Add(new Separator());

        if (cb.ProbeHost is not null)
            menu.Items.Add(MakeDynamicItem("刷新探测与延迟", "Refresh", TextSecondaryBrushKey, () => cb.ProbeHost(host)));
        if (cb.OpenAuth is not null)
            menu.Items.Add(MakeDynamicItem("认证助手 / 首次建钥", "Key", TextSecondaryBrushKey, () => cb.OpenAuth(host)));

        Action? enrollAction = onEnrollKey is not null
            ? () => onEnrollKey(host.Id)
            : cb.EnrollKey is not null
                ? () => cb.EnrollKey(host)
                : null;
        if (enrollAction is not null)
            menu.Items.Add(MakeDynamicItem("一键部署专属密钥 (免密升级)", "Key", TextSecondaryBrushKey, enrollAction));

        if (cb.EditHost is not null)
            menu.Items.Add(MakeDynamicItem("编辑主机配置…", "Pencil", TextSecondaryBrushKey, () => cb.EditHost(host)));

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
                Icon = CreateDynamicIcon("Shield", TextSecondaryBrushKey)
            };
            tierMenu.SetResourceReference(Control.ForegroundProperty, TextPrimaryBrushKey);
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
                sub.SetResourceReference(Control.ForegroundProperty, TextPrimaryBrushKey);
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
                var mergeMenu = new MenuItem
                {
                    Header = "合并入口到…",
                    Icon = CreateDynamicIcon("Link", TextSecondaryBrushKey)
                };
                mergeMenu.SetResourceReference(Control.ForegroundProperty, TextPrimaryBrushKey);
                foreach (var target in others)
                {
                    var t = target;
                    var sub = new MenuItem { Header = t.Name };
                    sub.SetResourceReference(Control.ForegroundProperty, TextPrimaryBrushKey);
                    sub.Click += (_, _) => cb.MergeIntoHost(t, host);
                    mergeMenu.Items.Add(sub);
                }
                menu.Items.Add(mergeMenu);
            }
        }

        if (cb.DeleteHost is not null)
        {
            menu.Items.Add(new Separator());
            var del = MakeDynamicItem("删除主机", "Close", DangerBrushKey, () => cb.DeleteHost(host), textBrushKey: DangerBrushKey);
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

    private static MenuItem MakeDynamicItem(
        string header,
        string? iconKind,
        string iconBrushKey,
        Action onClick,
        string textBrushKey = TextPrimaryBrushKey,
        string? shortcut = null)
    {
        var mi = new MenuItem { Header = header };
        mi.SetResourceReference(Control.ForegroundProperty, textBrushKey);
        if (!string.IsNullOrWhiteSpace(shortcut))
            mi.InputGestureText = shortcut;
        if (!string.IsNullOrWhiteSpace(iconKind))
            mi.Icon = CreateDynamicIcon(iconKind, iconBrushKey);
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private static CrispIcon CreateDynamicIcon(string iconKind, string brushKey)
    {
        var icon = CrispIcon.Create(iconKind, 13.5);
        icon.SetResourceReference(Control.ForegroundProperty, brushKey);
        return icon;
    }
}
