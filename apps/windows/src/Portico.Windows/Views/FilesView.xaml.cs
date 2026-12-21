using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Portico.Windows.Controls;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class FilesView : UserControl
{
    private DaemonClient? _client;
    private LocalEditWatcher? _watcher;
    private HostItem? _host;
    private List<HostItem> _allHosts = new();
    private string _currentPath = ".";
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();
    private List<RemoteFileEntry> _entries = new();
    private List<TransferJob> _jobs = new();

    private const string RemoteEntryDragFormat = "PorticoRemoteEntryPath";
    private Point _dragStartPoint;
    private RemoteFileEntry? _dragCandidate;
    private string? _selectedPath;
    private bool _gridMode;
    private bool _showHidden;
    private bool _inspectorOpen;
    private bool _recursiveSearch;
    private bool _transferDrawerOpen;
    private string _sortField = "name";
    private bool _sortAsc = true;

    public event Action<string>? ToastRequested;
    public event Action<string>? OpenTerminalHereRequested;

    public FilesView()
    {
        InitializeComponent();
        UpdateNavButtons();
    }

    public void Attach(DaemonClient client, LocalEditWatcher watcher)
    {
        _client = client;
        _watcher = watcher;
    }

    public void SetHost(HostItem? host, List<HostItem>? allHosts = null)
    {
        if (allHosts is not null) _allHosts = allHosts;
        bool changed = _host?.Id != host?.Id;
        _host = host;
        if (changed)
        {
            _currentPath = string.IsNullOrWhiteSpace(host?.Profile.WorkDir) ? "." : host!.Profile.WorkDir!;
            _backStack.Clear();
            _forwardStack.Clear();
            _selectedPath = null;
            _entries.Clear();
            RenderBreadcrumbs();
            RenderEntries();
            UpdateNavButtons();
        }
    }

    public void LoadFixture(HostItem host, string path, List<RemoteFileEntry> entries, List<TransferJob>? jobs = null)
    {
        _host = host;
        _currentPath = path;
        _entries = entries;
        _selectedPath = entries.FirstOrDefault(e => !e.IsDir)?.Path;
        _inspectorOpen = true;
        UpdateInspectorLayout();
        RenderBreadcrumbs();
        RenderEntries();
        if (jobs is not null)
        {
            _jobs = jobs;
            _transferDrawerOpen = jobs.Count > 0;
            RenderTransfers();
        }
    }

    public async Task RefreshAsync()
    {
        if (_client is null || _host is null) return;
        try
        {
            JsonNode? res = await _client.CallRawAsync("sftp.list", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["path"] = _currentPath
            });
            _currentPath = res?["path"]?.GetValue<string>() ?? _currentPath;
            var listNode = res?["entries"];
            _entries = listNode is not null
                ? listNode.Deserialize<List<RemoteFileEntry>>(PorticoJson.Options) ?? new()
                : new();
            RenderBreadcrumbs();
            RenderEntries();
            UpdateNavButtons();
            await RefreshTransfersAsync();
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"读取远端目录失败: {ex.Message}");
        }
    }

    public async Task RefreshTransfersAsync()
    {
        if (_client is null) return;
        try
        {
            _jobs = await _client.CallAsync<List<TransferJob>>("transfer.list");
            RenderTransfers();
        }
        catch { }
    }

    private async Task NavigateToAsync(string targetPath, bool recordHistory = true)
    {
        string normalized = string.IsNullOrWhiteSpace(targetPath) ? "/" : targetPath.Trim();
        if (recordHistory && !string.Equals(_currentPath, normalized, StringComparison.Ordinal))
        {
            _backStack.Push(_currentPath);
            _forwardStack.Clear();
        }
        _currentPath = normalized;
        _selectedPath = null;
        UpdateNavButtons();
        await RefreshAsync();
    }

    private void UpdateNavButtons()
    {
        BtnBack.IsEnabled = _backStack.Count > 0;
        BtnBack.Opacity = _backStack.Count > 0 ? 1.0 : 0.4;
        MenuForward.IsEnabled = _forwardStack.Count > 0;
    }

    private void RenderBreadcrumbs()
    {
        BreadcrumbPanel.Children.Clear();
        PathBox.Text = _currentPath;

        string normalized = _currentPath.Replace('\\', '/');
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool isUnixAbs = normalized.StartsWith('/');

        if (isUnixAbs || parts.Length == 0)
        {
            AddBreadcrumbButton("/", "/", isLast: parts.Length == 0);
        }

        string running = isUnixAbs ? "" : "";
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0 || isUnixAbs)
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
            items = items.Where(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase));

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
        bool selected = string.Equals(entry.Path, _selectedPath, StringComparison.Ordinal);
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

        // Col 0: Semantic Vector Icon + File Name
        var nameStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nameStack.Children.Add(FileIconFactory.CreateRowIcon(entry, 15));
        nameStack.Children.Add(new TextBlock
        {
            Text = entry.Name,
            FontSize = 12.5,
            FontWeight = entry.IsDir ? FontWeights.Medium : FontWeights.Normal,
            Foreground = (Brush)FindResource(entry.Name.StartsWith('.') ? "TextSecondaryBrush" : "TextPrimaryBrush"),
            Margin = new Thickness(9, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(nameStack, 0);
        grid.Children.Add(nameStack);

        // Col 1: Permissions
        var perm = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(entry.Permissions) ? (entry.IsDir ? "drwxr-xr-x" : "-rw-r--r--") : entry.Permissions,
            FontSize = 11,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(perm, 1);
        grid.Children.Add(perm);

        // Col 2: Size
        var size = new TextBlock
        {
            Text = entry.IsDir ? "—" : DisplayFormatters.FormatBytes(entry.Size),
            FontSize = 11,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource(entry.IsDir ? "TextMutedBrush" : "TextSecondaryBrush"),
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);

        // Col 3: Modified
        var mod = new TextBlock
        {
            Text = FormatShortModified(entry.ModifiedAt),
            FontSize = 11,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("TextMutedBrush"),
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(mod, 3);
        grid.Children.Add(mod);

        // Col 4: Kind
        var kind = new TextBlock
        {
            Text = FileIconFactory.Resolve(entry).KindLabel,
            FontSize = 11,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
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
        bool selected = string.Equals(entry.Path, _selectedPath, StringComparison.Ordinal);
        var tile = new Border
        {
            Width = 114,
            Height = 104,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 10, 8, 8),
            Margin = new Thickness(0, 0, 8, 8),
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
            Text = entry.Name,
            FontSize = 11.5,
            FontWeight = entry.IsDir ? FontWeights.Medium : FontWeights.Normal,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 98,
            Margin = new Thickness(0, 7, 0, 0)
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
        _selectedPath = entry.Path;
        RenderEntries();
        if (clickCount < 2) return;
        if (entry.IsDir) await NavigateToAsync(entry.Path, recordHistory: true);
        else await DownloadAndOpenAsync(entry);
    }

    private void RenderInspector()
    {
        InspectorContent.Children.Clear();
        var selected = _entries.FirstOrDefault(e => string.Equals(e.Path, _selectedPath, StringComparison.Ordinal));
        TxtSelectionSummary.Text = selected is null
            ? ""
            : selected.IsDir
                ? $"已选文件夹 · {selected.Name}"
                : $"已选 {selected.Name} · {DisplayFormatters.FormatBytes(selected.Size)}";

        if (!_inspectorOpen) return;

        if (selected is null)
        {
            InspectorContent.Children.Add(new TextBlock
            {
                Text = "单击任意文件或文件夹查看详情",
                FontSize = 12,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 0)
            });
            return;
        }

        var spec = FileIconFactory.Resolve(selected);
        var largeIcon = FileIconFactory.CreateLargeTileIcon(selected, 54);
        if (largeIcon is FrameworkElement fe)
        {
            fe.HorizontalAlignment = HorizontalAlignment.Center;
            fe.Margin = new Thickness(0, 8, 0, 10);
        }
        InspectorContent.Children.Add(largeIcon);

        InspectorContent.Children.Add(new TextBlock
        {
            Text = selected.Name,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        InspectorContent.Children.Add(new TextBlock
        {
            Text = spec.KindLabel,
            FontSize = 11,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 14)
        });

        InspectorContent.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderSubtleBrush"), Margin = new Thickness(0, 0, 0, 12) });
        AddInspectorRow("路径", selected.Path, mono: true);
        AddInspectorRow("大小", selected.IsDir ? "目录" : DisplayFormatters.FormatBytes(selected.Size), mono: true);
        AddInspectorRow("权限", string.IsNullOrWhiteSpace(selected.Permissions) ? (selected.IsDir ? "drwxr-xr-x" : "-rw-r--r--") : selected.Permissions!, mono: true);
        if (!string.IsNullOrWhiteSpace(selected.ModifiedAt))
            AddInspectorRow("修改", FormatShortModified(selected.ModifiedAt), mono: true);

        InspectorContent.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderSubtleBrush"), Margin = new Thickness(0, 12, 0, 12) });

        if (!selected.IsDir)
            AddInspectorAction("打开并自动回传", primary: true, () => _ = DownloadAndOpenAsync(selected));
        else
            AddInspectorAction("进入目录", primary: true, () => _ = NavigateToAsync(selected.Path));

        AddInspectorAction("复制远端路径", primary: false, () => { Clipboard.SetText(selected.Path); ToastRequested?.Invoke($"已复制路径 {selected.Path}"); });
        if (_allHosts.Count > 1)
            AddInspectorAction("跨主机流式传输…", primary: false, () => _ = CrossHostTransferAsync(selected));
        AddInspectorAction("在此打开终端", primary: false, () => OpenTerminalHereRequested?.Invoke(selected.IsDir ? selected.Path : _currentPath));
        AddInspectorAction("重命名…", primary: false, () => _ = RenameEntryAsync(selected));
        AddInspectorAction("删除", primary: false, () => _ = DeleteEntryAsync(selected), danger: true);
    }

    private void AddInspectorRow(string label, string value, bool mono)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 10.5, Foreground = (Brush)FindResource("TextMutedBrush") });
        sp.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 11.5,
            FontFamily = (FontFamily)FindResource(mono ? "MonoFont" : "UiFont"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        });
        InspectorContent.Children.Add(sp);
    }

    private void AddInspectorAction(string label, bool primary, Action click, bool danger = false)
    {
        var btn = new Button
        {
            Content = label,
            Style = (Style)FindResource(primary ? "PrimaryButton" : danger ? "DangerButton" : "SecondaryButton"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(10, 6, 10, 6)
        };
        btn.Click += (_, _) => click();
        InspectorContent.Children.Add(btn);
    }

    private ContextMenu BuildEntryContextMenu(RemoteFileEntry entry)
    {
        var ctx = new ContextMenu();
        Brush iconBrush = (Brush)FindResource("TextSecondaryBrush");
        Brush dangerBrush = (Brush)FindResource("DangerBrush");

        if (entry.IsDir)
            ctx.Items.Add(HostContextMenuFactory.MakeItem("进入目录", "Folder", iconBrush, () => _ = NavigateToAsync(entry.Path)));
        else
            ctx.Items.Add(HostContextMenuFactory.MakeItem("打开并自动回传", "FileText", iconBrush, () => _ = DownloadAndOpenAsync(entry)));

        ctx.Items.Add(HostContextMenuFactory.MakeItem("复制远端路径", "Copy", iconBrush, () => { Clipboard.SetText(entry.Path); ToastRequested?.Invoke($"已复制路径 {entry.Path}"); }));
        ctx.Items.Add(HostContextMenuFactory.MakeItem("重命名…", "Pencil", iconBrush, () => _ = RenameEntryAsync(entry), "F2"));
        ctx.Items.Add(HostContextMenuFactory.MakeItem("修改权限 (chmod)…", "Lock", iconBrush, () => _ = ChmodEntryAsync(entry)));
        ctx.Items.Add(HostContextMenuFactory.MakeItem("压缩 (.tar.gz)", "Archive", iconBrush, () => _ = CompressEntryAsync(entry)));
        if (!entry.IsDir && (entry.Name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            ctx.Items.Add(HostContextMenuFactory.MakeItem("解压到当前目录", "Download", iconBrush, () => _ = ExtractEntryAsync(entry)));
        if (_allHosts.Count > 1)
            ctx.Items.Add(HostContextMenuFactory.MakeItem("跨主机流式传输…", "Network", iconBrush, () => _ = CrossHostTransferAsync(entry)));
        ctx.Items.Add(HostContextMenuFactory.MakeItem("在此打开终端", "Terminal", iconBrush, () => OpenTerminalHereRequested?.Invoke(entry.IsDir ? entry.Path : _currentPath)));
        ctx.Items.Add(new Separator());
        var delItem = HostContextMenuFactory.MakeItem("删除", "Close", dangerBrush, () => _ = DeleteEntryAsync(entry), "Del");
        delItem.Foreground = dangerBrush;
        ctx.Items.Add(delItem);
        return ctx;
    }

    private void AttachEntryDragAndDrop(Border target, RemoteFileEntry entry, bool selected, Brush baseBg)
    {
        target.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is null || !ReferenceEquals(_dragCandidate, entry))
                return;
            var pos = e.GetPosition(target);
            if (Math.Abs(pos.X - _dragStartPoint.X) < 6 && Math.Abs(pos.Y - _dragStartPoint.Y) < 6)
                return;

            _dragCandidate = null;
            var data = new DataObject();
            data.SetData(RemoteEntryDragFormat, entry.Path);
            DragDrop.DoDragDrop(target, data, DragDropEffects.Move);
        };

        if (!entry.IsDir)
            return;

        target.AllowDrop = true;
        target.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(RemoteEntryDragFormat) || e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                DropOverlayBorder.Visibility = Visibility.Collapsed;
                target.Background = (Brush)FindResource("AccentSoftBrush");
                e.Effects = e.Data.GetDataPresent(RemoteEntryDragFormat) ? DragDropEffects.Move : DragDropEffects.Copy;
                e.Handled = true;
            }
        };
        target.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(RemoteEntryDragFormat) || e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                DropOverlayBorder.Visibility = Visibility.Collapsed;
                e.Effects = e.Data.GetDataPresent(RemoteEntryDragFormat) ? DragDropEffects.Move : DragDropEffects.Copy;
                e.Handled = true;
            }
        };
        target.DragLeave += (_, _) => target.Background = selected ? (Brush)FindResource("NavActiveBrush") : baseBg;
        target.Drop += async (_, e) =>
        {
            target.Background = selected ? (Brush)FindResource("NavActiveBrush") : baseBg;
            DropOverlayBorder.Visibility = Visibility.Collapsed;
            if (e.Data.GetDataPresent(RemoteEntryDragFormat) && e.Data.GetData(RemoteEntryDragFormat) is string srcPath)
            {
                e.Handled = true;
                await MoveRemoteEntryAsync(srcPath, entry.Path);
            }
            else if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                e.Handled = true;
                await UploadPathsAsync(files, entry.Path);
            }
        };
    }

    private async Task MoveRemoteEntryAsync(string srcPath, string targetDir)
    {
        if (_client is null || _host is null) return;
        string trimmedSrc = srcPath.TrimEnd('/');
        string trimmedDir = targetDir.TrimEnd('/');
        if (string.Equals(trimmedSrc, trimmedDir, StringComparison.Ordinal) || trimmedDir.StartsWith(trimmedSrc + "/", StringComparison.Ordinal))
            return;

        string name = trimmedSrc.Contains('/') ? trimmedSrc[(trimmedSrc.LastIndexOf('/') + 1)..] : trimmedSrc;
        string newPath = $"{trimmedDir}/{name}";
        if (string.Equals(newPath, trimmedSrc, StringComparison.Ordinal)) return;

        try
        {
            await _client.CallRawAsync("sftp.rename", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["old_path"] = srcPath,
                ["new_path"] = newPath
            });
            ToastRequested?.Invoke($"已移动 {name} → {targetDir}");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"移动失败: {ex.Message}");
        }
    }

    public async Task UploadExternalFilesAsync(HostItem host, string[] files)
    {
        SetHost(host, _allHosts);
        await UploadPathsAsync(files);
    }

    private void RenderTransfers()
    {
        TransfersPanel.Children.Clear();
        int running = _jobs.Count(j => j.Status == "running");
        int paused = _jobs.Count(j => j.Status == "paused");
        double totalBps = _jobs.Where(j => j.Status == "running").Sum(j => j.SpeedBps ?? 0);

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
            double pct = j.TotalBytes > 0 ? (j.BytesTransferred * 100.0 / j.TotalBytes) : 0;
            var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
            var top = new DockPanel();
            var ctl = new StackPanel { Orientation = Orientation.Horizontal };
            if (j.Status == "running") AddMiniBtn(ctl, "暂停", async () => { await _client!.CallRawAsync("transfer.pause", new Dictionary<string, object?> { ["id"] = j.Id }); await RefreshTransfersAsync(); });
            else if (j.Status == "paused") AddMiniBtn(ctl, "续传", async () => { await _client!.CallRawAsync("transfer.resume", new Dictionary<string, object?> { ["id"] = j.Id }); await RefreshTransfersAsync(); });
            if (j.Status is "running" or "paused" or "queued") AddMiniBtn(ctl, "取消", async () => { await _client!.CallRawAsync("transfer.cancel", new Dictionary<string, object?> { ["id"] = j.Id }); await RefreshTransfersAsync(); }, danger: true);
            DockPanel.SetDock(ctl, Dock.Right);
            top.Children.Add(ctl);

            var stat = new TextBlock
            {
                Text = $"{j.Status} · {DisplayFormatters.FormatSpeed(j.SpeedBps)}",
                FontSize = 10.5,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            DockPanel.SetDock(stat, Dock.Right);
            top.Children.Add(stat);

            top.Children.Add(new TextBlock { Text = $"{j.Label} ({pct:F0}%)", FontSize = 11.5, Foreground = (Brush)FindResource("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(top);
            sp.Children.Add(new ProgressBar { Style = (Style)FindResource("ModernProgressBar"), Maximum = 100, Value = Math.Clamp(pct, 0, 100), Margin = new Thickness(0, 3, 0, 0) });
            TransfersPanel.Children.Add(sp);
        }
    }

    private void AddMiniBtn(Panel panel, string label, Func<Task> action, bool danger = false)
    {
        var btn = new Button
        {
            Content = label,
            Style = (Style)FindResource(danger ? "DangerButton" : "SecondaryButton"),
            Padding = new Thickness(7, 2, 7, 2),
            FontSize = 10.5,
            Margin = new Thickness(4, 0, 0, 0)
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
        InspectorCol.Width = _inspectorOpen ? new GridLength(252) : new GridLength(0);
    }

    private static string FormatShortModified(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "—";
        if (DateTime.TryParse(raw, out var dt)) return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return raw.Length > 16 ? raw[..16] : raw;
    }

    private async Task DownloadAndOpenAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        try
        {
            string editDir = Path.Combine(Path.GetTempPath(), "portico-edits", _host.Id[..Math.Min(8, _host.Id.Length)]);
            Directory.CreateDirectory(editDir);
            string localPath = Path.Combine(editDir, entry.Name);
            await _client.CallRawAsync("transfer.download", new Dictionary<string, object?> { ["host"] = _host.Id, ["remote_path"] = entry.Path, ["local_dir"] = editDir });
            _watcher?.Track(_host.Id, _currentPath, localPath);
            if (File.Exists(localPath)) Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
            ToastRequested?.Invoke($"已打开 {entry.Name}（保存将自动同步回传）");
            await RefreshTransfersAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"下载打开失败: {ex.Message}"); }
    }

    private async Task RenameEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        var dlg = new TextPromptDialog("重命名", "新名称:", entry.Name);
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value) || dlg.Value.Trim() == entry.Name) return;
        string newPath = _currentPath.TrimEnd('/') + "/" + dlg.Value.Trim();
        try
        {
            await _client.CallRawAsync("sftp.rename", new Dictionary<string, object?> { ["host"] = _host.Id, ["old_path"] = entry.Path, ["new_path"] = newPath });
            ToastRequested?.Invoke($"已重命名为 {dlg.Value.Trim()}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"重命名失败: {ex.Message}"); }
    }

    private async Task ChmodEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        var dlg = new TextPromptDialog("修改权限 (chmod)", "八进制权限（例如 755 或 644）:", "644");
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value)) return;
        try
        {
            uint mode = Convert.ToUInt32(dlg.Value.Trim(), 8);
            await _client.CallRawAsync("sftp.chmod", new Dictionary<string, object?> { ["host"] = _host.Id, ["path"] = entry.Path, ["mode"] = mode });
            ToastRequested?.Invoke($"已将 {entry.Name} 权限设为 0{dlg.Value.Trim()}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"修改权限失败: {ex.Message}"); }
    }

    private async Task CompressEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        try
        {
            await _client.CallRawAsync("sftp.compress", new Dictionary<string, object?> { ["host"] = _host.Id, ["paths"] = new[] { entry.Path }, ["format"] = "tar_gz" }, TimeSpan.FromSeconds(60));
            ToastRequested?.Invoke($"已打包 {entry.Name}.tar.gz");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"压缩失败: {ex.Message}"); }
    }

    private async Task ExtractEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        try
        {
            await _client.CallRawAsync("sftp.extract", new Dictionary<string, object?> { ["host"] = _host.Id, ["archive_path"] = entry.Path, ["dest_dir"] = _currentPath }, TimeSpan.FromSeconds(60));
            ToastRequested?.Invoke($"已解压 {entry.Name}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"解压失败: {ex.Message}"); }
    }

    private async Task CrossHostTransferAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        var dlg = new CrossHostTransferDialog(_host, entry.Path, _allHosts);
        if (dlg.ShowDialog() != true || dlg.SelectedTarget is null) return;
        try
        {
            await _client.CallRawAsync("transfer.cross_host", new Dictionary<string, object?> { ["source_host"] = _host.Id, ["source_path"] = entry.Path, ["target_host"] = dlg.SelectedTarget.Id, ["target_dir"] = dlg.TargetDir, ["direct_preferred"] = dlg.DirectPreferred });
            _transferDrawerOpen = true;
            ToastRequested?.Invoke($"已发起跨机传输 {entry.Name} → {dlg.SelectedTarget.Name}");
            await RefreshTransfersAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"跨机传输失败: {ex.Message}"); }
    }

    private async Task DeleteEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        if (!ConfirmDialog.ShowConfirm(Window.GetWindow(this), "确认删除",
                $"确定删除远端「{entry.Name}」？\n删除后无法恢复。",
                confirmLabel: "确认删除", isDestructive: true))
            return;
        try
        {
            await _client.CallRawAsync("sftp.delete", new Dictionary<string, object?> { ["host"] = _host.Id, ["paths"] = new[] { entry.Path }, ["recursive"] = entry.IsDir });
            if (_selectedPath == entry.Path) _selectedPath = null;
            ToastRequested?.Invoke($"已删除 {entry.Name}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"删除失败: {ex.Message}"); }
    }

    private async Task UploadPathsAsync(string[] files, string? targetDir = null)
    {
        if (_client is null || _host is null || files.Length == 0) return;
        string dest = string.IsNullOrWhiteSpace(targetDir) ? _currentPath : targetDir;
        foreach (string file in files)
        {
            try { await _client.CallRawAsync("transfer.upload", new Dictionary<string, object?> { ["host"] = _host.Id, ["local_path"] = file, ["remote_dir"] = dest }); }
            catch (Exception ex) { ToastRequested?.Invoke($"上传失败: {ex.Message}"); }
        }
        _transferDrawerOpen = true;
        ToastRequested?.Invoke($"已提交 {files.Length} 个上传任务 → {dest}");
        await RefreshAsync();
    }

    private async Task SearchRemoteAsync()
    {
        if (_client is null || _host is null) return;
        string q = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(q)) { await RefreshAsync(); return; }
        try
        {
            JsonNode? res = await _client.CallRawAsync("sftp.search", new Dictionary<string, object?> { ["host"] = _host.Id, ["root"] = _currentPath, ["query"] = q, ["max_results"] = 80 }, TimeSpan.FromSeconds(30));
            var matches = res?["matches"] ?? res?["entries"];
            if (matches is not null)
            {
                _entries = matches.Deserialize<List<RemoteFileEntry>>(PorticoJson.Options) ?? new();
                RenderEntries();
                ToastRequested?.Invoke($"递归找到 {_entries.Count} 条匹配项");
            }
        }
        catch (Exception ex) { ToastRequested?.Invoke($"递归搜索失败: {ex.Message}"); }
    }

    private void BeginPathEdit()
    {
        BreadcrumbDisplay.Visibility = Visibility.Collapsed;
        PathEditorPanel.Visibility = Visibility.Visible;
        PathBox.Text = _currentPath;
        PathBox.Focus();
        PathBox.SelectAll();
    }

    private void EndPathEdit()
    {
        PathEditorPanel.Visibility = Visibility.Collapsed;
        BreadcrumbDisplay.Visibility = Visibility.Visible;
    }

    private async void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (_backStack.Count == 0) return;
        _forwardStack.Push(_currentPath);
        await NavigateToAsync(_backStack.Pop(), recordHistory: false);
    }

    private async void OnForwardClick(object sender, RoutedEventArgs e)
    {
        if (_forwardStack.Count == 0) return;
        _backStack.Push(_currentPath);
        await NavigateToAsync(_forwardStack.Pop(), recordHistory: false);
    }

    private async void OnUpClick(object sender, RoutedEventArgs e)
    {
        if (_currentPath is "/" or "." or "") return;
        string trimmed = _currentPath.TrimEnd('/');
        int idx = trimmed.LastIndexOf('/');
        await NavigateToAsync(idx <= 0 ? "/" : trimmed[..idx], recordHistory: true);
    }

    private void OnNavMenuClick(object sender, RoutedEventArgs e)
    {
        if (BtnNavMenu.ContextMenu is not null)
        {
            BtnNavMenu.ContextMenu.PlacementTarget = BtnNavMenu;
            BtnNavMenu.ContextMenu.IsOpen = true;
        }
    }

    private void OnCreateMenuClick(object sender, RoutedEventArgs e)
    {
        if (BtnCreateMenu.ContextMenu is not null)
        {
            BtnCreateMenu.ContextMenu.PlacementTarget = BtnCreateMenu;
            BtnCreateMenu.ContextMenu.IsOpen = true;
        }
    }

    private void OnBreadcrumbAreaClick(object sender, MouseButtonEventArgs e) => BeginPathEdit();
    private void OnCancelPathEditClick(object sender, RoutedEventArgs e) => EndPathEdit();
    private void OnPathEditorLostFocus(object sender, KeyboardFocusChangedEventArgs e) => EndPathEdit();

    private async void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            string next = PathBox.Text.Trim();
            EndPathEdit();
            if (!string.IsNullOrEmpty(next)) await NavigateToAsync(next, recordHistory: true);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            EndPathEdit();
        }
    }

    private void OnViewListChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _gridMode = false;
        ListModeContainer.Visibility = Visibility.Visible;
        GridModeContainer.Visibility = Visibility.Collapsed;
        RenderEntries();
    }

    private void OnViewGridChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _gridMode = true;
        ListModeContainer.Visibility = Visibility.Collapsed;
        GridModeContainer.Visibility = Visibility.Visible;
        RenderEntries();
    }

    private void OnSortHeaderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string field)
        {
            if (_sortField == field) _sortAsc = !_sortAsc;
            else { _sortField = field; _sortAsc = true; }
            RenderEntries();
        }
    }

    private void OnRecursiveToggleClick(object sender, RoutedEventArgs e)
    {
        _recursiveSearch = !_recursiveSearch;
        BtnRecursiveToggle.Background = (Brush)FindResource(_recursiveSearch ? "PrimaryBtnBgBrush" : "SurfaceAltBgBrush");
        BtnRecursiveToggle.Foreground = (Brush)FindResource(_recursiveSearch ? "PrimaryButtonFgBrush" : "TextSecondaryBrush");
        SearchHint.Text = _recursiveSearch ? "递归查找文件…" : "筛选当前目录…";
        if (!_recursiveSearch) RenderEntries();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (!_recursiveSearch) RenderEntries();
    }

    private async void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _recursiveSearch)
        {
            e.Handled = true;
            await SearchRemoteAsync();
        }
    }

    private void OnToggleHiddenClick(object sender, RoutedEventArgs e)
    {
        _showHidden = !_showHidden;
        IconHiddenState.Kind = _showHidden ? "Eye" : "EyeOff";
        RenderEntries();
    }

    private void OnToggleInspectorClick(object sender, RoutedEventArgs e)
    {
        _inspectorOpen = !_inspectorOpen;
        UpdateInspectorLayout();
        RenderInspector();
    }

    private void OnToggleTransferDrawerClick(object sender, RoutedEventArgs e)
    {
        _transferDrawerOpen = !_transferDrawerOpen;
        RenderTransfers();
    }

    private void OnViewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.Key == Key.L) { BeginPathEdit(); e.Handled = true; }
            else if (e.Key == Key.I) { OnToggleInspectorClick(sender, e); e.Handled = true; }
            return;
        }
        if (e.Key == Key.F2 && !string.IsNullOrEmpty(_selectedPath))
        {
            var sel = _entries.FirstOrDefault(x => string.Equals(x.Path, _selectedPath, StringComparison.Ordinal));
            if (sel is not null) { _ = RenameEntryAsync(sel); e.Handled = true; }
        }
        else if (e.Key == Key.Delete && !string.IsNullOrEmpty(_selectedPath))
        {
            var sel = _entries.FirstOrDefault(x => string.Equals(x.Path, _selectedPath, StringComparison.Ordinal));
            if (sel is not null) { _ = DeleteEntryAsync(sel); e.Handled = true; }
        }
    }

    private void OnFilesDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            TxtDropOverlayTitle.Text = $"释放即可上传至 {_currentPath}";
            DropOverlayBorder.Visibility = Visibility.Visible;
        }
        else if (e.Data.GetDataPresent(RemoteEntryDragFormat))
        {
            e.Effects = DragDropEffects.Move;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnFilesDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            if (DropOverlayBorder.Visibility != Visibility.Visible)
            {
                TxtDropOverlayTitle.Text = $"释放即可上传至 {_currentPath}";
                DropOverlayBorder.Visibility = Visibility.Visible;
            }
        }
        else if (e.Data.GetDataPresent(RemoteEntryDragFormat))
        {
            e.Effects = DragDropEffects.Move;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnFilesDragLeave(object sender, DragEventArgs e)
    {
        DropOverlayBorder.Visibility = Visibility.Collapsed;
    }

    private async void OnFilesDrop(object sender, DragEventArgs e)
    {
        DropOverlayBorder.Visibility = Visibility.Collapsed;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            await UploadPathsAsync(files);
    }
    private async void OnUploadClick(object sender, RoutedEventArgs e) { var dlg = new OpenFileDialog { Title = "选择要上传的文件", Multiselect = true }; if (dlg.ShowDialog() == true) await UploadPathsAsync(dlg.FileNames); }
    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void OnTerminalHereClick(object sender, RoutedEventArgs e) => OpenTerminalHereRequested?.Invoke(_currentPath);
    private async void OnClearTransfersClick(object sender, RoutedEventArgs e) { if (_client is null) return; try { await _client.CallRawAsync("transfer.clear_finished"); await RefreshTransfersAsync(); } catch { } }

    private async void OnNewFileClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _host is null) return;
        var dlg = new TextPromptDialog("新建空文件", "文件名（例如 config.yaml）:");
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value)) return;
        try { await _client.CallRawAsync("sftp.create_file", new Dictionary<string, object?> { ["host"] = _host.Id, ["path"] = _currentPath.TrimEnd('/') + "/" + dlg.Value.Trim() }); await RefreshAsync(); }
        catch (Exception ex) { ToastRequested?.Invoke($"新建文件失败: {ex.Message}"); }
    }

    private async void OnNewFolderClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _host is null) return;
        var dlg = new TextPromptDialog("新建文件夹", "文件夹名称:");
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value)) return;
        try { await _client.CallRawAsync("sftp.mkdir", new Dictionary<string, object?> { ["host"] = _host.Id, ["path"] = _currentPath.TrimEnd('/') + "/" + dlg.Value.Trim() }); await RefreshAsync(); }
        catch (Exception ex) { ToastRequested?.Invoke($"新建文件夹失败: {ex.Message}"); }
    }

    private async void OnHelperClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _host is null) return;
        try
        {
            JsonNode? st = await _client.CallRawAsync("sftp.helper_status", new Dictionary<string, object?> { ["host"] = _host.Id });
            bool installed = st?["installed"]?.GetValue<bool>() == true;
            if (installed)
            {
                if (ConfirmDialog.ShowConfirm(Window.GetWindow(this), "SFTP Helper",
                        "当前主机已注入 Portico 轻量 SFTP Helper（~/.portico/bin/），是否移除？",
                        confirmLabel: "移除 Helper", isDestructive: true))
                {
                    await _client.CallRawAsync("sftp.remove_helper", new Dictionary<string, object?> { ["host"] = _host.Id });
                    ToastRequested?.Invoke("已移除远端 SFTP Helper");
                }
            }
            else if (ConfirmDialog.ShowConfirm(Window.GetWindow(this), "SFTP Helper",
                         "是否向 ~/.portico/bin/ 注入轻量静态 SFTP Helper（无需 root 权限）？",
                         confirmLabel: "注入 Helper"))
            {
                await _client.CallRawAsync("sftp.inject_helper", new Dictionary<string, object?> { ["host"] = _host.Id });
                ToastRequested?.Invoke("已注入轻量 SFTP Helper");
            }
        }
        catch (Exception ex) { ToastRequested?.Invoke($"SFTP Helper 错误: {ex.Message}"); }
    }
}
