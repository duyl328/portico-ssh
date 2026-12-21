using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Controls;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;

namespace Portico.Windows.Views;

public partial class FilesView
{
    private ContextMenu BuildEntryContextMenu(RemoteFileEntry entry)
    {
        var ctx = new ContextMenu();
        Brush iconBrush = (Brush)FindResource("TextSecondaryBrush");
        Brush dangerBrush = (Brush)FindResource("DangerBrush");

        if (entry.IsDir)
            ctx.Items.Add(HostContextMenuFactory.MakeItem("进入目录", "Folder", iconBrush, () => _ = NavigateToAsync(entry.Path)));
        else
            ctx.Items.Add(HostContextMenuFactory.MakeItem("打开并自动回传", "FileText", iconBrush, () => _ = DownloadAndOpenAsync(entry)));

        ctx.Items.Add(HostContextMenuFactory.MakeItem("详细属性 (stat)", "Eye", iconBrush, () => _ = StatEntryAsync(entry)));
        if (entry.IsDir)
            ctx.Items.Add(HostContextMenuFactory.MakeItem("计算目录大小", "HardDrive", iconBrush, () => _ = ComputeDirSizeAsync(entry)));
        if (entry.IsSymlink)
            ctx.Items.Add(HostContextMenuFactory.MakeItem("解析符号链接目标", "Link", iconBrush, () => _ = ReadSymlinkAsync(entry)));

        ctx.Items.Add(new Separator());
        ctx.Items.Add(HostContextMenuFactory.MakeItem("复制（同机粘贴）", "Copy", iconBrush, () => StageRemoteClipboard(entry, isMove: false), "Ctrl+C"));
        ctx.Items.Add(HostContextMenuFactory.MakeItem("剪切（同机移动）", "Move", iconBrush, () => StageRemoteClipboard(entry, isMove: true), "Ctrl+X"));
        if (!string.IsNullOrEmpty(_remoteClipboardPath) && _host is not null && string.Equals(_remoteClipboardHostId, _host.Id, StringComparison.Ordinal))
        {
            string destDir = entry.IsDir ? entry.Path : _currentPath;
            ctx.Items.Add(HostContextMenuFactory.MakeItem(
                entry.IsDir ? $"粘贴到「{entry.Name}」" : "粘贴到当前目录",
                "Plus", iconBrush, () => _ = PasteRemoteClipboardAsync(destDir), "Ctrl+V"));
        }
        ctx.Items.Add(HostContextMenuFactory.MakeItem("复制远端路径", "Link", iconBrush, () => { Clipboard.SetText(entry.Path); ToastRequested?.Invoke($"已复制路径 {entry.Path}"); }));
        ctx.Items.Add(HostContextMenuFactory.MakeItem("重命名…", "Pencil", iconBrush, () => _ = RenameEntryAsync(entry), "F2"));
        ctx.Items.Add(HostContextMenuFactory.MakeItem("修改权限 (chmod)…", "Lock", iconBrush, () => _ = ChmodEntryAsync(entry)));
        ctx.Items.Add(HostContextMenuFactory.MakeItem("为此项创建符号链接…", "Link", iconBrush, () => _ = CreateSymlinkForTargetAsync(entry.Path)));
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

    private void StageRemoteClipboard(RemoteFileEntry entry, bool isMove)
    {
        if (_host is null) return;
        _remoteClipboardPath = entry.Path;
        _remoteClipboardHostId = _host.Id;
        _remoteClipboardIsMove = isMove;
        UpdatePasteMenuState();
        ToastRequested?.Invoke(isMove ? $"已剪切「{entry.Name}」，在目标目录按 Ctrl+V 移动" : $"已复制「{entry.Name}」，在目标目录按 Ctrl+V 粘贴");
    }

    private async Task PasteRemoteClipboardAsync(string? targetDir = null)
    {
        if (_client is null || _host is null || string.IsNullOrEmpty(_remoteClipboardPath)) return;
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
                ["sources"] = new[] { _remoteClipboardPath },
                ["target_dir"] = dest,
                ["operation"] = op
            }, TimeSpan.FromSeconds(60));
            ToastRequested?.Invoke(_remoteClipboardIsMove ? $"已移动至 {dest}" : $"已复制至 {dest}");
            if (_remoteClipboardIsMove)
            {
                _remoteClipboardPath = null;
                _remoteClipboardHostId = null;
                UpdatePasteMenuState();
            }
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"同机{(op == "move" ? "移动" : "复制")}失败: {ex.Message}"); }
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
            ConfirmDialog.ShowInfo(Window.GetWindow(this), $"符号链接 · {entry.Name}",
                $"链接目标：{target}\n解析路径：{resolved}");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"解析符号链接失败: {ex.Message}"); }
    }

    private async Task CreateSymlinkForTargetAsync(string? defaultTarget)
    {
        if (_client is null || _host is null) return;
        var owner = Window.GetWindow(this);
        var targetDlg = new TextPromptDialog("新建符号链接", "目标路径 (target):", defaultTarget ?? _currentPath) { Owner = owner };
        if (targetDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(targetDlg.Value)) return;
        string suggestedLink = _currentPath.TrimEnd('/') + "/link-" + System.IO.Path.GetFileName(targetDlg.Value.Trim().TrimEnd('/'));
        var linkDlg = new TextPromptDialog("符号链接路径", "新链接路径 (link path):", suggestedLink) { Owner = owner };
        if (linkDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(linkDlg.Value)) return;
        try
        {
            await _client.CallRawAsync("sftp.symlink", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["target_path"] = targetDlg.Value.Trim(),
                ["link_path"] = linkDlg.Value.Trim()
            });
            ToastRequested?.Invoke($"已创建符号链接 {linkDlg.Value.Trim()}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"创建符号链接失败: {ex.Message}"); }
    }

    private async Task RenameEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        var dlg = new TextPromptDialog("重命名", "新名称:", entry.Name) { Owner = Window.GetWindow(this) };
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
        var dlg = new TextPromptDialog("修改权限 (chmod)", "八进制权限（例如 755 或 644）:", "644") { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value)) return;
        string modeStr = dlg.Value.Trim();
        try
        {
            _ = Convert.ToUInt32(modeStr, 8);
            await _client.CallRawAsync("sftp.chmod", new Dictionary<string, object?>
            {
                ["host"] = _host.Id,
                ["path"] = entry.Path,
                ["mode"] = modeStr
            });
            ToastRequested?.Invoke($"已将 {entry.Name} 权限设为 {modeStr}");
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

    private async Task DeleteEntryAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        if (!ConfirmDialog.ShowConfirm(Window.GetWindow(this), "确认删除",
                $"确定删除远端「{entry.Name}」？\n删除后无法恢复。",
                confirmLabel: "确认删除", isDestructive: true))
            return;
        try
        {
            await _client.CallRawAsync("sftp.delete", new Dictionary<string, object?> { ["host"] = _host.Id, ["paths"] = new[] { entry.Path } });
            if (_selectedPath == entry.Path) _selectedPath = null;
            ToastRequested?.Invoke($"已删除 {entry.Name}");
            await RefreshAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"删除失败: {ex.Message}"); }
    }

    private async void OnNewFileClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _host is null) return;
        var dlg = new TextPromptDialog("新建空文件", "文件名（例如 config.yaml）:") { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value)) return;
        try { await _client.CallRawAsync("sftp.create_file", new Dictionary<string, object?> { ["host"] = _host.Id, ["path"] = _currentPath.TrimEnd('/') + "/" + dlg.Value.Trim() }); await RefreshAsync(); }
        catch (Exception ex) { ToastRequested?.Invoke($"新建文件失败: {ex.Message}"); }
    }

    private async void OnNewFolderClick(object sender, RoutedEventArgs e)
    {
        if (_client is null || _host is null) return;
        var dlg = new TextPromptDialog("新建文件夹", "文件夹名称:") { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value)) return;
        try { await _client.CallRawAsync("sftp.mkdir", new Dictionary<string, object?> { ["host"] = _host.Id, ["path"] = _currentPath.TrimEnd('/') + "/" + dlg.Value.Trim() }); await RefreshAsync(); }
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
