using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace Portico.Windows.Views;

public partial class FilesView
{
    private void RenderBreadcrumbs()
    {
        PathBox.Text = _currentPath;
        _breadcrumbSegments = BuildBreadcrumbSegments(_currentPath);
        SyncBreadcrumbItems();
    }

    private void OnBreadcrumbBarLoaded(object sender, RoutedEventArgs e)
    {
        QueueBreadcrumbSync(markReady: true);
    }

    private void OnBreadcrumbBarUnloaded(object sender, RoutedEventArgs e)
    {
        _breadcrumbReady = false;
    }

    private void OnBreadcrumbBarIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!PathBreadcrumbBar.IsVisible)
        {
            if (IsSelfOrAncestorHidden(PathBreadcrumbBar) && PathBreadcrumbBar.ItemsSource is not null)
                PathBreadcrumbBar.ItemsSource = null;
            return;
        }

        if (PathBreadcrumbBar.IsLoaded)
            QueueBreadcrumbSync(markReady: true);
    }

    private void QueueBreadcrumbSync(bool markReady)
    {
        if (_breadcrumbSyncQueued) return;
        _breadcrumbSyncQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _breadcrumbSyncQueued = false;
            if (markReady && PathBreadcrumbBar.IsLoaded)
                _breadcrumbReady = true;
            SyncBreadcrumbItems();
        }));
    }

    private void SyncBreadcrumbItems()
    {
        if (!_breadcrumbReady || !PathBreadcrumbBar.IsLoaded || !PathBreadcrumbBar.IsVisible || _breadcrumbSegments.Count == 0)
        {
            if (PathBreadcrumbBar.ItemsSource is not null && (!PathBreadcrumbBar.IsLoaded || IsSelfOrAncestorHidden(PathBreadcrumbBar) || _breadcrumbSegments.Count == 0))
                PathBreadcrumbBar.ItemsSource = null;
            return;
        }

        if (!ReferenceEquals(PathBreadcrumbBar.ItemsSource, _breadcrumbSegments))
            PathBreadcrumbBar.ItemsSource = _breadcrumbSegments;
    }

    private static bool IsSelfOrAncestorHidden(DependencyObject element)
    {
        for (DependencyObject? cur = element; cur is not null; cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur))
        {
            if (cur is UIElement ue && ue.Visibility != Visibility.Visible)
                return true;
        }
        return false;
    }

    internal static List<BreadcrumbSegment> BuildBreadcrumbSegments(string currentPath)
    {
        string normalized = string.IsNullOrWhiteSpace(currentPath) ? "/" : currentPath.Replace('\\', '/');
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool isUnixAbs = normalized.StartsWith('/');
        var segments = new List<BreadcrumbSegment>();

        if (isUnixAbs || parts.Length == 0)
            segments.Add(new BreadcrumbSegment("/", "/", IsLast: parts.Length == 0));

        string running = "";
        for (int i = 0; i < parts.Length; i++)
        {
            running = isUnixAbs
                ? $"{running}/{parts[i]}"
                : (i == 0 ? parts[i] : $"{running}/{parts[i]}");
            segments.Add(new BreadcrumbSegment(parts[i], running, IsLast: i == parts.Length - 1));
        }

        return segments;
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
                    sep.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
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
        icon.SetResourceReference(SymbolIcon.ForegroundProperty, "TextFillColorTertiaryBrush");
        sp.Children.Add(icon);

        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(SearchBox.Text) ? "当前目录为空" : $"没有匹配「{SearchBox.Text.Trim()}」的文件",
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 4)
        };
        title.SetResourceReference(FrameworkElement.StyleProperty, "FluentBodyStrongStyle");
        sp.Children.Add(title);

        var sub = new TextBlock
        {
            Text = "可直接从资源管理器拖入本地文件上传，或点击右上角 + 新建目录与文件。",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        sub.SetResourceReference(FrameworkElement.StyleProperty, "FluentCaptionMutedStyle");
        sp.Children.Add(sub);
        return sp;
    }

    private Border BuildFinderListRow(RemoteFileEntry entry)
    {
        bool selected = _selectedPaths.Contains(entry.Path) || string.Equals(entry.Path, _selectedPath, StringComparison.Ordinal);

        var row = new Border
        {
            Height = 38,
            Padding = new Thickness(16, 0, 16, 0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ContextMenu = BuildEntryContextMenu(entry)
        };
        AutomationProperties.SetAutomationId(row, $"FileRow_{entry.Name}");
        if (selected)
            row.SetResourceReference(Border.BackgroundProperty, "AccentSubtleBgBrush");

        row.MouseEnter += (_, _) => { if (!selected) row.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush"); };
        row.MouseLeave += (_, _) => { if (!selected) row.Background = Brushes.Transparent; };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(136) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });

        var nameGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        nameGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nameGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconEl = FileIconFactory.CreateRowIcon(entry, 16);
        if (iconEl is FrameworkElement iconFe)
            iconFe.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(iconEl, 0);
        nameGrid.Children.Add(iconEl);

        string displayName = entry.IsSymlink && !string.IsNullOrWhiteSpace(entry.SymlinkTarget)
            ? $"{entry.Name} → {entry.SymlinkTarget}"
            : entry.Name;
        var nameTxt = new TextBlock
        {
            Text = displayName,
            Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameTxt.SetResourceReference(FrameworkElement.StyleProperty, entry.IsDir ? "FluentBodyStrongStyle" : "FluentBodyStyle");
        if (entry.Name.StartsWith('.'))
            nameTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        Grid.SetColumn(nameTxt, 1);
        nameGrid.Children.Add(nameTxt);
        Grid.SetColumn(nameGrid, 0);
        grid.Children.Add(nameGrid);

        string permStr = string.IsNullOrWhiteSpace(entry.Permissions)
            ? (entry.IsDir ? "drwxr-xr-x" : "-rw-r--r--")
            : entry.Permissions!;
        var perm = FleetUiPrimitives.CreateCaptionText(permStr, mono: true, muted: false);
        Grid.SetColumn(perm, 1);
        grid.Children.Add(perm);

        string sizeText = entry.IsDir
            ? (_dirSizeCache.TryGetValue(entry.Path, out var ds) ? DisplayFormatters.FormatBytes(ds.TotalBytes) : "—")
            : DisplayFormatters.FormatBytes(entry.Size);
        bool dimSize = entry.IsDir && !_dirSizeCache.ContainsKey(entry.Path);
        var size = FleetUiPrimitives.CreateCaptionText(sizeText, mono: false, muted: dimSize, tabular: true);
        size.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);

        var mod = FleetUiPrimitives.CreateCaptionText(FormatShortModified(entry.ModifiedAt), mono: false, muted: true, tabular: true);
        mod.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(mod, 3);
        grid.Children.Add(mod);

        var kind = FleetUiPrimitives.CreateCaptionText(entry.IsSymlink ? "符号链接" : FileIconFactory.Resolve(entry).KindLabel, mono: false, muted: true);
        kind.TextAlignment = TextAlignment.Right;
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
            Width = 118,
            Height = 104,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 10, 8, 8),
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            ContextMenu = BuildEntryContextMenu(entry)
        };
        if (selected)
            tile.SetResourceReference(Border.BackgroundProperty, "AccentSubtleBgBrush");

        tile.MouseEnter += (_, _) => { if (!selected) tile.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush"); };
        tile.MouseLeave += (_, _) => { if (!selected) tile.Background = Brushes.Transparent; };

        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var iconBox = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = FileIconFactory.CreateRowIcon(entry, 24)
        };
        iconBox.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        sp.Children.Add(iconBox);

        var nameTxt = FleetUiPrimitives.CreateCaptionText(entry.Name, mono: false, muted: false);
        nameTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        nameTxt.FontWeight = entry.IsDir ? FontWeights.SemiBold : FontWeights.Normal;
        nameTxt.TextAlignment = TextAlignment.Center;
        nameTxt.TextTrimming = TextTrimming.CharacterEllipsis;
        nameTxt.MaxWidth = 102;
        nameTxt.Margin = new Thickness(0, 7, 0, 0);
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

        var detailed = selected is not null && _statCache.TryGetValue(selected.Path, out var st) ? st : selected;
        var dirSize = detailed is not null && _dirSizeCache.TryGetValue(detailed.Path, out var ds) ? ds : null;

        FilesInspectorBuilder.PopulateInspector(
            InspectorContent,
            detailed,
            dirSize,
            canCrossHostTransfer: _allHosts.Count > 1,
            new FilesInspectorCallbacks(
                FormatModified: FormatShortModified,
                OnOpenOrNavigate: entry => { if (entry.IsDir) _ = NavigateToAsync(entry.Path); else _ = DownloadAndOpenAsync(entry); },
                OnDownload: entry => _ = DownloadToLocalAsync([entry]),
                OnCopyPath: entry => { Clipboard.SetText(entry.Path); ToastRequested?.Invoke($"已复制路径 {entry.Path}"); },
                OnCrossHostTransfer: entry => _ = CrossHostTransferAsync(entry),
                OnRename: entry => _ = RenameEntryAsync(entry),
                OnChmod: entry => _ = ChmodEntryAsync(entry),
                OnStat: entry => _ = StatEntryAsync(entry),
                OnComputeDirSize: entry => _ = ComputeDirSizeAsync(entry),
                OnReadSymlink: entry => _ = ReadSymlinkAsync(entry),
                OnTerminalHere: entry => OpenTerminalHereRequested?.Invoke(entry.IsDir ? entry.Path : _currentPath),
                OnDelete: entry => _ = DeleteEntriesAsync([entry])));
    }

    private void RenderTransfers()
    {
        FilesInspectorBuilder.PopulateTransfers(
            TransfersPanel,
            TransferDrawer,
            DotTransferState,
            TxtTransferSummary,
            IconTransferChevron,
            _jobs,
            _transferDrawerOpen,
            new FilesTransferCallbacks(
                OnPause: async id => { if (_client is null) return; await _client.CallRawAsync("transfer.pause", new Dictionary<string, object?> { ["id"] = id }); await RefreshTransfersAsync(); },
                OnResume: async id => { if (_client is null) return; await _client.CallRawAsync("transfer.resume", new Dictionary<string, object?> { ["id"] = id }); await RefreshTransfersAsync(); },
                OnCancel: async id => { if (_client is null) return; await _client.CallRawAsync("transfer.cancel", new Dictionary<string, object?> { ["id"] = id }); await RefreshTransfersAsync(); }));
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
        tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        tb.SetResourceReference(TextBlock.ForegroundProperty, active ? "TextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush");
    }

    private void UpdateInspectorLayout()
    {
        InspectorPane.Visibility = _inspectorOpen ? Visibility.Visible : Visibility.Collapsed;
        InspectorSplitterCol.Width = _inspectorOpen ? new GridLength(1) : new GridLength(0);
        InspectorCol.Width = _inspectorOpen ? new GridLength(272) : new GridLength(0);
    }

    internal static string FormatShortModified(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "—";
        if (DateTime.TryParse(raw, out var dt)) return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return raw.Length > 16 ? raw[..16] : raw;
    }
}
