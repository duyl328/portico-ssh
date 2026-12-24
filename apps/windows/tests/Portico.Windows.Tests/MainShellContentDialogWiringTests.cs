using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Views;
using Wpf.Ui.Controls;

namespace Portico.Windows.Tests;

/// <summary>
/// Regression suite for M3-GAP-1-2:
/// 1) Static contract guard proving all 7 migrated production views contain zero legacy
///    ShowDialog() / ConfirmDialog.ShowConfirm calls, enforce <= 600 lines, and wire native ContentDialog APIs.
/// 2) Live STA verification on real MainWindow.DialogService (RootContentDialogHost) proving core,
///    security, lifecycle, background ConflictResolver, and child view dialogs mount cleanly and
///    synchronously suspend/resume WebView2 Airspace.
/// </summary>
internal static class MainShellContentDialogWiringTests
{
    private const int MaxFileLines = 600;

    private static readonly string[] MigratedViewFiles =
    [
        "MainWindow.xaml.cs",
        "MainWindow.HostActions.cs",
        "MainWindow.Lifecycle.cs",
        "HostDetailView.xaml.cs",
        "VaultView.xaml.cs",
        "SettingsView.xaml.cs",
        "AiCenterView.xaml.cs"
    ];

    private static readonly Regex LegacyShowDialogRegex =
        new(@"\.ShowDialog\s*\(", RegexOptions.Compiled);

    private static readonly Regex LegacySyncConfirmRegex =
        new(@"\bConfirmDialog\.(?:ShowConfirm|ShowInfo)\s*\(", RegexOptions.Compiled);

    private static readonly Regex LegacyDialogWindowInstantiationRegex =
        new(@"\bnew\s+(?:Dialogs\.)?(?:Confirm|HostForm|AuthAssistant|Vault|QuickJump|OnePasswordImport|WorkspaceForm|KeyDetail|TextPrompt|KbiChallenge)Dialog\s*\(",
            RegexOptions.Compiled);

    public static async Task RunUnitTestsAsync(
        Func<string, Func<Task>, Task> runTest,
        Action<bool, string> assert)
    {
        await runTest("M3-GAP-1-2: 7 migrated views have zero legacy ShowDialog/ShowConfirm calls, <=600 lines, and native ContentDialog wiring", () =>
        {
            string viewsDir = ResolveViewsDirectory();
            assert(Directory.Exists(viewsDir), $"Could not locate Views directory (resolved: {viewsDir})");

            var sourceByFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string fileName in MigratedViewFiles)
            {
                string fullPath = Path.Combine(viewsDir, fileName);
                assert(File.Exists(fullPath), $"Missing migrated production view: {fullPath}");

                string content = File.ReadAllText(fullPath);
                sourceByFile[fileName] = content;

                int lineCount = content.Split('\n').Length;
                assert(lineCount <= MaxFileLines,
                    $"{fileName} exceeds {MaxFileLines}-line governance limit ({lineCount} lines)");

                assert(!LegacyShowDialogRegex.IsMatch(content),
                    $"{fileName} still contains legacy .ShowDialog() call");
                assert(!LegacySyncConfirmRegex.IsMatch(content),
                    $"{fileName} still contains legacy synchronous ConfirmDialog.ShowConfirm/ShowInfo call");
                assert(!LegacyDialogWindowInstantiationRegex.IsMatch(content),
                    $"{fileName} still instantiates a legacy FluentWindow *Dialog wrapper directly");
            }

            // Assert expected native ContentDialog APIs and boundary safeguards exist in each file.
            assert(sourceByFile["MainWindow.xaml.cs"].Contains("ConfirmDialog.ShowConfirmAsync", StringComparison.Ordinal)
                   && sourceByFile["MainWindow.xaml.cs"].Contains("Dispatcher.InvokeAsync", StringComparison.Ordinal)
                   && sourceByFile["MainWindow.xaml.cs"].Contains(".Task.Unwrap().GetAwaiter().GetResult()", StringComparison.Ordinal),
                "MainWindow.xaml.cs must route LocalEditWatcher.ConflictResolver through ConfirmDialog.ShowConfirmAsync with deadlock-safe Dispatcher.InvokeAsync");

            string hostActions = sourceByFile["MainWindow.HostActions.cs"];
            foreach (string requiredApi in new[]
            {
                "ConfirmDialog.ShowConfirmAsync",
                "HostFormDialog.ShowAsync",
                "AuthAssistantDialog.ShowAsync",
                "VaultDialog.ShowAsync",
                "QuickJumpDialog.ShowAsync",
                "OnePasswordImportDialog.ShowAsync"
            })
            {
                assert(hostActions.Contains(requiredApi, StringComparison.Ordinal),
                    $"MainWindow.HostActions.cs must use native {requiredApi}");
            }

            string lifecycle = sourceByFile["MainWindow.Lifecycle.cs"];
            assert(lifecycle.Contains("KbiChallengeDialog.ShowAsync", StringComparison.Ordinal)
                   && lifecycle.Contains("ConfirmDialog.ShowConfirmAsync", StringComparison.Ordinal)
                   && lifecycle.Contains("e.Cancel = true;", StringComparison.Ordinal),
                "MainWindow.Lifecycle.cs must use KbiChallengeDialog.ShowAsync and cancel-then-await ConfirmDialog.ShowConfirmAsync on window closing");

            assert(sourceByFile["HostDetailView.xaml.cs"].Contains("WorkspaceFormDialog.ShowAsync", StringComparison.Ordinal),
                "HostDetailView.xaml.cs must use WorkspaceFormDialog.ShowAsync");

            string vaultView = sourceByFile["VaultView.xaml.cs"];
            foreach (string requiredApi in new[]
            {
                "KeyDetailDialog.ShowAsync",
                "OnePasswordImportDialog.ShowAsync",
                "ConfirmDialog.ShowConfirmAsync",
                "VaultDialog.ShowAsync"
            })
            {
                assert(vaultView.Contains(requiredApi, StringComparison.Ordinal),
                    $"VaultView.xaml.cs must use native {requiredApi}");
            }

            assert(sourceByFile["SettingsView.xaml.cs"].Contains("ConfirmDialog.ShowConfirmAsync", StringComparison.Ordinal),
                "SettingsView.xaml.cs must use ConfirmDialog.ShowConfirmAsync");

            assert(sourceByFile["AiCenterView.xaml.cs"].Contains("TextPromptDialog.ShowAsync", StringComparison.Ordinal),
                "AiCenterView.xaml.cs must use TextPromptDialog.ShowAsync");

            return Task.CompletedTask;
        });
    }

    public static void RunOnSta(
        MainWindow win,
        List<HostItem> hosts,
        Action<bool, string> assert)
    {
        var dialogHost = win.FindName("RootContentDialogHost") as ContentDialogHost;
        var dialogContainer = win.FindName("RootContentDialogContainer") as FrameworkElement;
        var webViewHost = win.TerminalViewForTesting.FindName("WebViewHost") as Panel;
        assert(dialogHost is not null && dialogContainer is not null && win.DialogService.IsHostAttached,
            "MainWindow must expose attached RootContentDialogHost and RootContentDialogContainer");
        assert(webViewHost is not null, "TerminalView must expose WebViewHost panel");

        var probeWebView = new WebView2 { Visibility = Visibility.Visible };
        webViewHost!.Children.Add(probeWebView);

        using var bridge = new TerminalBridge();
        using var bridgeReg = win.DialogService.RegisterTerminalBridge(bridge);

        try
        {
            // 1. Core dialog wiring via MainWindow.HostActions (QuickJump + ConfirmDeleteHost + HostForm)
            VerifyProductionDialogFlow(
                win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "MainWindow.OpenQuickJumpAsync",
                () => win.OpenQuickJumpAsync(),
                ContentDialogResult.None,
                assert);

            VerifyProductionDialogFlow(
                win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "MainWindow.ConfirmDeleteHostAsync",
                () => win.ConfirmDeleteHostAsync(hosts[0]),
                ContentDialogResult.None,
                assert);

            VerifyProductionDialogFlow(
                win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "MainWindow.OpenHostFormAsync",
                () => win.OpenHostFormAsync(hosts[0]),
                ContentDialogResult.None,
                assert);

            // 2. Security dialog wiring via MainWindow.HostActions (AuthAssistant)
            VerifyProductionDialogFlow(
                win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "MainWindow.OpenAuthAssistantAsync",
                () => win.OpenAuthAssistantAsync(hosts[0]),
                ContentDialogResult.None,
                assert);

            // 3. Background-thread LocalEditWatcher.ConflictResolver must mount ConfirmDialog without deadlocking UI thread
            var resolver = win.EditWatcherForTesting.ConflictResolver;
            assert(resolver is not null, "MainWindow must wire LocalEditWatcher.ConflictResolver");

            var sampleEntry = new LocalEditWatcher.WatchedEntry(
                hosts[0].Id, "/srv/app/config.yaml", "/srv/app",
                @"C:\Temp\config.yaml", DateTime.UtcNow, "abc123", null, 128);
            var sampleStat = new RemoteFileEntry { Name = "config.yaml", Path = "/srv/app/config.yaml", Size = 256 };

            var bgOverwriteTask = Task.Run(() => resolver!(sampleEntry, sampleStat));
            PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
            AssertDialogMountedAndAirspaceSuspended(win, dialogHost!, dialogContainer!, probeWebView, bridge, "ConflictResolver (overwrite)", assert);
            assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary),
                "ConflictResolver ContentDialog must dismiss with Primary");
            PumpUntil(win, () => bgOverwriteTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
            assert(bgOverwriteTask.IsCompletedSuccessfully && bgOverwriteTask.Result == RemoteConflictResolution.OverwriteRemote,
                $"ConflictResolver Primary must return OverwriteRemote (status={bgOverwriteTask.Status})");
            AssertDialogDismissedAndAirspaceResumed(win, dialogContainer!, probeWebView, bridge, "ConflictResolver (overwrite)", assert);

            var bgCancelTask = Task.Run(() => resolver!(sampleEntry, sampleStat));
            PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
            assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None),
                "ConflictResolver ContentDialog must dismiss with None");
            PumpUntil(win, () => bgCancelTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
            assert(bgCancelTask.IsCompletedSuccessfully && bgCancelTask.Result == RemoteConflictResolution.SaveAsLocalCopy,
                $"ConflictResolver cancel must return SaveAsLocalCopy (status={bgCancelTask.Status})");
            AssertDialogDismissedAndAirspaceResumed(win, dialogContainer!, probeWebView, bridge, "ConflictResolver (cancel)", assert);

            // 4. MainWindow.Lifecycle KBI challenge dialog via native ContentDialog + concurrency dedup lock
            var kbi1 = new KbiChallengeModel
            {
                ChallengeId = "kbi-wiring-1",
                HostName = hosts[0].Name,
                Username = hosts[0].Username,
                Prompts = [new KbiPromptModel { Prompt = "OTP Code", Echo = false }],
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
            };
            var kbi2 = new KbiChallengeModel
            {
                ChallengeId = "kbi-wiring-2",
                HostName = hosts[0].Name,
                Username = hosts[0].Username,
                Prompts = [new KbiPromptModel { Prompt = "OTP Code", Echo = false }],
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
            };

            assert(win.TryShowKbiChallengeDialogForTesting(kbi1), "First KBI challenge must open native ContentDialog");
            PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
            AssertDialogMountedAndAirspaceSuspended(win, dialogHost!, dialogContainer!, probeWebView, bridge, "KbiChallengeDialog", assert);
            assert(win.ActiveKbiChallengeIdForTesting == kbi1.ChallengeId,
                "ActiveKbiChallengeId must track active KBI challenge");
            assert(!win.TryShowKbiChallengeDialogForTesting(kbi2),
                "KBI deduplication lock must prevent concurrent second KBI dialog while first is active");

            assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None),
                "KbiChallengeDialog must dismiss cleanly");
            PumpUntil(win,
                () => !win.DialogService.HasActiveDialog && win.ActiveKbiChallengeIdForTesting is null && !win.DialogService.IsOverlaySuspended,
                TimeSpan.FromSeconds(3));
            AssertDialogDismissedAndAirspaceResumed(win, dialogContainer!, probeWebView, bridge, "KbiChallengeDialog", assert);

            // 4b. Canceling a queued KBI challenge behind an active user dialog must NOT dismiss the unrelated user dialog
            var userDialogTask = win.DialogService.ShowConfirmAsync("用户操作弹窗", "排队中的 KBI 超时取消不应误关此弹窗");
            PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
            assert(win.TryShowKbiChallengeDialogForTesting(kbi2), "Second KBI challenge should queue behind active user dialog");
            PumpUntil(win, () => win.ActiveKbiChallengeIdForTesting == kbi2.ChallengeId, TimeSpan.FromSeconds(2));
            win.CancelActiveKbiChallengeForTesting();
            PumpUntil(win, () => win.ActiveKbiChallengeIdForTesting is null, TimeSpan.FromSeconds(3));
            assert(!userDialogTask.IsCompleted && win.DialogService.HasActiveDialog && dialogHost!.Content is ContentDialog,
                "Canceling queued KBI challenge must leave the active unrelated user ContentDialog open");
            assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None),
                "Unrelated user ContentDialog must dismiss cleanly afterwards");
            PumpUntil(win, () => userDialogTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
            AssertDialogDismissedAndAirspaceResumed(win, dialogContainer!, probeWebView, bridge, "QueuedKbiCancelGuard", assert);

            // 5. MainWindow.Lifecycle exit confirmation cancel flow keeps MainWindow alive and restores Airspace
            var exitTask = win.ConfirmAndQuitAsync("当前仍有 1 个活跃的 SSH 终端会话正在运行。\n确定要退出并断开吗？");
            PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
            AssertDialogMountedAndAirspaceSuspended(win, dialogHost!, dialogContainer!, probeWebView, bridge, "ConfirmAndQuitAsync", assert);
            assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None),
                "Exit ConfirmDialog must dismiss cleanly on cancel");
            PumpUntil(win, () => exitTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
            assert(exitTask.IsCompletedSuccessfully && !exitTask.Result && win.IsVisible,
                "Canceling exit confirmation must return false and keep MainWindow open");
            AssertDialogDismissedAndAirspaceResumed(win, dialogContainer!, probeWebView, bridge, "ConfirmAndQuitAsync", assert);

            // 6. Child view (SettingsView) real click handler routes ConfirmDialog through MainWindow.DialogService
            var navSettings = win.FindName("NavSettings") as ButtonBase;
            var navStatus = win.FindName("NavStatus") as ButtonBase;
            var settingsView = win.FindName("SettingsView") as SettingsView;
            var btnUninstall = settingsView?.FindName("BtnUninstallAgents") as ButtonBase;
            assert(navSettings is not null && settingsView is not null && btnUninstall is not null,
                "NavSettings, SettingsView and BtnUninstallAgents must exist in MainWindow");

            InvokeButtonBase(navSettings!);
            PumpUntil(win, () => settingsView!.Visibility == Visibility.Visible, TimeSpan.FromSeconds(2));
            InvokeButtonBase(btnUninstall!);
            PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
            AssertDialogMountedAndAirspaceSuspended(win, dialogHost!, dialogContainer!, probeWebView, bridge, "SettingsView.BtnUninstallAgents", assert);
            assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None),
                "SettingsView uninstall ConfirmDialog must dismiss cleanly");
            PumpUntil(win, () => !win.DialogService.HasActiveDialog && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
            AssertDialogDismissedAndAirspaceResumed(win, dialogContainer!, probeWebView, bridge, "SettingsView.BtnUninstallAgents", assert);
            if (navStatus is not null)
                InvokeButtonBase(navStatus);
        }
        finally
        {
            webViewHost.Children.Remove(probeWebView);
        }
    }

    private static void VerifyProductionDialogFlow(
        MainWindow win,
        ContentDialogHost dialogHost,
        FrameworkElement dialogContainer,
        WebView2 probeWebView,
        TerminalBridge bridge,
        string label,
        Func<Task> openAction,
        ContentDialogResult dismissResult,
        Action<bool, string> assert)
    {
        var openTask = openAction();
        PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
        AssertDialogMountedAndAirspaceSuspended(win, dialogHost, dialogContainer, probeWebView, bridge, label, assert);

        assert(win.DialogService.TryDismissActiveDialog(dismissResult),
            $"{label}: TryDismissActiveDialog must dismiss active ContentDialog");
        PumpUntil(win, () => openTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(openTask.IsCompletedSuccessfully,
            $"{label}: async dialog flow must finish cleanly (status={openTask.Status}, err={openTask.Exception?.GetBaseException().Message})");
        AssertDialogDismissedAndAirspaceResumed(win, dialogContainer, probeWebView, bridge, label, assert);
    }

    private static void AssertDialogMountedAndAirspaceSuspended(
        MainWindow win,
        ContentDialogHost dialogHost,
        FrameworkElement dialogContainer,
        WebView2 probeWebView,
        TerminalBridge bridge,
        string label,
        Action<bool, string> assert)
    {
        assert(win.DialogService.HasActiveDialog && win.DialogService.IsOverlaySuspended,
            $"{label}: MainWindow.DialogService must report active dialog and suspended overlay");
        assert(dialogContainer.Visibility == Visibility.Visible && dialogContainer.IsHitTestVisible,
            $"{label}: RootContentDialogContainer must be visible and hit-testable");
        assert(dialogHost.Content is ContentDialog,
            $"{label}: RootContentDialogHost.Content must host a native ContentDialog");
        assert(bridge.IsSuspendedForOverlay,
            $"{label}: TerminalBridge must suspend for overlay");
        assert(probeWebView.Visibility == Visibility.Hidden,
            $"{label}: Visible WebView2 must be hidden during ContentDialog presentation");
    }

    private static void AssertDialogDismissedAndAirspaceResumed(
        MainWindow win,
        FrameworkElement dialogContainer,
        WebView2 probeWebView,
        TerminalBridge bridge,
        string label,
        Action<bool, string> assert)
    {
        assert(!win.DialogService.HasActiveDialog && !win.DialogService.IsOverlaySuspended,
            $"{label}: MainWindow.DialogService must clear active/suspended state after close");
        assert(dialogContainer.Visibility == Visibility.Collapsed && !dialogContainer.IsHitTestVisible,
            $"{label}: RootContentDialogContainer must collapse and release hit-testing after close");
        assert(!bridge.IsSuspendedForOverlay,
            $"{label}: TerminalBridge must resume after ContentDialog closes");
        assert(probeWebView.Visibility == Visibility.Visible,
            $"{label}: WebView2 must restore to Visible after ContentDialog closes");
    }

    private static string ResolveViewsDirectory()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, "apps", "windows", "src", "Portico.Windows", "Views");
                if (Directory.Exists(candidate))
                    return candidate;
                string altCandidate = Path.Combine(dir.FullName, "src", "Portico.Windows", "Views");
                if (Directory.Exists(altCandidate))
                    return altCandidate;
                dir = dir.Parent;
            }
        }
        return Path.Combine(Environment.CurrentDirectory, "apps", "windows", "src", "Portico.Windows", "Views");
    }

    private static void InvokeButtonBase(ButtonBase button)
    {
        if (UIElementAutomationPeer.CreatePeerForElement(button) is IInvokeProvider provider)
            provider.Invoke();
        else
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static void PumpUntil(Window win, Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(10);
        }
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
    }
}
