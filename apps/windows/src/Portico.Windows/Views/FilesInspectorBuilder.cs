using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Views;

internal sealed record FilesInspectorCallbacks(
    Func<string?, string> FormatModified,
    Action<RemoteFileEntry> OnOpenOrNavigate,
    Action<RemoteFileEntry> OnDownload,
    Action<RemoteFileEntry> OnCopyPath,
    Action<RemoteFileEntry> OnCrossHostTransfer,
    Action<RemoteFileEntry> OnRename,
    Action<RemoteFileEntry> OnChmod,
    Action<RemoteFileEntry> OnStat,
    Action<RemoteFileEntry> OnComputeDirSize,
    Action<RemoteFileEntry> OnReadSymlink,
    Action<RemoteFileEntry> OnTerminalHere,
    Action<RemoteFileEntry> OnDelete);

internal sealed record FilesTransferCallbacks(
    Func<string, Task> OnPause,
    Func<string, Task> OnResume,
    Func<string, Task> OnCancel);

/// <summary>
/// Renders the Fluent 2 right-side single-file property inspector and bottom cross-host
/// resumable transfer bar for <see cref="FilesView"/>. Strictly enforces the 5-level Type Ramp,
/// 3-tier ink hierarchy (muted label + bright Cascadia Mono value), and official Fluent tokens.
/// </summary>
internal static class FilesInspectorBuilder
{
    public static void PopulateInspector(
        Panel target,
        RemoteFileEntry? detailed,
        SftpDirSizeResultModel? dirSize,
        bool canCrossHostTransfer,
        FilesInspectorCallbacks cb)
    {
        if (detailed is null)
        {
            var empty = FleetUiPrimitives.CreateCaptionText("单击任意文件或文件夹查看详情", muted: true);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Margin = new Thickness(0, 48, 0, 0);
            target.Children.Add(empty);
            return;
        }

        var spec = FileIconFactory.Resolve(detailed);
        var iconBox = new Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 10),
            Child = FileIconFactory.CreateRowIcon(detailed, 26)
        };
        iconBox.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        target.Children.Add(iconBox);

        var title = FleetUiPrimitives.CreateBodyStrongText(detailed.Name);
        title.TextAlignment = TextAlignment.Center;
        title.TextWrapping = TextWrapping.Wrap;
        target.Children.Add(title);

        var kind = FleetUiPrimitives.CreateCaptionText(detailed.IsSymlink ? "符号链接" : spec.KindLabel, muted: false);
        kind.HorizontalAlignment = HorizontalAlignment.Center;
        kind.Margin = new Thickness(0, 2, 0, 14);
        target.Children.Add(kind);

        target.Children.Add(MakeDivider(new Thickness(0, 0, 0, 12)));

        AddMetaRow(target, "路径", detailed.Path, mono: false, bodySize: false, tabular: true);
        if (detailed.IsDir)
        {
            string dirSz = dirSize is not null
                ? $"{DisplayFormatters.FormatBytes(dirSize.TotalBytes)}" + (dirSize.FileCount is not null ? $"（{dirSize.FileCount} 个文件）" : "")
                : "目录（点击更多可计算总大小）";
            AddMetaRow(target, "大小", dirSz, mono: false, bodySize: dirSize is not null, tabular: dirSize is not null);
        }
        else
        {
            AddMetaRow(target, "大小", DisplayFormatters.FormatBytes(detailed.Size), mono: false, bodySize: true, tabular: true);
        }

        string perms = string.IsNullOrWhiteSpace(detailed.Permissions)
            ? (detailed.IsDir ? "drwxr-xr-x" : "-rw-r--r--")
            : detailed.Permissions!;
        // Scope 4: SFTP POSIX permissions retain monospace font
        AddMetaRow(target, "权限", perms, mono: true, bodySize: true);

        if (!string.IsNullOrWhiteSpace(detailed.Owner) || !string.IsNullOrWhiteSpace(detailed.Group))
            AddMetaRow(target, "所有者", $"{detailed.Owner ?? "-"}:{detailed.Group ?? "-"}", mono: false, bodySize: false, tabular: true);
        if (!string.IsNullOrWhiteSpace(detailed.SymlinkTarget))
            AddMetaRow(target, "链接目标", detailed.SymlinkTarget!, mono: false, bodySize: false, tabular: true);
        if (!string.IsNullOrWhiteSpace(detailed.ModifiedAt))
            AddMetaRow(target, "修改时间", cb.FormatModified(detailed.ModifiedAt), mono: false, bodySize: false, tabular: true);

        target.Children.Add(MakeDivider(new Thickness(0, 10, 0, 12)));

        // 2x2 Primary Action Grid: Open/Edit | Download / Copy Path | Cross-Host Direct Transfer
        var row1 = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 6) };
        var btnPrimary = MakeActionBtn(
            detailed.IsDir ? "进入目录" : "打开编辑",
            ControlAppearance.Primary,
            new Thickness(0, 0, 3, 0),
            "BtnInspectorOpenEdit",
            () => cb.OnOpenOrNavigate(detailed));
        btnPrimary.ToolTip = detailed.IsDir ? "打开此远程目录" : "下载到临时目录打开，保存后自动回传远端";

        var btnDownload = MakeActionBtn(
            "下载",
            ControlAppearance.Secondary,
            new Thickness(3, 0, 0, 0),
            "BtnInspectorDownload",
            () => cb.OnDownload(detailed));
        row1.Children.Add(btnPrimary);
        row1.Children.Add(btnDownload);
        target.Children.Add(row1);

        var row2 = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 6) };
        var btnCopyPath = MakeActionBtn(
            "复制路径",
            ControlAppearance.Secondary,
            new Thickness(0, 0, 3, 0),
            "BtnInspectorCopyPath",
            () => cb.OnCopyPath(detailed));

        var btnCross = MakeActionBtn(
            "跨机直传",
            ControlAppearance.Secondary,
            new Thickness(3, 0, 0, 0),
            "BtnInspectorCrossTransfer",
            () => cb.OnCrossHostTransfer(detailed));
        btnCross.IsEnabled = canCrossHostTransfer;
        btnCross.ToolTip = canCrossHostTransfer
            ? "发起跨主机内存流直连传输"
            : "至少配置 2 台主机后可使用跨主机直传";
        row2.Children.Add(btnCopyPath);
        row2.Children.Add(btnCross);
        target.Children.Add(row2);

        // Overflow menu preserves every secondary action cleanly without button clutter
        var moreMenu = BuildOverflowMenu(detailed, cb);
        var btnMore = MakeActionBtn(
            "更多操作 ▾",
            ControlAppearance.Transparent,
            new Thickness(0),
            "BtnInspectorMoreActions",
            () => { });
        btnMore.ContextMenu = moreMenu;
        btnMore.Click += (_, _) =>
        {
            moreMenu.PlacementTarget = btnMore;
            moreMenu.IsOpen = true;
        };
        target.Children.Add(btnMore);
    }

    public static void PopulateTransfers(
        Panel transfersPanel,
        Border transferDrawer,
        Ellipse dotTransferState,
        TextBlock txtTransferSummary,
        SymbolIcon iconTransferChevron,
        IReadOnlyList<TransferJob> jobs,
        bool transferDrawerOpen,
        FilesTransferCallbacks cb)
    {
        transfersPanel.Children.Clear();
        int running = jobs.Count(j => j.Status == "running");
        int paused = jobs.Count(j => j.Status == "paused");
        double totalBps = jobs.Where(j => j.Status == "running").Sum(j => j.EffectiveSpeedBps ?? 0);

        dotTransferState.SetResourceReference(Shape.FillProperty,
            running > 0 ? "StatusOnlineBrush" : paused > 0 ? "StatusWarnBrush" : "StatusMutedBrush");
        txtTransferSummary.Text = running > 0
            ? $"{running} 进行中 · {DisplayFormatters.FormatSpeed(totalBps)}"
            : paused > 0
                ? $"已暂停 {paused} 项"
                : jobs.Count > 0 ? $"记录 {jobs.Count}" : "空闲";

        transferDrawer.Visibility = (transferDrawerOpen && jobs.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        iconTransferChevron.Symbol = transferDrawer.Visibility == Visibility.Visible
            ? SymbolRegular.ChevronDown20
            : SymbolRegular.ChevronUp20;

        foreach (var j in jobs.Take(6))
            transfersPanel.Children.Add(BuildTransferRow(j, cb));
    }

    private static UIElement BuildTransferRow(TransferJob j, FilesTransferCallbacks cb)
    {
        double pct = j.TotalBytes > 0 ? (j.EffectiveBytesTransferred * 100.0 / j.TotalBytes) : 0;
        var container = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };

        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        var topLine = new DockPanel();

        string statusCn = j.Status switch
        {
            "running" => "传输中",
            "paused" => "已暂停",
            "queued" => "排队中",
            "completed" => "已完成",
            "cancelled" => "已取消",
            "failed" => "失败",
            _ => j.Status
        };
        string statText = j.Status == "running"
            ? $"{statusCn} · {DisplayFormatters.FormatSpeed(j.EffectiveSpeedBps)}"
            : statusCn;
        var stat = FleetUiPrimitives.CreateCaptionText(statText, mono: false, muted: false, tabular: true);
        stat.Margin = new Thickness(10, 0, 0, 0);
        if (j.Status == "failed")
            stat.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
        else if (j.Status == "paused")
            stat.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarnBrush");
        DockPanel.SetDock(stat, Dock.Right);
        topLine.Children.Add(stat);

        var lbl = FleetUiPrimitives.CreateBodyStrongText($"{j.EffectiveLabel} ({pct:F0}%)", mono: false, tabular: true);
        lbl.TextTrimming = TextTrimming.CharacterEllipsis;
        topLine.Children.Add(lbl);
        left.Children.Add(topLine);

        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = Math.Clamp(pct, 0, 100),
            Height = 4,
            Margin = new Thickness(0, 6, 0, 0)
        };
        bar.SetResourceReference(FrameworkElement.StyleProperty, "ModernProgressBar");
        bar.SetResourceReference(Control.ForegroundProperty,
            j.Status == "failed" ? "StatusDangerBrush"
            : j.Status == "paused" ? "StatusWarnBrush"
            : "AccentFillColorDefaultBrush");
        left.Children.Add(bar);

        if (!string.IsNullOrWhiteSpace(j.EffectiveError))
        {
            var err = FleetUiPrimitives.CreateCaptionText(j.EffectiveError!, muted: false);
            err.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
            err.TextTrimming = TextTrimming.CharacterEllipsis;
            err.Margin = new Thickness(0, 3, 0, 0);
            left.Children.Add(err);
        }

        Grid.SetColumn(left, 0);
        rowGrid.Children.Add(left);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (j.Status == "running")
            AddTransferBtn(controls, "暂停", ControlAppearance.Secondary, false, $"BtnTransferPause_{j.Id}", () => cb.OnPause(j.Id));
        else if (j.Status == "paused")
            AddTransferBtn(controls, "继续", ControlAppearance.Secondary, false, $"BtnTransferResume_{j.Id}", () => cb.OnResume(j.Id));

        if (j.Status is "running" or "paused" or "queued")
            AddTransferBtn(controls, "取消", ControlAppearance.Transparent, true, $"BtnTransferCancel_{j.Id}", () => cb.OnCancel(j.Id));

        Grid.SetColumn(controls, 1);
        rowGrid.Children.Add(controls);

        container.Children.Add(rowGrid);
        return container;
    }

    private static ContextMenu BuildOverflowMenu(RemoteFileEntry detailed, FilesInspectorCallbacks cb)
    {
        var menu = new ContextMenu();
        void Add(string header, Action action, bool danger = false)
        {
            var mi = new MenuItem { Header = header };
            if (danger) mi.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }

        Add("重命名…", () => cb.OnRename(detailed));
        Add("修改权限 (chmod)…", () => cb.OnChmod(detailed));
        Add("刷新详细属性 (stat)", () => cb.OnStat(detailed));
        if (detailed.IsDir) Add("计算目录大小", () => cb.OnComputeDirSize(detailed));
        if (detailed.IsSymlink) Add("解析符号链接目标", () => cb.OnReadSymlink(detailed));
        Add("在此打开终端", () => cb.OnTerminalHere(detailed));
        menu.Items.Add(new Separator());
        Add("删除", () => cb.OnDelete(detailed), danger: true);
        return menu;
    }

    private static void AddMetaRow(Panel target, string label, string value, bool mono, bool bodySize, bool tabular = false)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(FleetUiPrimitives.CreateCaptionText(label, muted: true));

        var val = new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        string styleKey = (mono, tabular, bodySize) switch
        {
            (true, _, true) => "FluentMonoBodyStyle",
            (true, _, false) => "FluentMonoCaptionStyle",
            (false, true, true) => "FluentTabularBodyStyle",
            (false, true, false) => "FluentTabularCaptionStyle",
            (false, false, true) => "FluentBodyStyle",
            _ => "FluentCaptionStyle"
        };
        val.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        val.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        sp.Children.Add(val);
        target.Children.Add(sp);
    }

    private static UiButton MakeActionBtn(string label, ControlAppearance appearance, Thickness margin, string automationId, Action click)
    {
        var btn = new UiButton
        {
            Content = label,
            Appearance = appearance,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = margin,
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 12
        };
        AutomationProperties.SetAutomationId(btn, automationId);
        btn.Click += (_, _) => click();
        return btn;
    }

    private static void AddTransferBtn(Panel panel, string label, ControlAppearance appearance, bool danger, string automationId, Func<Task> action)
    {
        var btn = new UiButton
        {
            Content = label,
            Appearance = appearance,
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            Margin = new Thickness(6, 0, 0, 0)
        };
        if (danger)
            btn.SetResourceReference(Control.ForegroundProperty, "StatusDangerBrush");
        AutomationProperties.SetAutomationId(btn, automationId);
        btn.Click += async (_, ev) => { ev.Handled = true; await action(); };
        panel.Children.Add(btn);
    }

    private static Border MakeDivider(Thickness margin)
    {
        var sep = new Border { Height = 1, Margin = margin };
        sep.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
        return sep;
    }
}
