using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Portico.Windows.Tests;

internal static class CoreDialogsTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static async Task RunUnitTestsAsync(
        Func<string, Func<Task>, Task> runTest,
        Action<bool, string> assert)
    {
        await runTest("HostSshQuickParser parses ssh CLI, ProxyJump, URI, and host:port while ignoring plain hosts & IPv6", () =>
        {
            assert(HostSshQuickParser.TryParse("ssh ops@gpu.lab -p 2222", out var p1) && p1 is not null, "ssh -p parse");
            assert(p1!.Host == "gpu.lab" && p1.Port == 2222 && p1.Username == "ops" && p1.ProxyJump is null,
                $"unexpected p1: {p1}");

            assert(HostSshQuickParser.TryParse("ssh -p2200 -J jump@bastion:22 -i ~/.ssh/id_ed25519 root@10.0.0.5", out var p2) && p2 is not null,
                "ssh -p2200 -J -i parse");
            assert(p2!.Host == "10.0.0.5" && p2.Port == 2200 && p2.Username == "root" && p2.ProxyJump == "jump@bastion:22",
                $"unexpected p2: {p2}");

            assert(HostSshQuickParser.TryParse("ssh://dev@192.168.1.99:2222", out var p3) && p3 is not null, "ssh:// parse");
            assert(p3!.Host == "192.168.1.99" && p3.Port == 2222 && p3.Username == "dev", $"unexpected p3: {p3}");

            assert(HostSshQuickParser.TryParse("10.0.0.88:2222", out var p4) && p4 is not null, "host:port parse");
            assert(p4!.Host == "10.0.0.88" && p4.Port == 2222 && p4.Username is null, $"unexpected p4: {p4}");

            assert(!HostSshQuickParser.TryParse("10.0.0.10", out _), "plain IPv4 should not trigger quick-ssh parse");
            assert(!HostSshQuickParser.TryParse("2001:db8::1", out _), "IPv6 literal must not trigger host:port parse");
            return Task.CompletedTask;
        });

        await runTest("AtomicCommandContent.ExtractParameters deduplicates {{param}} tokens preserving order", () =>
        {
            var p = AtomicCommandContent.ExtractParameters("docker logs --tail {{lines}} {{ container }} && echo {{lines}}");
            assert(p.Count == 2 && p[0] == "lines" && p[1] == "container",
                $"expected [lines, container], got [{string.Join(", ", p)}]");
            assert(AtomicCommandContent.ExtractParameters("uname -a").Count == 0, "no placeholders expected");
            return Task.CompletedTask;
        });

        await runTest("QuickJumpPaletteCatalog matches hosts by name/group/tag/tier/purpose and commands by keywords", () =>
        {
            var host = new HostItem
            {
                Id = "h-gpu",
                Name = "5090-gpu-lab",
                Group = "AI Lab",
                Username = "dev",
                Tier = "prod",
                Tags = ["cuda", "inference"],
                Endpoints = [new HostEndpoint { Label = "LAN", Address = "10.0.0.50", Port = 22 }],
                Profile = new HostProfile { Purpose = "模型推理", Hardware = "RTX 5090" }
            };
            assert(QuickJumpPaletteCatalog.MatchesHost(host, "gpu cuda"), "multi-token name + tag");
            assert(QuickJumpPaletteCatalog.MatchesHost(host, "AI Lab"), "group match");
            assert(QuickJumpPaletteCatalog.MatchesHost(host, "PROD 5090"), "tier + hardware match");
            assert(!QuickJumpPaletteCatalog.MatchesHost(host, "nonexistent-token"), "non-match must return false");

            var jitCmd = QuickJumpPaletteCatalog.GlobalCommands.First(c => c.Id == "action:revoke_all_jit");
            assert(jitCmd.IsDanger, "revoke_all_jit command must be flagged IsDanger");
            assert(QuickJumpPaletteCatalog.MatchesCommand(jitCmd, "急停 jit"), "command multi-token match");
            return Task.CompletedTask;
        });
    }

    public static void RunOnSta(
        MainWindow win,
        List<HostItem> hosts,
        Dictionary<string, HostSnapshot> snaps,
        DaemonClient client,
        Action<bool, string> assert)
    {
        // 1. ConfirmDialog native ContentDialog + backward-compatible FluentWindow
        var confirmCd = ConfirmDialog.CreateContentDialog("移除主机", "确认移除 prod-api？", "移除主机", isConfirm: true, isDestructive: true);
        assert(confirmCd.PrimaryButtonAppearance == ControlAppearance.Danger && confirmCd.DefaultButton == ContentDialogButton.Close,
            "Destructive ConfirmDialog ContentDialog must use Danger Primary and Close DefaultButton");
        var confirmTask = win.DialogService.ShowDialogAsync(confirmCd);
        FlushDispatcher(win);
        assert(win.DialogService.HasActiveDialog && win.DialogService.IsOverlaySuspended,
            "ConfirmDialog ContentDialog must mount on RootContentDialogHost and suspend overlay");
        VerifyTypeRampAndFontPurity(confirmCd, "ConfirmDialog ContentDialog", assert);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Dismiss ConfirmDialog ContentDialog");
        PumpUntil(win, () => confirmTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(confirmTask.Result == ContentDialogResult.Primary, "ConfirmDialog ContentDialog must return Primary");

        var legacyConfirm = new ConfirmDialog("移除主机", "确认移除 prod-api？", "移除主机", isConfirm: true, isDestructive: true);
        try
        {
            assert(legacyConfirm.WindowBackdropType == WindowBackdropType.Tabbed, "ConfirmDialog window must use Mica Alt");
            VerifyTypeRampAndFontPurity(legacyConfirm, "ConfirmDialog Window", assert);
        }
        finally { legacyConfirm.Close(); }

        // 2. WorkspaceFormDialog native ContentDialog validation + backward-compatible window
        var (wsCd, wsContent) = WorkspaceFormDialog.CreateContentDialog("prod-api", "", "/srv/app");
        assert(!wsContent.TryValidate(out _), "WorkspaceFormContent must reject blank name");
        var wsInfoBar = (InfoBar)wsContent.FindName("ValidationInfoBar")!;
        assert(wsInfoBar.IsOpen && wsInfoBar.Visibility == Visibility.Visible,
            "WorkspaceFormContent validation error must open native InfoBar");
        ((Wpf.Ui.Controls.TextBox)wsContent.FindName("NameBox")!).Text = "portico-api";
        assert(wsContent.TryValidate(out _) && wsContent.WorkspaceName == "portico-api" && wsContent.WorkspaceRoot == "/srv/app",
            "WorkspaceFormContent must validate when both fields are populated");

        var wsTask = win.DialogService.ShowDialogAsync(wsCd);
        FlushDispatcher(win);
        VerifyTypeRampAndFontPurity(wsCd, "WorkspaceFormDialog ContentDialog", assert);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Dismiss WorkspaceFormDialog ContentDialog");
        PumpUntil(win, () => wsTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(wsTask.Result == ContentDialogResult.Primary, "WorkspaceFormDialog ContentDialog must return Primary");

        var legacyWs = new WorkspaceFormDialog("prod-api", "portico-api", "/srv/app");
        try
        {
            assert(legacyWs.WindowBackdropType == WindowBackdropType.Tabbed, "WorkspaceFormDialog window must use Mica Alt");
            VerifyTypeRampAndFontPurity(legacyWs, "WorkspaceFormDialog Window", assert);
        }
        finally { legacyWs.Close(); }

        // 3. AtomicCommandDialog native ContentDialog ({{param}} live preview + Risk tiers + Suggestion factory)
        var suggestion = new CommandSuggestionItem
        {
            Id = "sug-t305a",
            SuggestedName = "docker-tail",
            Description = "查看容器日志",
            HostName = "prod-api",
            SkeletonTemplate = "docker logs --tail {{lines}} {{container}}",
            InferredRisk = "high_risk",
            SuccessCount = 5
        };
        var (cmdCd, cmdContent) = AtomicCommandDialog.CreateSuggestionContentDialog(suggestion);
        assert(cmdContent.CommandName == "docker-tail" && cmdContent.RiskLevel == "high_risk",
            "AtomicCommandDialog suggestion factory must populate name and high_risk tier");
        assert(cmdContent.DetectedParameters.Count == 2
               && cmdContent.DetectedParameters[0] == "lines"
               && cmdContent.DetectedParameters[1] == "container",
            "AtomicCommandContent must detect live {{param}} placeholders");
        var paramPanel = (Panel)cmdContent.FindName("ParamChipsPanel")!;
        assert(paramPanel.Visibility == Visibility.Visible && paramPanel.Children.Count == 3,
            "AtomicCommandContent must render prefix + 2 quiet parameter chips");

        var cmdTask = win.DialogService.ShowDialogAsync(cmdCd);
        FlushDispatcher(win);
        VerifyTypeRampAndFontPurity(cmdCd, "AtomicCommandDialog ContentDialog", assert);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Dismiss AtomicCommandDialog ContentDialog");
        PumpUntil(win, () => cmdTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));

        var legacyCmd = AtomicCommandDialog.ForSuggestion(suggestion);
        try
        {
            assert(legacyCmd.WindowBackdropType == WindowBackdropType.Tabbed, "AtomicCommandDialog window must use Mica Alt");
            VerifyTypeRampAndFontPurity(legacyCmd, "AtomicCommandDialog Window", assert);
        }
        finally { legacyCmd.Close(); }

        // 4. HostFormDialog native ContentDialog (SSH quick-parse + concurrent multi-endpoint probe & optimal sort + metadata/cautions)
        var (hostCd, hostContent) = HostFormDialog.CreateContentDialog(client, existing: null);
        hostContent.EndpointEditor.SetFirstRowAddressForTesting("ssh root@10.9.8.7 -p 2222 -J jump@bastion:22");
        assert(((Wpf.Ui.Controls.TextBox)hostContent.FindName("UserBox")!).Text == "root",
            "HostFormContent quick-ssh paste must populate UserBox");
        assert(((Wpf.Ui.Controls.TextBox)hostContent.FindName("ProxyJumpBox")!).Text == "jump@bastion:22",
            "HostFormContent quick-ssh paste must populate ProxyJumpBox");
        assert(((Wpf.Ui.Controls.TextBox)hostContent.FindName("NameBox")!).Text == "10.9.8.7",
            "HostFormContent quick-ssh paste must default empty NameBox to parsed host");

        // Add a second faster endpoint and verify concurrent probe + latency-based optimal reorder
        hostContent.EndpointEditor.AddRow(null, "LAN-Fast", "192.168.1.50", 22, false);
        hostContent.ProbeOverrideForTesting = (label, addr, port) =>
        {
            long rtt = addr == "192.168.1.50" ? 4 : 92;
            return Task.FromResult(new EndpointProbeResult(label, addr, port, true, rtt, "SSH-2.0-OpenSSH_9.6", null));
        };

        var probeTask = hostContent.RunEndpointProbeAsync();
        PumpUntil(win, () => probeTask.IsCompleted, TimeSpan.FromSeconds(3));
        var probeSummary = probeTask.Result;
        assert(probeSummary is not null && probeSummary.ReachableCount == 2 && probeSummary.FastestReachable?.Address == "192.168.1.50",
            $"Expected LAN-Fast (192.168.1.50) to win concurrent probe, got {probeSummary?.FastestReachable}");
        assert(probeSummary!.CanOptimizeOrder, "Expected CanOptimizeOrder=true when faster endpoint is second");
        assert(hostContent.ApplyOptimalEndpointOrder(), "ApplyOptimalEndpointOrder must reorder endpoints by RTT");
        var drafts = hostContent.EndpointEditor.SnapshotDrafts();
        assert(drafts[0].Address == "192.168.1.50" && drafts[1].Address == "10.9.8.7",
            $"Optimal sort expected 192.168.1.50 first, got {drafts[0].Address}, {drafts[1].Address}");

        ((Wpf.Ui.Controls.TextBox)hostContent.FindName("PurposeBox")!).Text = "模型推理";
        ((Wpf.Ui.Controls.TextBox)hostContent.FindName("HardwareBox")!).Text = "RTX 5090 · 64GB";
        ((Wpf.Ui.Controls.TextBox)hostContent.FindName("CautionsBox")!).Text = "禁止重启训练节点";
        assert(hostContent.TryValidate(out _), "HostFormContent with valid endpoints and metadata must validate");

        var hostTask = win.DialogService.ShowDialogAsync(hostCd);
        FlushDispatcher(win);
        VerifyTypeRampAndFontPurity(hostCd, "HostFormDialog ContentDialog", assert);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None), "Dismiss HostFormDialog ContentDialog");
        PumpUntil(win, () => hostTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));

        var legacyHost = new HostFormDialog(client, hosts[0]);
        try
        {
            assert(legacyHost.WindowBackdropType == WindowBackdropType.Tabbed, "HostFormDialog window must use Mica Alt");
            VerifyTypeRampAndFontPurity(legacyHost, "HostFormDialog Window", assert);
        }
        finally { legacyHost.Close(); }

        // 5. QuickJumpDialog native ContentDialog (fuzzy host search, > commands, Enter / Shift+Enter / Ctrl+F)
        var standaloneQj = new QuickJumpContent(hosts, snaps);
        standaloneQj.SetQuery("docker");
        assert(standaloneQj.TryCommitCurrentSelection(QuickJumpAction.Detail), "Shift+Enter detail commit must succeed");
        assert(standaloneQj.Result?.Host?.Id == "h-1" && standaloneQj.Result.Action == QuickJumpAction.Detail && !standaloneQj.Result.OpenTerminal,
            "Detail commit must select matched host with Detail action");

        assert(standaloneQj.TryCommitCurrentSelection(QuickJumpAction.Files), "Ctrl+F files commit must succeed");
        assert(standaloneQj.Result?.Host?.Id == "h-1" && standaloneQj.Result.Action == QuickJumpAction.Files,
            "Files commit must select matched host with Files action");

        var (qjCd, qjContent) = QuickJumpDialog.CreateContentDialog(hosts, snaps);
        assert(!qjCd.IsFooterVisible, "QuickJumpDialog ContentDialog must hide redundant footer buttons");
        qjContent.SetQuery("> jit");
        assert(qjContent.ActionableItemCount == 2, $"Expected 2 matched '>' JIT commands (nav:ai + revoke_all_jit), got {qjContent.ActionableItemCount}");
        qjContent.SetQuery("> revoke jit");
        assert(qjContent.ActionableItemCount == 1, $"Expected 1 matched '>' revoke JIT command, got {qjContent.ActionableItemCount}");

        var qjTask = win.DialogService.ShowDialogAsync(qjCd);
        FlushDispatcher(win);
        VerifyTypeRampAndFontPurity(qjCd, "QuickJumpDialog ContentDialog", assert);
        assert(qjContent.HandleShortcutKey(Key.Enter, ModifierKeys.None), "Enter in QuickJump ContentDialog must commit command");
        PumpUntil(win, () => qjTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(qjTask.Result == ContentDialogResult.Primary && qjContent.Result?.CommandId == "action:revoke_all_jit",
            $"Expected command 'action:revoke_all_jit', got result={qjTask.Result}, cmd={qjContent.Result?.CommandId}");

        var legacyQj = new QuickJumpDialog(hosts, snaps);
        try
        {
            assert(legacyQj.WindowBackdropType == WindowBackdropType.Tabbed, "QuickJumpDialog window must use Mica Alt");
            VerifyTypeRampAndFontPurity(legacyQj, "QuickJumpDialog Window", assert);
        }
        finally { legacyQj.Close(); }
    }

    private static void VerifyTypeRampAndFontPurity(DependencyObject root, string context, Action<bool, string> assert)
    {
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            if (tb.Visibility != Visibility.Visible || !IsEffectivelyVisible(tb) || string.IsNullOrWhiteSpace(tb.Text) || IsInsideIconElement(tb))
                continue;

            assert(AllowedTypeRampSizes.Any(s => Math.Abs(tb.FontSize - s) < 0.01),
                $"{context} TextBlock '{tb.Text}' has non-ramp FontSize={tb.FontSize}");

            bool isMono = tb.FontFamily?.Source?.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase) == true
                       || tb.FontFamily?.Source?.Contains("Consolas", StringComparison.OrdinalIgnoreCase) == true;
            if (isMono)
            {
                bool insideAllowedScope = IsInsideAutomationId(tb, "AtomicCommandTemplateBox");
                assert(insideAllowedScope,
                    $"Phase 2 Font Purity violation ({context}): MonoFont TextBlock '{tb.Text}' outside AtomicCommandTemplateBox");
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

    private static void PumpUntil(Window win, Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            FlushDispatcher(win);
            if (!condition())
                Thread.Sleep(10);
        }
        FlushDispatcher(win);
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
