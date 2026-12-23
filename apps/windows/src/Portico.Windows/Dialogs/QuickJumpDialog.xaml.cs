using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public enum QuickJumpAction
{
    Terminal,
    Detail,
    Files,
    Command
}

public partial class QuickJumpDialog : WpfUi.FluentWindow
{
    private sealed record PaletteCommand(
        string Id,
        string Title,
        string Category,
        WpfUi.SymbolRegular Icon,
        string Keywords,
        bool IsDanger = false);

    private static readonly PaletteCommand[] GlobalCommands =
    [
        new("nav:fleet", "切换到主机状态", "导航", WpfUi.SymbolRegular.Grid20, "fleet status hosts overview 主机 状态 概览 列表 卡片"),
        new("nav:terminal", "切换到终端工作区", "导航", WpfUi.SymbolRegular.WindowConsole20, "terminal ssh shell console 终端 命令行 工作区"),
        new("nav:files", "切换到文件 SFTP", "导航", WpfUi.SymbolRegular.Folder20, "files sftp upload download 文件 传输 目录"),
        new("nav:containers", "切换到 Docker 容器", "导航", WpfUi.SymbolRegular.Box20, "docker containers podman 容器 镜像"),
        new("nav:tunnels", "切换到端口转发", "导航", WpfUi.SymbolRegular.Globe20, "tunnels port forward socks5 proxy 端口 转发 隧道 代理"),
        new("nav:commands", "切换到指令编排", "导航", WpfUi.SymbolRegular.Code20, "commands playbook atomic scripts 指令 编排 命令 脚本"),
        new("nav:ai", "切换到 AI 接入中心", "导航", WpfUi.SymbolRegular.Sparkle20, "ai mcp agent approval jit 接入 审批 智能体"),
        new("nav:vault", "切换到密钥库 Vault", "导航", WpfUi.SymbolRegular.LockClosed20, "vault keys secrets password dpapi 密钥 密钥库 凭证 密码"),
        new("nav:settings", "切换到系统设置", "导航", WpfUi.SymbolRegular.Settings20, "settings preferences config telemetry 设置 偏好 配置"),
        new("action:add_host", "新增主机", "操作", WpfUi.SymbolRegular.Add20, "add new host server create 新增 添加 新建 主机"),
        new("action:import_ssh", "导入 SSH Config", "操作", WpfUi.SymbolRegular.Document20, "import ssh config ~/.ssh/config 导入 配置"),
        new("action:import_1password", "从 1Password 导入 SSH 密钥", "操作", WpfUi.SymbolRegular.Key20, "1password onepassword op import ssh key 导入 密钥"),
        new("action:toggle_theme", "切换浅色 / 深色模式", "外观", WpfUi.SymbolRegular.WeatherMoon20, "theme dark light mode appearance 主题 浅色 深色 夜间 亮色"),
        new("action:refresh", "立即刷新全部主机状态", "操作", WpfUi.SymbolRegular.ArrowClockwise20, "refresh probe reload sync 刷新 探测 状态 同步"),
        new("action:revoke_all_jit", "急停：撤销全部 AI 临时免审 (JIT)", "安全", WpfUi.SymbolRegular.ShieldError20, "revoke jit emergency stop kill switch 急停 撤销 免审 安全 暂停 ai", IsDanger: true)
    ];

    private readonly List<HostItem> _hosts;
    private readonly Dictionary<string, HostSnapshot> _snapshots;

    public HostItem? ChosenHost { get; private set; }
    public string? SelectedHostId => ChosenHost?.Id;
    public bool OpenTerminal { get; private set; } = true;
    public QuickJumpAction SelectedAction { get; private set; } = QuickJumpAction.Terminal;
    public string? SelectedCommandId { get; private set; }

    public QuickJumpDialog(List<HostItem> hosts, Dictionary<string, HostSnapshot>? snapshots = null)
    {
        InitializeComponent();
        _hosts = hosts ?? new List<HostItem>();
        _snapshots = snapshots ?? new Dictionary<string, HostSnapshot>(StringComparer.OrdinalIgnoreCase);
        RenderResults();
        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            QueryBox.Focus();
        };
    }

    private void OnHeaderDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not TextBox)
            DragMove();
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        TxtPlaceholder.Visibility = string.IsNullOrEmpty(QueryBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RenderResults();
    }

    private void RenderResults()
    {
        string rawQuery = (QueryBox.Text ?? "").Trim();
        bool commandOnly = rawQuery.StartsWith('>');
        string effectiveQuery = commandOnly ? rawQuery[1..].Trim() : rawQuery;

        List<HostItem> matchedHosts = commandOnly
            ? new List<HostItem>()
            : _hosts
                .Where(h => MatchesHost(h, effectiveQuery))
                .OrderByDescending(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable && string.IsNullOrWhiteSpace(s.Error))
                .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

        List<PaletteCommand> matchedCommands = GlobalCommands
            .Where(c => MatchesCommand(c, effectiveQuery))
            .ToList();

        ResultsList.Items.Clear();

        if (matchedHosts.Count > 0)
        {
            ResultsList.Items.Add(BuildSectionHeader($"主机 ({matchedHosts.Count})"));
            foreach (var h in matchedHosts)
                ResultsList.Items.Add(BuildHostListItem(h));
        }

        if (matchedCommands.Count > 0)
        {
            ResultsList.Items.Add(BuildSectionHeader($"快捷命令 ({matchedCommands.Count})"));
            foreach (var cmd in matchedCommands)
                ResultsList.Items.Add(BuildCommandListItem(cmd));
        }

        if (matchedHosts.Count == 0 && matchedCommands.Count == 0)
        {
            var emptyText = new TextBlock
            {
                Text = commandOnly ? "未找到匹配的快捷命令" : "未找到匹配的主机或快捷命令",
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 28, 0, 28)
            };
            emptyText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            ResultsList.Items.Add(new ListBoxItem
            {
                Content = emptyText,
                IsEnabled = false,
                Focusable = false,
                IsHitTestVisible = false
            });
        }

        TxtCount.Text = commandOnly
            ? $"{matchedCommands.Count} 条命令"
            : $"{matchedHosts.Count} 台主机 · {matchedCommands.Count} 条命令";

        SelectFirstActionableItem();
    }

    private static bool MatchesHost(HostItem h, string query)
    {
        if (string.IsNullOrEmpty(query))
            return true;
        if (DisplayFormatters.HostMatchesQuery(h, query))
            return true;
        if (HostTierHelper.ShortBadge(h.EffectiveTier).Contains(query, StringComparison.OrdinalIgnoreCase)
            || HostTierHelper.DisplayName(h.EffectiveTier).Contains(query, StringComparison.OrdinalIgnoreCase))
            return true;
        if (h.EffectiveTransportMode.IsBastionShell
            && "堡垒机 bastion".Contains(query, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool MatchesCommand(PaletteCommand cmd, string query)
    {
        if (string.IsNullOrEmpty(query))
            return true;
        string haystack = $"{cmd.Title} {cmd.Category} {cmd.Id} {cmd.Keywords}";
        foreach (string token in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static ListBoxItem BuildSectionHeader(string title)
    {
        var tb = new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 6, 6, 2)
        };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");

        return new ListBoxItem
        {
            Content = tb,
            Padding = new Thickness(4, 2, 4, 2),
            IsEnabled = false,
            Focusable = false,
            IsHitTestVisible = false,
            Tag = null
        };
    }

    private ListBoxItem BuildHostListItem(HostItem h)
    {
        _snapshots.TryGetValue(h.Id, out var snap);
        bool connected = snap is { Reachable: true } && string.IsNullOrWhiteSpace(snap.Error);
        bool failed = snap is not null && !connected;

        var dp = new DockPanel();

        // Right: RTT / status pill + subtle keyboard hint when connected
        var rightStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };

        if (connected && snap?.ActiveEndpoint is not null)
        {
            var ep = snap.ActiveEndpoint;
            string bgKey = ep.RttMs >= 300 ? "BadgeDangerBgBrush" : ep.RttMs >= 80 ? "BadgeWarnBgBrush" : "LatencyPillBgBrush";
            string fgKey = ep.RttMs >= 300 ? "BadgeDangerFgBrush" : ep.RttMs >= 80 ? "BadgeWarnFgBrush" : "LatencyPillFgBrush";
            rightStack.Children.Add(BuildPill($"{ep.RttMs}ms", bgKey, fgKey));
        }
        else if (failed)
        {
            rightStack.Children.Add(BuildPill("待处理", "BadgeWarnBgBrush", "BadgeWarnFgBrush"));
        }
        else
        {
            rightStack.Children.Add(BuildPill(DisplayFormatters.HostDisplayGroup(h), "LatencyPillBgBrush", "TextSecondaryBrush"));
        }

        DockPanel.SetDock(rightStack, Dock.Right);
        dp.Children.Add(rightStack);

        // Left: Online status dot + OS icon
        var leftIcons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };

        var dot = new Ellipse
        {
            Width = 6.5,
            Height = 6.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        dot.SetResourceReference(Shape.FillProperty,
            snap is null ? "TextTertiaryBrush" : connected ? "StatusOnlineBrush" : "ActionAmberBrush");
        leftIcons.Children.Add(dot);
        leftIcons.Children.Add(OsBadgeFactory.Create(snap?.System?.OsName ?? h.Profile.OsHint, 15));

        DockPanel.SetDock(leftIcons, Dock.Left);
        dp.Children.Add(leftIcons);

        // Center: Name + Tier Badge + optional Bastion pill; Subtitle = user@endpoint · group
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var nameText = new TextBlock
        {
            Text = h.Name,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        titleRow.Children.Add(nameText);

        var tierBadge = HostTierBadgeFactory.Create(h.EffectiveTier, compact: true);
        tierBadge.Margin = new Thickness(6, 0, 0, 0);
        titleRow.Children.Add(tierBadge);

        if (h.EffectiveTransportMode.IsBastionShell)
        {
            var bastionPill = BuildPill("堡垒机", "HandoverSoftBrush", "HandoverBrush");
            bastionPill.Margin = new Thickness(5, 0, 0, 0);
            titleRow.Children.Add(bastionPill);
        }

        sp.Children.Add(titleRow);

        string activeAddr = connected && snap?.ActiveEndpoint is { } activeEp
            ? (activeEp.Port != 22 ? $"{activeEp.Address}:{activeEp.Port}" : activeEp.Address)
            : DisplayFormatters.PrimaryEndpointLabel(h);
        string groupText = DisplayFormatters.HostDisplayGroup(h);
        var subText = new TextBlock
        {
            Text = $"{h.Username}@{activeAddr}  ·  {groupText}",
            FontSize = 11.5,
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Typography.SetNumeralAlignment(subText, FontNumeralAlignment.Tabular);
        subText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        sp.Children.Add(subText);

        dp.Children.Add(sp);

        return new ListBoxItem { Content = dp, Tag = h };
    }

    private static ListBoxItem BuildCommandListItem(PaletteCommand cmd)
    {
        var dp = new DockPanel();

        var catPill = BuildPill(
            cmd.Category,
            cmd.IsDanger ? "BadgeDangerBgBrush" : "LatencyPillBgBrush",
            cmd.IsDanger ? "BadgeDangerFgBrush" : "TextSecondaryBrush");
        catPill.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(catPill, Dock.Right);
        dp.Children.Add(catPill);

        var icon = new WpfUi.SymbolIcon(cmd.Icon)
        {
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 10, 0)
        };
        icon.SetResourceReference(Control.ForegroundProperty, cmd.IsDanger ? "BadgeDangerFgBrush" : "TextSecondaryBrush");
        DockPanel.SetDock(icon, Dock.Left);
        dp.Children.Add(icon);

        var titleText = new TextBlock
        {
            Text = cmd.Title,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, cmd.IsDanger ? "BadgeDangerFgBrush" : "TextPrimaryBrush");
        dp.Children.Add(titleText);

        return new ListBoxItem { Content = dp, Tag = cmd };
    }

    private static Border BuildPill(string text, string bgKey, string fgKey)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);

        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = tb
        };
        badge.SetResourceReference(Border.BackgroundProperty, bgKey);
        return badge;
    }

    private void SelectFirstActionableItem()
    {
        for (int i = 0; i < ResultsList.Items.Count; i++)
        {
            if (ResultsList.Items[i] is ListBoxItem item && item.Tag is not null)
            {
                ResultsList.SelectedIndex = i;
                return;
            }
        }
        ResultsList.SelectedIndex = -1;
    }

    private void MoveSelection(int direction)
    {
        int count = ResultsList.Items.Count;
        if (count == 0) return;

        int idx = ResultsList.SelectedIndex;
        int next = idx;
        for (int step = 0; step < count; step++)
        {
            next += direction;
            if (next < 0 || next >= count)
                return;
            if (ResultsList.Items[next] is ListBoxItem item && item.Tag is not null)
            {
                ResultsList.SelectedIndex = next;
                ResultsList.ScrollIntoView(item);
                return;
            }
        }
    }

    private void ConfirmSelection(QuickJumpAction hostAction)
    {
        if (ResultsList.SelectedItem is not ListBoxItem item || item.Tag is null)
            return;

        if (item.Tag is HostItem host)
        {
            ChosenHost = host;
            SelectedCommandId = null;
            SelectedAction = hostAction == QuickJumpAction.Command ? QuickJumpAction.Terminal : hostAction;
            OpenTerminal = SelectedAction == QuickJumpAction.Terminal;
            DialogResult = true;
            Close();
        }
        else if (item.Tag is PaletteCommand cmd)
        {
            ChosenHost = null;
            OpenTerminal = false;
            SelectedAction = QuickJumpAction.Command;
            SelectedCommandId = cmd.Id;
            DialogResult = true;
            Close();
        }
    }

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down)
        {
            MoveSelection(1);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            MoveSelection(-1);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            var action = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                ? QuickJumpAction.Detail
                : QuickJumpAction.Terminal;
            ConfirmSelection(action);
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (ResultsList.SelectedItem is ListBoxItem item && item.Tag is HostItem)
            {
                ConfirmSelection(QuickJumpAction.Files);
                e.Handled = true;
            }
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            var action = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                ? QuickJumpAction.Detail
                : QuickJumpAction.Terminal;
            ConfirmSelection(action);
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (ResultsList.SelectedItem is ListBoxItem item && item.Tag is HostItem)
            {
                ConfirmSelection(QuickJumpAction.Files);
                e.Handled = true;
            }
        }
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
        => ConfirmSelection(QuickJumpAction.Terminal);
}
