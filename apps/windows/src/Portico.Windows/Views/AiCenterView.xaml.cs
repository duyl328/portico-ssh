using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;

namespace Portico.Windows.Views;

public partial class AiCenterView : UserControl
{
    private DaemonClient? _client;
    private bool _suppressPolicyEvent;
    private readonly HashSet<string> _notifiedPendingIds = new();
    private ulong? _lastTotalCalls;

    public bool HasActiveWork { get; private set; }
    public event Action<string>? ToastRequested;
    public event Action<int>? PendingCountChanged;
    public event Action<ApprovalRecord>? NewPendingApprovalArrived;
    public event Action<ulong>? TotalCallsChanged;

    public AiCenterView()
    {
        InitializeComponent();
        SetPolicyMode("guard_high_risk");
    }

    public void Attach(DaemonClient client) => _client = client;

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

        HasActiveWork = pendingCount > 0 || activeSessionCount > 0;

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
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };

            string stateTone = DisplayFormatters.ResolveAiStatusTone(rec.State);
            var statePill = BuildTonePill(
                $"{DisplayFormatters.FormatRiskLabel(rec.Risk)} · {DisplayFormatters.FormatApprovalStateLabel(rec.State)}",
                stateTone);
            DockPanel.SetDock(statePill, Dock.Right);
            top.Children.Add(statePill);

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
            top.Children.Add(title);
            sp.Children.Add(top);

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
                Margin = new Thickness(0, 0, 0, isPending ? 10 : 0)
            };
            reasonText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            sp.Children.Add(reasonText);

            if (isPending)
            {
                var btns = new StackPanel { Orientation = Orientation.Horizontal };
                var btnApprove = new Wpf.Ui.Controls.Button
                {
                    Content = "批准执行",
                    Appearance = ControlAppearance.Primary,
                    Padding = new Thickness(12, 4.5, 12, 4.5),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                btnApprove.Click += async (_, _) => await DecideAsync(rec.Id, true);

                var btnHandover = new Wpf.Ui.Controls.Button
                {
                    Content = "终端接管",
                    Appearance = ControlAppearance.Secondary,
                    Padding = new Thickness(10, 4.5, 10, 4.5),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                btnHandover.Click += async (_, _) => await HandoverAsync(rec.Id);

                var btnReject = new Wpf.Ui.Controls.Button
                {
                    Content = "拒绝",
                    Appearance = ControlAppearance.Danger,
                    Padding = new Thickness(10, 4.5, 10, 4.5),
                    FontSize = 11.5
                };
                btnReject.Click += async (_, _) => await DecideAsync(rec.Id, false);

                btns.Children.Add(btnApprove);
                btns.Children.Add(btnHandover);
                btns.Children.Add(btnReject);
                sp.Children.Add(btns);
            }

            card.Content = sp;
            ApprovalsPanel.Children.Add(card);
        }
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

    private async void OnInstallAllAgentsClick(object sender, RoutedEventArgs e) => await InstallAgentAsync(null);

    private async void OnClearActivityClick(object sender, RoutedEventArgs e)
    {
        if (_client is null) return;
        try { await _client.CallRawAsync("ai.activity_clear"); await RefreshAsync(notifyPopup: false); }
        catch { }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync(notifyPopup: false);
}
