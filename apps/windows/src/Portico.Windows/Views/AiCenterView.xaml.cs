using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Portico.Windows.Controls;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class AiCenterView : UserControl
{
    private const long DefaultJitTtlSecs = 900;

    private DaemonClient? _client;
    private bool _suppressPolicyEvent;
    private readonly HashSet<string> _notifiedPendingIds = new();
    private List<JitGrantModel> _jitGrants = new();
    private readonly DispatcherTimer _jitCountdownTimer;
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

        _jitCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _jitCountdownTimer.Tick += (_, _) =>
        {
            if (_jitGrants.Count == 0)
            {
                _jitCountdownTimer.Stop();
                return;
            }
            RenderJitGrants();
        };
        Loaded += (_, _) =>
        {
            if (_jitGrants.Any(g => g.IsActive) && !_jitCountdownTimer.IsEnabled)
                _jitCountdownTimer.Start();
        };
        Unloaded += (_, _) => _jitCountdownTimer.Stop();
    }

    public void Attach(DaemonClient client) => _client = client;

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

    public async Task RefreshAsync(bool notifyPopup = true)
    {
        if (_client is null) return;
        int pendingCount = 0;
        try
        {
            var approvals = await _client.CallAsync<List<ApprovalRecord>>("approval.list", new Dictionary<string, object?> { ["only_pending"] = false });
            RenderApprovals(approvals, notifyNew: notifyPopup);
            pendingCount = approvals.Count(a => a.State.Equals("pending", StringComparison.OrdinalIgnoreCase));
            PendingCountChanged?.Invoke(pendingCount);
        }
        catch { }

        int activeSessionCount = 0;
        try
        {
            var snap = await _client.CallAsync<AiActivitySnapshot>("ai.activity", new Dictionary<string, object?> { ["limit"] = 60 });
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
                if (PolicyModeCombo.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), mode, StringComparison.OrdinalIgnoreCase))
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

    private void RenderJitGrants()
    {
        if (!IsInitialized || JitGrantsCard is null || JitGrantsPanel is null) return;

        var active = _jitGrants.Where(g => g.IsActive).ToList();
        if (active.Count == 0)
        {
            JitGrantsPanel.Children.Clear();
            JitGrantsCard.Visibility = Visibility.Collapsed;
            _jitCountdownTimer.Stop();
            return;
        }

        JitGrantsCard.Visibility = Visibility.Visible;
        TxtJitCount.Text = $"{active.Count} 项生效";
        if (!_jitCountdownTimer.IsEnabled && IsLoaded)
            _jitCountdownTimer.Start();

        JitGrantsPanel.Children.Clear();
        for (int i = 0; i < active.Count; i++)
        {
            var grant = active[i];
            if (i > 0)
            {
                var divider = new Border { Height = 1, Margin = new Thickness(0, 7, 0, 7) };
                divider.SetResourceReference(Border.BackgroundProperty, "CardDividerBrush");
                JitGrantsPanel.Children.Add(divider);
            }

            var row = new DockPanel();

            var btnRevoke = new Wpf.Ui.Controls.Button
            {
                Content = "撤销",
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(10, 3.5, 10, 3.5),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            btnRevoke.Click += async (_, _) => await RevokeJitAsync(grant.Id);
            DockPanel.SetDock(btnRevoke, Dock.Right);
            row.Children.Add(btnRevoke);

            var info = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            var metaLine = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var scopePill = BuildTonePill(grant.Scope.DisplayLabel, "muted");
            scopePill.Margin = new Thickness(0, 0, 6, 2);
            metaLine.Children.Add(scopePill);

            var remainingPill = BuildTonePill(grant.RemainingText, "warning");
            remainingPill.Margin = new Thickness(0, 0, 6, 2);
            metaLine.Children.Add(remainingPill);

            var riskPill = BuildTonePill(DisplayFormatters.FormatRiskLabel(grant.MaxRisk), "muted");
            riskPill.Margin = new Thickness(0, 0, 8, 2);
            metaLine.Children.Add(riskPill);

            if (!string.IsNullOrWhiteSpace(grant.Source))
            {
                var srcTxt = new System.Windows.Controls.TextBlock
                {
                    Text = $"来源：{grant.Source}",
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 2)
                };
                srcTxt.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                metaLine.Children.Add(srcTxt);
            }

            info.Children.Add(metaLine);

            if (!string.IsNullOrWhiteSpace(grant.Reason))
            {
                var reasonTxt = new System.Windows.Controls.TextBlock
                {
                    Text = grant.Reason,
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                };
                reasonTxt.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                info.Children.Add(reasonTxt);
            }

            if (grant.AllowedPaths.Count > 0)
            {
                var pathsTxt = new System.Windows.Controls.TextBlock
                {
                    Text = $"允许路径：{string.Join(", ", grant.AllowedPaths)}",
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = string.Join(Environment.NewLine, grant.AllowedPaths),
                    Margin = new Thickness(0, 3, 0, 0)
                };
                pathsTxt.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
                info.Children.Add(pathsTxt);
            }

            row.Children.Add(info);
            JitGrantsPanel.Children.Add(row);
        }
    }

    private void RenderApprovals(List<ApprovalRecord> records, bool notifyNew)
    {
        ApprovalsPanel.Children.Clear();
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
            ApprovalsPanel.Children.Add(BuildEmptyCard("当前没有待确认或近期审批记录。"));
            return;
        }

        foreach (var rec in records.Take(20))
        {
            bool isPending = rec.State.Equals("pending", StringComparison.OrdinalIgnoreCase);
            bool isHighRisk = rec.Risk.Contains("high", StringComparison.OrdinalIgnoreCase);

            var card = CreateItemCard(
                padding: new Thickness(15, 12, 15, 12),
                margin: new Thickness(0, 0, 0, 8),
                borderKey: isPending && isHighRisk ? "BadgeDangerFgBrush" : "CardOutlineBrush");

            var sp = new StackPanel();
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };

            string stateTone = DisplayFormatters.ResolveAiStatusTone(rec.State);
            var statePill = BuildTonePill(
                $"{DisplayFormatters.FormatRiskLabel(rec.Risk)} · {DisplayFormatters.FormatApprovalStateLabel(rec.State)}",
                stateTone);
            DockPanel.SetDock(statePill, Dock.Right);
            top.Children.Add(statePill);

            var titleLeft = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            var tierBadge = HostTierBadgeFactory.Create(rec.EffectiveHostTier, compact: true);
            tierBadge.Margin = new Thickness(0, 0, 6, 0);
            titleLeft.Children.Add(tierBadge);

            var title = new System.Windows.Controls.TextBlock
            {
                Text = $"{rec.HostName} · {rec.Source ?? "AI Agent"}",
                FontFamily = (FontFamily)FindResource("DisplayFont"),
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            title.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            titleLeft.Children.Add(title);
            top.Children.Add(titleLeft);
            sp.Children.Add(top);

            // Extended semantic tags row (SUDO / Countdown / HandoverOnly / MatchedRule)
            bool hasTags = rec.RequiresSudo || rec.IsCountdownAuto || rec.IsHandoverOnly || !string.IsNullOrWhiteSpace(rec.MatchedRule);
            if (hasTags)
            {
                var tagRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 7) };

                if (rec.RequiresSudo)
                {
                    var sudoPill = BuildTonePill("SUDO", "danger");
                    sudoPill.Margin = new Thickness(0, 0, 6, 2);
                    tagRow.Children.Add(sudoPill);
                }

                if (rec.IsCountdownAuto)
                {
                    var cdPill = BuildTonePill($"倒计时 {rec.CountdownSecs}s", "warning");
                    cdPill.Margin = new Thickness(0, 0, 6, 2);
                    tagRow.Children.Add(cdPill);
                }

                if (rec.IsHandoverOnly)
                {
                    var hoPill = BuildTonePill("仅限移交终端", "handover");
                    hoPill.Margin = new Thickness(0, 0, 6, 2);
                    tagRow.Children.Add(hoPill);
                }

                if (!string.IsNullOrWhiteSpace(rec.MatchedRule))
                {
                    var rulePill = new Border
                    {
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 2, 6, 2),
                        Margin = new Thickness(0, 0, 6, 2),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    rulePill.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
                    var ruleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    var rulePrefix = new System.Windows.Controls.TextBlock
                    {
                        Text = "命中规则: ",
                        FontSize = 10.5,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    rulePrefix.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                    var rulePattern = new System.Windows.Controls.TextBlock
                    {
                        Text = rec.MatchedRule.Trim(),
                        FontFamily = (FontFamily)FindResource("MonoFont"),
                        FontSize = 10.5,
                        FontWeight = FontWeights.Medium,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    rulePattern.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "LatencyPillFgBrush");
                    ruleRow.Children.Add(rulePrefix);
                    ruleRow.Children.Add(rulePattern);
                    rulePill.Child = ruleRow;
                    tagRow.Children.Add(rulePill);
                }

                sp.Children.Add(tagRow);
            }

            var cmdContainer = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 7)
            };
            cmdContainer.SetResourceReference(Border.BackgroundProperty, "TerminalBgBrush");
            var cmdText = new System.Windows.Controls.TextBlock
            {
                Text = rec.Command,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap
            };
            cmdText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TerminalFgBrush");
            cmdContainer.Child = cmdText;
            sp.Children.Add(cmdContainer);

            var reasonText = new System.Windows.Controls.TextBlock
            {
                Text = rec.Reason,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, isPending ? 8 : 0)
            };
            reasonText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            sp.Children.Add(reasonText);

            if (isPending)
            {
                bool isHandoverOnly = rec.IsHandoverOnly;
                bool isDeny = rec.EffectiveEffect == PolicyEffectHelper.Deny;
                bool isSudoMode = rec.RequiresSudo && !isHandoverOnly && !isDeny;

                if (isSudoMode)
                {
                    var sudoHint = new System.Windows.Controls.TextBlock
                    {
                        Text = "此命令需要 sudo 提权，请打开审批窗输入 sudo 密码或移交终端人工执行。",
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 0, 8)
                    };
                    sudoHint.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "BadgeWarnFgBrush");
                    sp.Children.Add(sudoHint);
                }
                else if (isHandoverOnly)
                {
                    var hoHint = new System.Windows.Controls.TextBlock
                    {
                        Text = "安全策略要求该命令仅限移交终端人工执行。",
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 0, 8)
                    };
                    hoHint.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "HandoverBrush");
                    sp.Children.Add(hoHint);
                }

                var btns = new WrapPanel { Orientation = Orientation.Horizontal };

                if (isSudoMode)
                {
                    var btnOpenSudo = new Wpf.Ui.Controls.Button
                    {
                        Content = "打开审批窗输入 sudo",
                        Appearance = ControlAppearance.Primary,
                        Icon = new SymbolIcon(SymbolRegular.Key20) { FontSize = 13 },
                        Padding = new Thickness(11, 4.5, 11, 4.5),
                        FontSize = 11.5,
                        Margin = new Thickness(0, 0, 6, 4)
                    };
                    btnOpenSudo.Click += (_, _) => OpenSudoApprovalPopup(rec);
                    btns.Children.Add(btnOpenSudo);
                }
                else if (!isHandoverOnly && !isDeny)
                {
                    var btnApprove = new Wpf.Ui.Controls.Button
                    {
                        Content = "批准执行",
                        Appearance = ControlAppearance.Primary,
                        Padding = new Thickness(12, 4.5, 12, 4.5),
                        FontSize = 11.5,
                        Margin = new Thickness(0, 0, 6, 4)
                    };
                    btnApprove.Click += async (_, _) => await DecideAsync(rec.Id, true);
                    btns.Children.Add(btnApprove);

                    if (rec.CanGrantJit)
                    {
                        var btnApproveJit = new Wpf.Ui.Controls.Button
                        {
                            Content = "批准 + 15m JIT",
                            Appearance = ControlAppearance.Secondary,
                            Padding = new Thickness(10, 4.5, 10, 4.5),
                            FontSize = 11.5,
                            Margin = new Thickness(0, 0, 6, 4),
                            ToolTip = "批准本次操作，并在 15 分钟内对该主机 L2 受控操作免审"
                        };
                        btnApproveJit.Click += async (_, _) => await DecideWithJitAsync(rec.Id, DefaultJitTtlSecs);
                        btns.Children.Add(btnApproveJit);
                    }
                }

                var btnHandover = new Wpf.Ui.Controls.Button
                {
                    Content = isHandoverOnly ? "移交终端执行" : "终端接管",
                    Appearance = isHandoverOnly ? ControlAppearance.Primary : ControlAppearance.Secondary,
                    Padding = new Thickness(10, 4.5, 10, 4.5),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 4)
                };
                btnHandover.Click += async (_, _) => await HandoverAsync(rec.Id);
                btns.Children.Add(btnHandover);

                var btnReject = new Wpf.Ui.Controls.Button
                {
                    Content = "拒绝",
                    Appearance = ControlAppearance.Danger,
                    Padding = new Thickness(10, 4.5, 10, 4.5),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 0, 4)
                };
                btnReject.Click += async (_, _) => await DecideAsync(rec.Id, false);
                btns.Children.Add(btnReject);

                sp.Children.Add(btns);
            }

            card.Content = sp;
            ApprovalsPanel.Children.Add(card);
        }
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

    private void RenderActivity(AiActivitySnapshot snap)
    {
        SessionsWrap.Children.Clear();
        if (snap.ActiveSessions.Count == 0)
        {
            var emptySession = new System.Windows.Controls.TextBlock
            {
                Text = "当前暂无在线 MCP / AI CLI 会话",
                FontSize = 12
            };
            emptySession.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
            SessionsWrap.Children.Add(emptySession);
        }
        else
        {
            foreach (var s in snap.ActiveSessions)
            {
                var pill = BuildStatusDotPill(
                    $"{s.ClientName} ({s.Transport}) · {s.CallCount} 次",
                    "LatencyPillBgBrush",
                    "StatusOnlineBrush",
                    "LatencyPillFgBrush");
                pill.Margin = new Thickness(0, 0, 8, 2);
                SessionsWrap.Children.Add(pill);
            }
        }

        ActivityPanel.Children.Clear();
        TxtActivityTitle.Text = $"实时调用记录（累计 {snap.TotalCalls} 次）";
        if (snap.RecentEvents.Count == 0)
        {
            ActivityPanel.Children.Add(BuildEmptyCard("尚无 AI 调用记录。"));
            return;
        }

        foreach (var ev in snap.RecentEvents.Take(35))
        {
            var card = CreateItemCard(new Thickness(14, 10, 14, 10), new Thickness(0, 0, 0, 8));
            var sp = new StackPanel();
            var top = new DockPanel();
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            if (!string.IsNullOrWhiteSpace(ev.Command) && ev.Action.Contains("exec", StringComparison.OrdinalIgnoreCase))
            {
                var btnBookmark = new Wpf.Ui.Controls.Button
                {
                    Content = "收藏",
                    ToolTip = "收藏为原子指令以便后续复用",
                    Appearance = ControlAppearance.Secondary,
                    Padding = new Thickness(7, 2, 7, 2),
                    FontSize = 10.5,
                    Margin = new Thickness(0, 0, 5, 0)
                };
                btnBookmark.Click += async (_, _) => await BookmarkEventCommandAsync(ev);
                right.Children.Add(btnBookmark);

                var btnGuard = new Wpf.Ui.Controls.Button
                {
                    Content = "标 L3",
                    ToolTip = "将首指令标为 L3 高危安全策略",
                    Appearance = ControlAppearance.Secondary,
                    Padding = new Thickness(6, 2, 6, 2),
                    FontSize = 10.5,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                btnGuard.Click += async (_, _) => await MarkEventHighRiskAsync(ev);
                right.Children.Add(btnGuard);
            }

            var statusPill = BuildTonePill(
                DisplayFormatters.FormatAiStatusLabel(ev.Status),
                DisplayFormatters.ResolveAiStatusTone(ev.Status));
            if (ev.DurationMs is not null)
                statusPill.Margin = new Thickness(0, 0, 6, 0);
            right.Children.Add(statusPill);

            if (ev.DurationMs is not null)
            {
                var dur = new System.Windows.Controls.TextBlock
                {
                    Text = $"{ev.DurationMs}ms",
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Typography.SetNumeralAlignment(dur, FontNumeralAlignment.Tabular);
                dur.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
                right.Children.Add(dur);
            }

            DockPanel.SetDock(right, Dock.Right);
            top.Children.Add(right);

            var actionTitle = new System.Windows.Controls.TextBlock
            {
                Text = $"{ev.Action}{(string.IsNullOrWhiteSpace(ev.Host) ? "" : $" · {ev.Host}")}",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            actionTitle.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            top.Children.Add(actionTitle);
            sp.Children.Add(top);

            if (!string.IsNullOrWhiteSpace(ev.Command))
            {
                var cmdBlock = new System.Windows.Controls.TextBlock
                {
                    Text = ev.Command,
                    FontSize = 11.5,
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 4, 0, 0),
                    ToolTip = ev.Command
                };
                cmdBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextBodyBrush");
                sp.Children.Add(cmdBlock);
            }

            if (!string.IsNullOrWhiteSpace(ev.ResultSummary))
            {
                var summaryBlock = new System.Windows.Controls.TextBlock
                {
                    Text = ev.ResultSummary,
                    FontSize = 11.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                summaryBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
                sp.Children.Add(summaryBlock);
            }

            if (!string.IsNullOrWhiteSpace(ev.ResultPreview))
            {
                var previewBox = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(9, 7, 9, 7),
                    Margin = new Thickness(0, 6, 0, 0),
                    Visibility = Visibility.Collapsed
                };
                previewBox.SetResourceReference(Border.BackgroundProperty, "TerminalBgBrush");
                var previewText = new System.Windows.Controls.TextBlock
                {
                    Text = ev.ResultPreview,
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap
                };
                previewText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TerminalFgBrush");
                previewBox.Child = previewText;

                var togglePreview = new System.Windows.Controls.TextBlock
                {
                    Text = "查看返回预览 ▸",
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                    Margin = new Thickness(0, 5, 0, 0),
                    Cursor = Cursors.Hand
                };
                togglePreview.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "NavAccentBarBrush");
                togglePreview.MouseLeftButtonUp += (_, _) =>
                {
                    bool expand = previewBox.Visibility != Visibility.Visible;
                    previewBox.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                    togglePreview.Text = expand ? "收起返回预览 ▾" : "查看返回预览 ▸";
                };
                sp.Children.Add(togglePreview);
                sp.Children.Add(previewBox);
            }

            card.Content = sp;
            ActivityPanel.Children.Add(card);
        }
    }

    private void RenderAgents(List<DetectedAgentInfo> agents)
    {
        AgentsPanel.Children.Clear();
        if (agents.Count == 0)
        {
            AgentsPanel.Children.Add(BuildEmptyCard("未检测到本机已安装的 AI Agent，或尚未连接守护进程。"));
            return;
        }

        foreach (var ag in agents)
        {
            var card = CreateItemCard(new Thickness(16, 12, 16, 12), new Thickness(0, 0, 0, 8));
            var dock = new DockPanel();
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            right.Children.Add(BuildAgentStatusPill(ag.SkillInstalled ? "Skill 已装" : "Skill 未装", ag.SkillInstalled));
            right.Children.Add(BuildAgentStatusPill(ag.McpInstalled ? "MCP 已装" : "MCP 未装", ag.McpInstalled));

            var btnSync = new Wpf.Ui.Controls.Button
            {
                Content = ag.SkillInstalled && ag.McpInstalled ? "重新同步" : "安装集成",
                Appearance = ag.SkillInstalled && ag.McpInstalled ? ControlAppearance.Secondary : ControlAppearance.Primary,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                Margin = new Thickness(6, 0, 0, 0)
            };
            btnSync.Click += async (_, _) => await InstallAgentAsync([ag.Id]);
            right.Children.Add(btnSync);

            DockPanel.SetDock(right, Dock.Right);
            dock.Children.Add(right);

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nameBlock = new System.Windows.Controls.TextBlock
            {
                Text = ag.DisplayName,
                FontFamily = (FontFamily)FindResource("DisplayFont"),
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold
            };
            nameBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            left.Children.Add(nameBlock);

            var subBlock = new System.Windows.Controls.TextBlock
            {
                Text = ag.Detected ? $"已检测到本机配置 ({ag.Id})" : $"未检测到目录 ({ag.Id})",
                FontSize = 11.5,
                Margin = new Thickness(0, 2, 0, 0)
            };
            subBlock.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            left.Children.Add(subBlock);

            dock.Children.Add(left);
            card.Content = dock;
            AgentsPanel.Children.Add(card);
        }
    }

    private static Card CreateItemCard(Thickness padding, Thickness margin, string borderKey = "CardOutlineBrush")
    {
        var card = new Card
        {
            Padding = padding,
            Margin = margin,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        card.SetResourceReference(Control.BackgroundProperty, "CardSurfaceBgBrush");
        card.SetResourceReference(Control.BorderBrushProperty, borderKey);
        return card;
    }

    private static Card BuildEmptyCard(string message)
    {
        var card = CreateItemCard(new Thickness(20, 24, 20, 24), new Thickness(0));
        var tb = new System.Windows.Controls.TextBlock
        {
            Text = message,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
        card.Content = tb;
        return card;
    }

    private static Border BuildStatusDotPill(string text, string bgKey, string dotKey, string fgKey)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse
        {
            Width = 5,
            Height = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4.5, 0)
        };
        dot.SetResourceReference(Shape.FillProperty, dotKey);
        row.Children.Add(dot);

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(lbl, FontNumeralAlignment.Tabular);
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        row.Children.Add(lbl);

        pill.Child = row;
        return pill;
    }

    private static Border BuildTonePill(string text, string tone)
    {
        if (tone == "success")
            return BuildStatusDotPill(text, "LatencyPillBgBrush", "StatusOnlineBrush", "LatencyPillFgBrush");

        (string bgKey, string fgKey) = tone switch
        {
            "warning" => ("BadgeWarnBgBrush", "BadgeWarnFgBrush"),
            "handover" => ("HandoverSoftBrush", "HandoverBrush"),
            "danger" => ("BadgeDangerBgBrush", "BadgeDangerFgBrush"),
            _ => ("LatencyPillBgBrush", "TextSecondaryBrush")
        };

        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);

        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(lbl, FontNumeralAlignment.Tabular);
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, fgKey);
        pill.Child = lbl;
        return pill;
    }

    private static Border BuildAgentStatusPill(string text, bool ok)
    {
        if (ok)
        {
            var pill = BuildStatusDotPill(text, "LatencyPillBgBrush", "StatusOnlineBrush", "LatencyPillFgBrush");
            pill.Margin = new Thickness(0, 0, 6, 0);
            return pill;
        }

        var mutedPill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 6, 0),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        mutedPill.SetResourceReference(Border.BackgroundProperty, "LatencyPillBgBrush");
        var lbl = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        lbl.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");
        mutedPill.Child = lbl;
        return mutedPill;
    }

    private async Task BookmarkEventCommandAsync(AiActivityEvent ev)
    {
        if (_client is null) return;
        string suggested = string.IsNullOrWhiteSpace(ev.Host) ? "ai-cmd" : $"ai-{ev.Host}";
        var dlg = new Dialogs.TextPromptDialog("收藏为原子指令", $"模板：{ev.Command}\n请输入指令名称:", suggested);
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value)) return;
        try
        {
            await _client.CallRawAsync("cmd.add", new Dictionary<string, object?>
            {
                ["name"] = dlg.Value.Trim(),
                ["command_template"] = ev.Command,
                ["description"] = $"收藏自 AI 实时调用 ({ev.Source})",
                ["risk_level"] = "read_only",
                ["target_tags"] = new[] { "ai" }
            });
            ToastRequested?.Invoke($"已收藏原子指令「{dlg.Value.Trim()}」");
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
