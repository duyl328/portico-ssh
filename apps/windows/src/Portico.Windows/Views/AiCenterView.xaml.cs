using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Portico.Windows.Models;
using Portico.Windows.Services;

namespace Portico.Windows.Views;

public partial class AiCenterView : UserControl
{
    private DaemonClient? _client;
    private bool _suppressPolicyEvent;
    private readonly HashSet<string> _notifiedPendingIds = new();

    public event Action<string>? ToastRequested;
    public event Action<int>? PendingCountChanged;
    public event Action<ApprovalRecord>? NewPendingApprovalArrived;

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
        try
        {
            var approvals = await _client.CallAsync<List<ApprovalRecord>>("approval.list", new Dictionary<string, object?> { ["only_pending"] = false });
            RenderApprovals(approvals, notifyNew: notifyPopup);
            int pending = approvals.Count(a => a.State.Equals("pending", StringComparison.OrdinalIgnoreCase));
            PendingCountChanged?.Invoke(pending);
        }
        catch { }

        try
        {
            var snap = await _client.CallAsync<AiActivitySnapshot>("ai.activity", new Dictionary<string, object?> { ["limit"] = 60 });
            RenderActivity(snap);
        }
        catch { }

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
            ApprovalsPanel.Children.Add(new TextBlock
            {
                Text = "当前没有待确认或近期审批记录。",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 12
            });
            return;
        }

        foreach (var rec in records.Take(20))
        {
            bool isPending = rec.State.Equals("pending", StringComparison.OrdinalIgnoreCase);
            bool isHighRisk = rec.Risk.Contains("high", StringComparison.OrdinalIgnoreCase);

            var card = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Background = (Brush)FindResource("SurfaceAltBgBrush"),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)FindResource(isPending && isHighRisk ? "DangerBrush" : "BorderSubtleBrush")
            };

            var sp = new StackPanel();
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var statePill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(7, 1.5, 7, 1.5),
                Background = (Brush)FindResource(isPending ? "WarningSoftBrush" : "SurfaceHoverBrush"),
                Child = new TextBlock
                {
                    Text = $"{rec.Risk.ToUpperInvariant()} · {rec.State.ToUpperInvariant()}",
                    FontSize = 10, FontWeight = FontWeights.Bold,
                    Foreground = (Brush)FindResource(isPending ? "WarningBrush" : "TextMutedBrush")
                }
            };
            DockPanel.SetDock(statePill, Dock.Right);
            top.Children.Add(statePill);
            top.Children.Add(new TextBlock
            {
                Text = $"{rec.HostName} · {rec.Source ?? "AI Agent"}",
                FontWeight = FontWeights.SemiBold, FontSize = 13,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            sp.Children.Add(top);

            sp.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(0, 0, 0, 6),
                Background = (Brush)FindResource("TerminalBgBrush"),
                Child = new TextBlock
                {
                    Text = rec.Command, FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 11.5, Foreground = (Brush)FindResource("TerminalFgBrush"), TextWrapping = TextWrapping.Wrap
                }
            });

            sp.Children.Add(new TextBlock
            {
                Text = rec.Reason, FontSize = 11.5, Foreground = (Brush)FindResource("TextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, isPending ? 8 : 0)
            });

            if (isPending)
            {
                var btns = new StackPanel { Orientation = Orientation.Horizontal };
                var btnApprove = new Button { Content = "批准执行", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(11, 4, 11, 4), Margin = new Thickness(0, 0, 6, 0) };
                btnApprove.Click += async (_, _) => await DecideAsync(rec.Id, true);
                var btnHandover = new Button { Content = "终端接管", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
                btnHandover.Click += async (_, _) => await HandoverAsync(rec.Id);
                var btnReject = new Button { Content = "拒绝", Style = (Style)FindResource("DangerButton"), Padding = new Thickness(10, 4, 10, 4) };
                btnReject.Click += async (_, _) => await DecideAsync(rec.Id, false);
                btns.Children.Add(btnApprove);
                btns.Children.Add(btnHandover);
                btns.Children.Add(btnReject);
                sp.Children.Add(btns);
            }

            card.Child = sp;
            ApprovalsPanel.Children.Add(card);
        }
    }

    private void RenderActivity(AiActivitySnapshot snap)
    {
        SessionsWrap.Children.Clear();
        if (snap.ActiveSessions.Count == 0)
        {
            SessionsWrap.Children.Add(new TextBlock
            {
                Text = "当前暂无在线 MCP / AI CLI 会话",
                FontSize = 11.5, Foreground = (Brush)FindResource("TextMutedBrush")
            });
        }
        else
        {
            foreach (var s in snap.ActiveSessions)
            {
                var pill = new Border
                {
                    CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(0, 0, 8, 2),
                    Background = (Brush)FindResource("SuccessSoftBrush")
                };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = (Brush)FindResource("SuccessBrush"), Margin = new Thickness(0, 0, 6, 0) });
                sp.Children.Add(new TextBlock
                {
                    Text = $"{s.ClientName} ({s.Transport}) · {s.CallCount} 次",
                    FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("SuccessBrush")
                });
                pill.Child = sp;
                SessionsWrap.Children.Add(pill);
            }
        }

        ActivityPanel.Children.Clear();
        TxtActivityTitle.Text = $"实时调用记录（累计 {snap.TotalCalls} 次）";
        if (snap.RecentEvents.Count == 0)
        {
            ActivityPanel.Children.Add(new TextBlock
            {
                Text = "尚无 AI 调用记录。",
                Foreground = (Brush)FindResource("TextMutedBrush"), FontSize = 12
            });
            return;
        }
        foreach (var ev in snap.RecentEvents.Take(35))
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 6),
                Background = (Brush)FindResource("SurfaceAltBgBrush")
            };
            var sp = new StackPanel();
            var top = new DockPanel();
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrWhiteSpace(ev.Command) && ev.Action.Contains("exec", StringComparison.OrdinalIgnoreCase))
            {
                var btnBookmark = new Button
                {
                    Content = "收藏",
                    ToolTip = "收藏为原子指令以便后续复用",
                    Style = (Style)FindResource("SecondaryButton"),
                    Padding = new Thickness(7, 1.5, 7, 1.5),
                    FontSize = 10,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                btnBookmark.Click += async (_, _) => await BookmarkEventCommandAsync(ev);
                right.Children.Add(btnBookmark);
            }
            right.Children.Add(new TextBlock
            {
                Text = ev.DurationMs is not null ? $"{ev.DurationMs}ms" : ev.Status,
                FontSize = 10.5, FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            DockPanel.SetDock(right, Dock.Right);
            top.Children.Add(right);
            top.Children.Add(new TextBlock
            {
                Text = $"{ev.Action}{(string.IsNullOrWhiteSpace(ev.Host) ? "" : $" · {ev.Host}")}",
                FontSize = 12, FontFamily = (FontFamily)FindResource("MonoFont"), FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(top);
            if (!string.IsNullOrWhiteSpace(ev.Command))
            {
                sp.Children.Add(new TextBlock
                {
                    Text = ev.Command, FontSize = 11, FontFamily = (FontFamily)FindResource("MonoFont"),
                    Foreground = (Brush)FindResource("TextSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0)
                });
            }
            if (!string.IsNullOrWhiteSpace(ev.ResultSummary))
            {
                sp.Children.Add(new TextBlock
                {
                    Text = ev.ResultSummary, FontSize = 11, Foreground = (Brush)FindResource("TextMutedBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0)
                });
            }
            row.Child = sp;
            ActivityPanel.Children.Add(row);
        }
    }

    private void RenderAgents(List<DetectedAgentInfo> agents)
    {
        AgentsPanel.Children.Clear();
        if (agents.Count == 0)
        {
            AgentsPanel.Children.Add(new TextBlock
            {
                Text = "未检测到本机已安装的 AI Agent，或尚未连接守护进程。",
                Foreground = (Brush)FindResource("TextMutedBrush"), FontSize = 12
            });
            return;
        }
        foreach (var ag in agents)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(9), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 8),
                Background = (Brush)FindResource("SurfaceAltBgBrush")
            };
            var dock = new DockPanel();
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(BuildStatusPill(ag.SkillInstalled ? "Skill 已装" : "Skill 未装", ag.SkillInstalled));
            right.Children.Add(BuildStatusPill(ag.McpInstalled ? "MCP 已装" : "MCP 未装", ag.McpInstalled));
            var btnSync = new Button
            {
                Content = ag.SkillInstalled && ag.McpInstalled ? "重新同步" : "安装集成",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 11,
                Margin = new Thickness(6, 0, 0, 0)
            };
            btnSync.Click += async (_, _) => await InstallAgentAsync([ag.Id]);
            right.Children.Add(btnSync);
            DockPanel.SetDock(right, Dock.Right);
            dock.Children.Add(right);

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = ag.DisplayName, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            left.Children.Add(new TextBlock
            {
                Text = ag.Detected ? $"已检测到本机配置 ({ag.Id})" : $"未检测到目录 ({ag.Id})",
                FontSize = 11, Foreground = (Brush)FindResource("TextMutedBrush")
            });
            dock.Children.Add(left);
            row.Child = dock;
            AgentsPanel.Children.Add(row);
        }
    }

    private Border BuildStatusPill(string text, bool ok) => new()
    {
        CornerRadius = new CornerRadius(9),
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(0, 0, 5, 0),
        Background = (Brush)FindResource(ok ? "SuccessSoftBrush" : "SurfaceBgBrush"),
        Child = new TextBlock
        {
            Text = text, FontSize = 10.5,
            Foreground = (Brush)FindResource(ok ? "SuccessBrush" : "TextMutedBrush")
        }
    };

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

    private async Task InstallAgentAsync(List<string>? agentIds)
    {
        if (_client is null) return;
        try
        {
            var args = new Dictionary<string, object?> { ["install_skill"] = true, ["install_mcp"] = true };
            if (agentIds is not null) args["agents"] = agentIds;
            await _client.CallRawAsync("agent.install", args);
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
