using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Controls;
using Portico.Windows.Models;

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
                BreadcrumbPanel.Children.Add(new TextBlock
                {
                    Text = "/",
                    FontSize = 11,
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(1, 0, 1, 0)
                });
            }
            running = isUnixAbs ? (running + "/" + parts[i]) : (i == 0 ? parts[i] : running + "/" + parts[i]);
            string jumpTarget = running;
            AddBreadcrumbButton(parts[i], jumpTarget, isLast: i == parts.Length - 1);
        }
    }

    private void AddBreadcrumbButton(string label, string targetPath, bool isLast)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            Cursor = Cursors.Hand,
            Background = isLast ? (Brush)FindResource("SurfaceAltBgBrush") : Brushes.Transparent,
            Child = new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                FontWeight = isLast ? FontWeights.SemiBold : FontWeights.Normal,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource(isLast ? "TextPrimaryBrush" : "TextSecondaryBrush")
            }
        };
        pill.MouseEnter += (_, _) => { if (!isLast) pill.Background = (Brush)FindResource("NavHoverBrush"); };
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
            // Support `/pattern/` inline regex filter alongside plain substring matching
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
                ListEntriesPanel.Children.Add(BuildFinderListRow(items[i], isStriped: i % 2 == 1));
                ListEntriesPanel.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderSubtleBrush"), Opacity = 0.65 });
            }
        }

        RenderInspector();
    }

    private UIElement BuildEmptyDirectoryView()
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 64, 0, 0) };
        sp.Children.Add(CrispIcon.Create("Folder", 32, (Brush)FindResource("TextMutedBrush"), stroke: 1.5));
        sp.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(SearchBox.Text) ? "当前目录为空" : $"没有匹配「{SearchBox.Text.Trim()}」的文件",
            FontSize = 13.5,
            FontWeight = FontWeights.Medium,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 4)
        });
        sp.Children.Add(new TextBlock
        {
            Text = "可直接从资源管理器拖入本地文件上传，或点击右上角 + 新建目录与文件。",
            FontSize = 12,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        return sp;
    }

    private Border BuildFinderListRow(RemoteFileEntry entry, bool isStriped)
    {
        bool selected = _selectedPaths.Contains(entry.Path) || string.Equals(entry.Path, _selectedPath, StringComparison.Ordinal);
        Brush baseBg = selected
            ? (Brush)FindResource("NavActiveBrush")
            : isStriped
                ? new SolidColorBrush(Color.FromArgb(14, 128, 138, 155))
                : Brushes.Transparent;

        var row = new Border
        {
            Height = 32,
            Padding = new Thickness(18, 0, 18, 0),
            Background = baseBg,
            Cursor = Cursors.Hand,
            ContextMenu = BuildEntryContextMenu(entry)
        };
        row.MouseEnter += (_, _) => { if (!selected) row.Background = (Brush)FindResource("NavHoverBrush"); };
        row.MouseLeave += (_, _) => { if (!selected) row.Background = baseBg; };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });

        var nameStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nameStack.Children.Add(FileIconFactory.CreateRowIcon(entry, 15));
        string displayName = entry.IsSymlink && !string.IsNullOrWhiteSpace(entry.SymlinkTarget)
            ? $"{entry.Name} → {entry.SymlinkTarget}"
            : entry.Name;
        nameStack.Children.Add(new TextBlock
        {
            Text = displayName,
            FontSize = 12.5,
            FontWeight = entry.IsDir ? FontWeights.Medium : FontWeights.Normal,
            Foreground = (Brush)FindResource(entry.Name.StartsWith('.') ? "TextSecondaryBrush" : "TextPrimaryBrush"),
            Margin = new Thickness(9, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(nameStack, 0);
        grid.Children.Add(nameStack);

        var perm = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(entry.Permissions) ? (entry.IsDir ? "drwxr-xr-x" : "-rw-r--r--") : entry.Permissions,
            FontSize = 11, FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(perm, 1);
        grid.Children.Add(perm);

        string sizeText = entry.IsDir
            ? (_dirSizeCache.TryGetValue(entry.Path, out var ds) ? DisplayFormatters.FormatBytes(ds.TotalBytes) : "—")
            : DisplayFormatters.FormatBytes(entry.Size);
        var size = new TextBlock
        {
            Text = sizeText,
            FontSize = 11, FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource(entry.IsDir && !_dirSizeCache.ContainsKey(entry.Path) ? "TextMutedBrush" : "TextSecondaryBrush"),
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);

        var mod = new TextBlock
        {
            Text = FormatShortModified(entry.ModifiedAt),
            FontSize = 11, FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("TextMutedBrush"),
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(mod, 3);
        grid.Children.Add(mod);

        var kind = new TextBlock
        {
            Text = entry.IsSymlink ? "符号链接" : FileIconFactory.Resolve(entry).KindLabel,
            FontSize = 11, Foreground = (Brush)FindResource("TextMutedBrush"),
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(kind, 4);
        grid.Children.Add(kind);

        row.Child = grid;
        AttachEntryDragAndDrop(row, entry, selected, baseBg);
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
            Width = 114, Height = 104, CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 10, 8, 8), Margin = new Thickness(0, 0, 8, 8),
            Cursor = Cursors.Hand,
            Background = selected ? (Brush)FindResource("NavActiveBrush") : Brushes.Transparent,
            ContextMenu = BuildEntryContextMenu(entry)
        };
        tile.MouseEnter += (_, _) => { if (!selected) tile.Background = (Brush)FindResource("NavHoverBrush"); };
        tile.MouseLeave += (_, _) => { if (!selected) tile.Background = Brushes.Transparent; };

        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var icon = FileIconFactory.CreateLargeTileIcon(entry, 44);
        if (icon is FrameworkElement fe) fe.HorizontalAlignment = HorizontalAlignment.Center;
        sp.Children.Add(icon);
        sp.Children.Add(new TextBlock
        {
            Text = entry.Name, FontSize = 11.5, FontWeight = entry.IsDir ? FontWeights.Medium : FontWeights.Normal,
            Foreground = (Brush)FindResource("TextPrimaryBrush"), TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 98, Margin = new Thickness(0, 7, 0, 0)
        });
        tile.Child = sp;
        AttachEntryDragAndDrop(tile, entry, selected, Brushes.Transparent);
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
            InspectorContent.Children.Add(new TextBlock
            {
                Text = "单击任意文件或文件夹查看详情",
                FontSize = 12, Foreground = (Brush)FindResource("TextMutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 48, 0, 0)
            });
            return;
        }

        var detailed = _statCache.TryGetValue(selected.Path, out var st) ? st : selected;
        var spec = FileIconFactory.Resolve(detailed);
        var largeIcon = FileIconFactory.CreateLargeTileIcon(detailed, 54);
        if (largeIcon is FrameworkElement fe) { fe.HorizontalAlignment = HorizontalAlignment.Center; fe.Margin = new Thickness(0, 8, 0, 10); }
        InspectorContent.Children.Add(largeIcon);

        InspectorContent.Children.Add(new TextBlock
        {
            Text = detailed.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
        });
        InspectorContent.Children.Add(new TextBlock
        {
            Text = detailed.IsSymlink ? "符号链接" : spec.KindLabel, FontSize = 11,
            Foreground = (Brush)FindResource("TextMutedBrush"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 14)
        });

        InspectorContent.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderSubtleBrush"), Margin = new Thickness(0, 0, 0, 12) });
        AddInspectorRow("路径", detailed.Path, mono: true);
        if (detailed.IsDir)
        {
            string dirSz = _dirSizeCache.TryGetValue(detailed.Path, out var ds)
                ? $"{DisplayFormatters.FormatBytes(ds.TotalBytes)}" + (ds.FileCount is not null ? $"（{ds.FileCount} 个文件）" : "")
                : "目录（点击下方计算总大小）";
            AddInspectorRow("大小", dirSz, mono: true);
        }
        else
        {
            AddInspectorRow("大小", DisplayFormatters.FormatBytes(detailed.Size), mono: true);
        }
        AddInspectorRow("权限", string.IsNullOrWhiteSpace(detailed.Permissions) ? (detailed.IsDir ? "drwxr-xr-x" : "-rw-r--r--") : detailed.Permissions!, mono: true);
        if (!string.IsNullOrWhiteSpace(detailed.Owner) || !string.IsNullOrWhiteSpace(detailed.Group))
            AddInspectorRow("所有者", $"{detailed.Owner ?? "-"}:{detailed.Group ?? "-"}", mono: true);
        if (!string.IsNullOrWhiteSpace(detailed.SymlinkTarget))
            AddInspectorRow("链接目标", detailed.SymlinkTarget, mono: true);
        if (!string.IsNullOrWhiteSpace(detailed.ModifiedAt))
            AddInspectorRow("修改时间", FormatShortModified(detailed.ModifiedAt), mono: true);

        InspectorContent.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderSubtleBrush"), Margin = new Thickness(0, 12, 0, 12) });

        if (!detailed.IsDir)
            AddInspectorAction("打开并自动回传", primary: true, () => _ = DownloadAndOpenAsync(detailed));
        else
            AddInspectorAction("进入目录", primary: true, () => _ = NavigateToAsync(detailed.Path));

        AddInspectorAction("下载到本地 / 另存为…", primary: false, () => _ = DownloadToLocalAsync([detailed]));
        if (detailed.IsDir)
            AddInspectorAction("计算目录大小", primary: false, () => _ = ComputeDirSizeAsync(detailed));
        if (detailed.IsSymlink)
            AddInspectorAction("解析符号链接目标", primary: false, () => _ = ReadSymlinkAsync(detailed));
        AddInspectorAction("刷新详细属性 (stat)", primary: false, () => _ = StatEntryAsync(detailed));
        AddInspectorAction("修改权限 (chmod)…", primary: false, () => _ = ChmodEntryAsync(detailed));
        AddInspectorAction("复制远端路径", primary: false, () => { Clipboard.SetText(detailed.Path); ToastRequested?.Invoke($"已复制路径 {detailed.Path}"); });
        if (_allHosts.Count > 1)
            AddInspectorAction("跨主机流式传输…", primary: false, () => _ = CrossHostTransferAsync(detailed));
        AddInspectorAction("在此打开终端", primary: false, () => OpenTerminalHereRequested?.Invoke(detailed.IsDir ? detailed.Path : _currentPath));
        AddInspectorAction("重命名…", primary: false, () => _ = RenameEntryAsync(detailed));
        AddInspectorAction("删除", primary: false, () => _ = DeleteEntriesAsync([detailed]), danger: true);
    }

    private void AddInspectorRow(string label, string value, bool mono)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 10.5, Foreground = (Brush)FindResource("TextMutedBrush") });
        sp.Children.Add(new TextBlock
        {
            Text = value, FontSize = 11.5, FontFamily = (FontFamily)FindResource(mono ? "MonoFont" : "UiFont"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0)
        });
        InspectorContent.Children.Add(sp);
    }

    private void AddInspectorAction(string label, bool primary, Action click, bool danger = false)
    {
        var btn = new Button
        {
            Content = label,
            Style = (Style)FindResource(primary ? "PrimaryButton" : danger ? "DangerButton" : "SecondaryButton"),
            HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(10, 6, 10, 6)
        };
        btn.Click += (_, _) => click();
        InspectorContent.Children.Add(btn);
    }

    private void RenderTransfers()
    {
        TransfersPanel.Children.Clear();
        int running = _jobs.Count(j => j.Status == "running");
        int paused = _jobs.Count(j => j.Status == "paused");
        double totalBps = _jobs.Where(j => j.Status == "running").Sum(j => j.EffectiveSpeedBps ?? 0);

        DotTransferState.Fill = (Brush)FindResource(running > 0 ? "SuccessBrush" : paused > 0 ? "WarningBrush" : "TextMutedBrush");
        TxtTransferSummary.Text = running > 0
            ? $"{running} 进行中 · {DisplayFormatters.FormatSpeed(totalBps)}"
            : paused > 0
                ? $"已暂停 {paused} 项"
                : _jobs.Count > 0 ? $"记录 {_jobs.Count}" : "空闲";

        TransferDrawer.Visibility = (_transferDrawerOpen && _jobs.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        IconTransferChevron.Kind = TransferDrawer.Visibility == Visibility.Visible ? "ChevronDown" : "ChevronUp";

        foreach (var j in _jobs.Take(6))
        {
            double pct = j.TotalBytes > 0 ? (j.EffectiveBytesTransferred * 100.0 / j.TotalBytes) : 0;
            var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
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
                FontSize = 10.5, FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource(j.Status == "failed" ? "DangerBrush" : "TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
            };
            DockPanel.SetDock(stat, Dock.Right);
            top.Children.Add(stat);

            top.Children.Add(new TextBlock
            {
                Text = $"{j.EffectiveLabel} ({pct:F0}%)", FontSize = 11.5,
                Foreground = (Brush)FindResource("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            sp.Children.Add(top);
            sp.Children.Add(new ProgressBar { Style = (Style)FindResource("ModernProgressBar"), Maximum = 100, Value = Math.Clamp(pct, 0, 100), Margin = new Thickness(0, 3, 0, 0) });
            if (!string.IsNullOrWhiteSpace(j.EffectiveError))
            {
                sp.Children.Add(new TextBlock
                {
                    Text = j.EffectiveError, FontSize = 10.5, Foreground = (Brush)FindResource("DangerBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0)
                });
            }
            TransfersPanel.Children.Add(sp);
        }
    }

    private void AddMiniBtn(Panel panel, string label, Func<Task> action, bool danger = false)
    {
        var btn = new Button
        {
            Content = label, Style = (Style)FindResource(danger ? "DangerButton" : "SecondaryButton"),
            Padding = new Thickness(7, 2, 7, 2), FontSize = 10.5, Margin = new Thickness(4, 0, 0, 0)
        };
        btn.Click += async (_, ev) => { ev.Handled = true; await action(); };
        panel.Children.Add(btn);
    }

    private void UpdateSortHeaders()
    {
        string arrow = _sortAsc ? " ▲" : " ▼";
        HdrName.Text = "名称" + (_sortField == "name" ? arrow : "");
        HdrPerm.Text = "权限" + (_sortField == "perm" ? arrow : "");
        HdrSize.Text = "大小" + (_sortField == "size" ? arrow : "");
        HdrModified.Text = "修改时间" + (_sortField == "modified" ? arrow : "");
        HdrKind.Text = "类型" + (_sortField == "kind" ? arrow : "");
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
