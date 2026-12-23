using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using UiButton = Wpf.Ui.Controls.Button;
using ControlAppearance = Wpf.Ui.Controls.ControlAppearance;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace Portico.Windows.Views;

public partial class FilesView
{
    private void RenderBreadcrumbs()
    {
        BreadcrumbPanel.Children.Clear();
        PathBox.Text = _currentPath;

        string normalized = _currentPath.Replace('\\', '/');
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool isUnixAbs = normalized.StartsWith('/');

        if (isUnixAbs || parts.Length == 0)
            AddBreadcrumbButton("/", "/", isLast: parts.Length == 0);

        string running = "";
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                var slash = new TextBlock
                {
                    Text = "/",
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(1, 0, 1, 0)
                };
                slash.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
                BreadcrumbPanel.Children.Add(slash);
            }
            running = isUnixAbs ? (running + "/" + parts[i]) : (i == 0 ? parts[i] : running + "/" + parts[i]);
            string jumpTarget = running;
            AddBreadcrumbButton(parts[i], jumpTarget, isLast: i == parts.Length - 1);
        }
    }

    private void AddBreadcrumbButton(string label, string targetPath, bool isLast)
    {
        var txt = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = isLast ? FontWeights.SemiBold : FontWeights.Normal
        };
        txt.SetResourceReference(TextBlock.ForegroundProperty, isLast ? "TextPrimaryBrush" : "TextSecondaryBrush");

        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Child = txt
        };
        if (isLast)
            pill.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");

        pill.MouseEnter += (_, _) => { if (!isLast) pill.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush"); };
        pill.MouseLeave += (_, _) => { if (!isLast) pill.Background = Brushes.Transparent; };
        pill.MouseLeftButtonDown += async (_, ev) =>
        {
            ev.Handled = true;
            await NavigateToAsync(targetPath, recordHistory: true);
        };
        BreadcrumbPanel.Children.Add(pill);
    }

    private List<RemoteFileEntry> GetFilteredAndSorted()
    {
        string q = (SearchBox.Text ?? "").Trim();
        IEnumerable<RemoteFileEntry> items = _entries;
        if (!_showHidden)
            items = items.Where(e => !e.Name.StartsWith('.'));
        if (!string.IsNullOrEmpty(q) && !_recursiveSearch)
        {
            if (q.Length >= 3 && q.StartsWith('/') && q.EndsWith('/'))
            {
                try
                {
                    var rx = new System.Text.RegularExpressions.Regex(q[1..^1], System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    items = items.Where(e => rx.IsMatch(e.Name));
                }
                catch
                {
                    items = items.Where(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
                }
            }
            else
            {
                items = items.Where(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
            }
        }

        IOrderedEnumerable<RemoteFileEntry> ordered = items.OrderByDescending(e => e.IsDir);
        ordered = (_sortField, _sortAsc) switch
        {
            ("size", true) => ordered.ThenBy(e => e.Size),
            ("size", false) => ordered.ThenByDescending(e => e.Size),
            ("perm", true) => ordered.ThenBy(e => e.Permissions ?? "", StringComparer.Ordinal),
            ("perm", false) => ordered.ThenByDescending(e => e.Permissions ?? "", StringComparer.Ordinal),
            ("modified", true) => ordered.ThenBy(e => e.ModifiedAt ?? "", StringComparer.Ordinal),
            ("modified", false) => ordered.ThenByDescending(e => e.ModifiedAt ?? "", StringComparer.Ordinal),
            ("kind", true) => ordered.ThenBy(e => FileIconFactory.Resolve(e).KindLabel, StringComparer.OrdinalIgnoreCase),
            ("kind", false) => ordered.ThenByDescending(e => FileIconFactory.Resolve(e).KindLabel, StringComparer.OrdinalIgnoreCase),
            (_, false) => ordered.ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase),
            _ => ordered.ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
        };
        return ordered.ToList();
    }

    private void RenderEntries()
    {
        ListEntriesPanel.Children.Clear();
        GridEntriesPanel.Children.Clear();
        UpdateSortHeaders();

        var items = GetFilteredAndSorted();
        TxtItemCount.Text = $"共 {items.Count} 项";

        if (items.Count == 0)
        {
            var empty = BuildEmptyDirectoryView();
            if (_gridMode) GridEntriesPanel.Children.Add(empty);
            else ListEntriesPanel.Children.Add(empty);
            RenderInspector();
            return;
        }

        if (_gridMode)
        {
            foreach (var entry in items)
                GridEntriesPanel.Children.Add(BuildGridTile(entry));
        }
        else
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    var sep = new Border { Height = 1 };
                    sep.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
                    ListEntriesPanel.Children.Add(sep);
                }
                ListEntriesPanel.Children.Add(BuildFinderListRow(items[i]));
            }
        }

        RenderInspector();
    }

    private UIElement BuildEmptyDirectoryView()
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 64, 0, 0) };
        var icon = new SymbolIcon(SymbolRegular.Folder20) { FontSize = 32, HorizontalAlignment = HorizontalAlignment.Center };
        icon.SetResourceReference(SymbolIcon.ForegroundProperty, "TextTertiaryBrush");
        sp.Children.Add(icon);

        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(SearchBox.Text) ? "当前目录为空" : $"没有匹配「{SearchBox.Text.Trim()}」的文件",
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 4)
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        sp.Children.Add(title);

        var sub = new TextBlock
        {
            Text = "可直接从资源管理器拖入本地文件上传，或点击右上角 + 新建目录与文件。",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        sp.Children.Add(sub);
        return sp;
    }

    private Border BuildFinderListRow(RemoteFileEntry entry)
    {
        bool selected = _selectedPaths.Contains(entry.Path) || string.Equals(entry.Path, _selectedPath, StringComparison.Ordinal);

        var row = new Border
        {
            Height = 34,
            Padding = new Thickness(18, 0, 18, 0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ContextMenu = BuildEntryContextMenu(entry)
        };
        if (selected)
            row.SetResourceReference(Border.BackgroundProperty, "NavSelectedBgBrush");

        row.MouseEnter += (_, _) => { if (!selected) row.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush"); };
        row.MouseLeave += (_, _) => { if (!selected) row.Background = Brushes.Transparent; };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });

        var nameStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nameStack.Children.Add(FileIconFactory.CreateRowIcon(entry, 15));
        string displayName = entry.IsSymlink && !string.IsNullOrWhiteSpace(entry.SymlinkTarget)
            ? $"{entry.Name} → {entry.SymlinkTarget}"
            : entry.Name;
        var nameTxt = new TextBlock
        {
            Text = displayName,
            FontSize = 12.5,
            FontWeight = entry.IsDir ? FontWeights.Medium : FontWeights.Normal,
            Margin = new Thickness(9, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameTxt.SetResourceReference(TextBlock.ForegroundProperty, entry.Name.StartsWith('.') ? "TextSecondaryBrush" : "TextPrimaryBrush");
        nameStack.Children.Add(nameTxt);
        Grid.SetColumn(nameStack, 0);
        grid.Children.Add(nameStack);

        var perm = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(entry.Permissions) ? (entry.IsDir ? "drwxr-xr-x" : "-rw-r--r--") : entry.Permissions,
            FontSize = 11,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            VerticalAlignment = VerticalAlignment.Center
        };
        perm.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        Grid.SetColumn(perm, 1);
        grid.Children.Add(perm);

        string sizeText = entry.IsDir
            ? (_dirSizeCache.TryGetValue(entry.Path, out var ds) ? DisplayFormatters.FormatBytes(ds.TotalBytes) : "—")
            : DisplayFormatters.FormatBytes(entry.Size);
        var size = new TextBlock
        {
            Text = sizeText,
            FontSize = 11.5,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(size, FontNumeralAlignment.Tabular);
        size.SetResourceReference(TextBlock.ForegroundProperty, entry.IsDir && !_dirSizeCache.ContainsKey(entry.Path) ? "TextTertiaryBrush" : "TextSecondaryBrush");
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);

        var mod = new TextBlock
        {
            Text = FormatShortModified(entry.ModifiedAt),
            FontSize = 11.5,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(mod, FontNumeralAlignment.Tabular);
        mod.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        Grid.SetColumn(mod, 3);
        grid.Children.Add(mod);

        var kind = new TextBlock
        {
            Text = entry.IsSymlink ? "符号链接" : FileIconFactory.Resolve(entry).KindLabel,
            FontSize = 11.5,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        kind.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        Grid.SetColumn(kind, 4);
        grid.Children.Add(kind);

        row.Child = grid;
        AttachEntryDragAndDrop(row, entry, selected);
        row.MouseLeftButtonDown += async (_, args) =>
        {
            _dragStartPoint = args.GetPosition(row);
            _dragCandidate = entry;
            await HandleEntryClickAsync(entry, args.ClickCount);
        };
        return row;
    }

    private Border BuildGridTile(RemoteFileEntry entry)
    {
        bool selected = _selectedPaths.Contains(entry.Path) || string.Equals(entry.Path, _selectedPath, StringComparison.Ordinal);
        var tile = new Border
        {
            Width = 114,
            Height = 104,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 10, 8, 8),
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            ContextMenu = BuildEntryContextMenu(entry)
        };
        if (selected)
            tile.SetResourceReference(Border.BackgroundProperty, "NavSelectedBgBrush");

        tile.MouseEnter += (_, _) => { if (!selected) tile.SetResourceReference(Border.BackgroundProperty, "NavHoverBgBrush"); };
        tile.MouseLeave += (_, _) => { if (!selected) tile.Background = Brushes.Transparent; };

        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var icon = FileIconFactory.CreateLargeTileIcon(entry, 44);
        if (icon is FrameworkElement fe) fe.HorizontalAlignment = HorizontalAlignment.Center;
        sp.Children.Add(icon);

        var nameTxt = new TextBlock
        {
            Text = entry.Name,
            FontSize = 11.5,
            FontWeight = entry.IsDir ? FontWeights.Medium : FontWeights.Normal,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 98,
            Margin = new Thickness(0, 7, 0, 0)
        };
        nameTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        sp.Children.Add(nameTxt);
        tile.Child = sp;

        AttachEntryDragAndDrop(tile, entry, selected);
        tile.MouseLeftButtonDown += async (_, args) =>
        {
            _dragStartPoint = args.GetPosition(tile);
            _dragCandidate = entry;
            await HandleEntryClickAsync(entry, args.ClickCount);
        };
        return tile;
    }

    private async Task HandleEntryClickAsync(RemoteFileEntry entry, int clickCount)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        if (shift && !string.IsNullOrEmpty(_selectionAnchorPath))
        {
            var visible = GetFilteredAndSorted();
            int a = visible.FindIndex(x => string.Equals(x.Path, _selectionAnchorPath, StringComparison.Ordinal));
            int b = visible.FindIndex(x => string.Equals(x.Path, entry.Path, StringComparison.Ordinal));
            if (a >= 0 && b >= 0)
            {
                int lo = Math.Min(a, b);
                int hi = Math.Max(a, b);
                if (!ctrl) _selectedPaths.Clear();
                for (int i = lo; i <= hi; i++) _selectedPaths.Add(visible[i].Path);
            }
            _selectedPath = entry.Path;
        }
        else if (ctrl)
        {
            if (!_selectedPaths.Add(entry.Path))
                _selectedPaths.Remove(entry.Path);
            _selectedPath = _selectedPaths.Contains(entry.Path) ? entry.Path : _selectedPaths.LastOrDefault();
            _selectionAnchorPath = entry.Path;
        }
        else
        {
            _selectedPaths.Clear();
            _selectedPaths.Add(entry.Path);
            _selectedPath = entry.Path;
            _selectionAnchorPath = entry.Path;
        }

        RenderEntries();
        if (clickCount < 2) return;
        if (entry.IsDir) await NavigateToAsync(entry.Path, recordHistory: true);
        else await DownloadAndOpenAsync(entry);
    }

    private void RenderInspector()
    {
        InspectorContent.Children.Clear();
        var selected = _entries.FirstOrDefault(e => string.Equals(e.Path, _selectedPath, StringComparison.Ordinal));
        if (_selectedPaths.Count > 1)
        {
            var multi = GetSelectedEntries();
            ulong sumBytes = multi.Where(x => !x.IsDir).Aggregate(0UL, (acc, x) => acc + x.Size);
            TxtSelectionSummary.Text = $"已多选 {multi.Count} 项（文件共 {DisplayFormatters.FormatBytes(sumBytes)}）";
        }
        else
        {
            TxtSelectionSummary.Text = selected is null
                ? ""
                : selected.IsDir
                    ? $"已选文件夹 · {selected.Name}"
                    : $"已选 {selected.Name} · {DisplayFormatters.FormatBytes(selected.Size)}";
        }

        if (!_inspectorOpen) return;

        if (selected is null)
        {
            var empty = new TextBlock
            {
                Text = "单击任意文件或文件夹查看详情",
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 0)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            InspectorContent.Children.Add(empty);
            return;
        }

        var detailed = _statCache.TryGetValue(selected.Path, out var st) ? st : selected;
        var spec = FileIconFactory.Resolve(detailed);
        var largeIcon = FileIconFactory.CreateLargeTileIcon(detailed, 54);
        if (largeIcon is FrameworkElement fe) { fe.HorizontalAlignment = HorizontalAlignment.Center; fe.Margin = new Thickness(0, 8, 0, 10); }
        InspectorContent.Children.Add(largeIcon);

        var title = new TextBlock
        {
            Text = detailed.Name,
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        InspectorContent.Children.Add(title);

        var kind = new TextBlock
        {
            Text = detailed.IsSymlink ? "符号链接" : spec.KindLabel,
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 14)
        };
        kind.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        InspectorContent.Children.Add(kind);

        InspectorContent.Children.Add(MakeInspectorDivider(new Thickness(0, 0, 0, 12)));
        AddInspectorRow("路径", detailed.Path, mono: true);
        if (detailed.IsDir)
        {
            string dirSz = _dirSizeCache.TryGetValue(detailed.Path, out var ds)
                ? $"{DisplayFormatters.FormatBytes(ds.TotalBytes)}" + (ds.FileCount is not null ? $"（{ds.FileCount} 个文件）" : "")
                : "目录（点击下方计算总大小）";
            AddInspectorRow("大小", dirSz, tabular: true);
        }
        else
        {
            AddInspectorRow("大小", DisplayFormatters.FormatBytes(detailed.Size), tabular: true);
        }
        AddInspectorRow("权限", string.IsNullOrWhiteSpace(detailed.Permissions) ? (detailed.IsDir ? "drwxr-xr-x" : "-rw-r--r--") : detailed.Permissions!, mono: true);
        if (!string.IsNullOrWhiteSpace(detailed.Owner) || !string.IsNullOrWhiteSpace(detailed.Group))
            AddInspectorRow("所有者", $"{detailed.Owner ?? "-"}:{detailed.Group ?? "-"}", mono: true);
        if (!string.IsNullOrWhiteSpace(detailed.SymlinkTarget))
            AddInspectorRow("链接目标", detailed.SymlinkTarget, mono: true);
        if (!string.IsNullOrWhiteSpace(detailed.ModifiedAt))
            AddInspectorRow("修改时间", FormatShortModified(detailed.ModifiedAt), tabular: true);

        InspectorContent.Children.Add(MakeInspectorDivider(new Thickness(0, 12, 0, 12)));

        // Restrained 2x2 action layout (Primary + Download on row 1; Copy Path + More menu on row 2)
        // Replaces the previous vertical stack of 9-10 giant buttons with clean Finder/Fluent 2 hierarchy.
        var primaryRow = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 6) };
        var btnPrimary = MakeCompactInspectorBtn(
            detailed.IsDir ? "进入目录" : "打开编辑",
            primary: true,
            new Thickness(0, 0, 4, 0),
            () => { if (detailed.IsDir) _ = NavigateToAsync(detailed.Path); else _ = DownloadAndOpenAsync(detailed); });
        btnPrimary.ToolTip = detailed.IsDir ? "打开此远程目录" : "下载到临时目录打开，保存后自动回传远端";
        var btnDownload = MakeCompactInspectorBtn("下载", primary: false, new Thickness(4, 0, 0, 0),
            () => _ = DownloadToLocalAsync([detailed]));
        primaryRow.Children.Add(btnPrimary);
        primaryRow.Children.Add(btnDownload);
        InspectorContent.Children.Add(primaryRow);

        var secondaryRow = new UniformGrid { Columns = 2 };
        var btnCopyPath = MakeCompactInspectorBtn("复制路径", primary: false, new Thickness(0, 0, 4, 0),
            () => { Clipboard.SetText(detailed.Path); ToastRequested?.Invoke($"已复制路径 {detailed.Path}"); });

        var moreMenu = new ContextMenu();
        var addMenu = (string header, Action act, bool danger) =>
        {
            var mi = new MenuItem { Header = header };
            if (danger) mi.SetResourceReference(Control.ForegroundProperty, "BadgeDangerFgBrush");
            mi.Click += (_, _) => act();
            moreMenu.Items.Add(mi);
        };
        addMenu("重命名…", () => _ = RenameEntryAsync(detailed), false);
        addMenu("修改权限 (chmod)…", () => _ = ChmodEntryAsync(detailed), false);
        addMenu("刷新详细属性 (stat)", () => _ = StatEntryAsync(detailed), false);
        if (detailed.IsDir) addMenu("计算目录大小", () => _ = ComputeDirSizeAsync(detailed), false);
        if (detailed.IsSymlink) addMenu("解析符号链接目标", () => _ = ReadSymlinkAsync(detailed), false);
        if (_allHosts.Count > 1) addMenu("跨主机流式传输…", () => _ = CrossHostTransferAsync(detailed), false);
        addMenu("在此打开终端", () => OpenTerminalHereRequested?.Invoke(detailed.IsDir ? detailed.Path : _currentPath), false);
        moreMenu.Items.Add(new Separator());
        addMenu("删除", () => _ = DeleteEntriesAsync([detailed]), true);

        var btnMore = MakeCompactInspectorBtn("更多操作 ▾", primary: false, new Thickness(4, 0, 0, 0), () => { });
        btnMore.ContextMenu = moreMenu;
        btnMore.Click += (_, _) =>
        {
            moreMenu.PlacementTarget = btnMore;
            moreMenu.IsOpen = true;
        };
        secondaryRow.Children.Add(btnCopyPath);
        secondaryRow.Children.Add(btnMore);
        InspectorContent.Children.Add(secondaryRow);
    }

    private static UiButton MakeCompactInspectorBtn(string label, bool primary, Thickness margin, Action click)
    {
        var btn = new UiButton
        {
            Content = label,
            Appearance = primary ? ControlAppearance.Primary : ControlAppearance.Secondary,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = margin,
            Padding = new Thickness(8, 6, 8, 6),
            FontSize = 12
        };
        btn.Click += (_, _) => click();
        return btn;
    }

    private static Border MakeInspectorDivider(Thickness margin)
    {
        var sep = new Border { Height = 1, Margin = margin };
        sep.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
        return sep;
    }

    private void AddInspectorRow(string label, string value, bool mono = false, bool tabular = false)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var lbl = new TextBlock { Text = label, FontSize = 11 };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        sp.Children.Add(lbl);

        var val = new TextBlock
        {
            Text = value,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        if (mono) val.FontFamily = (FontFamily)FindResource("MonoFont");
        if (tabular) Typography.SetNumeralAlignment(val, FontNumeralAlignment.Tabular);
        val.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        sp.Children.Add(val);
        InspectorContent.Children.Add(sp);
    }

    private void RenderTransfers()
    {
        TransfersPanel.Children.Clear();
        int running = _jobs.Count(j => j.Status == "running");
        int paused = _jobs.Count(j => j.Status == "paused");
        double totalBps = _jobs.Where(j => j.Status == "running").Sum(j => j.EffectiveSpeedBps ?? 0);

        DotTransferState.SetResourceReference(Shape.FillProperty,
            running > 0 ? "StatusOnlineBrush" : paused > 0 ? "RingWarnBrush" : "TextTertiaryBrush");
        TxtTransferSummary.Text = running > 0
            ? $"{running} 进行中 · {DisplayFormatters.FormatSpeed(totalBps)}"
            : paused > 0
                ? $"已暂停 {paused} 项"
                : _jobs.Count > 0 ? $"记录 {_jobs.Count}" : "空闲";

        TransferDrawer.Visibility = (_transferDrawerOpen && _jobs.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        IconTransferChevron.Symbol = TransferDrawer.Visibility == Visibility.Visible
            ? SymbolRegular.ChevronDown20
            : SymbolRegular.ChevronUp20;

        foreach (var j in _jobs.Take(6))
        {
            double pct = j.TotalBytes > 0 ? (j.EffectiveBytesTransferred * 100.0 / j.TotalBytes) : 0;
            var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var top = new DockPanel();
            var ctl = new StackPanel { Orientation = Orientation.Horizontal };
            if (j.Status == "running") AddMiniBtn(ctl, "暂停", async () => { await _client!.CallRawAsync("transfer.pause", new Dictionary<string, object?> { ["id"] = j.Id }); await RefreshTransfersAsync(); });
            else if (j.Status == "paused") AddMiniBtn(ctl, "续传", async () => { await _client!.CallRawAsync("transfer.resume", new Dictionary<string, object?> { ["id"] = j.Id }); await RefreshTransfersAsync(); });
            if (j.Status is "running" or "paused" or "queued") AddMiniBtn(ctl, "取消", async () => { await _client!.CallRawAsync("transfer.cancel", new Dictionary<string, object?> { ["id"] = j.Id }); await RefreshTransfersAsync(); }, danger: true);
            DockPanel.SetDock(ctl, Dock.Right);
            top.Children.Add(ctl);

            string statusCn = j.Status switch
            {
                "running" => "传输中", "paused" => "已暂停", "queued" => "排队中",
                "completed" => "已完成", "cancelled" => "已取消", "failed" => "失败", _ => j.Status
            };
            var stat = new TextBlock
            {
                Text = $"{statusCn} · {DisplayFormatters.FormatSpeed(j.EffectiveSpeedBps)}",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Typography.SetNumeralAlignment(stat, FontNumeralAlignment.Tabular);
            stat.SetResourceReference(TextBlock.ForegroundProperty, j.Status == "failed" ? "BadgeDangerFgBrush" : "TextTertiaryBrush");
            DockPanel.SetDock(stat, Dock.Right);
            top.Children.Add(stat);

            var lbl = new TextBlock
            {
                Text = $"{j.EffectiveLabel} ({pct:F0}%)",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Typography.SetNumeralAlignment(lbl, FontNumeralAlignment.Tabular);
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            top.Children.Add(lbl);
            sp.Children.Add(top);

            var bar = new ProgressBar
            {
                Style = (Style)FindResource("ModernProgressBar"),
                Maximum = 100,
                Value = Math.Clamp(pct, 0, 100),
                Margin = new Thickness(0, 4, 0, 0)
            };
            bar.SetResourceReference(ProgressBar.BackgroundProperty, "RingTrackBrush");
            bar.SetResourceReference(ProgressBar.ForegroundProperty,
                j.Status == "failed" ? "RingDangerBrush" : j.Status == "paused" ? "RingWarnBrush" : "RingNormalBrush");
            sp.Children.Add(bar);

            if (!string.IsNullOrWhiteSpace(j.EffectiveError))
            {
                var err = new TextBlock
                {
                    Text = j.EffectiveError,
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                err.SetResourceReference(TextBlock.ForegroundProperty, "BadgeDangerFgBrush");
                sp.Children.Add(err);
            }
            TransfersPanel.Children.Add(sp);
        }
    }

    private static void AddMiniBtn(Panel panel, string label, Func<Task> action, bool danger = false)
    {
        var btn = new UiButton
        {
            Content = label,
            Appearance = danger ? ControlAppearance.Danger : ControlAppearance.Secondary,
            Padding = new Thickness(8, 2.5, 8, 2.5),
            FontSize = 10.5,
            Margin = new Thickness(4, 0, 0, 0)
        };
        btn.Click += async (_, ev) => { ev.Handled = true; await action(); };
        panel.Children.Add(btn);
    }

    private void UpdateSortHeaders()
    {
        string arrow = _sortAsc ? " ▲" : " ▼";
        SetSortHeader(HdrName, "名称", "name", arrow);
        SetSortHeader(HdrPerm, "权限", "perm", arrow);
        SetSortHeader(HdrSize, "大小", "size", arrow);
        SetSortHeader(HdrModified, "修改时间", "modified", arrow);
        SetSortHeader(HdrKind, "类型", "kind", arrow);
    }

    private void SetSortHeader(TextBlock tb, string title, string field, string arrow)
    {
        bool active = _sortField == field;
        tb.Text = title + (active ? arrow : "");
        tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
        tb.SetResourceReference(TextBlock.ForegroundProperty, active ? "TextPrimaryBrush" : "TextTertiaryBrush");
    }

    private void UpdateInspectorLayout()
    {
        InspectorPane.Visibility = _inspectorOpen ? Visibility.Visible : Visibility.Collapsed;
        InspectorSplitterCol.Width = _inspectorOpen ? new GridLength(1) : new GridLength(0);
        InspectorCol.Width = _inspectorOpen ? new GridLength(256) : new GridLength(0);
    }

    private static string FormatShortModified(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "—";
        if (DateTime.TryParse(raw, out var dt)) return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return raw.Length > 16 ? raw[..16] : raw;
    }
}
