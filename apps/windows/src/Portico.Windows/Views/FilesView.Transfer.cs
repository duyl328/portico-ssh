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
        catch (Exception ex) { ToastRequested?.Invoke($"移动失败: {ex.Message}"); }
    }

    public async Task UploadExternalFilesAsync(HostItem host, string[] files)
    {
        SetHost(host, _allHosts);
        await UploadPathsAsync(files);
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

    private async Task CrossHostTransferAsync(RemoteFileEntry entry)
    {
        if (_client is null || _host is null) return;
        var dlg = new CrossHostTransferDialog(_host, entry.Path, _allHosts) { Owner = Window.GetWindow(this) };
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
