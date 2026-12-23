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
                    _telemetry.Logger.Info("lifecycle", "vault.auto_unlocked", $"method={method}");
                }
                catch (Exception ex)
                {
                    _vaultUnlocked = false;
                    _telemetry.Logger.Warn("lifecycle", "vault.auto_unlock_failed", ex.Message);
                }
            }
            else
            {
                _vaultUnlocked = status.VaultUnlocked;
            }

            await ReloadHostsAsync();
            await LoadCachedSnapshotsAsync();
            await AiCenterView.RefreshAsync(notifyPopup: false);
            AdjustApprovalTimerInterval();
            _ = ProbeAllAsync();
        }
        catch (Exception ex)
        {
            _telemetry.Logger.Exception("lifecycle", "bootstrap.failed", ex);
            ShowToast($"守护进程启动异常: {ex.Message}");
        }
    }

    private async Task LoadCachedSnapshotsAsync()
    {
        try
        {
            var cached = await _client.CallAsync<List<HostSnapshot>>("host.snapshots", null, TimeSpan.FromSeconds(5));
            if (cached.Count > 0)
            {
                foreach (var s in cached) _snapshots[s.HostId] = s;
                SyncAllViews();
                UpdateShellState();
            }
        }
        catch (Exception ex)
        {
            _telemetry.Logger.Warn("ipc", "snapshots.cache_load_failed", ex.Message);
        }
    }

    private async Task HandleSystemResumeAsync()
    {
        if (!_prefs.AutoReconnectOnWake)
        {
            _telemetry.Logger.Debug("lifecycle", "power.resume_skipped", "AutoReconnectOnWake is disabled");
            return;
        }
        _telemetry.Logger.Info("lifecycle", "power.resume_reconnect_start", "Resetting SSH pool and reconnecting tunnels");
        try { await _client.CallRawAsync("daemon.reset_pool"); }
        catch (Exception ex) { _telemetry.Logger.Warn("lifecycle", "power.reset_pool_failed", ex.Message); }
        await Task.Delay(2000);
        try { await _client.CallRawAsync("tunnel.reconnect_all", null, TimeSpan.FromSeconds(15)); }
        catch (Exception ex) { _telemetry.Logger.Warn("lifecycle", "power.tunnel_reconnect_failed", ex.Message); }
        await ProbeAllAsync();
        _telemetry.Logger.Info("lifecycle", "power.resume_reconnect_done", "Wake recovery finished");
        ShowToast("休眠唤醒后已自动恢复 SSH 连接池与持久转发规则");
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

    private void AdjustApprovalTimerInterval()
    {
        var desired = (_pendingApprovalCount > 0 || _pendingKbiCount > 0 || AiCenterView.HasActiveWork)
            ? TimeSpan.FromMilliseconds(800)
            : TimeSpan.FromSeconds(5);
        if (_approvalTimer.Interval != desired)
            _approvalTimer.Interval = desired;
    }

    private async Task SendWatcherHeartbeatAsync()
    {
        if (_offlineDemoMode) return;
        try
        {
            await _policyService.SendWatcherHeartbeatAsync(_watcherId, Environment.ProcessId, ttlSecs: 15);
        }
        catch { }
    }

    private void SyncTrayCompanionStatus()
    {
        if (!_trayService.IsAttached) return;
        int online = _hosts.Count(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable && string.IsNullOrWhiteSpace(s.Error));
        _trayService.UpdateCompanionStatus(online, _hosts.Count, _pendingApprovalCount, _pendingKbiCount, AiCenterView.ActiveJitCount);
    }

    private async Task PollKbiChallengesAsync()
    {
        if (_offlineDemoMode) return;
        try
        {
            var challenges = await _policyService.ListKbiChallengesAsync();
            _pendingKbiCount = challenges.Count;
            var activeIds = challenges.Select(c => c.ChallengeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _dismissedKbiIds.RemoveWhere(id => !activeIds.Contains(id));

            if (_activeKbiDialog is not null &&
                !string.IsNullOrEmpty(_activeKbiDialog.CurrentChallengeId) &&
                !activeIds.Contains(_activeKbiDialog.CurrentChallengeId))
            {
                try { _activeKbiDialog.Close(); } catch { }
                _activeKbiDialog = null;
            }

            if (_activeKbiDialog is null)
            {
                var next = challenges.FirstOrDefault(c => !_dismissedKbiIds.Contains(c.ChallengeId));
                if (next is not null)
                    ShowKbiChallengeDialog(next);
            }
        }
        catch { }
    }

    private void ShowKbiChallengeDialog(KbiChallengeModel challenge)
    {
        if (_activeKbiDialog is not null) return;
        var dlg = new KbiChallengeDialog(challenge);
        if (IsVisible && WindowState != System.Windows.WindowState.Minimized)
            dlg.Owner = this;

        dlg.SubmitRequested += async (id, responses) =>
        {
            await _policyService.RespondKbiChallengeAsync(id, responses);
            ShowToast($"已提交「{challenge.HostName}」二次验证");
        };
        dlg.CancelRequested += async id =>
        {
            _dismissedKbiIds.Add(id);
            try { await _policyService.CancelKbiChallengeAsync(id); } catch { }
        };
        dlg.Closed += (_, _) =>
        {
            _activeKbiDialog = null;
            SyncTrayCompanionStatus();
        };
        _activeKbiDialog = dlg;
        dlg.Show();
        dlg.Activate();
    }

    private async Task AdaptiveApprovalPollAsync()
    {
        if (_approvalPollInFlight) return;
        _approvalPollInFlight = true;
        try
        {
            await AiCenterView.RefreshAsync(notifyPopup: _prefs.AiApprovalPopupEnabled);
            await PollKbiChallengesAsync();
            try
            {
                var dStatus = await _client.CallAsync<DaemonStatus>("daemon.status", null, TimeSpan.FromSeconds(2));
                AiCenterView.SetDaemonStatus(dStatus);
            }
            catch { }
            SyncTrayCompanionStatus();
            AdjustApprovalTimerInterval();
            if (_inspectingHostId is not null && _hostDetailTab == "files")
                await FilesView.RefreshTransfersAsync();
        }
        catch (Exception ex)
        {
            _telemetry.Logger.Debug("ipc", "approval.poll_failed", ex.Message);
        }
        finally { _approvalPollInFlight = false; }
    }

    private async Task FocusAwareAutoRefreshTickAsync()
    {
        if (_offlineDemoMode || !_prefs.AutoRefreshEnabled || _autoRefreshInFlight) return;
        if (!IsVisible || !IsActive || WindowState == System.Windows.WindowState.Minimized) return;
        if (_approvalPopupOpen || _fullScreenTerminalId is not null) return;
        if (_hosts.Count == 0) return;

        var now = DateTime.UtcNow;

        if (_inspectingHostId is not null && _hostDetailTab == "overview")
        {
            int intervalSec = _prefs.DetailRefreshSeconds;
            if (intervalSec <= 0 || (now - _lastDetailRefreshUtc).TotalSeconds < intervalSec) return;
            // Pause auto-refresh when host has a fingerprint conflict or pending auth guidance.
            if (_snapshots.TryGetValue(_inspectingHostId, out var curSnap) &&
                (curSnap.AuthGuidance is not null || FingerprintMismatchInfo.Parse(curSnap.Error) is not null))
                return;

            _autoRefreshInFlight = true;
            _lastDetailRefreshUtc = now;
            try { await ProbeSingleHostAsync(_inspectingHostId, silent: true); }
            finally { _autoRefreshInFlight = false; }
            return;
        }

        if (_inspectingHostId is null && _activeSection == "containers")
        {
            int intervalSec = _prefs.ContainerRefreshSeconds;
            if (intervalSec <= 0 || (now - _lastContainerRefreshUtc).TotalSeconds < intervalSec) return;
            _autoRefreshInFlight = true;
            _lastContainerRefreshUtc = now;
            try { await ProbeOnlineHostsQuietlyAsync(); }
            finally { _autoRefreshInFlight = false; }
            return;
        }

        if (_inspectingHostId is null && _activeSection == "status")
        {
            int onlineInterval = _prefs.OverviewRefreshSeconds;
            int offlineInterval = _prefs.OfflineBackoffSeconds;
            bool dueOnline = onlineInterval > 0 && (now - _lastOverviewRefreshUtc).TotalSeconds >= onlineInterval;
            bool dueOffline = offlineInterval > 0 && (now - _lastOfflineRefreshUtc).TotalSeconds >= offlineInterval;
            if (!dueOnline && !dueOffline) return;

            _autoRefreshInFlight = true;
            if (dueOnline) _lastOverviewRefreshUtc = now;
            if (dueOffline) _lastOfflineRefreshUtc = now;
            try
            {
                if (dueOffline)
                {
                    var snaps = await _client.CallAsync<List<HostSnapshot>>("host.probe_all", null, TimeSpan.FromSeconds(30));
                    foreach (var s in snaps) _snapshots[s.HostId] = s;
                    SyncAllViews();
                    UpdateShellState();
                }
                else
                {
                    await ProbeOnlineHostsQuietlyAsync();
                }
            }
            catch (Exception ex)
            {
                _telemetry.Logger.Debug("ipc", "auto_refresh.overview_failed", ex.Message);
            }
            finally { _autoRefreshInFlight = false; }
        }
    }

    private async Task ProbeOnlineHostsQuietlyAsync()
    {
        var onlineIds = _hosts
            .Where(h => _snapshots.TryGetValue(h.Id, out var s) && s.Reachable)
            .Select(h => h.Id)
            .ToList();
        if (onlineIds.Count == 0) return;

        using var sem = new SemaphoreSlim(4);
        var tasks = onlineIds.Select(async id =>
        {
            await sem.WaitAsync();
            try
            {
                var snap = await _client.CallAsync<HostSnapshot>("host.snapshot",
                    new Dictionary<string, object?> { ["host"] = id }, TimeSpan.FromSeconds(18));
                Dispatcher.Invoke(() => _snapshots[snap.HostId] = snap);
            }
            catch { }
            finally { sem.Release(); }
        });
        await Task.WhenAll(tasks);
        SyncAllViews();
        UpdateShellState();
    }

    private void OnNewPendingApproval(ApprovalRecord rec)
    {
        if (_offlineDemoMode || !_prefs.AiApprovalPopupEnabled) return;
        OpenApprovalPopupForRecord(rec, userInitiated: false);
    }

    private void OpenApprovalPopupForRecord(ApprovalRecord rec, bool userInitiated)
    {
        if (_offlineDemoMode || (!userInitiated && _approvalPopupOpen)) return;
        _approvalPopupOpen = true;
        var popup = new ApprovalPopupWindow(rec);
        popup.ApproveRequested += async id => await AiCenterView.DecideAsync(id, true);
        popup.RejectRequested += async id => await AiCenterView.DecideAsync(id, false);
        popup.HandoverRequested += async id => await AiCenterView.HandoverAsync(id);
        popup.ApproveWithJitRequested += async (id, ttl) =>
        {
            await _policyService.DecideApprovalWithJitAsync(id, ttlSecs: ttl);
            await AiCenterView.RefreshAsync(notifyPopup: false);
            SyncTrayCompanionStatus();
            ShowToast($"已批准并授予 {ttl / 60} 分钟临时免审 (JIT)");
        };
        popup.ApproveSudoPasswordRequested += async (id, password, saveForSubsequent) =>
        {
            await _policyService.ApproveSudoWithPasswordAsync(id, password, saveForSubsequent);
            await AiCenterView.RefreshAsync(notifyPopup: false);
            ShowToast(saveForSubsequent ? "已授权执行 sudo 并加密保存凭据至密钥库" : "已授权执行受控 sudo 命令");
        };
        popup.LearnRuleRequested += async (hostName, pattern, effect) =>
        {
            try
            {
                await _policyService.AddScopedPolicyRuleAsync(
                    pattern,
                    "controlled",
                    "从桌面审批弹窗记住",
                    PolicyScopeModel.ForHost(hostName),
                    effect);
                _ = CommandsView.RefreshAsync();
            }
            catch (Exception ex)
            {
                _telemetry.Logger.Exception("ui", "approval.learn_rule_failed", ex, host: hostName, context: $"pattern={pattern}");
                ShowToast($"记住规则失败: {ex.Message}");
            }
        };
        popup.Closed += (_, _) => _approvalPopupOpen = false;
        popup.Show();
        popup.Activate();
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == System.Windows.WindowState.Minimized)
            WindowState = System.Windows.WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void RequestExplicitExit()
    {
        if (_terminalView.HasRunningSessions && _prefs.ConfirmCloseRunningTerminal)
        {
            RestoreFromTray();
            if (!ConfirmDialog.ShowConfirm(this, "退出 Portico",
                    $"当前仍有 {_terminalView.RunningSessionCount} 个活跃的 SSH 终端会话正在运行。\n确定要退出并断开这些会话吗？（后台 porticod 守护进程将继续运行）",
                    confirmLabel: "退出并断开", isDestructive: true))
                return;
        }
        _forceQuit = true;
        Close();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_offlineDemoMode || _forceQuit) return;
        if (_prefs.MinimizeToTrayOnClose && _trayService.IsAttached)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        if (_terminalView.HasRunningSessions && _prefs.ConfirmCloseRunningTerminal)
        {
            if (!ConfirmDialog.ShowConfirm(this, "退出 Portico",
                    $"当前仍有 {_terminalView.RunningSessionCount} 个活跃的 SSH 终端会话正在运行。\n确定要退出并断开吗？",
                    confirmLabel: "退出并断开", isDestructive: true))
            {
                e.Cancel = true;
            }
        }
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

    private async Task MergeHostsAsync(HostItem primary, HostItem secondary)
    {
        if (!ConfirmDialog.ShowConfirm(this, "合并同机多入口",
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
        var dlg = new QuickJumpDialog(_hosts, _snapshots) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        if (!string.IsNullOrEmpty(dlg.SelectedCommandId))
        {
            ExecuteCommandPaletteAction(dlg.SelectedCommandId);
            return;
        }

        if (dlg.ChosenHost is not null)
        {
            switch (dlg.SelectedAction)
            {
                case QuickJumpAction.Files:
                    OpenHostDetail(dlg.ChosenHost.Id, "files");
                    break;
                case QuickJumpAction.Detail:
                    OpenHostDetail(dlg.ChosenHost.Id, "overview");
                    break;
                default:
                    if (dlg.OpenTerminal) _ = OpenDockedTerminalForHostAsync(dlg.ChosenHost);
                    else OpenHostDetail(dlg.ChosenHost.Id, "overview");
                    break;
            }
        }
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

    private void OpenOnePasswordImportDialog()
    {
        var dlg = new OnePasswordImportDialog(_client) { Owner = this };
        dlg.ShowDialog();
        if (dlg.ImportedCount > 0)
        {
            ShowToast($"已从 1Password 导入 {dlg.ImportedCount} 个 SSH 密钥至密钥库");
            _ = VaultView.RefreshAsync();
        }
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
        if (!ConfirmDialog.ShowConfirm(this, "一键合并全部同机多入口",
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
