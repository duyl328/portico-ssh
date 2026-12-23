using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Portico.Windows.Models;

namespace Portico.Windows.Services;

public enum RemoteConflictResolution
{
    OverwriteRemote,
    SaveAsLocalCopy,
    Abort
}

/// <summary>
/// Tracks downloaded remote files opened in native Windows apps, deduplicates saves via SHA256,
/// detects remote modifications via `sftp.stat` before uploading, and automatically syncs changes back.
/// </summary>
public sealed class LocalEditWatcher : IDisposable
{
    public sealed record WatchedEntry(
        string HostId,
        string RemotePath,
        string RemoteDir,
        string LocalPath,
        DateTime LastWriteUtc,
        string LastSha256,
        string? BaselineRemoteModifiedAt,
        ulong? BaselineRemoteSize);

    private readonly DaemonClient _client;
    private readonly Action<string> _onStatus;
    private readonly ClientLogger? _logger;
    private readonly ConcurrentDictionary<string, WatchedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public Func<WatchedEntry, RemoteFileEntry, RemoteConflictResolution>? ConflictResolver { get; set; }
    public event Action<int>? ActiveCountChanged;
    public int ActiveCount => _entries.Count;

    public LocalEditWatcher(DaemonClient client, Action<string> onStatus, ClientLogger? logger = null)
    {
        _client = client;
        _onStatus = onStatus;
        _logger = logger ?? client.Logger;
    }

    public IReadOnlyList<WatchedEntry> GetTrackedEntries() => _entries.Values.ToList();

    public void StopTracking(string localPath)
    {
        if (_entries.TryRemove(localPath, out _))
            ActiveCountChanged?.Invoke(_entries.Count);
    }

    public void Track(string hostId, string remoteDir, string localPath, string? remotePath = null, string? baselineRemoteMod = null, ulong? baselineRemoteSize = null)
    {
        if (!File.Exists(localPath))
            return;
        DateTime mtime = File.GetLastWriteTimeUtc(localPath);
        string sha = ComputeSha256(localPath);
        string fullRemote = string.IsNullOrWhiteSpace(remotePath)
            ? remoteDir.TrimEnd('/') + "/" + Path.GetFileName(localPath)
            : remotePath;
        _entries[localPath] = new WatchedEntry(hostId, fullRemote, remoteDir, localPath, mtime, sha, baselineRemoteMod, baselineRemoteSize);
        _logger?.Debug("watcher", "file.tracked", $"remote={fullRemote}", host: hostId);
        ActiveCountChanged?.Invoke(_entries.Count);
    }

    public async Task PollChangesAsync()
    {
        foreach (var kv in _entries.ToArray())
        {
            var entry = kv.Value;
            if (!File.Exists(entry.LocalPath))
            {
                if (_entries.TryRemove(kv.Key, out _))
                    ActiveCountChanged?.Invoke(_entries.Count);
                continue;
            }
            DateTime currentMtime = File.GetLastWriteTimeUtc(entry.LocalPath);
            if (currentMtime <= entry.LastWriteUtc)
                continue;

            string newSha = ComputeSha256(entry.LocalPath);
            if (string.IsNullOrEmpty(newSha) || string.Equals(newSha, entry.LastSha256, StringComparison.Ordinal))
            {
                _entries[kv.Key] = entry with { LastWriteUtc = currentMtime };
                continue;
            }

            _entries[kv.Key] = entry with { LastWriteUtc = currentMtime, LastSha256 = newSha };

            // Conflict protection: check if remote file changed since we opened it
            string uploadLocalPath = entry.LocalPath;
            try
            {
                JsonNode? statRes = await _client.CallRawAsync("sftp.stat", new Dictionary<string, object?>
                {
                    ["host"] = entry.HostId,
                    ["path"] = entry.RemotePath
                }, TimeSpan.FromSeconds(10));
                var remoteStat = statRes?["entry"]?.Deserialize<RemoteFileEntry>(PorticoJson.Options);
                bool conflict = remoteStat is not null
                    && ((!string.IsNullOrWhiteSpace(entry.BaselineRemoteModifiedAt) && !string.Equals(remoteStat.ModifiedAt, entry.BaselineRemoteModifiedAt, StringComparison.Ordinal))
                        || (entry.BaselineRemoteSize.HasValue && remoteStat.Size != entry.BaselineRemoteSize.Value));

                if (conflict && remoteStat is not null && ConflictResolver is not null)
                {
                    var resolution = ConflictResolver(entry, remoteStat);
                    _logger?.Warn("watcher", "sync.conflict",
                        $"remote={entry.RemotePath} resolution={resolution} baseline_size={entry.BaselineRemoteSize} remote_size={remoteStat.Size}",
                        host: entry.HostId);
                    if (resolution == RemoteConflictResolution.Abort)
                    {
                        _onStatus($"已放弃回传冲突文件 {Path.GetFileName(entry.LocalPath)}");
                        continue;
                    }
                    if (resolution == RemoteConflictResolution.SaveAsLocalCopy)
                    {
                        string ext = Path.GetExtension(entry.LocalPath);
                        string stem = Path.GetFileNameWithoutExtension(entry.LocalPath);
                        string copyPath = Path.Combine(Path.GetDirectoryName(entry.LocalPath) ?? Path.GetTempPath(), $"{stem}.local{ext}");
                        File.Copy(entry.LocalPath, copyPath, overwrite: true);
                        uploadLocalPath = copyPath;
                    }
                }
            }
            catch (Exception statEx)
            {
                _logger?.Warn("watcher", "sync.stat_failed", $"remote={entry.RemotePath} err={statEx.Message}", host: entry.HostId);
            }

            try
            {
                await _client.CallRawAsync("transfer.upload", new Dictionary<string, object?>
                {
                    ["host"] = entry.HostId,
                    ["local_path"] = uploadLocalPath,
                    ["remote_dir"] = entry.RemoteDir
                });
                // Update remote baseline after successful upload
                try
                {
                    JsonNode? postStat = await _client.CallRawAsync("sftp.stat", new Dictionary<string, object?>
                    {
                        ["host"] = entry.HostId,
                        ["path"] = entry.RemotePath
                    }, TimeSpan.FromSeconds(8));
                    var updated = postStat?["entry"]?.Deserialize<RemoteFileEntry>(PorticoJson.Options);
                    if (updated is not null && _entries.TryGetValue(kv.Key, out var cur))
                        _entries[kv.Key] = cur with { BaselineRemoteModifiedAt = updated.ModifiedAt, BaselineRemoteSize = updated.Size };
                }
                catch (Exception postStatEx)
                {
                    _logger?.Debug("watcher", "sync.post_stat_failed", $"remote={entry.RemotePath} err={postStatEx.Message}", host: entry.HostId);
                }
                _logger?.Info("watcher", "sync.uploaded", $"file={Path.GetFileName(uploadLocalPath)} remote_dir={entry.RemoteDir}", host: entry.HostId);
                _onStatus($"已自动同步 {Path.GetFileName(uploadLocalPath)} 回传至远端");
            }
            catch (Exception ex)
            {
                _logger?.Exception("watcher", "sync.upload_failed", ex, host: entry.HostId, context: $"remote={entry.RemotePath}");
                _onStatus($"自动回传失败 ({Path.GetFileName(entry.LocalPath)}): {ex.Message}");
            }
        }
    }

    private static string ComputeSha256(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch { return ""; }
    }

    public void Dispose() => _entries.Clear();
}
