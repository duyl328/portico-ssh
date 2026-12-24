using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Portico.Windows.Tests;

/// <summary>
/// Regression suite for M3-GAP-1-1:
/// 1. Mixed visual/logical tree traversal safety when Grid RowDefinition/ColumnDefinition or inline Run/Span
///    (non-Visual DependencyObjects) are yielded by LogicalTreeHelper during descendant or ancestor walks.
/// 2. T-305b security &amp; authentication native ContentDialogs under live Application.Current Light/Dark
///    theme resources, verifying real MainWindow RootContentDialogHost presentation and paired
///    TerminalBridge WebView2 Airspace suspend/resume transitions.
/// </summary>
internal static class VisualTreeSafetyAndAuthDialogStaTests
{
    public static void RunOnSta(
        MainWindow win,
        Application app,
        List<HostItem> hosts,
        DaemonClient client,
        Action<bool, string> assert)
    {
        VerifyMixedVisualAndLogicalTreeSafety(assert);
        VerifySecurityAuthDialogsThemedAirspaceIntegration(win, app, hosts, client, assert);
    }

    private static void VerifyMixedVisualAndLogicalTreeSafety(Action<bool, string> assert)
    {
        var grid = new Grid();
        var row0 = new RowDefinition { Height = GridLength.Auto };
        var row1 = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };
        var col0 = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
        var col1 = new ColumnDefinition { Width = GridLength.Auto };
        grid.RowDefinitions.Add(row0);
        grid.RowDefinitions.Add(row1);
        grid.ColumnDefinitions.Add(col0);
        grid.ColumnDefinitions.Add(col1);

        var inlineRun = new Run("inline-run-payload");
        var spanRun = new Run("nested-span-run");
        var richText = new TextBlock();
        richText.Inlines.Add(inlineRun);
        richText.Inlines.Add(new Span(spanRun));
        Grid.SetRow(richText, 0);
        Grid.SetColumn(richText, 0);

        var card = new CardControl
        {
            Header = new TextBlock { Text = "card-header-text" },
            Content = new SymbolIcon { Symbol = SymbolRegular.Shield24 }
        };
        Grid.SetRow(card, 1);
        Grid.SetColumn(card, 0);

        grid.Children.Add(richText);
        grid.Children.Add(card);

        var hostWin = new Window
        {
            Width = 480,
            Height = 240,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.None,
            Content = grid
        };

        hostWin.Show();
        FlushDispatcher(hostWin);
        try
        {
            // Confirm WPF indeed exposes non-Visual DependencyObjects via LogicalTreeHelper on Grid & TextBlock.
            var gridLogicalChildren = LogicalTreeHelper.GetChildren(grid).OfType<DependencyObject>().ToList();
            assert(gridLogicalChildren.Any(c => c is RowDefinition or ColumnDefinition),
                "Fixture sanity check: LogicalTreeHelper.GetChildren(Grid) must yield RowDefinition/ColumnDefinition");
            assert(!IsVisualNode(row0) && !IsVisualNode(col0),
                "RowDefinition/ColumnDefinition must be non-Visual DependencyObjects");

            var textLogicalChildren = LogicalTreeHelper.GetChildren(richText).OfType<DependencyObject>().ToList();
            assert(textLogicalChildren.Any(c => c is Run),
                "Fixture sanity check: LogicalTreeHelper.GetChildren(TextBlock) must yield inline Run");
            assert(!IsVisualNode(inlineRun) && !IsVisualNode(spanRun),
                "Run elements must be non-Visual DependencyObjects");

            // Guarded descendant collection must traverse visual + logical trees without InvalidOperationException.
            var textBlocks = CollectDescendantsSafe<TextBlock>(grid);
            assert(textBlocks.Contains(richText) && textBlocks.Any(t => t.Text == "card-header-text"),
                "Safe mixed-tree traversal must discover all TextBlocks across Grid and CardControl.Header");

            var runs = CollectDescendantsSafe<Run>(grid);
            assert(runs.Contains(inlineRun) && runs.Contains(spanRun),
                "Safe mixed-tree traversal must discover inline Run nodes without throwing on VisualTreeHelper");

            var rowDefs = CollectDescendantsSafe<RowDefinition>(grid);
            var colDefs = CollectDescendantsSafe<ColumnDefinition>(grid);
            assert(rowDefs.Contains(row0) && rowDefs.Contains(row1) && colDefs.Contains(col0) && colDefs.Contains(col1),
                $"Safe mixed-tree traversal must visit all fixture RowDefinitions/ColumnDefinitions (got {rowDefs.Count}/{colDefs.Count})");

            // Guarded ancestor & visual-child helpers must handle non-Visual DependencyObjects gracefully.
            assert(UiAutomationTests.IsDescendantOf(row0, grid),
                "UiAutomationTests.IsDescendantOf must safely walk upward from RowDefinition via LogicalTreeHelper");
            assert(UiAutomationTests.IsDescendantOf(col0, grid),
                "UiAutomationTests.IsDescendantOf must safely walk upward from ColumnDefinition via LogicalTreeHelper");
            assert(UiAutomationTests.IsDescendantOf(inlineRun, grid) && UiAutomationTests.IsDescendantOf(spanRun, grid),
                "UiAutomationTests.IsDescendantOf must safely walk upward from Run/Span to ancestor Grid");
            assert(UiAutomationTests.FindFirstVisualChild<TextBlock>(row0) is null
                   && UiAutomationTests.FindFirstVisualChild<TextBlock>(inlineRun) is null,
                "UiAutomationTests.FindFirstVisualChild must return null safely for non-Visual roots");
        }
        finally
        {
            hostWin.Close();
        }
    }

    private static void VerifySecurityAuthDialogsThemedAirspaceIntegration(
        MainWindow win,
        Application app,
        List<HostItem> hosts,
        DaemonClient client,
        Action<bool, string> assert)
    {
        assert(ReferenceEquals(Application.Current, app),
            "STA integration suite must run against the single initialized WPF Application instance");
        foreach (string key in new[]
                 {
                     "FluentTitleStyle",
                     "FluentBodyStyle",
                     "FluentMonoCaptionStyle",
                     "FluentSurfaceCard",
                     "QuietLatencyBgBrush",
                     "ControlElevationBorderBrush"
                 })
        {
            assert(app.TryFindResource(key) is not null,
                $"Initialized LightTheme/FluentStyles context must resolve resource '{key}'");
        }

        var policy = new SecurityPolicyService(client);
        const string pubKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl portico-managed";

        var challenge = new KbiChallengeModel
        {
            ChallengeId = "kbi-sta-airspace",
            HostName = hosts[0].Name,
            Username = hosts[0].Username,
            Prompts = [new KbiPromptModel { Prompt = "OTP", Echo = false }],
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
        };

        // Mount all 4 T-305b native ContentDialogs on the real MainWindow.DialogService (RootContentDialogHost)
        // and confirm paired TerminalBridge WebView2 Airspace suspend/resume transitions.
        var dialogs = new (string Label, ContentDialog Dialog)[]
        {
            ("KeyDetailDialog", SecurityAuthDialogFactory.CreateKeyDetailContentDialog(
                policy, "s-sta", "portico-ed25519", "ssh_private_key", pubKey, null, hosts, out _)),
            ("KbiChallengeDialog", SecurityAuthDialogFactory.CreateKbiChallengeContentDialog(
                challenge, out _)),
            ("OnePasswordImportDialog", SecurityAuthDialogFactory.CreateOnePasswordImportContentDialog(
                client, out _, autoScan: false)),
            ("AuthAssistantDialog", SecurityAuthDialogFactory.CreateAuthAssistantContentDialog(
                client, hosts[0], out _, autoLoadVaultKeys: false))
        };

        int suspendCount = 0;
        int resumeCount = 0;
        using var bridge = new TerminalBridge();
        using var registration = win.DialogService.RegisterTerminalBridge(bridge);
        bridge.OverlaySuspensionChanged += suspended =>
        {
            if (suspended) suspendCount++;
            else resumeCount++;
        };

        foreach (var (label, dialog) in dialogs)
        {
            var showTask = win.DialogService.ShowDialogAsync(dialog);
            PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
            assert(win.DialogService.HasActiveDialog && win.DialogService.IsOverlaySuspended,
                $"{label} must mount on RootContentDialogHost and suspend overlay");
            assert(bridge.IsSuspendedForOverlay,
                $"{label} must suspend registered TerminalBridge for WebView2 Airspace");
            assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None),
                $"{label} must dismiss cleanly from RootContentDialogHost");
            PumpUntil(win, () => showTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
            assert(showTask.IsCompletedSuccessfully && showTask.Result == ContentDialogResult.None,
                $"{label} ShowDialogAsync must complete cleanly with ContentDialogResult.None");
            assert(!bridge.IsSuspendedForOverlay,
                $"{label} dismissal must immediately resume TerminalBridge");
        }

        assert(suspendCount == 4 && resumeCount == 4 && !bridge.IsSuspendedForOverlay,
            $"All 4 T-305b dialogs must pair suspend/resume cleanly on real RootContentDialogHost (suspend={suspendCount}, resume={resumeCount})");

        // Verify all 4 T-305b dialog bodies also resolve StaticResource cleanly under DarkTheme.
        ThemeManager.Apply(AppThemeMode.Dark, app);
        try
        {
            _ = SecurityAuthDialogFactory.CreateKeyDetailContentDialog(
                policy, "s-dark", "portico-dark", "ssh_private_key", pubKey, null, hosts, out _);
            _ = SecurityAuthDialogFactory.CreateKbiChallengeContentDialog(challenge, out var darkKbi);
            darkKbi.StopExpiryTimer();
            _ = SecurityAuthDialogFactory.CreateOnePasswordImportContentDialog(client, out _, autoScan: false);
            _ = SecurityAuthDialogFactory.CreateAuthAssistantContentDialog(client, hosts[0], out _, autoLoadVaultKeys: false);
        }
        finally
        {
            ThemeManager.Apply(AppThemeMode.Light, app);
        }
    }

    private static bool IsVisualNode(DependencyObject node) => node is Visual or Visual3D;

    private static List<T> CollectDescendantsSafe<T>(DependencyObject root) where T : DependencyObject
    {
        var results = new List<T>();
        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<DependencyObject>();
        if (visited.Add(root))
            queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match && !ReferenceEquals(cur, root))
                results.Add(match);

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

            if (cur is CardControl cc && cc.Header is DependencyObject cardHeader && visited.Add(cardHeader))
                queue.Enqueue(cardHeader);
            if (cur is CardExpander ce && ce.Header is DependencyObject expHeader && visited.Add(expHeader))
                queue.Enqueue(expHeader);

            foreach (object? logicalChild in LogicalTreeHelper.GetChildren(cur))
            {
                if (logicalChild is DependencyObject dep && visited.Add(dep))
                    queue.Enqueue(dep);
            }
        }

        return results;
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
