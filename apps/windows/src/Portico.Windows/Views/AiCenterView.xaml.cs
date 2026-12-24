using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class AiCenterView : UserControl
{
    private const long DefaultJitTtlSecs = 900;

    private DaemonClient? _client;
    private IFluentDialogService? _dialogService;
    private bool _suppressPolicyEvent;
    private readonly HashSet<string> _notifiedPendingIds = new(StringComparer.Ordinal);
    private List<JitGrantModel> _jitGrants = new();
    private readonly List<JitCountdownTarget> _jitCountdownTargets = new();
    private readonly List<ApprovalCountdownTarget> _approvalCountdownTargets = new();
    private readonly DispatcherTimer _liveTimer;
    private ulong? _lastTotalCalls;

    public bool HasActiveWork { get; private set; }
    public int ActiveJitCount => _jitGrants.Count(g => g.IsActive);
    public event Action<string>? ToastRequested;
    public event Action<int>? PendingCountChanged;
    public event Action<ApprovalRecord>? NewPendingApprovalArrived;
    public event Action<ApprovalRecord>? OpenApprovalPopupRequested;
    public event Action<ulong>? TotalCallsChanged;
    public event Action? JitChanged;

    public AiCenterView()
    {
        InitializeComponent();
        SetPolicyMode("guard_high_risk");

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _liveTimer.Tick += OnLiveTimerTick;

        Loaded += (_, _) => UpdateLiveTimerState();
        Unloaded += (_, _) => _liveTimer.Stop();
    }

    public void Attach(DaemonClient client, IFluentDialogService? dialogService = null)
    {
        _client = client;
        _dialogService = dialogService;
    }

    private IFluentDialogService? ResolveDialogService() =>
        _dialogService ?? (Window.GetWindow(this) as MainWindow)?.DialogService;

    public void SetJitGrants(IReadOnlyList<JitGrantModel> grants)
    {
        _jitGrants = grants?.Where(g => g.IsActive).ToList() ?? new List<JitGrantModel>();
        RenderJitGrants();
    }

    public void SetDaemonStatus(DaemonStatus? status)
    {
        int activeAsyncJobs = status?.ActiveAsyncJobs ?? 0;
        if (activeAsyncJobs > 0)
        {
            TxtAsyncJobs.Text = $"后台异步任务: {activeAsyncJobs}";
            AsyncJobsPill.Visibility = Visibility.Visible;
        }
        else
        {
            AsyncJobsPill.Visibility = Visibility.Collapsed;
        }
    }

    public void LoadFixture(string mode, List<ApprovalRecord> approvals, AiActivitySnapshot activity)
    {
        SetPolicyMode(mode);
        RenderApprovals(approvals, notifyNew: false);
        RenderActivity(activity);
    }

    public void LoadAgentsFixture(List<DetectedAgentInfo> agents) => RenderAgents(agents);

    public async Task RefreshAsync(bool notifyPopup = true)
    {
        if (_client is null) return;
        int pendingCount = 0;
        try
        {
            var approvals = await _client.CallAsync<List<ApprovalRecord>>(
                "approval.list",
                new Dictionary<string, object?> { ["only_pending"] = false });
            RenderApprovals(approvals, notifyNew: notifyPopup);
            pendingCount = approvals.Count(a => a.State.Equals("pending", StringComparison.OrdinalIgnoreCase));
            PendingCountChanged?.Invoke(pendingCount);
        }
        catch { }

        int activeSessionCount = 0;
        try
        {
            var snap = await _client.CallAsync<AiActivitySnapshot>(
                "ai.activity",
                new Dictionary<string, object?> { ["limit"] = 60 });
            RenderActivity(snap);
            activeSessionCount = snap.ActiveSessions.Count;
            if (_lastTotalCalls is not null && snap.TotalCalls != _lastTotalCalls.Value)
                TotalCallsChanged?.Invoke(snap.TotalCalls);
            _lastTotalCalls = snap.TotalCalls;
        }
        catch { }

        // Gracefully poll active JIT grants (older daemons without jit.list are ignored silently).
        try
        {
            var grants = await _client.CallAsync<List<JitGrantModel>>(
                "jit.list",
                new Dictionary<string, object?> { ["include_inactive"] = false },
                TimeSpan.FromSeconds(4));
            SetJitGrants(grants);
        }
        catch { }

        HasActiveWork = pendingCount > 0 || activeSessionCount > 0 || _jitGrants.Any(g => g.IsActive);

        try
        {
            JsonNode? pol = await _client.CallRawAsync("config.ai_approval.get");
            string mode = pol?["mode"]?.GetValue<string>() ?? "guard_high_risk";
            SetPolicyMode(mode);
        }
        catch { }

        if (TabAgents.IsChecked == true)
            await RefreshAgentsAsync();
    }

    private async Task RefreshAgentsAsync()
    {
        if (_client is null) return;
        try
        {
            var agents = await _client.CallAsync<List<DetectedAgentInfo>>("agent.detect");
            RenderAgents(agents);
        }
        catch { }
    }

    private void SetPolicyMode(string mode)
    {
        _suppressPolicyEvent = true;
        try
        {
            for (int i = 0; i < PolicyModeCombo.Items.Count; i++)
            {
                if (PolicyModeCombo.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
                {
                    PolicyModeCombo.SelectedIndex = i;
                    return;
                }
            }
            PolicyModeCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressPolicyEvent = false;
        }
    }

    private void UpdateLiveTimerState()
    {
        bool needsTick = _jitGrants.Any(g => g.IsActive) || _approvalCountdownTargets.Count > 0;
        if (needsTick && IsLoaded)
        {
            if (!_liveTimer.IsEnabled)
                _liveTimer.Start();
        }
        else if (!needsTick && _liveTimer.IsEnabled)
        {
            _liveTimer.Stop();
        }
    }

    private void OnLiveTimerTick(object? sender, EventArgs e)
    {
        if (_jitGrants.Count > 0)
        {
            int beforeCount = _jitGrants.Count;
            var active = _jitGrants.Where(g => g.IsActive).ToList();
            if (active.Count != beforeCount)
            {
                _jitGrants = active;
                RenderJitGrants();
            }
            else if (active.Count == 1)
            {
                JitInfoBar.Message = AiCenterApprovalsBuilder.BuildSingleJitSummary(active[0]);
            }
            else if (active.Count > 1)
            {
                JitInfoBar.Message = AiCenterApprovalsBuilder.BuildMultiJitSummary(active);
                foreach (var target in _jitCountdownTargets)
                    target.Label.Text = target.Grant.RemainingText;
            }
        }

        foreach (var target in _approvalCountdownTargets)
        {
            int rem = AiCenterApprovalsBuilder.ComputeRemainingSeconds(target.DeadlineUtc, target.Record.CountdownSecs ?? 0);
            target.Label.Text = $"倒计时 {rem}s";
        }

        UpdateLiveTimerState();
    }

    private void RenderJitGrants()
    {
        if (!IsInitialized || JitGrantsBanner is null || JitInfoBar is null || JitGrantsPanel is null) return;

        _jitCountdownTargets.Clear();
        JitGrantsPanel.Children.Clear();

        var active = _jitGrants.Where(g => g.IsActive).ToList();
        if (active.Count == 0)
        {
            JitGrantsPanel.Visibility = Visibility.Collapsed;
            JitGrantsBanner.Visibility = Visibility.Collapsed;
            UpdateLiveTimerState();
            return;
        }

        JitGrantsBanner.Visibility = Visibility.Visible;
        JitInfoBar.IsOpen = true;
        JitInfoBar.Title = $"生效中的临时免审授权 (JIT) · {active.Count} 项生效";

        if (active.Count == 1)
        {
            JitInfoBar.Message = AiCenterApprovalsBuilder.BuildSingleJitSummary(active[0]);
            JitGrantsPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            JitInfoBar.Message = AiCenterApprovalsBuilder.BuildMultiJitSummary(active);
            JitGrantsPanel.Visibility = Visibility.Visible;
            for (int i = 0; i < active.Count; i++)
            {
                var divider = new Border { Height = 1, Margin = new Thickness(0, i == 0 ? 0 : 6, 0, 2) };
                divider.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
                JitGrantsPanel.Children.Add(divider);

                var row = AiCenterApprovalsBuilder.BuildJitGrantDetailRow(active[i], RevokeJitAsync, out var target);
                _jitCountdownTargets.Add(target);
                JitGrantsPanel.Children.Add(row);
            }
        }

        UpdateLiveTimerState();
    }

    private void RenderApprovals(List<ApprovalRecord> records, bool notifyNew)
    {
        ApprovalsPanel.Children.Clear();
        _approvalCountdownTargets.Clear();

        var pending = records.Where(r => r.State.Equals("pending", StringComparison.OrdinalIgnoreCase)).ToList();
        TxtApprovalsTitle.Text = $"待审批请求（{pending.Count}）";

        if (notifyNew)
        {
            foreach (var p in pending)
            {
                if (_notifiedPendingIds.Add(p.Id))
                    NewPendingApprovalArrived?.Invoke(p);
            }
        }

        if (records.Count == 0)
        {
            ApprovalsPanel.Children.Add(AiCenterUiPrimitives.BuildEmptyCard("当前没有待确认或近期审批记录。"));
            UpdateLiveTimerState();
            return;
        }

        var callbacks = new ApprovalCardCallbacks(
            OnOpenSudoPopup: OpenSudoApprovalPopup,
            OnDecide: DecideAsync,
            OnDecideWithJit: id => DecideWithJitAsync(id, DefaultJitTtlSecs),
            OnHandover: HandoverAsync);

        foreach (var rec in records.Take(20))
        {
            var card = AiCenterApprovalsBuilder.BuildApprovalCard(rec, callbacks, out var countdownTarget);
            if (countdownTarget is not null)
                _approvalCountdownTargets.Add(countdownTarget);
            ApprovalsPanel.Children.Add(card);
        }

        UpdateLiveTimerState();
    }

    private void OpenSudoApprovalPopup(ApprovalRecord rec)
    {
        if (OpenApprovalPopupRequested is not null)
        {
            OpenApprovalPopupRequested.Invoke(rec);
            return;
        }

        if (_client is null) return;
        var svc = new SecurityPolicyService(_client);
        var popup = new ApprovalPopupWindow(rec) { Owner = Window.GetWindow(this) };
        popup.ApproveRequested += async id => await DecideAsync(id, true);
        popup.RejectRequested += async id => await DecideAsync(id, false);
        popup.HandoverRequested += async id => await HandoverAsync(id);
        popup.ApproveWithJitRequested += async (id, ttl) => await DecideWithJitAsync(id, ttl);
        popup.ApproveSudoPasswordRequested += async (id, password, save) =>
        {
            await svc.ApproveSudoWithPasswordAsync(id, password, save);
            ToastRequested?.Invoke("已使用 sudo 凭据批准执行");
            await RefreshAsync(notifyPopup: false);
        };
        popup.LearnRuleRequested += async (hostName, pattern, effect) =>
        {
            await svc.AddScopedPolicyRuleAsync(pattern, "controlled", "从审批弹窗记住自动放行", PolicyScopeModel.ForHost(hostName), effect);
            ToastRequested?.Invoke($"已添加主机级规则「{pattern}」");
        };
        popup.Show();
    }

    private void RenderAgents(List<DetectedAgentInfo> agents)
    {
        AgentsPanel.Children.Clear();
        if (agents.Count == 0)
        {
            AgentsPanel.Children.Add(AiCenterUiPrimitives.BuildEmptyCard("未检测到本机已安装的 AI Agent，或尚未连接守护进程。"));
            return;
        }

        foreach (var ag in agents)
        {
            AgentsPanel.Children.Add(AiCenterApprovalsBuilder.BuildAgentCard(ag, ids => InstallAgentAsync(ids)));
        }
    }

    private async Task BookmarkEventCommandAsync(AiActivityEvent ev)
    {
        if (_client is null) return;
        var dialogService = ResolveDialogService();
        if (dialogService is null) return;
        string suggested = string.IsNullOrWhiteSpace(ev.Host) ? "ai-cmd" : $"ai-{ev.Host}";
        string? name = await TextPromptDialog.ShowAsync(
            dialogService,
            "收藏为原子指令",
            $"模板：{ev.Command}\n请输入指令名称:",
            initial: suggested,
            requireNonEmpty: true);
        if (string.IsNullOrWhiteSpace(name)) return;
        string trimmed = name.Trim();
        try
        {
            await _client.CallRawAsync("cmd.add", new Dictionary<string, object?>
            {
                ["name"] = trimmed,
                ["command_template"] = ev.Command,
                ["description"] = CommandSuggestionItem.ResolveCommandPurpose(ev.Command, ev.Task),
                ["risk_level"] = "read_only",
                ["target_tags"] = new[] { "ai" }
            });
            ToastRequested?.Invoke($"已收藏原子指令「{trimmed}」");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"收藏失败: {ex.Message}"); }
    }

    private async Task MarkEventHighRiskAsync(AiActivityEvent ev)
    {
        if (_client is null || string.IsNullOrWhiteSpace(ev.Command)) return;
        string token = ev.Command.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (string.IsNullOrWhiteSpace(token)) return;
        try
        {
            await _client.CallRawAsync("cmd.policy_add", new Dictionary<string, object?>
            {
                ["pattern"] = token,
                ["risk_level"] = "high_risk",
                ["reason"] = "在 AI 审计记录中一键标记为 L3 高危"
            });
            ToastRequested?.Invoke($"已将「{token}」加入 L3 高危安全策略");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"添加策略失败: {ex.Message}"); }
    }

    public static Dictionary<string, object?> BuildAgentInstallPayload(List<string>? agentIds, bool includeMcp = true)
    {
        var args = new Dictionary<string, object?> { ["include_mcp"] = includeMcp };
        if (agentIds is not null && agentIds.Count > 0)
            args["targets"] = agentIds;
        return args;
    }

    private async Task InstallAgentAsync(List<string>? agentIds)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("agent.install", BuildAgentInstallPayload(agentIds, includeMcp: true));
            ToastRequested?.Invoke("已完成 Skill 与 MCP 增量同步");
            await RefreshAgentsAsync();
        }
        catch (Exception ex) { ToastRequested?.Invoke($"同步失败: {ex.Message}"); }
    }

    public async Task DecideAsync(string id, bool approve)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("approval.decide", new Dictionary<string, object?> { ["id"] = id, ["approve"] = approve });
            ToastRequested?.Invoke(approve ? "已批准 AI 请求" : "已拒绝 AI 请求");
            await RefreshAsync(notifyPopup: false);
        }
        catch (Exception ex) { ToastRequested?.Invoke($"审批提交失败: {ex.Message}"); }
    }

    public async Task DecideWithJitAsync(string id, long ttlSecs = DefaultJitTtlSecs)
    {
        if (_client is null) return;
        try
        {
            var svc = new SecurityPolicyService(_client);
            await svc.DecideApprovalWithJitAsync(id, ttlSecs);
            ToastRequested?.Invoke($"已批准请求并授予 {ttlSecs / 60} 分钟临时免审 (JIT)");
            JitChanged?.Invoke();
            await RefreshAsync(notifyPopup: false);
        }
        catch (Exception ex) { ToastRequested?.Invoke($"JIT 授权失败: {ex.Message}"); }
    }

    public async Task RevokeJitAsync(string grantId)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("jit.revoke", new Dictionary<string, object?> { ["id"] = grantId });
            _jitGrants.RemoveAll(g => string.Equals(g.Id, grantId, StringComparison.Ordinal));
            RenderJitGrants();
            JitChanged?.Invoke();
            ToastRequested?.Invoke("已撤销该临时免审授权 (JIT)");
            await RefreshAsync(notifyPopup: false);
        }
        catch (Exception ex) { ToastRequested?.Invoke($"撤销 JIT 失败: {ex.Message}"); }
    }

    public async Task RevokeAllJitAsync()
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("jit.revoke_all");
            _jitGrants.Clear();
            RenderJitGrants();
            JitChanged?.Invoke();
            ToastRequested?.Invoke("已急停并撤销全部临时免审授权 (JIT)");
            await RefreshAsync(notifyPopup: false);
        }
        catch (Exception ex) { ToastRequested?.Invoke($"撤销全部 JIT 失败: {ex.Message}"); }
    }

    public async Task HandoverAsync(string id)
    {
        if (_client is null) return;
        try
        {
            await _client.CallRawAsync("approval.handover", new Dictionary<string, object?> { ["id"] = id, ["terminal"] = "windows_terminal" });
            ToastRequested?.Invoke("已移交至 Windows Terminal 人工接管");
            await RefreshAsync(notifyPopup: false);
        }
        catch (Exception ex) { ToastRequested?.Invoke($"终端接管失败: {ex.Message}"); }
    }

    private async void OnAiTabChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || ActivityTabGrid is null || AgentsTabCard is null || BtnClearLog is null) return;
        bool showAgents = TabAgents.IsChecked == true;
        ActivityTabGrid.Visibility = showAgents ? Visibility.Collapsed : Visibility.Visible;
        AgentsTabCard.Visibility = showAgents ? Visibility.Visible : Visibility.Collapsed;
        BtnClearLog.Visibility = showAgents ? Visibility.Collapsed : Visibility.Visible;
        if (showAgents)
            await RefreshAgentsAsync();
    }

    private async void OnPolicyComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPolicyEvent || _client is null) return;
        if (PolicyModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string mode) return;
        try
        {
            await _client.CallRawAsync("config.ai_approval.set", new Dictionary<string, object?> { ["mode"] = mode });
            ToastRequested?.Invoke($"AI 审批策略已切换为 {item.Content}");
        }
        catch (Exception ex) { ToastRequested?.Invoke($"策略更新失败: {ex.Message}"); }
    }

    private async void OnRevokeAllJitClick(object sender, RoutedEventArgs e) => await RevokeAllJitAsync();
    private async void OnInstallAllAgentsClick(object sender, RoutedEventArgs e) => await InstallAgentAsync(null);

    private async void OnClearActivityClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        try { await _client.CallRawAsync("ai.activity_clear"); await RefreshAsync(notifyPopup: false); }
        catch { }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync(notifyPopup: false);
}
