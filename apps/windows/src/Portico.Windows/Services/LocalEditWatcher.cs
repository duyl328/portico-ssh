using System.Collections.Concurrent;
using System.IO;

namespace Portico.Windows.Services;

/// <summary>
/// Tracks downloaded remote files opened in native Windows apps and automatically uploads
/// changes back to the remote host when the user saves.
/// </summary>
public sealed class LocalEditWatcher : IDisposable
{
    private sealed record WatchedEntry(string HostId, string RemoteDir, string LocalPath, DateTime LastWriteUtc);

    private readonly DaemonClient _client;
    private readonly Action<string> _onStatus;
    private readonly ConcurrentDictionary<string, WatchedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public LocalEditWatcher(DaemonClient client, Action<string> onStatus)
    {
        _client = client;
        _onStatus = onStatus;
    }

    public void Track(string hostId, string remoteDir, string localPath)
    {
        if (!File.Exists(localPath))
            return;
        DateTime mtime = File.GetLastWriteTimeUtc(localPath);
        _entries[localPath] = new WatchedEntry(hostId, remoteDir, localPath, mtime);
    }

    public async Task PollChangesAsync()
    {
        foreach (var kv in _entries.ToArray())
        {
            var entry = kv.Value;
            if (!File.Exists(entry.LocalPath))
            {
                _entries.TryRemove(kv.Key, out _);
                continue;
            }
            DateTime currentMtime = File.GetLastWriteTimeUtc(entry.LocalPath);
            if (currentMtime <= entry.LastWriteUtc)
                continue;

            _entries[kv.Key] = entry with { LastWriteUtc = currentMtime };
            try
            {
                await _client.CallRawAsync("transfer.upload", new Dictionary<string, object?>
                {
                    ["host"] = entry.HostId,
                    ["local_path"] = entry.LocalPath,
                    ["remote_dir"] = entry.RemoteDir
                });
                _onStatus($"Auto-synced {Path.GetFileName(entry.LocalPath)} back to remote");
            }
            catch (Exception ex)
            {
                _onStatus($"Auto-sync failed for {Path.GetFileName(entry.LocalPath)}: {ex.Message}");
            }
        }
    }

    public void Dispose() => _entries.Clear();
}
