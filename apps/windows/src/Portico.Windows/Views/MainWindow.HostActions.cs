using System.IO;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;

namespace Portico.Windows.Views;

public partial class MainWindow
{
    private async Task BootstrapAsync()
    {
        try
        {
            var status = await _client.EnsureRunningAsync();
            _telemetry.Track("cold_start", "windows.bootstrap", durationMs: _bootWatch.ElapsedMilliseconds);

            if (!status.VaultInitialized || !status.VaultUnlocked)
            {
                try
                {
                    var (key, _) = _keyStore.LoadOrCreateKey();
                    string method = status.VaultInitialized ? "vault.unlock" : "vault.init";
                    await _client.CallRawAsync(method, new Dictionary<string, object?> { ["passphrase"] = key });
                    _vaultUnlocked = true;
                }
                catch { _vaultUnlocked = false; }
            }
            else
            {
                _vaultUnlocked = status.VaultUnlocked;
            }

            await ReloadHostsAsync();
            await AiCenterView.RefreshAsync(notifyPopup: false);
            _ = ProbeAllAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"守护进程启动异常: {ex.Message}");
        }
    }

    private async Task HandleSystemResumeAsync()
    {
        if (!_prefs.AutoReconnectOnWake) return;
        try { await _client.CallRawAsync("daemon.reset_pool"); } catch { }
        await Task.Delay(2000);
        await ProbeAllAsync();
        ShowToast("休眠唤醒后已自动恢复 SSH 连接池");
    }

    private async Task ReloadHostsAsync()
    {
        try
        {
            _hosts = await _client.CallAsync<List<HostItem>>("host.list");
            if (_inspectingHostId is not null && !_hosts.Any(h => h.Id == _inspectingHostId))
                _inspectingHostId = null;
            SyncAllViews();
            UpdateShellState();
        }
        catch (Exception ex) { ShowToast($"加载主机列表失败: {ex.Message}"); }
    }

    private async Task ProbeAllAsync()
    {
        try
        {
            var snaps = await _client.CallAsync<List<HostSnapshot>>("host.probe_all", null, TimeSpan.FromSeconds(35));
            foreach (var s in snaps) _snapshots[s.HostId] = s;
            SyncAllViews();
            UpdateShellState();
        }
        catch (Exception ex) { ShowToast($"探测失败: {ex.Message}"); }
    }

    private async Task ProbeSingleHostAsync(string hostId)
    {
        try
        {
            var snap = await _client.CallAsync<HostSnapshot>("host.snapshot",
                new Dictionary<string, object?> { ["host"] = hostId }, TimeSpan.FromSeconds(25));
            _snapshots[snap.HostId] = snap;
            SyncAllViews();
            UpdateShellState();
            ShowToast($"已刷新 {snap.HostName}");
        }
        catch (Exception ex) { ShowToast($"刷新失败: {ex.Message}"); }
    }

    private async Task ProbeEndpointsAsync(HostItem host)
    {
        try
        {
            await _client.CallRawAsync("host.probe_endpoints", new Dictionary<string, object?> { ["host"] = host.Id });
            await ProbeSingleHostAsync(host.Id);
        }
        catch (Exception ex) { ShowToast($"多入口探测失败: {ex.Message}"); }
    }

    private async Task ToggleLockEndpointAsync(HostItem host, string label)
    {
        try
        {
            var ep = host.Endpoints.FirstOrDefault(e => e.Label == label);
            bool nextLock = ep is not null && !ep.Locked;
            await _client.CallRawAsync("host.lock_endpoint", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["endpoint_label"] = nextLock ? label : null
            });
            await ReloadHostsAsync();
            ShowToast(nextLock ? $"已锁定入口「{label}」" : "已恢复自动延迟选路");
        }
        catch (Exception ex) { ShowToast($"入口锁定失败: {ex.Message}"); }
    }

    private async Task CloneHostForFingerprintAsync(HostItem source, string newName, string fingerprint)
    {
        try
        {
            var created = await _client.CallAsync<HostItem>("host.clone_for_fingerprint", new Dictionary<string, object?>
            {
                ["source_host"] = source.Id,
                ["new_name"] = newName,
                ["fingerprint"] = fingerprint
            });
            await ReloadHostsAsync();
            OpenHostDetail(created.Id, "overview");
            _ = ProbeSingleHostAsync(created.Id);
            ShowToast($"已另存为独立设备「{created.Name}」");
        }
        catch (Exception ex) { ShowToast($"另存失败: {ex.Message}"); }
    }

    private async Task TrustFingerprintAsync(HostItem host, string fingerprint)
    {
        try
        {
            await _client.CallRawAsync("host.trust_fingerprint", new Dictionary<string, object?>
            {
                ["host"] = host.Id,
                ["fingerprint"] = fingerprint
            });
            await ReloadHostsAsync();
            await ProbeSingleHostAsync(host.Id);
            ShowToast($"已信任「{host.Name}」的新指纹");
        }
        catch (Exception ex) { ShowToast($"更新指纹失败: {ex.Message}"); }
    }

    private async Task AddWorkspaceAsync(HostItem host, string name, string root)
    {
        try
        {
            await _client.CallRawAsync("host.workspace_set", new Dictionary<string, object?> { ["host"] = host.Id, ["name"] = name, ["root"] = root });
            await ReloadHostsAsync();
            ShowToast($"已登记工作区「{name}」");
        }
        catch (Exception ex) { ShowToast($"添加工作区失败: {ex.Message}"); }
    }

    private async Task RemoveWorkspaceAsync(HostItem host, string name)
    {
        try
        {
            await _client.CallRawAsync("host.workspace_remove", new Dictionary<string, object?> { ["host"] = host.Id, ["name"] = name });
            await ReloadHostsAsync();
            ShowToast($"已移除工作区「{name}」");
        }
        catch (Exception ex) { ShowToast($"移除工作区失败: {ex.Message}"); }
    }

    private async Task PeriodicPollAsync()
    {
        await AiCenterView.RefreshAsync(notifyPopup: true);
        if (_inspectingHostId is not null && _hostDetailTab == "files")
            await FilesView.RefreshTransfersAsync();
    }

    private async void OnNewPendingApproval(ApprovalRecord rec)
    {
        if (_offlineDemoMode || _approvalPopupOpen) return;
        _approvalPopupOpen = true;
        try
        {
            var popup = new ApprovalPopupWindow(rec);
            popup.ShowDialog();
            if (popup.Choice == ApprovalPopupChoice.Approve) await AiCenterView.DecideAsync(rec.Id, true);
            else if (popup.Choice == ApprovalPopupChoice.Reject) await AiCenterView.DecideAsync(rec.Id, false);
            else if (popup.Choice == ApprovalPopupChoice.Handover) await AiCenterView.HandoverAsync(rec.Id);
        }
        finally { _approvalPopupOpen = false; }
    }

    private async Task OpenDockedTerminalForHostAsync(HostItem host, string? workingDir = null)
    {
        OpenHostDetail(host.Id, _hostDetailTab);
        _dockedTerminalOpen = true;
        UpdateShellState();
        if (workingDir is null && _terminalView.SelectSessionForHost(host.Id))
            return;
        await _terminalView.StartEmbeddedSessionAsync(host, workingDir ?? host.Profile.WorkDir);
    }

    private async Task ImportSshConfigAsync()
    {
        try
        {
            string sshConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
            await _client.CallRawAsync("host.import_ssh_config", new Dictionary<string, object?> { ["path"] = sshConfigPath });
            await ReloadHostsAsync();
            ShowToast("已从 ~/.ssh/config 无损导入主机");
            _ = ProbeAllAsync();
        }
        catch (Exception ex) { ShowToast($"导入失败: {ex.Message}"); }
    }

    private async Task ConfirmDeleteHostAsync(HostItem host)
    {
        if (!ConfirmDialog.ShowConfirm(this, "移除主机",
                $"确定从 Portico 移除主机「{host.Name}」？\n（不会改动远端服务器或 ~/.ssh/config）",
                confirmLabel: "移除主机", isDestructive: true))
            return;
        try
        {
            await _client.CallRawAsync("host.remove", new Dictionary<string, object?> { ["query"] = host.Id });
            _inspectingHostId = null;
            _dockedTerminalOpen = false;
            await ReloadHostsAsync();
            ShowToast($"已移除「{host.Name}」");
        }
        catch (Exception ex) { ShowToast($"删除失败: {ex.Message}"); }
    }

    private void OpenHostForm(HostItem? existing)
    {
        var dlg = new HostFormDialog(_client, existing) { Owner = this };
        if (dlg.ShowDialog() == true) _ = ReloadHostsAsync();
    }

    private void OpenAuthAssistant(HostItem host)
    {
        var dlg = new AuthAssistantDialog(_client, host) { Owner = this };
        dlg.ShowDialog();
        if (dlg.AuthChanged)
        {
            _ = ReloadHostsAsync();
            _ = ProbeSingleHostAsync(host.Id);
        }
    }

    private void OpenVaultDialog()
    {
        var dlg = new VaultDialog(_client, _keyStore) { Owner = this };
        dlg.ShowDialog();
        if (!_offlineDemoMode) _ = VaultView.RefreshAsync();
    }

    private void OpenQuickJump()
    {
        var dlg = new QuickJumpDialog(_hosts) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ChosenHost is not null)
        {
            if (dlg.OpenTerminal) _ = OpenDockedTerminalForHostAsync(dlg.ChosenHost);
            else OpenHostDetail(dlg.ChosenHost.Id, "overview");
        }
    }
}
