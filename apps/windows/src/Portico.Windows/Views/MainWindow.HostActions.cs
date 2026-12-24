using System.IO;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;

namespace Portico.Windows.Views;

public partial class MainWindow
{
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
        catch (Exception ex)
        {
            _telemetry.Logger.Exception("ipc", "hosts.reload_failed", ex);
            ShowToast($"加载主机列表失败: {ex.Message}");
        }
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
        catch (Exception ex)
        {
            _telemetry.Logger.Exception("ipc", "hosts.probe_all_failed", ex);
            ShowToast($"探测失败: {ex.Message}");
        }
    }

    private async Task ProbeSingleHostAsync(string hostId, bool silent = false)
    {
        try
        {
            var snap = await _client.CallAsync<HostSnapshot>("host.snapshot",
                new Dictionary<string, object?> { ["host"] = hostId }, TimeSpan.FromSeconds(25));
            _snapshots[snap.HostId] = snap;
            // Sync host.list when auth status transitions so bound credentials appear immediately (parity with 1cc4b2f).
            if (snap.Reachable && snap.AuthGuidance is null)
            {
                try
                {
                    var latestHosts = await _client.CallAsync<List<HostItem>>("host.list", null, TimeSpan.FromSeconds(5));
                    if (latestHosts.Count > 0) _hosts = latestHosts;
                }
                catch (Exception listEx)
                {
                    _telemetry.Logger.Debug("ipc", "hosts.sync_after_probe_failed", listEx.Message, host: snap.HostName);
                }
            }
            SyncAllViews();
            UpdateShellState();
            if (!silent) ShowToast($"已刷新 {snap.HostName}");
        }
        catch (Exception ex)
        {
            _telemetry.Logger.Warn("ipc", "host.probe_failed", ex.Message, host: hostId);
            if (!silent) ShowToast($"刷新失败: {ex.Message}");
        }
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

    private async Task OpenDockedTerminalForHostAsync(HostItem host, string? workingDir = null, string? remoteCommand = null, string? customTitle = null)
    {
        OpenHostDetail(host.Id, _hostDetailTab);
        _dockedTerminalOpen = true;
        UpdateShellState();
        if (workingDir is null && remoteCommand is null && _terminalView.SelectSessionForHost(host.Id))
            return;
        await _terminalView.StartEmbeddedSessionAsync(host, workingDir ?? host.Profile.WorkDir, remoteCommand, customTitle);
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

    internal async Task MergeHostsAsync(HostItem primary, HostItem secondary)
    {
        if (!await ConfirmDialog.ShowConfirmAsync(
                _dialogService,
                "合并同机多入口",
                $"将「{secondary.Name}」的所有网络入口合并入「{primary.Name}」，并移除重复条目？\n合并后将自动按延迟与可用性智能选路。",
                confirmLabel: "确认合并"))
            return;
        try
        {
            await _client.CallRawAsync("host.merge", new Dictionary<string, object?>
            {
                ["target"] = primary.Id,
                ["source"] = secondary.Id
            });
            if (_inspectingHostId == secondary.Id)
                _inspectingHostId = primary.Id;
            await ReloadHostsAsync();
            _ = ProbeSingleHostAsync(primary.Id);
            ShowToast($"已将「{secondary.Name}」合并入「{primary.Name}」");
        }
        catch (Exception ex) { ShowToast($"合并主机失败: {ex.Message}"); }
    }

    internal async Task ConfirmDeleteHostAsync(HostItem host)
    {
        if (!await ConfirmDialog.ShowConfirmAsync(
                _dialogService,
                "移除主机",
                $"确定从 Portico 移除主机「{host.Name}」？\n（不会改动远端服务器或 ~/.ssh/config）",
                confirmLabel: "移除主机",
                isDestructive: true))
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

    private void OpenHostForm(HostItem? existing) => _ = OpenHostFormAsync(existing);

    internal async Task OpenHostFormAsync(HostItem? existing)
    {
        try
        {
            if (await HostFormDialog.ShowAsync(_dialogService, _client, existing))
                await ReloadHostsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _telemetry.Logger.Debug("ui", "host_form.failed", ex.Message); }
    }

    private void OpenAuthAssistant(HostItem host) => _ = OpenAuthAssistantAsync(host);

    internal async Task OpenAuthAssistantAsync(HostItem host)
    {
        try
        {
            if (await AuthAssistantDialog.ShowAsync(_dialogService, _client, host))
            {
                await ReloadHostsAsync();
                await ProbeSingleHostAsync(host.Id);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _telemetry.Logger.Debug("ui", "auth_assistant.failed", ex.Message, host: host.Name); }
    }

    private void OpenVaultDialog() => _ = OpenVaultDialogAsync();

    internal async Task OpenVaultDialogAsync()
    {
        try
        {
            await VaultDialog.ShowAsync(_dialogService, _client, _keyStore);
            if (!_offlineDemoMode)
                await VaultView.RefreshAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _telemetry.Logger.Debug("ui", "vault_dialog.failed", ex.Message); }
    }

    private void OpenQuickJump() => _ = OpenQuickJumpAsync();

    internal async Task OpenQuickJumpAsync()
    {
        try
        {
            var result = await QuickJumpDialog.ShowAsync(_dialogService, _hosts, _snapshots);
            if (result is null) return;

            if (!string.IsNullOrEmpty(result.CommandId))
            {
                ExecuteCommandPaletteAction(result.CommandId);
                return;
            }

            if (result.Host is not null)
            {
                switch (result.Action)
                {
                    case QuickJumpAction.Files:
                        OpenHostDetail(result.Host.Id, "files");
                        break;
                    case QuickJumpAction.Detail:
                        OpenHostDetail(result.Host.Id, "overview");
                        break;
                    default:
                        if (result.OpenTerminal) _ = OpenDockedTerminalForHostAsync(result.Host);
                        else OpenHostDetail(result.Host.Id, "overview");
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _telemetry.Logger.Debug("ui", "quick_jump.failed", ex.Message); }
    }

    private void ExecuteCommandPaletteAction(string commandId)
    {
        switch (commandId)
        {
            case "nav:fleet": CloseHostDetail(); SelectSection("status"); break;
            case "nav:terminal":
                if (_terminalView.ActiveSessionId is not null) OpenFullScreenTerminal(_terminalView.ActiveSessionId);
                else if (_hosts.FirstOrDefault() is { } firstHost) _ = OpenDockedTerminalForHostAsync(firstHost);
                break;
            case "nav:files":
                if ((CurrentInspectedHost ?? _hosts.FirstOrDefault()) is { } fh) OpenHostDetail(fh.Id, "files");
                break;
            case "nav:containers": SelectSection("containers"); break;
            case "nav:tunnels":
                if ((CurrentInspectedHost ?? _hosts.FirstOrDefault()) is { } th) OpenHostDetail(th.Id, "tunnels");
                break;
            case "nav:commands": SelectSection("snippets"); break;
            case "nav:ai": SelectSection("ai"); break;
            case "nav:vault": SelectSection("vault"); break;
            case "nav:settings": SelectSection("settings"); break;
            case "action:add_host": OpenHostForm(null); break;
            case "action:import_ssh": _ = ImportSshConfigAsync(); break;
            case "action:import_1password": OpenOnePasswordImportDialog(); break;
            case "action:toggle_theme": OnToggleThemeClick(this, new System.Windows.RoutedEventArgs()); break;
            case "action:refresh": OnRefreshClick(this, new System.Windows.RoutedEventArgs()); break;
            case "action:revoke_all_jit": _ = RevokeAllJitAsync(); break;
        }
    }

    private void OpenOnePasswordImportDialog() => _ = OpenOnePasswordImportDialogAsync();

    internal async Task OpenOnePasswordImportDialogAsync()
    {
        try
        {
            int importedCount = await OnePasswordImportDialog.ShowAsync(_dialogService, _client);
            if (importedCount > 0)
            {
                ShowToast($"已从 1Password 导入 {importedCount} 个 SSH 密钥至密钥库");
                await VaultView.RefreshAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _telemetry.Logger.Debug("ui", "onepassword_import.failed", ex.Message); }
    }

    private async Task QuickChangeHostTierAsync(string hostId, string newTier)
    {
        try
        {
            var updated = await _policyService.SetHostSecurityPolicyAsync(hostId, tier: newTier);
            int idx = _hosts.FindIndex(h => h.Id == updated.Id);
            if (idx >= 0) _hosts[idx] = updated;
            SyncAllViews();
            UpdateShellState();
            ShowToast($"已将「{updated.Name}」安全分级切换为 {HostTierHelper.DisplayName(updated.EffectiveTier)}");
        }
        catch (Exception ex) { ShowToast($"切换安全分级失败: {ex.Message}"); }
    }

    private void OpenEnrollKeyForHost(string hostId)
    {
        var host = _hosts.FirstOrDefault(h => h.Id == hostId);
        if (host is not null)
            OpenAuthAssistant(host);
    }

    private async Task MergeAllCandidatesAsync()
    {
        var suggestions = Services.HostMergeHelper.DetectMergeSuggestions(_hosts);
        if (suggestions.Count == 0) return;
        if (!await ConfirmDialog.ShowConfirmAsync(
                _dialogService,
                "一键合并全部同机多入口",
                $"检测到 {suggestions.Count} 组同机多入口主机，确定全部合并吗？\n合并后将保留主记录并自动按延迟选路。",
                confirmLabel: "合并全部"))
            return;

        int merged = 0;
        var mergedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in suggestions)
        {
            if (mergedIds.Contains(s.Primary.Id) || mergedIds.Contains(s.Secondary.Id)) continue;
            try
            {
                await _client.CallRawAsync("host.merge", new Dictionary<string, object?>
                {
                    ["target"] = s.Primary.Id,
                    ["source"] = s.Secondary.Id
                });
                mergedIds.Add(s.Secondary.Id);
                merged++;
            }
            catch { }
        }
        await ReloadHostsAsync();
        if (merged > 0) ShowToast($"已完成 {merged} 组同机入口合并");
    }

    private async Task RevokeAllJitAsync()
    {
        try
        {
            await _policyService.RevokeAllJitGrantsAsync();
            await AiCenterView.RefreshAsync(notifyPopup: false);
            SyncTrayCompanionStatus();
            ShowToast("已急停撤销全部 AI 临时免审授权 (JIT)");
        }
        catch (Exception ex) { ShowToast($"撤销 JIT 失败: {ex.Message}"); }
    }
}
