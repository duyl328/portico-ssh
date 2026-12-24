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

            if (!string.IsNullOrEmpty(_activeKbiChallengeId) && !activeIds.Contains(_activeKbiChallengeId))
            {
                CancelActiveKbiChallenge();
            }

            if (_activeKbiChallengeId is null)
            {
                var next = challenges.FirstOrDefault(c => !_dismissedKbiIds.Contains(c.ChallengeId));
                if (next is not null)
                    ShowKbiChallengeDialog(next);
            }
        }
        catch { }
    }

    internal string? ActiveKbiChallengeIdForTesting => _activeKbiChallengeId;

    internal bool TryShowKbiChallengeDialogForTesting(KbiChallengeModel challenge)
    {
        if (!string.IsNullOrEmpty(_activeKbiChallengeId))
            return false;

        ShowKbiChallengeDialog(challenge);
        return true;
    }

    internal void CancelActiveKbiChallengeForTesting() => CancelActiveKbiChallenge();

    private void CancelActiveKbiChallenge()
    {
        string? challengeId = _activeKbiChallengeId;
        var cts = Interlocked.Exchange(ref _activeKbiCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            if (IsActiveDialogMatchingKbiChallenge(challengeId))
                _dialogService.TryDismissActiveDialog(Wpf.Ui.Controls.ContentDialogResult.None);
        }
    }

    private bool IsActiveDialogMatchingKbiChallenge(string? challengeId)
    {
        if (string.IsNullOrEmpty(challengeId))
            return false;

        return RootContentDialogHost.Content is Wpf.Ui.Controls.ContentDialog activeDialog
            && activeDialog.Content is KbiChallengeDialogBody kbiBody
            && string.Equals(kbiBody.CurrentChallengeId, challengeId, StringComparison.OrdinalIgnoreCase);
    }

    private void ShowKbiChallengeDialog(KbiChallengeModel challenge)
    {
        if (!string.IsNullOrEmpty(_activeKbiChallengeId)) return;

        _activeKbiChallengeId = challenge.ChallengeId;
        var cts = new CancellationTokenSource();
        _activeKbiCts = cts;

        if (!IsVisible || WindowState == System.Windows.WindowState.Minimized)
            RestoreFromTray();

        _ = PresentKbiChallengeAsync(challenge, cts);
    }

    private async Task PresentKbiChallengeAsync(KbiChallengeModel challenge, CancellationTokenSource cts)
    {
        try
        {
            await KbiChallengeDialog.ShowAsync(
                _dialogService,
                challenge,
                onSubmit: async (id, responses) =>
                {
                    await _policyService.RespondKbiChallengeAsync(id, responses);
                    ShowToast($"已提交「{challenge.HostName}」二次验证");
                },
                onCancel: async id =>
                {
                    _dismissedKbiIds.Add(id);
                    try { await _policyService.CancelKbiChallengeAsync(id); } catch { }
                },
                cancellationToken: cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _telemetry.Logger.Debug("lifecycle", "kbi_dialog.failed", ex.Message, host: challenge.HostName);
        }
        finally
        {
            if (ReferenceEquals(_activeKbiCts, cts))
                _activeKbiCts = null;
            if (string.Equals(_activeKbiChallengeId, challenge.ChallengeId, StringComparison.OrdinalIgnoreCase))
                _activeKbiChallengeId = null;
            cts.Dispose();
            SyncTrayCompanionStatus();
        }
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

    internal ApprovalPopupWindow? ActiveApprovalPopup => _approvalPopup;
    internal bool LastApprovalPopupActivated { get; private set; }

    private void OnNewPendingApproval(ApprovalRecord rec)
    {
        if (_offlineDemoMode || !_prefs.AiApprovalPopupEnabled) return;
        OpenApprovalPopupForRecord(rec, userInitiated: false);
    }

    private void OpenApprovalPopupForRecord(ApprovalRecord rec, bool userInitiated)
    {
        if (_offlineDemoMode) return;
        ShowOrEnqueueApprovalPopup(rec, userInitiated);
    }

    internal void ShowOrEnqueueApprovalPopup(ApprovalRecord rec, bool userInitiated)
    {
        if (_approvalPopup is { IsVisible: true } existing)
        {
            existing.EnqueueApproval(rec, focusNew: userInitiated);
            LastApprovalPopupActivated = userInitiated;
            if (userInitiated)
                existing.Activate();
            return;
        }

        _approvalPopupOpen = true;
        var popup = new ApprovalPopupWindow(rec);
        _approvalPopup = popup;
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
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_approvalPopup, popup))
                _approvalPopup = null;
            _approvalPopupOpen = false;
        };
        popup.Show();
        LastApprovalPopupActivated = userInitiated;
        if (userInitiated)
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

    private void RequestExplicitExit() => _ = RequestExplicitExitAsync();

    private async Task RequestExplicitExitAsync()
    {
        if (_terminalView.HasRunningSessions && _prefs.ConfirmCloseRunningTerminal)
        {
            RestoreFromTray();
            await ConfirmAndQuitAsync(
                $"当前仍有 {_terminalView.RunningSessionCount} 个活跃的 SSH 终端会话正在运行。\n确定要退出并断开这些会话吗？（后台 porticod 守护进程将继续运行）");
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
            e.Cancel = true;
            _ = ConfirmAndQuitAsync(
                $"当前仍有 {_terminalView.RunningSessionCount} 个活跃的 SSH 终端会话正在运行。\n确定要退出并断开吗？");
        }
    }

    internal async Task<bool> ConfirmAndQuitAsync(string message)
    {
        if (_exitConfirmInProgress) return false;
        _exitConfirmInProgress = true;
        try
        {
            bool confirmed = await ConfirmDialog.ShowConfirmAsync(
                _dialogService,
                "退出 Portico",
                message,
                confirmLabel: "退出并断开",
                isDestructive: true);
            if (confirmed)
            {
                _forceQuit = true;
                Close();
            }
            return confirmed;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _telemetry.Logger.Debug("lifecycle", "exit_confirm.failed", ex.Message);
            return false;
        }
        finally
        {
            _exitConfirmInProgress = false;
        }
    }
}
