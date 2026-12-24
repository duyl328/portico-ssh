using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Portico.Windows.Tests;

internal static class AiCenterViewTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static void RunOnSta(Action<bool, string> assert)
    {
        var view = new AiCenterView { Width = 1120, Height = 720 };

        ApprovalRecord? openedSudoRec = null;
        view.OpenApprovalPopupRequested += rec => openedSudoRec = rec;

        var approvals = new List<ApprovalRecord>
        {
            new()
            {
                Id = "apr-sudo",
                HostName = "5090-gpu-lab",
                HostTier = "prod",
                Effect = "ask",
                RequiresTouchId = true,
                Command = "sudo systemctl restart docker && docker system prune -f",
                Risk = "high_risk",
                Reason = "Privilege escalation + container prune",
                MatchedRule = "builtin:sudo-elevation",
                State = "pending",
                Source = "Antigravity MCP",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            },
            new()
            {
                Id = "apr-stg",
                HostName = "gomami-jp",
                HostTier = "staging",
                Effect = "countdown_auto",
                CountdownSecs = 10,
                Command = "docker restart trace-gateway",
                Risk = "controlled",
                Reason = "STG L2 countdown auto-approve",
                State = "pending",
                Source = "Codex CLI",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            },
            new()
            {
                Id = "apr-done",
                HostName = "dev-box",
                HostTier = "dev",
                Effect = "allow",
                Command = "docker ps",
                Risk = "read_only",
                Reason = "Approved routine inspection",
                State = "approved",
                Source = "Cursor",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O")
            }
        };

        var activity = new AiActivitySnapshot
        {
            TotalCalls = 142,
            ActiveSessions =
            [
                new AiClientSession { SessionId = "s1", ClientName = "Antigravity", AgentKind = "antigravity", SessionLabel = "portico-ssh", Transport = "mcp-stdio", CallCount = 96 },
                new AiClientSession { SessionId = "s2", ClientName = "OpenAI Codex", AgentKind = "codex", SessionLabel = "gpu-lab", Transport = "mcp-stdio", CallCount = 46 }
            ],
            RecentEvents =
            [
                new AiActivityEvent
                {
                    Id = "ev-1", Timestamp = "2026-12-23T08:05:10Z", SessionId = "s1", Source = "Antigravity",
                    AgentKind = "antigravity", SessionLabel = "portico-ssh", Task = "巡检 GPU 负载与容器健康",
                    Action = "ai.exec", Host = "5090-gpu-lab", Command = "nvidia-smi --query-gpu=utilization.gpu",
                    Status = "ok", DurationMs = 24, ResultSummary = "RTX 5090 42%", ResultPreview = "42 %"
                },
                new AiActivityEvent
                {
                    Id = "ev-2a", Timestamp = "2026-12-23T08:05:05Z", SessionId = "s1", Source = "Antigravity",
                    AgentKind = "antigravity", SessionLabel = "portico-ssh", Action = "exec_poll",
                    Host = "5090-gpu-lab", Command = "poll job-1", Status = "ok", DurationMs = 11, ResultSummary = "running"
                },
                new AiActivityEvent
                {
                    Id = "ev-2b", Timestamp = "2026-12-23T08:05:02Z", SessionId = "s1", Source = "Antigravity",
                    AgentKind = "antigravity", SessionLabel = "portico-ssh", Action = "exec_poll",
                    Host = "5090-gpu-lab", Command = "poll job-1", Status = "ok", DurationMs = 13, ResultSummary = "running"
                },
                new AiActivityEvent
                {
                    Id = "ev-3", Timestamp = "2026-12-23T08:04:40Z", SessionId = "s2", Source = "OpenAI Codex",
                    AgentKind = "codex", SessionLabel = "gpu-lab", Task = "重启 STG 追踪网关",
                    Action = "ai.exec", Host = "gomami-jp", Command = "docker restart trace-gateway",
                    Status = "pending_approval", DurationMs = 5, ResultSummary = "Waiting STG L2 approval"
                }
            ]
        };

        var jitGrants = new List<JitGrantModel>
        {
            new()
            {
                Id = "jit-01",
                Scope = PolicyScopeModel.ForHost("5090-gpu-lab"),
                MaxRisk = "controlled",
                AllowedPaths = ["/home/dev/src/portico-linux"],
                Source = "Antigravity MCP",
                Reason = "15m deployment window",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(13)
            }
        };

        view.LoadFixture("guard_high_risk", approvals, activity);
        view.SetJitGrants(jitGrants);
        view.SetDaemonStatus(new DaemonStatus { ActiveAsyncJobs = 2 });

        var win = new Window
        {
            Width = 1120,
            Height = 720,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Content = view
        };

        win.Show();
        FlushDispatcher(win);

        try
        {
            // 1. Verify P-002 Native InfoBar JIT Banner contract (2-col Grid, InfoBar.Content == null, Col 1 kill switch)
            var jitBanner = (Border)view.FindName("JitGrantsBanner")!;
            var jitInfoBar = (InfoBar)view.FindName("JitInfoBar")!;
            var btnRevokeAll = (Wpf.Ui.Controls.Button)view.FindName("BtnRevokeAllJit")!;
            var jitPanel = (StackPanel)view.FindName("JitGrantsPanel")!;

            assert(jitBanner.Visibility == Visibility.Visible, "JitGrantsBanner must be Visible when active JIT grants exist");
            assert(jitInfoBar.Severity == InfoBarSeverity.Warning && jitInfoBar.IsOpen,
                "JitInfoBar must use official Warning severity and be Open");
            assert(jitInfoBar.Content is null,
                "P-002 violation: interactive buttons must NEVER be placed inside ui:InfoBar.Content");
            assert(Grid.GetColumn(jitInfoBar) == 0 && Grid.GetColumn(btnRevokeAll) == 1,
                "P-002 violation: JitInfoBar must occupy Col 0 and BtnRevokeAllJit must occupy Col 1");
            assert(jitInfoBar.Message.Contains("5090-gpu-lab", StringComparison.Ordinal)
                   && jitInfoBar.Message.Contains("剩余", StringComparison.Ordinal),
                $"Single JIT grant summary must render inside JitInfoBar.Message (got: '{jitInfoBar.Message}')");
            assert(jitPanel.Visibility == Visibility.Collapsed,
                "Single active JIT grant should avoid duplicate detail rows below InfoBar");

            // Multi-grant JIT expands individual rows + per-grant revoke actions
            view.SetJitGrants([
                jitGrants[0],
                new JitGrantModel
                {
                    Id = "jit-02",
                    Scope = PolicyScopeModel.ForHost("gomami-jp"),
                    MaxRisk = "controlled",
                    Source = "Codex CLI",
                    CreatedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(9)
                }
            ]);
            FlushDispatcher(win);
            assert(jitPanel.Visibility == Visibility.Visible && jitPanel.Children.Count >= 4,
                "Multiple JIT grants must render individual detail rows with dividers below InfoBar");
            view.SetJitGrants([]);
            FlushDispatcher(win);
            assert(jitBanner.Visibility == Visibility.Collapsed, "Clearing JIT grants must collapse JitGrantsBanner");
            view.SetJitGrants(jitGrants);
            FlushDispatcher(win);

            // 2. Verify Pending Approval Cards: Layer 2 Card + Left 3px Semantic Risk Bar (no full red border!)
            var approvalsPanel = (StackPanel)view.FindName("ApprovalsPanel")!;
            assert(approvalsPanel.Children.Count == 3, $"Expected 3 approval cards, got {approvalsPanel.Children.Count}");

            var sudoCard = FindByAutomationId<Card>(approvalsPanel, "ApprovalCard_apr-sudo")!;
            var sudoRiskBar = FindByAutomationId<Border>(sudoCard, "ApprovalRiskBar_apr-sudo");
            assert(sudoRiskBar is not null && Math.Abs(sudoRiskBar.Width - 3.0) < 0.01,
                "Pending L3 SUDO approval card must render a 3px left semantic risk bar");
            var btnSudo = FindByAutomationId<Wpf.Ui.Controls.Button>(sudoCard, "BtnApprovalSudo_apr-sudo");
            assert(btnSudo is not null, "L3 SUDO card must retain '打开审批窗输入 sudo' button");
            assert(FindByAutomationId<Wpf.Ui.Controls.Button>(sudoCard, "BtnApprovalApprove_apr-sudo") is null,
                "L3 SUDO card must not expose plain Approve button");
            btnSudo!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnSudo));
            assert(openedSudoRec?.Id == "apr-sudo", "Clicking SUDO button must fire OpenApprovalPopupRequested");

            var stgCard = FindByAutomationId<Card>(approvalsPanel, "ApprovalCard_apr-stg")!;
            var stgRiskBar = FindByAutomationId<Border>(stgCard, "ApprovalRiskBar_apr-stg");
            assert(stgRiskBar is not null && Math.Abs(stgRiskBar.Width - 3.0) < 0.01,
                "Pending STG L2 approval card must render a 3px left semantic risk bar");
            var stgCountdown = FindByAutomationId<TextBlock>(stgCard, "ApprovalCountdown_apr-stg");
            assert(stgCountdown is not null && stgCountdown.Text.StartsWith("倒计时 ", StringComparison.Ordinal),
                "STG L2 approval card must display live countdown label");
            assert(FindByAutomationId<Wpf.Ui.Controls.Button>(stgCard, "BtnApprovalJit_apr-stg") is not null
                   && FindByAutomationId<Wpf.Ui.Controls.Button>(stgCard, "BtnApprovalApprove_apr-stg") is not null,
                "STG L2 approval card must retain both '批准 + 15m JIT' and '批准执行' actions");

            // Historical non-pending card must NOT have a pending risk bar
            var doneCard = FindByAutomationId<Card>(approvalsPanel, "ApprovalCard_apr-done")!;
            assert(FindByAutomationId<Border>(doneCard, "ApprovalRiskBar_apr-done") is null,
                "Historical approved record must not display a pending risk accent bar");

            // 3. Verify Multi-Agent Session Attribution, Host Filter, Consecutive Poll Collapsing, Task Intent & Hover Actions
            var activityPanel = (StackPanel)view.FindName("ActivityPanel")!;
            var hostFilterCombo = (ComboBox)view.FindName("HostFilterCombo")!;
            assert(hostFilterCombo.Visibility == Visibility.Visible && hostFilterCombo.Items.Count == 3,
                $"Multi-host activity stream must expose HostFilterCombo (全部主机 + 2 hosts), got {hostFilterCombo.Items.Count}");

            var activityTexts = CollectDescendants<TextBlock>(activityPanel);
            assert(activityTexts.Any(t => t.Text.Contains("任务意图：巡检 GPU 负载与容器健康", StringComparison.Ordinal)),
                "Activity stream must render macOS-parity Task intent");
            assert(activityTexts.Any(t => t.Text == "×2"),
                "Consecutive exec_poll events must collapse into ×2 badge");
            assert(activityTexts.Any(t => t.Text == "24ms"),
                "Activity card must display tabular duration");
            assert(activityTexts.Any(t => t.Text.Length == 8 && t.Text[2] == ':' && t.Text[5] == ':'),
                "Activity card must display formatted HH:mm:ss timestamp");

            // Exec event card secondary actions (Bookmark / L3) must be hidden at rest in hover overlay + ContextMenu
            var execCard = FindByAutomationId<Card>(activityPanel, "AiActivityCard_ev-1")!;
            assert(execCard.ContextMenu is not null && execCard.ContextMenu.Items.Count >= 3,
                "Exec activity card must expose ContextMenu with copy/bookmark/L3 actions");
            var hoverTools = FindByAutomationId<Panel>(execCard, "AiActivityHoverTools_ev-1");
            assert(hoverTools is not null && Math.Abs(hoverTools.Opacity) < 0.01 && !hoverTools.IsHitTestVisible,
                "Activity card secondary actions must start hidden (Opacity=0, IsHitTestVisible=false) until hover");

            // Switch to Timeline mode & verify inline per-event Agent attribution
            var timelineRadio = (RadioButton)view.FindName("ViewModeTimeline")!;
            timelineRadio.IsChecked = true;
            FlushDispatcher(win);
            var timelineTexts = CollectDescendants<TextBlock>(activityPanel);
            assert(timelineTexts.Any(t => t.Text == "Antigravity") && timelineTexts.Any(t => t.Text == "Codex"),
                "Timeline mode must display inline per-event Agent attribution badges");

            // Verify strict 5-level Type Ramp & Phase 2 Font Purity on Activity Tab
            VerifyTypeRampAndFontPurity(view, "Activity tab", assert);

            // 4. Verify Local Agents Tab (One-Click Sync + Quiet Status Pills + Borderless Re-sync)
            var tabAgents = (RadioButton)view.FindName("TabAgents")!;
            tabAgents.IsChecked = true;
            view.LoadAgentsFixture([
                new DetectedAgentInfo { Id = "codex", DisplayName = "OpenAI Codex", Detected = true, BaseDir = "~/.codex", SkillInstalled = true, McpInstalled = true },
                new DetectedAgentInfo { Id = "claude-code", DisplayName = "Claude Code", Detected = true, BaseDir = "~/.claude", SkillInstalled = false, McpInstalled = false }
            ]);
            FlushDispatcher(win);
            var agentsPanel = (StackPanel)view.FindName("AgentsPanel")!;
            assert(agentsPanel.Children.Count == 2, $"Expected 2 detected agent cards, got {agentsPanel.Children.Count}");
            var agentButtons = CollectDescendants<Wpf.Ui.Controls.Button>(agentsPanel);
            assert(agentButtons.Any(b => Equals(b.Content, "重新同步") && b.Appearance == ControlAppearance.Transparent),
                "Installed agent row must use borderless Transparent '重新同步' ghost button");
            assert(agentButtons.Any(b => Equals(b.Content, "安装集成") && b.Appearance == ControlAppearance.Primary),
                "Uninstalled agent row must use Primary '安装集成' CTA");

            VerifyTypeRampAndFontPurity(view, "Agents tab", assert);
        }
        finally
        {
            win.Close();
        }
    }

    private static void VerifyTypeRampAndFontPurity(DependencyObject root, string context, Action<bool, string> assert)
    {
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            if (tb.Visibility != Visibility.Visible || !IsEffectivelyVisible(tb) || string.IsNullOrWhiteSpace(tb.Text) || IsInsideIconElement(tb))
                continue;

            assert(AllowedTypeRampSizes.Any(s => Math.Abs(tb.FontSize - s) < 0.01),
                $"AiCenterView ({context}) TextBlock '{tb.Text}' has non-ramp FontSize={tb.FontSize}");

            bool isMono = tb.FontFamily?.Source?.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase) == true
                       || tb.FontFamily?.Source?.Contains("Consolas", StringComparison.OrdinalIgnoreCase) == true;
            if (isMono)
            {
                // Phase 2 Font Purity: inside AiCenterView, MonoFont is strictly limited to black-background command/preview boxes
                bool insideDarkCommandBox = IsInsideAutomationId(tb, "AiCommandCodeBox") || IsInsideAutomationId(tb, "AiResultPreviewBox");
                assert(insideDarkCommandBox,
                    $"Phase 2 Font Purity violation ({context}): MonoFont TextBlock '{tb.Text}' must reside strictly inside AiCommandCodeBox/AiResultPreviewBox");
            }
        }
    }

    private static DependencyObject? GetParent(DependencyObject node)
    {
        if (node is Visual or Visual3D)
        {
            var visualParent = VisualTreeHelper.GetParent(node);
            if (visualParent is not null)
                return visualParent;
        }
        return LogicalTreeHelper.GetParent(node);
    }

    private static bool IsInsideAutomationId(DependencyObject node, string automationId)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (string.Equals(AutomationProperties.GetAutomationId(cur), automationId, StringComparison.Ordinal))
                return true;
            cur = GetParent(cur);
        }
        return false;
    }

    private static bool IsEffectivelyVisible(DependencyObject node)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (cur is UIElement ui && ui.Visibility != Visibility.Visible)
                return false;
            cur = GetParent(cur);
        }
        return true;
    }

    private static bool IsInsideIconElement(DependencyObject node)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (cur is SymbolIcon or FontIcon or IconElement)
                return true;
            cur = GetParent(cur);
        }
        return false;
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject
    {
        return CollectDescendants<T>(root)
            .FirstOrDefault(el => string.Equals(AutomationProperties.GetAutomationId(el), automationId, StringComparison.Ordinal));
    }

    private static List<T> CollectDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        visited.Add(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match && !ReferenceEquals(cur, root))
                list.Add(match);

            if (cur is Visual or Visual3D)
            {
                int vCount = VisualTreeHelper.GetChildrenCount(cur);
                for (int i = 0; i < vCount; i++)
                {
                    var child = VisualTreeHelper.GetChild(cur, i);
                    if (child is not null && visited.Add(child))
                        queue.Enqueue(child);
                }
            }

            foreach (var child in LogicalTreeHelper.GetChildren(cur))
            {
                if (child is DependencyObject dep && visited.Add(dep))
                    queue.Enqueue(dep);
            }
            if (cur is ContentControl cc && cc.Content is DependencyObject contentDep && visited.Add(contentDep))
                queue.Enqueue(contentDep);
        }
        return list;
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
