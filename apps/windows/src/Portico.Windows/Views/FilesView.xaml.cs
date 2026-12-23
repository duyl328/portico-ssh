using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;
using ControlAppearance = Wpf.Ui.Controls.ControlAppearance;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using TextBox = System.Windows.Controls.TextBox;

namespace Portico.Windows.Views;

internal sealed record BreadcrumbSegment(string Label, string TargetPath, bool IsLast);

public partial class FilesView : UserControl
{
    private DaemonClient? _client;
    private LocalEditWatcher? _watcher;
    private ClientLogger? _logger;
    private HostItem? _host;
    private List<HostItem> _allHosts = new();
    private string _currentPath = ".";
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();
    private List<RemoteFileEntry> _entries = new();
    private List<TransferJob> _jobs = new();
    private List<BreadcrumbSegment> _breadcrumbSegments = new();
    private bool _breadcrumbReady;
    private bool _breadcrumbSyncQueued;

    private const string RemoteEntryDragFormat = "PorticoRemoteEntryPath";
    private Point _dragStartPoint;
    private RemoteFileEntry? _dragCandidate;
    private string? _selectedPath;
    private readonly HashSet<string> _selectedPaths = new(StringComparer.Ordinal);
    private string? _selectionAnchorPath;
    private readonly Dictionary<string, SftpDirSizeResultModel> _dirSizeCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteFileEntry> _statCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _openWithByExt = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _promptedHelperHosts = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _remoteClipboardPaths = new();
    private string? _remoteClipboardHostId;
    private bool _remoteClipboardIsMove;

    public string SftpMissingPolicy { get; set; } = "ask"; // ask | auto | fallback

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
        PathBreadcrumbBar.Loaded += OnBreadcrumbBarLoaded;
        PathBreadcrumbBar.Unloaded += OnBreadcrumbBarUnloaded;
        PathBreadcrumbBar.IsVisibleChanged += OnBreadcrumbBarIsVisibleChanged;
        UpdateNavButtons();
    }

    public void Attach(DaemonClient client, LocalEditWatcher watcher, ClientLogger? logger = null)
    {
        _client = client;
        _watcher = watcher;
        _logger = logger ?? client.Logger;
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
            _selectedPaths.Clear();
            _selectionAnchorPath = null;
            _entries.Clear();
            _dirSizeCache.Clear();
            _statCache.Clear();
            UpdatePasteMenuState();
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
        _selectedPaths.Clear();
        if (_selectedPath is not null) _selectedPaths.Add(_selectedPath);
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
            string? canonical = res?["canonical_path"]?.GetValue<string>();
            _currentPath = !string.IsNullOrWhiteSpace(canonical)
                ? canonical
                : (res?["path"]?.GetValue<string>() ?? _currentPath);
            var listNode = res?["entries"];
            _entries = listNode is not null
                ? listNode.Deserialize<List<RemoteFileEntry>>(PorticoJson.Options) ?? new()
                : new();
            string transportMode = res?["transport_mode"]?.GetValue<string>() ?? "";
            RenderBreadcrumbs();
            RenderEntries();
            UpdateNavButtons();
            await RefreshTransfersAsync();

            if (string.Equals(transportMode, "shell_fallback", StringComparison.OrdinalIgnoreCase)
                && !_promptedHelperHosts.Contains(_host.Id))
            {
                _promptedHelperHosts.Add(_host.Id);
                await HandleShellFallbackPolicyAsync(_host);
            }
        }
        catch (Exception ex)
        {
            _logger?.Exception("sftp", "list.failed", ex, host: _host.Name, context: $"path={_currentPath}");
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
        catch (Exception ex)
        {
            _logger?.Debug("sftp", "transfers.refresh_failed", ex.Message, host: _host?.Name);
        }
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
        _selectedPaths.Clear();
        _selectionAnchorPath = null;
        RenderBreadcrumbs();
        UpdateNavButtons();
        await RefreshAsync();
    }

    private void UpdateNavButtons()
    {
        BtnBack.IsEnabled = _backStack.Count > 0;
        BtnBack.Opacity = _backStack.Count > 0 ? 1.0 : 0.4;
        MenuForward.IsEnabled = _forwardStack.Count > 0;
    }

    private void UpdatePasteMenuState()
    {
        bool canPaste = _remoteClipboardPaths.Count > 0
                        && _host is not null
                        && string.Equals(_remoteClipboardHostId, _host.Id, StringComparison.Ordinal);
        string opLabel = _remoteClipboardIsMove ? "移动" : "复制";
        string countSuffix = _remoteClipboardPaths.Count > 1 ? $" {_remoteClipboardPaths.Count} 项" : "";
        string header = canPaste ? $"粘贴到此处（{opLabel}{countSuffix}）" : "粘贴到此处";
        if (MenuListPaste is not null) { MenuListPaste.IsEnabled = canPaste; MenuListPaste.Header = header; }
        if (MenuGridPaste is not null) { MenuGridPaste.IsEnabled = canPaste; MenuGridPaste.Header = header; }
    }

    private List<RemoteFileEntry> GetSelectedEntries(RemoteFileEntry? fallbackEntry = null)
    {
        var list = _entries.Where(e => _selectedPaths.Contains(e.Path)).ToList();
        if (list.Count == 0 && fallbackEntry is not null)
            list.Add(fallbackEntry);
        return list;
    }

    public void BeginPathEdit()
    {
        BreadcrumbBorder.Visibility = Visibility.Collapsed;
        PathEditorPanel.Visibility = Visibility.Visible;
        PathBox.Text = _currentPath;
        PathBox.Focus();
        PathBox.SelectAll();
    }

    public void EndPathEdit()
    {
        PathEditorPanel.Visibility = Visibility.Collapsed;
        BreadcrumbBorder.Visibility = Visibility.Visible;
    }

    private async void OnBreadcrumbItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is BreadcrumbSegment seg && !string.Equals(seg.TargetPath, _currentPath, StringComparison.Ordinal))
            await NavigateToAsync(seg.TargetPath, recordHistory: true);
    }

    private void OnBreadcrumbAreaClick(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideBreadcrumbInteractiveChild(e.OriginalSource as DependencyObject))
            return;
        e.Handled = true;
        BeginPathEdit();
    }

    private static bool IsInsideBreadcrumbInteractiveChild(DependencyObject? source)
    {
        DependencyObject? cur = source;
        while (cur is not null)
        {
            if (cur is BreadcrumbBarItem or ButtonBase)
                return true;
            cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void OnBeginPathEditClick(object sender, RoutedEventArgs e) => BeginPathEdit();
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
        if (sender is ButtonBase b && b.Tag is string field)
        {
            if (_sortField == field) _sortAsc = !_sortAsc;
            else { _sortField = field; _sortAsc = true; }
            RenderEntries();
        }
    }

    private void OnRecursiveToggleClick(object sender, RoutedEventArgs e)
    {
        _recursiveSearch = !_recursiveSearch;
        BtnRecursiveToggle.Appearance = _recursiveSearch ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        BtnRecursiveToggle.Content = _recursiveSearch ? "递归: 开" : "递归: 关";
        SearchBox.PlaceholderText = _recursiveSearch ? "递归查找文件…" : "筛选当前目录…";
        if (!_recursiveSearch) RenderEntries();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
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
        IconHiddenState.Symbol = _showHidden ? SymbolRegular.Eye20 : SymbolRegular.EyeOff20;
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
        if (Keyboard.FocusedElement is TextBox) return;

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.Key == Key.L) { BeginPathEdit(); e.Handled = true; }
            else if (e.Key == Key.I) { OnToggleInspectorClick(sender, e); e.Handled = true; }
            else if (e.Key == Key.A)
            {
                var visible = GetFilteredAndSorted();
                _selectedPaths.Clear();
                foreach (var item in visible) _selectedPaths.Add(item.Path);
                _selectedPath = visible.FirstOrDefault()?.Path;
                RenderEntries();
                e.Handled = true;
            }
            else if (e.Key == Key.C && _selectedPaths.Count > 0)
            {
                var sels = GetSelectedEntries();
                if (sels.Count > 0) { StageRemoteClipboard(sels, isMove: false); e.Handled = true; }
            }
            else if (e.Key == Key.X && _selectedPaths.Count > 0)
            {
                var sels = GetSelectedEntries();
                if (sels.Count > 0) { StageRemoteClipboard(sels, isMove: true); e.Handled = true; }
            }
            else if (e.Key == Key.V && _remoteClipboardPaths.Count > 0)
            {
                _ = PasteRemoteClipboardAsync();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.F2 && !string.IsNullOrEmpty(_selectedPath))
        {
            var sel = _entries.FirstOrDefault(x => string.Equals(x.Path, _selectedPath, StringComparison.Ordinal));
            if (sel is not null) { _ = RenameEntryAsync(sel); e.Handled = true; }
        }
        else if (e.Key == Key.Delete && _selectedPaths.Count > 0)
        {
            var sels = GetSelectedEntries();
            if (sels.Count > 0) { _ = DeleteEntriesAsync(sels); e.Handled = true; }
        }
    }

    private async void OnUploadClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "选择要上传的文件", Multiselect = true };
        if (dlg.ShowDialog() == true) await UploadPathsAsync(dlg.FileNames);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void OnTerminalHereClick(object sender, RoutedEventArgs e) => OpenTerminalHereRequested?.Invoke(_currentPath);
    private async void OnPasteClipboardClick(object sender, RoutedEventArgs e) => await PasteRemoteClipboardAsync();

    private async void OnClearTransfersClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        try { await _client.CallRawAsync("transfer.clear_finished"); await RefreshTransfersAsync(); }
        catch (Exception ex) { _logger?.Warn("sftp", "transfers.clear_failed", ex.Message, host: _host?.Name); }
    }
}
