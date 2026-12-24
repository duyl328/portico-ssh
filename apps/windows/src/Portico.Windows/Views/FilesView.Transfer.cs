using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;

namespace Portico.Windows.Views;

public partial class FilesView
{
    private void AttachEntryDragAndDrop(Border target, RemoteFileEntry entry, bool selected)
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
                target.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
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
        target.DragLeave += (_, _) => RestoreEntryBackground(target, selected);
        target.Drop += async (_, e) =>
        {
            RestoreEntryBackground(target, selected);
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

    private static void RestoreEntryBackground(Border target, bool selected)
    {
        if (selected)
            target.SetResourceReference(Border.BackgroundProperty, "AccentSubtleBgBrush");
        else
            target.Background = Brushes.Transparent;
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
        catch (Exception ex) { ToastRequested?.Invoke($"移动失败: {ex.Message}"); }
    }

    public async Task UploadExternalFilesAsync(HostItem host, string[] files)
    {
        SetHost(host, _allHosts);
        await UploadPathsAsync(files);
    }

    private async Task DownloadToLocalAsync(IReadOnlyList<RemoteFileEntry> entries)
    {
        if (_client is null || _host is null || entries.Count == 0) return;
        string? targetDir = null;
        string? renameAfter = null;

        if (entries.Count == 1 && !entries[0].IsDir)
        {
            var saveDlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = $"下载「{entries[0].Name}」到本地",
                FileName = entries[0].Name
            };
            if (saveDlg.ShowDialog() != true) return;
            targetDir = Path.GetDirectoryName(saveDlg.FileName);
            string chosenName = Path.GetFileName(saveDlg.FileName);
            if (!string.Equals(chosenName, entries[0].Name, StringComparison.OrdinalIgnoreCase))
                renameAfter = saveDlg.FileName;
        }
        else
        {
            var folderDlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = entries.Count == 1 ? $"选择保存目录「{entries[0].Name}」的位置" : $"选择保存 {entries.Count} 个项目的本地文件夹"
            };
            if (folderDlg.ShowDialog() != true) return;
            targetDir = folderDlg.FolderName;
        }

        if (string.IsNullOrWhiteSpace(targetDir)) return;
        Directory.CreateDirectory(targetDir);
        _transferDrawerOpen = true;

        int ok = 0;
        foreach (var entry in entries)
        {
            try
            {
                await _client.CallRawAsync("transfer.download", new Dictionary<string, object?>
                {
                    ["host"] = _host.Id,
                    ["remote_path"] = entry.Path,
                    ["local_dir"] = targetDir
                }, TimeSpan.FromSeconds(120));
                ok++;
                if (renameAfter is not null)
                {
                    string downloaded = Path.Combine(targetDir, entry.Name);
                    if (File.Exists(downloaded) && !string.Equals(downloaded, renameAfter, StringComparison.OrdinalIgnoreCase))
                        File.Move(downloaded, renameAfter, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                _logger?.Exception("sftp", "download.failed", ex, host: _host.Name, context: $"remote={entry.Path}");
                ToastRequested?.Invoke($"下载 {entry.Name} 失败: {ex.Message}");
            }
        }
        if (ok > 0)
        {
            ToastRequested?.Invoke($"已下载 {ok} 项至 {targetDir}");
            try
            {
                string revealTarget = renameAfter ?? Path.Combine(targetDir, entries[0].Name);
                if (File.Exists(revealTarget) || Directory.Exists(revealTarget))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{revealTarget}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _logger?.Warn("ui", "explorer.reveal_failed", ex.Message);
            }
        }
        await RefreshTransfersAsync();
    }

    private async Task DownloadAndOpenWithAsync(RemoteFileEntry entry)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"选择打开「{entry.Name}」的本机编辑器/应用",
            Filter = "可执行程序 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        string ext = Path.GetExtension(entry.Name);
        if (!string.IsNullOrWhiteSpace(ext))
            _openWithByExt[ext] = dlg.FileName;
        await DownloadAndOpenAsync(entry, dlg.FileName);
    }

    private async Task DownloadAndOpenAsync(RemoteFileEntry entry, string? preferredAppPath = null)
    {
        if (_client is null || _host is null) return;
        try
        {
            string editDir = Path.Combine(Path.GetTempPath(), "portico-edits", _host.Id[..Math.Min(8, _host.Id.Length)]);
            Directory.CreateDirectory(editDir);
            string localPath = Path.Combine(editDir, entry.Name);
            await _client.CallRawAsync("transfer.download", new Dictionary<string, object?> { ["host"] = _host.Id, ["remote_path"] = entry.Path, ["local_dir"] = editDir });
            _watcher?.Track(_host.Id, _currentPath, localPath, entry.Path, entry.ModifiedAt, entry.Size);
            if (File.Exists(localPath))
            {
                string? appPath = preferredAppPath;
                if (string.IsNullOrWhiteSpace(appPath))
                {
                    string ext = Path.GetExtension(entry.Name);
                    if (!string.IsNullOrWhiteSpace(ext) && _openWithByExt.TryGetValue(ext, out var remembered) && File.Exists(remembered))
                        appPath = remembered;
                }
                if (!string.IsNullOrWhiteSpace(appPath))
                    Process.Start(new ProcessStartInfo(appPath, $"\"{localPath}\"") { UseShellExecute = true });
                else
                    Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
            }
            ToastRequested?.Invoke($"已打开 {entry.Name}（保存将自动冲突检查并同步回传）");
            await RefreshTransfersAsync();
        }
        catch (Exception ex)
        {
            _logger?.Exception("sftp", "download_open.failed", ex, host: _host.Name, context: $"remote={entry.Path}");
            ToastRequested?.Invoke($"下载打开失败: {ex.Message}");
        }
    }

    internal Task CrossHostTransferForTestingAsync(RemoteFileEntry entry) => CrossHostTransferAsync(entry);

    private async Task CrossHostTransferAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;

        var transfer = await CrossHostTransferDialog.ShowAsync(dialogService, _host, entry.Path, _allHosts);
        if (transfer is null) return;
        try
        {
            await _client.CallRawAsync("transfer.cross_host", new Dictionary<string, object?>
            {
                ["source_host"] = _host.Id,
                ["source_path"] = entry.Path,
                ["target_host"] = transfer.TargetHost.Id,
                ["target_dir"] = transfer.TargetDir,
                ["direct_preferred"] = transfer.DirectPreferred
            });
            _transferDrawerOpen = true;
            ToastRequested?.Invoke($"已发起跨机传输 {entry.Name} → {transfer.TargetHost.Name}");
            await RefreshTransfersAsync();
        }
        catch (Exception ex)
        {
            _logger?.Exception("sftp", "cross_host.failed", ex, host: _host.Name, context: $"target={transfer.TargetHost.Name} path={entry.Path}");
            ToastRequested?.Invoke($"跨机传输失败: {ex.Message}");
        }
    }

    private async Task UploadPathsAsync(string[] files, string? targetDir = null)
    {
        if (_client is null || _host is null || files.Length == 0) return;
        string dest = string.IsNullOrWhiteSpace(targetDir) ? _currentPath : targetDir;
        foreach (string file in files)
        {
            try { await _client.CallRawAsync("transfer.upload", new Dictionary<string, object?> { ["host"] = _host.Id, ["local_path"] = file, ["remote_dir"] = dest }); }
            catch (Exception ex)
            {
                _logger?.Exception("sftp", "upload.failed", ex, host: _host.Name, context: $"file={Path.GetFileName(file)} dest={dest}");
                ToastRequested?.Invoke($"上传失败: {ex.Message}");
            }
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

    private void OnFilesDragLeave(object sender, DragEventArgs e) => DropOverlayBorder.Visibility = Visibility.Collapsed;

    private async void OnFilesDrop(object sender, DragEventArgs e)
    {
        DropOverlayBorder.Visibility = Visibility.Collapsed;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            await UploadPathsAsync(files);
    }
}
