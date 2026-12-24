using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace Portico.Windows.Views;

public partial class FilesView
{
    internal IFluentDialogService? DialogServiceOverride { get; set; }

    internal Task ChmodEntryForTestingAsync(RemoteFileEntry entry) => ChmodEntryAsync(entry);
    internal Task DeleteEntriesForTestingAsync(IReadOnlyList<RemoteFileEntry> entries) => DeleteEntriesAsync(entries);
    internal Task CreateSymlinkForTestingAsync(string? defaultTarget) => CreateSymlinkForTargetAsync(defaultTarget);
    internal Task RenameEntryForTestingAsync(RemoteFileEntry entry) => RenameEntryAsync(entry);
    internal Task NewFileForTestingAsync() => NewFileAsync();

    private IFluentDialogService? ResolveDialogService()
    {
        var service = DialogServiceOverride
            ?? (Window.GetWindow(this) as MainWindow)?.DialogService
            ?? (Application.Current?.MainWindow as MainWindow)?.DialogService;
        if (service is null)
            ToastRequested?.Invoke("无法定位主窗口对话框宿主，请稍后重试");
        return service;
    }
    private ContextMenu BuildEntryContextMenu(RemoteFileEntry entry)
    {
        var ctx = new ContextMenu();
        var batch = _selectedPaths.Contains(entry.Path) && _selectedPaths.Count > 1
            ? GetSelectedEntries(entry)
            : new List<RemoteFileEntry> { entry };
        bool isMulti = batch.Count > 1;
        string batchSuffix = isMulti ? $" ({batch.Count} 项)" : "";

        if (!isMulti && entry.IsDir)
            ctx.Items.Add(MakeMenuItem("进入目录", SymbolRegular.Folder20, "TextFillColorSecondaryBrush", () => _ = NavigateToAsync(entry.Path)));
        else if (!isMulti)
        {
            ctx.Items.Add(MakeMenuItem("打开并自动回传", SymbolRegular.Document20, "TextFillColorSecondaryBrush", () => _ = DownloadAndOpenAsync(entry)));
            ctx.Items.Add(MakeMenuItem("使用指定软件打开并回传…", SymbolRegular.Open20, "TextFillColorSecondaryBrush", () => _ = DownloadAndOpenWithAsync(entry)));
        }

        ctx.Items.Add(MakeMenuItem(
            isMulti ? $"下载到本地文件夹{batchSuffix}…" : "下载到本地 / 另存为…",
            SymbolRegular.ArrowDownload20, "TextFillColorSecondaryBrush", () => _ = DownloadToLocalAsync(batch)));

        if (!isMulti)
        {
            ctx.Items.Add(MakeMenuItem("详细属性 (stat)", SymbolRegular.Info20, "TextFillColorSecondaryBrush", () => _ = StatEntryAsync(entry)));
            if (entry.IsDir)
                ctx.Items.Add(MakeMenuItem("计算目录大小", SymbolRegular.DataBarVertical20, "TextFillColorSecondaryBrush", () => _ = ComputeDirSizeAsync(entry)));
            if (entry.IsSymlink)
                ctx.Items.Add(MakeMenuItem("解析符号链接目标", SymbolRegular.Link20, "TextFillColorSecondaryBrush", () => _ = ReadSymlinkAsync(entry)));
        }

        ctx.Items.Add(new Separator());
        ctx.Items.Add(MakeMenuItem($"复制（同机粘贴）{batchSuffix}", SymbolRegular.Copy16, "TextFillColorSecondaryBrush", () => StageRemoteClipboard(batch, isMove: false), "Ctrl+C"));
        ctx.Items.Add(MakeMenuItem($"剪切（同机移动）{batchSuffix}", SymbolRegular.Cut20, "TextFillColorSecondaryBrush", () => StageRemoteClipboard(batch, isMove: true), "Ctrl+X"));
        if (_remoteClipboardPaths.Count > 0 && _host is not null && string.Equals(_remoteClipboardHostId, _host.Id, StringComparison.Ordinal))
        {
            string destDir = entry.IsDir ? entry.Path : _currentPath;
            ctx.Items.Add(MakeMenuItem(
                entry.IsDir ? $"粘贴到「{entry.Name}」" : "粘贴到当前目录",
                SymbolRegular.ClipboardPaste20, "TextFillColorSecondaryBrush", () => _ = PasteRemoteClipboardAsync(destDir), "Ctrl+V"));
        }
        if (!isMulti)
        {
            ctx.Items.Add(MakeMenuItem("复制远端路径", SymbolRegular.Link20, "TextFillColorSecondaryBrush", () => { Clipboard.SetText(entry.Path); ToastRequested?.Invoke($"已复制路径 {entry.Path}"); }));
            ctx.Items.Add(MakeMenuItem("复制 scp 下载命令", SymbolRegular.WindowConsole20, "TextFillColorSecondaryBrush", () => CopyScpCommand(entry)));
            ctx.Items.Add(MakeMenuItem("重命名…", SymbolRegular.Edit20, "TextFillColorSecondaryBrush", () => _ = RenameEntryAsync(entry), "F2"));
            ctx.Items.Add(MakeMenuItem("修改权限 (chmod)…", SymbolRegular.LockClosed20, "TextFillColorSecondaryBrush", () => _ = ChmodEntryAsync(entry)));
            ctx.Items.Add(MakeMenuItem("为此项创建符号链接…", SymbolRegular.Link20, "TextFillColorSecondaryBrush", () => _ = CreateSymlinkForTargetAsync(entry.Path)));
        }
        ctx.Items.Add(MakeMenuItem($"打包为 .tar.gz{batchSuffix}", SymbolRegular.Archive20, "TextFillColorSecondaryBrush", () => _ = CompressEntriesAsync(batch, "tar_gz")));
        ctx.Items.Add(MakeMenuItem($"打包为 .zip{batchSuffix}", SymbolRegular.Archive20, "TextFillColorSecondaryBrush", () => _ = CompressEntriesAsync(batch, "zip")));
        if (!isMulti && !entry.IsDir && (entry.Name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            ctx.Items.Add(MakeMenuItem("解压到当前目录", SymbolRegular.ArrowDownload20, "TextFillColorSecondaryBrush", () => _ = ExtractEntryAsync(entry)));
        if (!isMulti && _allHosts.Count > 1)
            ctx.Items.Add(MakeMenuItem("跨主机流式传输…", SymbolRegular.Globe20, "TextFillColorSecondaryBrush", () => _ = CrossHostTransferAsync(entry)));
        ctx.Items.Add(MakeMenuItem("在此打开终端", SymbolRegular.WindowConsole20, "TextFillColorSecondaryBrush", () => OpenTerminalHereRequested?.Invoke(entry.IsDir ? entry.Path : _currentPath)));
        ctx.Items.Add(new Separator());
        ctx.Items.Add(MakeMenuItem($"删除{batchSuffix}", SymbolRegular.Delete20, "StatusDangerBrush", () => _ = DeleteEntriesAsync(batch), "Del", textBrushKey: "StatusDangerBrush"));
        return ctx;
    }

    private static MenuItem MakeMenuItem(
        string header,
        SymbolRegular symbol,
        string iconBrushKey,
        Action onClick,
        string? shortcut = null,
        string? textBrushKey = null)
    {
        var icon = new SymbolIcon(symbol) { FontSize = 14 };
        icon.SetResourceReference(SymbolIcon.ForegroundProperty, iconBrushKey);
        var mi = new MenuItem { Header = header, Icon = icon };
        if (textBrushKey is not null)
            mi.SetResourceReference(MenuItem.ForegroundProperty, textBrushKey);
        if (!string.IsNullOrWhiteSpace(shortcut))
            mi.InputGestureText = shortcut;
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private void CopyScpCommand(RemoteFileEntry entry)
    {
        if (_host is null) return;
        var ep = _host.Endpoints.FirstOrDefault(e => e.Locked) ?? _host.Endpoints.OrderBy(e => e.Priority).FirstOrDefault();
        if (ep is null) return;
        string portFlag = ep.Port != 22 ? $"-P {ep.Port} " : "";
        string recFlag = entry.IsDir ? "-r " : "";
        string escapedPath = "'" + entry.Path.Replace("'", "'\\''") + "'";
        string cmd = $"scp {recFlag}{portFlag}{_host.Username}@{ep.Address}:{escapedPath} .";
        Clipboard.SetText(cmd);
        ToastRequested?.Invoke($"已复制：{cmd}");
    }

    private void StageRemoteClipboard(IReadOnlyList<RemoteFileEntry> entries, bool isMove)
    {
        if (_host is null || entries.Count == 0) return;
        _remoteClipboardPaths = entries.Select(e => e.Path).ToList();
        _remoteClipboardHostId = _host.Id;
        _remoteClipboardIsMove = isMove;
        UpdatePasteMenuState();
        string desc = entries.Count == 1 ? $"「{entries[0].Name}」" : $"{entries.Count} 个项目";
        ToastRequested?.Invoke(isMove ? $"已剪切 {desc}，在目标目录按 Ctrl+V 移动" : $"已复制 {desc}，在目标目录按 Ctrl+V 粘贴");
    }

    private async Task PasteRemoteClipboardAsync(string? targetDir = null)
    {
        if (_client is null || _host is null || _remoteClipboardPaths.Count == 0) return;
        if (!string.Equals(_remoteClipboardHostId, _host.Id, StringComparison.Ordinal))
        {
            ToastRequested?.Invoke("剪贴板项目属于另一台主机，请使用「跨主机流式传输」");
            return;
        }
        string dest = string.IsNullOrWhiteSpace(targetDir) ? _currentPath : targetDir;
        string op = _remoteClipboardIsMove ? "move" : "copy";
        try
        {
            await _client.CallRawAsync("transfer.same_host", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["sources"] = _remoteClipboardPaths.ToArray(),
                ["target_dir"] = dest,
                ["operation"] = op
            }, TimeSpan.FromSeconds(60));
            ToastRequested?.Invoke(_remoteClipboardIsMove ? $"已移动 {_remoteClipboardPaths.Count} 项至 {dest}" : $"已复制 {_remoteClipboardPaths.Count} 项至 {dest}");
            if (_remoteClipboardIsMove)
            {
                _remoteClipboardPaths.Clear();
                _remoteClipboardHostId = null;
                UpdatePasteMenuState();
            }
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _logger?.Exception("sftp", $"same_host.{op}.failed", ex, host: _host.Name, context: $"dest={dest} count={_remoteClipboardPaths.Count}");
            ToastRequested?.Invoke($"同机{(op == "move" ? "移动" : "复制")}失败: {ex.Message}");
        }
    }

    private async Task StatEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        try
        {
            JsonNode? res = await _client.CallRawAsync("sftp.stat", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["path"] = entry.Path
            });
            var detailed = res?["entry"]?.Deserialize<RemoteFileEntry>(PorticoJson.Options);
            if (detailed is not null)
            {
                _statCache[entry.Path] = detailed;
                _selectedPath = entry.Path;
                _inspectorOpen = true;
                UpdateInspectorLayout();
                RenderInspector();
                ToastRequested?.Invoke($"已刷新「{detailed.Name}」详细属性");
            }
        }
        catch (Exception ex) { ToastRequested?.Invoke($"读取属性失败: {ex.Message}"); }
    }

    private async Task ComputeDirSizeAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        try
        {
            ToastRequested?.Invoke($"正在统计目录「{entry.Name}」大小…");
            var res = await _client.CallAsync<SftpDirSizeResultModel>("sftp.dir_size", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["path"] = entry.Path
            }, TimeSpan.FromSeconds(60));
            _dirSizeCache[entry.Path] = res;
            RenderEntries();
            string extra = res.FileCount is not null ? $"（{res.FileCount} 个文件）" : "";
            ToastRequested?.Invoke($"目录「{entry.Name}」总计 {DisplayFormatters.FormatBytes(res.TotalBytes)}{extra}");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"计算目录大小失败: {ex.Message}"); }
    }

    private async Task ReadSymlinkAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        try
        {
            JsonNode? res = await _client.CallRawAsync("sftp.readlink", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["path"] = entry.Path
            });
            string target = res?["target"]?.GetValue<string>() ?? "";
            string resolved = res?["resolved"]?.GetValue<string>() ?? target;
            entry.SymlinkTarget = target;
            RenderEntries();
            var dialogService = ResolveDialogService();
            if (dialogService is not null)
            {
                await ConfirmDialog.ShowInfoAsync(
                    dialogService,
                    $"符号链接 · {entry.Name}",
                    $"链接目标：{target}\n解析路径：{resolved}");
            }
        }
        catch (Exception ex) { ToastRequested?.Invoke($"解析符号链接失败: {ex.Message}"); }
    }

    private async Task CreateSymlinkForTargetAsync(string? defaultTarget)
    {
        if (_client is null || _host is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        string? targetPath = await TextPromptDialog.ShowAsync(
            dialogService,
            "新建符号链接",
            "目标路径 (target):",
            defaultTarget ?? _currentPath);
        if (string.IsNullOrWhiteSpace(targetPath)) return;

        string trimmedTarget = targetPath.Trim();
        string suggestedLink = _currentPath.TrimEnd('/') + "/link-" + System.IO.Path.GetFileName(trimmedTarget.TrimEnd('/'));
        string? linkPath = await TextPromptDialog.ShowAsync(
            dialogService,
            "符号链接路径",
            "新链接路径 (link path):",
            suggestedLink);
        if (string.IsNullOrWhiteSpace(linkPath)) return;

        string trimmedLink = linkPath.Trim();
        try
        {
            await _client.CallRawAsync("sftp.symlink", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["target_path"] = trimmedTarget,
                ["link_path"] = trimmedLink
            });
            ToastRequested?.Invoke($"已创建符号链接 {trimmedLink}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"创建符号链接失败: {ex.Message}"); }
    }

    private async Task RenameEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        string? newName = await TextPromptDialog.ShowAsync(dialogService, "重命名", "新名称:", entry.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == entry.Name) return;
        string trimmedName = newName.Trim();
        string newPath = _currentPath.TrimEnd('/') + "/" + trimmedName;
        try
        {
            await _client.CallRawAsync("sftp.rename", new Dictionary<string, object?> { ["host"] = _host.Id, ["old_path"] = entry.Path, ["new_path"] = newPath });
            ToastRequested?.Invoke($"已重命名为 {trimmedName}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"重命名失败: {ex.Message}"); }
    }

    private async Task ChmodEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        var chmodResult = await ChmodDialog.ShowAsync(dialogService, entry.Path, entry.Mode, entry.Permissions);
        if (chmodResult is null) return;
        string modeStr = chmodResult.ModeOctal;
        try
        {
            await _client.CallRawAsync("sftp.chmod", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["path"] = entry.Path,
                ["mode"] = modeStr
            });
            ToastRequested?.Invoke($"已将 {entry.Name} 权限设为 0{modeStr}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"修改权限失败: {ex.Message}"); }
    }

    private async Task CompressEntriesAsync(IReadOnlyList<RemoteFileEntry> entries, string format)
    {
        if (_client is null || _host is null || entries.Count == 0) return;
        try
        {
            await _client.CallRawAsync("sftp.compress", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["paths"] = entries.Select(e => e.Path).ToArray(),
                ["format"] = format
            }, TimeSpan.FromSeconds(60));
            string ext = format == "zip" ? ".zip" : ".tar.gz";
            string label = entries.Count == 1 ? $"{entries[0].Name}{ext}" : $"{entries.Count} 项归档 ({ext})";
            ToastRequested?.Invoke($"已打包 {label}");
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

    private async Task DeleteEntriesAsync(IReadOnlyList<RemoteFileEntry> entries)
    {
        if (_client is null || _host is null || entries.Count == 0) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        string desc = entries.Count == 1 ? $"「{entries[0].Name}」" : $"选中的 {entries.Count} 个远端项目";
        if (!await ConfirmDialog.ShowConfirmAsync(
                dialogService,
                "确认删除",
                $"确定删除远端{desc}？\n删除后无法恢复。",
                confirmLabel: "确认删除",
                isDestructive: true))
            return;
        try
        {
            await _client.CallRawAsync("sftp.delete", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["paths"] = entries.Select(e => e.Path).ToArray()
            });
            foreach (var e in entries) _selectedPaths.Remove(e.Path);
            if (_selectedPath is not null && !_selectedPaths.Contains(_selectedPath)) _selectedPath = _selectedPaths.FirstOrDefault();
            ToastRequested?.Invoke($"已删除 {desc}");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _logger?.Exception("sftp", "delete.failed", ex, host: _host.Name, context: $"count={entries.Count}");
            ToastRequested?.Invoke($"删除失败: {ex.Message}");
        }
    }

    private async Task HandleShellFallbackPolicyAsync(HostItem host)
    {
        if (_client is null || string.Equals(SftpMissingPolicy, "fallback", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            JsonNode? st = await _client.CallRawAsync("sftp.helper_status", new Dictionary<string, object?> { ["host"] = host.Id });
            bool canInject = st?["helper_installed"]?.GetValue<bool>() != true && st?["bundled_available"]?.GetValue<bool>() == true;
            if (!canInject) return;

            bool shouldInject = string.Equals(SftpMissingPolicy, "auto", StringComparison.OrdinalIgnoreCase);
            if (!shouldInject)
            {
                var dialogService = ResolveDialogService();
                if (dialogService is null) return;
                shouldInject = await ConfirmDialog.ShowConfirmAsync(
                    dialogService,
                    "目标主机缺少原生 SFTP 服务",
                    $"「{host.Name}」当前正运行在 Shell 兼容模式。\n是否一键向 ~/.portico/bin/ 注入轻量静态 SFTP Helper 以大幅提升浏览与断点续传性能？（无需 root）",
                    confirmLabel: "注入 SFTP Helper");
            }
            if (shouldInject)
            {
                await _client.CallRawAsync("sftp.inject_helper", new Dictionary<string, object?> { ["host"] = host.Id });
                _logger?.Info("sftp", "helper.injected", $"policy={SftpMissingPolicy}", host: host.Name);
                ToastRequested?.Invoke($"已为「{host.Name}」注入轻量 SFTP Helper");
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn("sftp", "helper.policy_check_failed", ex.Message, host: host.Name);
        }
    }

    private async void OnNewFileClick(object sender, RoutedEventArgs e) => await NewFileAsync();

    private async Task NewFileAsync()
    {
        if (_client is null || _host is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        string? fileName = await TextPromptDialog.ShowAsync(dialogService, "新建空文件", "文件名（例如 config.yaml）:");
        if (string.IsNullOrWhiteSpace(fileName)) return;
        try { await _client.CallRawAsync("sftp.create_file", new Dictionary<string, object?> { ["host"] = _host.Id, ["path"] = _currentPath.TrimEnd('/') + "/" + fileName.Trim() }); await RefreshAsync(); }
        catch (Exception ex) { ToastRequested?.Invoke($"新建文件失败: {ex.Message}"); }
    }

    private async void OnNewFolderClick(object sender, RoutedEventArgs e) => await NewFolderAsync();

    private async Task NewFolderAsync()
    {
        if (_client is null || _host is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        string? folderName = await TextPromptDialog.ShowAsync(dialogService, "新建文件夹", "文件夹名称:");
        if (string.IsNullOrWhiteSpace(folderName)) return;
        try { await _client.CallRawAsync("sftp.mkdir", new Dictionary<string, object?> { ["host"] = _host.Id, ["path"] = _currentPath.TrimEnd('/') + "/" + folderName.Trim() }); await RefreshAsync(); }
        catch (Exception ex) { ToastRequested?.Invoke($"新建文件夹失败: {ex.Message}"); }
    }

    private async void OnNewSymlinkClick(object sender, RoutedEventArgs e) => await CreateSymlinkForTargetAsync(null);

    private async void OnHelperClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _host is null) return;
        try
        {
            JsonNode? st = await _client.CallRawAsync("sftp.helper_status", new Dictionary<string, object?> { ["host"] = _host.Id });
            bool installed = st?["helper_installed"]?.GetValue<bool>() == true;
            var dialogService = ResolveDialogService();
            if (dialogService is null) return;

            if (installed)
            {
                if (await ConfirmDialog.ShowConfirmAsync(
                        dialogService,
                        "SFTP Helper",
                        "当前主机已注入 Portico 轻量 SFTP Helper（~/.portico/bin/），是否移除？",
                        confirmLabel: "移除 Helper",
                        isDestructive: true))
                {
                    await _client.CallRawAsync("sftp.remove_helper", new Dictionary<string, object?> { ["host"] = _host.Id });
                    ToastRequested?.Invoke("已移除远端 SFTP Helper");
                }
            }
            else if (await ConfirmDialog.ShowConfirmAsync(
                         dialogService,
                         "SFTP Helper",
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
