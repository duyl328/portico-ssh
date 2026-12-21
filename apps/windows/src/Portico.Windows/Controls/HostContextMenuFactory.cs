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
    public Action<HostItem>? DeleteHost { get; init; }
}

/// <summary>
/// Builds a consistent, native-styled right-click context menu for any Host item across
/// FleetView cards, FleetView compact list rows, and SidebarView quick device items.
/// </summary>
public static class HostContextMenuFactory
{
    public static ContextMenu Build(FrameworkElement resourceScope, HostItem host, HostMenuCallbacks cb)
    {
        var menu = new ContextMenu();
        Brush iconBrush = resourceScope.TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray;
        Brush dangerBrush = resourceScope.TryFindResource("DangerBrush") as Brush ?? Brushes.Crimson;

        if (cb.OpenTerminal is not null)
            menu.Items.Add(MakeItem("打开内嵌终端", "Terminal", iconBrush, () => cb.OpenTerminal(host)));
        if (cb.OpenExternalTerminal is not null)
            menu.Items.Add(MakeItem("在 Windows Terminal 中打开", "Window", iconBrush, () => cb.OpenExternalTerminal(host)));
        if (cb.OpenFiles is not null)
            menu.Items.Add(MakeItem("浏览远程文件", "Folder", iconBrush, () => cb.OpenFiles(host)));
        if (cb.OpenTunnels is not null)
            menu.Items.Add(MakeItem("端口转发 / SOCKS5 (-D)", "Network", iconBrush, () => cb.OpenTunnels(host)));

        menu.Items.Add(new Separator());

        if (cb.CopySshCommand is not null)
            menu.Items.Add(MakeItem("复制 SSH 命令", "Copy", iconBrush, () => cb.CopySshCommand(host)));
        if (cb.CopyAddress is not null)
            menu.Items.Add(MakeItem("复制主机地址", "Link", iconBrush, () => cb.CopyAddress(host)));

        menu.Items.Add(new Separator());

        if (cb.ProbeHost is not null)
            menu.Items.Add(MakeItem("刷新探测与延迟", "Refresh", iconBrush, () => cb.ProbeHost(host)));
        if (cb.OpenAuth is not null)
            menu.Items.Add(MakeItem("认证助手 / 首次建钥", "Key", iconBrush, () => cb.OpenAuth(host)));
        if (cb.EditHost is not null)
            menu.Items.Add(MakeItem("编辑主机配置…", "Pencil", iconBrush, () => cb.EditHost(host)));

        if (cb.DeleteHost is not null)
        {
            menu.Items.Add(new Separator());
            var del = MakeItem("删除主机", "Close", dangerBrush, () => cb.DeleteHost(host));
            del.Foreground = dangerBrush;
            menu.Items.Add(del);
        }

        return menu;
    }

    public static MenuItem MakeItem(string header, string? iconKind, Brush iconBrush, Action onClick, string? shortcut = null)
    {
        var mi = new MenuItem { Header = header };
        if (!string.IsNullOrWhiteSpace(shortcut))
            mi.InputGestureText = shortcut;
        if (!string.IsNullOrWhiteSpace(iconKind))
            mi.Icon = CrispIcon.Create(iconKind, 13.5, iconBrush);
        mi.Click += (_, _) => onClick();
        return mi;
    }
}
