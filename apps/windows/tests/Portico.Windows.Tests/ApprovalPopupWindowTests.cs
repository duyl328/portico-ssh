using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using PasswordBox = Wpf.Ui.Controls.PasswordBox;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace Portico.Windows.Tests;

internal static class ApprovalPopupWindowTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static void RunOnSta(Action<bool, string> assert)
    {
        var sudoRec = new ApprovalRecord
        {
            Id = "apr-t306-sudo",
            HostName = "5090-gpu-lab",
            HostTier = "prod",
            Effect = "ask",
            RequiresTouchId = true,
            Command = "sudo systemctl restart docker && docker system prune -f",
            Risk = "high_risk",
            Reason = "Privilege escalation (sudo) + container prune",
            MatchedRule = "builtin:sudo-elevation",
            HostCautions = ["严禁在训练高峰期重启 GPU 容器", "变更前请先确认 NVLink 作业状态"],
            State = "pending",
            Source = "Antigravity MCP",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        var stgRec = new ApprovalRecord
        {
            Id = "apr-t306-stg",
            HostName = "gomami-jp",
            HostTier = "staging",
            Effect = "countdown_auto",
            CountdownSecs = 10,
            Command = "docker restart trace-gateway",
            Risk = "controlled",
            Reason = "STG L2 countdown auto-approve",
            MatchedRule = "policy:stg-countdown-approve",
            State = "pending",
            Source = "Codex CLI",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        var handoverRec = new ApprovalRecord
        {
            Id = "apr-t306-hw",
            HostName = "arm-robot-01",
            HostTier = "hardware",
            Effect = "handover_only",
            Command = "ros2 topic pub /arm/cmd geometry_msgs/Twist",
            Risk = "high_risk",
            Reason = "Physical actuator requires human terminal",
            State = "pending",
            Source = "cli-ai",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        var readOnlyRec = new ApprovalRecord
        {
            Id = "apr-t306-ro",
            HostName = "dev-box",
            HostTier = "dev",
            Effect = "ask",
            Command = "df -h",
            Risk = "read_only",
            Reason = "Disk check",
            State = "pending",
            Source = "mcp",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        var popup = new ApprovalPopupWindow([sudoRec, stgRec, handoverRec]);
        try
        {
            // 1. Verify non-activating Topmost Mica Alt window chrome contract
            assert(popup.Topmost, "ApprovalPopupWindow must preserve Topmost=True");
            assert(!popup.ShowActivated, "ApprovalPopupWindow must preserve ShowActivated=False");
            assert(!popup.ShowInTaskbar, "ApprovalPopupWindow must preserve ShowInTaskbar=False");
            assert(popup.ExtendsContentIntoTitleBar, "ApprovalPopupWindow must extend content into Fluent TitleBar");
            assert(popup.WindowBackdropType == WindowBackdropType.Tabbed,
                $"ApprovalPopupWindow must enable Mica Alt (WindowBackdropType.Tabbed), got {popup.WindowBackdropType}");

            popup.Show();
            FlushDispatcher(popup);

            // 1b. Verify CommandBox dark-surface hover/focus contrast overrides (prevents Light-mode whiteout)
            var commandBox = (System.Windows.Controls.TextBox)popup.FindName("CommandBox")!;
            foreach (string key in new[]
            {
                "TextControlBackgroundPointerOver",
                "TextControlBackgroundFocused",
                "TextControlBorderBrushFocused",
                "ControlFillColorSecondaryBrush",
                "ControlFillColorInputActiveBrush"
            })
            {
                assert(commandBox.Resources[key] is SolidColorBrush scb && scb.Color == Colors.Transparent,
                    $"CommandBox must override '{key}' to Transparent to preserve dark-surface contrast in Light mode");
            }

            // 2. Verify Mode 1: L3 SUDO + Host Cautions InfoBar + Batch Queue 1/3
            var queuePill = (Border)popup.FindName("QueuePill")!;
            var txtQueue = (TextBlock)popup.FindName("TxtQueueCount")!;
            var btnPrev = (Button)popup.FindName("BtnQueuePrev")!;
            var btnNext = (Button)popup.FindName("BtnQueueNext")!;
            var cautionsBar = (InfoBar)popup.FindName("CautionsInfoBar")!;
            var sudoPanel = (UIElement)popup.FindName("SudoPasswordPanel")!;
            var sudoBox = (PasswordBox)popup.FindName("SudoPasswordBox")!;
            var chkSaveSudo = (CheckBox)popup.FindName("ChkSaveSudoPassword")!;
            var txtSudoErr = (TextBlock)popup.FindName("TxtSudoError")!;
            var btnApproveSudo = (Button)popup.FindName("BtnApproveSudo")!;
            var btnApprove = (Button)popup.FindName("BtnApprove")!;
            var btnApproveJit = (Button)popup.FindName("BtnApproveJit")!;

            assert(popup.QueueCount == 3 && popup.CurrentQueueIndex == 0,
                $"Batch queue should start at 0 of 3, got index={popup.CurrentQueueIndex}, count={popup.QueueCount}");
            assert(queuePill.Visibility == Visibility.Visible && txtQueue.Text == "1 / 3",
                $"QueuePill must show '1 / 3', got '{txtQueue.Text}'");
            assert(btnPrev.Visibility == Visibility.Visible && !btnPrev.IsEnabled,
                "BtnQueuePrev must be disabled on first queued item");
            assert(btnNext.Visibility == Visibility.Visible && btnNext.IsEnabled,
                "BtnQueueNext must be enabled when subsequent items exist");

            assert(cautionsBar.IsOpen && cautionsBar.Visibility == Visibility.Visible
                   && cautionsBar.Message.Contains("严禁在训练高峰期重启 GPU 容器", StringComparison.Ordinal),
                "Host cautions must render in official CautionsInfoBar");
            assert(sudoPanel.Visibility == Visibility.Visible, "L3 SUDO mode must show SudoPasswordPanel");
            assert(btnApproveSudo.Visibility == Visibility.Visible && btnApprove.Visibility == Visibility.Collapsed,
                "L3 SUDO mode must show BtnApproveSudo and hide plain BtnApprove");

            // Empty password validation blocks submit and displays TxtSudoError
            ClickButton(btnApproveSudo);
            FlushDispatcher(popup);
            assert(txtSudoErr.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(txtSudoErr.Text),
                "Submitting empty sudo password must display inline validation error");

            VerifyTypeRampAndFontPurity(popup, "L3 SUDO mode", assert);

            // 3. Switch to item 2 (STG L2 Countdown + P-002 InfoBar + Cancel/Resume + 15m JIT + Learn-from-Popup)
            ClickButton(btnNext);
            FlushDispatcher(popup);
            assert(popup.CurrentApprovalId == stgRec.Id && txtQueue.Text == "2 / 3",
                $"Clicking Next must switch to STG L2 approval ('2 / 3'), got '{popup.CurrentApprovalId}' / '{txtQueue.Text}'");
            assert(!cautionsBar.IsOpen && cautionsBar.Visibility == Visibility.Collapsed,
                "Host cautions InfoBar must collapse when approval has no host cautions");

            var countdownBanner = (Border)popup.FindName("CountdownBanner")!;
            var countdownBar = (InfoBar)popup.FindName("CountdownInfoBar")!;
            var btnToggleCountdown = (Button)popup.FindName("BtnCancelCountdown")!;
            var learnPanel = (UIElement)popup.FindName("LearnRulePanel")!;
            var chkLearn = (CheckBox)popup.FindName("ChkLearnRule")!;
            var learnPatternBox = (TextBox)popup.FindName("LearnPatternBox")!;

            assert(countdownBanner.Visibility == Visibility.Visible, "STG L2 must show CountdownBanner");
            assert(countdownBar.Content is null, "P-002: CountdownInfoBar.Content must stay null");
            assert(Grid.GetColumn(countdownBar) == 0 && Grid.GetColumn(btnToggleCountdown) == 1,
                "P-002: CountdownInfoBar must sit in Col 0 and BtnCancelCountdown in Col 1");
            assert(countdownBar.Severity == InfoBarSeverity.Warning
                   && Equals(btnToggleCountdown.Content, "取消倒计时")
                   && !popup.IsCountdownPaused,
                "Active STG countdown must use Warning InfoBar and '取消倒计时' action");
            assert(btnApproveJit.Visibility == Visibility.Visible && btnApprove.Visibility == Visibility.Visible,
                "STG L2 must expose both '批准 + 15m JIT' and '批准执行'");
            assert(learnPanel.Visibility == Visibility.Visible && learnPatternBox.Text == "docker restart",
                $"Learn-from-Popup must prefill command prefix 'docker restart', got '{learnPatternBox.Text}'");

            // Pause countdown -> switches to Informational InfoBar + '恢复倒计时'
            ClickButton(btnToggleCountdown);
            FlushDispatcher(popup);
            assert(popup.IsCountdownPaused
                   && countdownBar.Severity == InfoBarSeverity.Informational
                   && Equals(btnToggleCountdown.Content, "恢复倒计时"),
                "Clicking '取消倒计时' must pause countdown and switch button to '恢复倒计时'");

            // Switch to item 3 (HandoverOnly), then return to item 2 and verify paused state persisted
            ClickButton(btnNext);
            FlushDispatcher(popup);
            var handoverBanner = (UIElement)popup.FindName("HandoverNoticeBanner")!;
            var btnHandover = (Button)popup.FindName("BtnHandover")!;
            assert(popup.CurrentApprovalId == handoverRec.Id && txtQueue.Text == "3 / 3" && !btnNext.IsEnabled,
                "Item 3 must show HandoverOnly at '3 / 3' with Next disabled");
            assert(handoverBanner.Visibility == Visibility.Visible && btnHandover.Appearance == ControlAppearance.Primary,
                "HandoverOnly must show HandoverNoticeBanner and promote BtnHandover to Primary");

            ClickButton(btnPrev);
            FlushDispatcher(popup);
            assert(popup.CurrentApprovalId == stgRec.Id && popup.IsCountdownPaused
                   && Equals(btnToggleCountdown.Content, "恢复倒计时"),
                "Returning to STG L2 item in queue must preserve its paused countdown state");

            // Resume countdown -> restores Warning InfoBar + '取消倒计时'
            ClickButton(btnToggleCountdown);
            FlushDispatcher(popup);
            assert(!popup.IsCountdownPaused
                   && countdownBar.Severity == InfoBarSeverity.Warning
                   && Equals(btnToggleCountdown.Content, "取消倒计时"),
                "Clicking '恢复倒计时' must resume countdown and restore Warning InfoBar");

            // Reveal Learn-from-Popup pattern editor and verify Type Ramp & Font Purity
            chkLearn.IsChecked = true;
            FlushDispatcher(popup);
            assert(learnPatternBox.Visibility == Visibility.Visible,
                "Checking Learn-from-Popup must reveal LearnPatternBox");
            VerifyTypeRampAndFontPurity(popup, "STG L2 + Learn mode", assert);

            // 4. Verify async callbacks: Learn-from-Popup + Approve advances queue automatically instead of closing
            string? learnedHost = null;
            string? learnedPattern = null;
            string? learnedEffect = null;
            string? approvedId = null;
            popup.LearnRuleRequested += (host, pattern, effect) =>
            {
                learnedHost = host;
                learnedPattern = pattern;
                learnedEffect = effect;
                return Task.CompletedTask;
            };
            popup.ApproveRequested += id =>
            {
                approvedId = id;
                return Task.CompletedTask;
            };

            ClickButton(btnApprove);
            FlushDispatcher(popup);
            assert(learnedHost == "gomami-jp" && learnedPattern == "docker restart" && learnedEffect == "allow",
                $"LearnRuleRequested received unexpected payload ({learnedHost}, {learnedPattern}, {learnedEffect})");
            assert(approvedId == stgRec.Id, $"ApproveRequested expected '{stgRec.Id}', got '{approvedId}'");
            assert(popup.QueueCount == 2 && popup.IsVisible,
                $"Completing 1 of 3 queued approvals must auto-advance and stay open (QueueCount={popup.QueueCount})");

            // 5. Verify SUDO memory-only injection clears password immediately & passes save flag
            string? sudoId = null;
            string? sudoPwd = null;
            bool sudoSave = false;
            popup.ApproveSudoPasswordRequested += (id, pwd, save) =>
            {
                sudoId = id;
                sudoPwd = pwd;
                sudoSave = save;
                return Task.CompletedTask;
            };

            popup.SelectPreviousApproval();
            FlushDispatcher(popup);
            assert(popup.CurrentApprovalId == sudoRec.Id, "Must navigate back to SUDO item");
            sudoBox.Password = "ephemeral-secret-pass";
            chkSaveSudo.IsChecked = true;
            ClickButton(btnApproveSudo);
            FlushDispatcher(popup);
            assert(sudoId == sudoRec.Id && sudoPwd == "ephemeral-secret-pass" && sudoSave,
                "ApproveSudoPasswordRequested must receive id, memory password, and save=true");
            assert(string.IsNullOrEmpty(sudoBox.Password),
                "SudoPasswordBox must clear sensitive password immediately after submit");
            assert(popup.QueueCount == 1 && popup.CurrentApprovalId == handoverRec.Id,
                "After SUDO approval completes, popup must advance to remaining handover item");

            // 5b. Verify BtnApproveJit invokes ApproveWithJitRequested(id, 900)
            string? jitId = null;
            long jitTtl = 0;
            popup.ApproveWithJitRequested += (id, ttl) =>
            {
                jitId = id;
                jitTtl = ttl;
                return Task.CompletedTask;
            };
            var stgJitRec = new ApprovalRecord
            {
                Id = "apr-t306-jit",
                HostName = "gomami-jp",
                HostTier = "staging",
                Effect = "countdown_auto",
                CountdownSecs = 8,
                Command = "docker compose restart api",
                Risk = "controlled",
                Reason = "STG L2 JIT grant",
                State = "pending",
                Source = "Codex CLI",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            };
            popup.SetQueue([stgJitRec, readOnlyRec]);
            FlushDispatcher(popup);
            ClickButton(btnApproveJit);
            FlushDispatcher(popup);
            assert(jitId == stgJitRec.Id && jitTtl == 900,
                $"BtnApproveJit must invoke ApproveWithJitRequested('{stgJitRec.Id}', 900), got ('{jitId}', {jitTtl})");
            assert(popup.QueueCount == 1 && popup.CurrentApprovalId == readOnlyRec.Id,
                "Completing JIT approval must advance queue to remaining read-only item");

            // 6. Verify L1 Read-Only uses quiet healthy single-dot pill (no saturated green wash)
            var quietDot = (Ellipse)popup.FindName("RiskQuietDot")!;
            assert(quietDot.Visibility == Visibility.Visible,
                "L1 read_only risk badge must display quiet healthy 6px online dot");
            VerifyTypeRampAndFontPurity(popup, "L1 quiet read-only mode", assert);
        }
        finally
        {
            popup.ForceClose();
        }
    }

    public static void VerifyMainWindowQueueWiringOnSta(MainWindow mainWindow, Action<bool, string> assert)
    {
        var rec1 = new ApprovalRecord
        {
            Id = "mw-apr-1",
            HostName = "5090-gpu-lab",
            HostTier = "prod",
            Effect = "ask",
            RequiresTouchId = true,
            Command = "sudo systemctl restart docker",
            Risk = "high_risk",
            Reason = "Sudo restart",
            State = "pending",
            Source = "Antigravity MCP",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };
        var rec2 = new ApprovalRecord
        {
            Id = "mw-apr-2",
            HostName = "gomami-jp",
            HostTier = "staging",
            Effect = "countdown_auto",
            CountdownSecs = 10,
            Command = "docker restart trace-gateway",
            Risk = "controlled",
            Reason = "STG L2 countdown",
            State = "pending",
            Source = "Codex CLI",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };
        var rec3 = new ApprovalRecord
        {
            Id = "mw-apr-3",
            HostName = "arm-robot-01",
            HostTier = "hardware",
            Effect = "handover_only",
            Command = "ros2 topic pub /arm/cmd geometry_msgs/Twist",
            Risk = "high_risk",
            Reason = "Hardware manual execution",
            State = "pending",
            Source = "cli-ai",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        try
        {
            // Background arrival #1 must open without stealing focus (no Activate)
            mainWindow.ShowOrEnqueueApprovalPopup(rec1, userInitiated: false);
            FlushDispatcher(mainWindow);
            var popup = mainWindow.ActiveApprovalPopup;
            assert(popup is not null && popup.IsVisible, "MainWindow must open ActiveApprovalPopup for first background approval");
            assert(!mainWindow.LastApprovalPopupActivated,
                "Background tray approval (userInitiated=false) must NEVER call Activate() so ShowActivated=False holds");
            assert(popup!.QueueCount == 1 && popup.CurrentApprovalId == rec1.Id,
                $"Expected queue count 1 at '{rec1.Id}', got {popup.QueueCount} / '{popup.CurrentApprovalId}'");

            // Background arrival #2 must enqueue into the SAME popup instance without dropping or stealing focus
            mainWindow.ShowOrEnqueueApprovalPopup(rec2, userInitiated: false);
            FlushDispatcher(popup);
            assert(ReferenceEquals(mainWindow.ActiveApprovalPopup, popup),
                "Second concurrent approval must reuse the active ApprovalPopupWindow instance");
            assert(!mainWindow.LastApprovalPopupActivated,
                "Background enqueue (userInitiated=false) must NOT steal focus");
            assert(popup.QueueCount == 2 && popup.CurrentApprovalId == rec1.Id,
                $"Background enqueue must keep active item '{rec1.Id}' and raise QueueCount to 2 (got {popup.QueueCount} / '{popup.CurrentApprovalId}')");
            var txtQueue = (TextBlock)popup.FindName("TxtQueueCount")!;
            assert(txtQueue.Text == "1 / 2", $"MainWindow batch queue pill expected '1 / 2', got '{txtQueue.Text}'");

            // User-initiated click on approval #3 must enqueue, focus new item, and activate popup
            mainWindow.ShowOrEnqueueApprovalPopup(rec3, userInitiated: true);
            FlushDispatcher(popup);
            assert(ReferenceEquals(mainWindow.ActiveApprovalPopup, popup),
                "User-initiated approval must enqueue into the active ApprovalPopupWindow instance");
            assert(mainWindow.LastApprovalPopupActivated,
                "User-initiated approval (userInitiated=true) must activate the popup");
            assert(popup.QueueCount == 3 && popup.CurrentApprovalId == rec3.Id && txtQueue.Text == "3 / 3",
                $"User-initiated enqueue must focus '{rec3.Id}' at '3 / 3' (got '{popup.CurrentApprovalId}' / '{txtQueue.Text}')");

            // Closing popup must clear MainWindow._approvalPopup state cleanly
            popup.ForceClose();
            FlushDispatcher(mainWindow);
            assert(mainWindow.ActiveApprovalPopup is null,
                "Closing ApprovalPopupWindow must clear MainWindow.ActiveApprovalPopup");
        }
        finally
        {
            mainWindow.ActiveApprovalPopup?.ForceClose();
        }
    }

    private static void ClickButton(ButtonBase button)
    {
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static void VerifyTypeRampAndFontPurity(DependencyObject root, string context, Action<bool, string> assert)
    {
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            if (tb.Visibility != Visibility.Visible || !IsEffectivelyVisible(tb) || string.IsNullOrWhiteSpace(tb.Text) || IsInsideIconElement(tb))
                continue;

            assert(AllowedTypeRampSizes.Any(s => Math.Abs(tb.FontSize - s) < 0.01),
                $"ApprovalPopupWindow ({context}) TextBlock '{tb.Text}' has non-ramp FontSize={tb.FontSize}");

            bool isMono = tb.FontFamily?.Source?.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase) == true
                       || tb.FontFamily?.Source?.Contains("Consolas", StringComparison.OrdinalIgnoreCase) == true;
            if (isMono)
            {
                bool insideAllowedCodeScope = IsInsideAutomationId(tb, "ApprovalCommandCodeBox")
                                              || IsInsideAutomationId(tb, "ApprovalLearnPatternBox");
                assert(insideAllowedCodeScope,
                    $"Phase 2 Font Purity violation ({context}): MonoFont TextBlock '{tb.Text}' must reside strictly inside ApprovalCommandCodeBox/ApprovalLearnPatternBox");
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
            if (cur is SymbolIcon or FontIcon or IconElement or TitleBarButton)
                return true;
            cur = GetParent(cur);
        }
        return false;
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
