using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Portico.Windows.Models;
using Portico.Windows.QA;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace Portico.Windows.Tests;

/// <summary>
/// T-402 comprehensive STA UI Automation & visual regression hardening suite:
/// 1) Static contract guard proving OffscreenRenderer covers all 8+ routes (Light & Dark),
///    >= 10 native ContentDialogs (Light & Dark), dual-mode ApprovalPopupWindow (Light & Dark),
///    >= 35 total PNGs, zero filename collisions, and <= 600 lines across QA & core test files.
/// 2) Full-page InputHitTest zero-occlusion assertions across every MainWindow route
///    (Fleet Cards/List, Host Detail Overview/Files/Tunnels, Fullscreen Terminal, Containers,
///    Commands 3 sub-tabs, AI Center, Vault, Settings) + TitleBar + NavigationView rail.
/// 3) Integrated MainWindow flows for dynamic context sidebar switching, fullscreen terminal
///    Compact rail auto-collapse/restore (both expanded & collapsed pre-states), Host Detail
///    3-subview SelectorBar clicking, SFTP BreadcrumbBar & cross-host transfer bar, Docker
///    Inspect drawer, FluentDialogService ContentDialog modal hit-test & WebView2 Airspace callbacks.
/// 4) Pixel-verified STA renders for dual-mode ApprovalPopupWindow (L3 SUDO & STG Countdown, Light & Dark)
///    and key route scenarios.
/// </summary>
internal static class FullPageHitTestAndFlowTests
{
    private const int MaxHardenedFileLines = 600;
    private const int MinQaScenarioPngCount = 35;

    private static readonly string[] RequiredRouteGroups =
    [
        "fleet", "host-detail", "files", "tunnels", "terminal",
        "containers", "commands", "ai", "vault", "settings"
    ];

    public static async Task RunUnitTestsAsync(
        Func<string, Func<Task>, Task> runTest,
        Action<bool, string> assert)
    {
        await runTest("T-402: OffscreenRenderer 35+ scenario matrix (8+ routes, 13 ContentDialogs, dual-mode Approval Light/Dark) & <=600-line guard", () =>
        {
            var dummyClient = new DaemonClient(Path.Combine(Path.GetTempPath(), "portico-qa-spec-test"), @"\\.\pipe\portico-qa-spec-test");
            var keyStore = new WindowsKeyStore(Path.Combine(Path.GetTempPath(), "portico-qa-spec-test"));

            var routeSpecs = OffscreenRenderer.BuildRouteScenarioSpecs();
            var dialogSpecs = OffscreenRenderer.BuildNativeContentDialogSpecs(dummyClient, keyStore);
            var approvalSpecs = OffscreenRenderer.BuildApprovalPopupSpecs();

            foreach (string routeGroup in RequiredRouteGroups)
            {
                bool hasLight = routeSpecs.Any(s => s.RouteGroup == routeGroup && s.Theme == AppThemeMode.Light);
                bool hasDark = routeSpecs.Any(s => s.RouteGroup == routeGroup && s.Theme == AppThemeMode.Dark);
                assert(hasLight && hasDark,
                    $"OffscreenRenderer route group '{routeGroup}' must cover both Light and Dark themes (light={hasLight}, dark={hasDark})");
            }

            var lightTermSpec = routeSpecs.FirstOrDefault(s => s.Id == "fullscreen-term-light");
            assert(lightTermSpec is not null && TerminalPalettes.IsFollowTheme(lightTermSpec.TerminalTheme),
                "fullscreen-term-light scenario must use Follow Theme ('auto') terminal palette");

            assert(dialogSpecs.Count >= 10,
                $"OffscreenRenderer must define >= 10 native ContentDialogs (found {dialogSpecs.Count})");

            assert(approvalSpecs.Any(a => a.Mode == "l3_sudo") && approvalSpecs.Any(a => a.Mode == "stg_countdown"),
                "OffscreenRenderer must define both L3 SUDO and STG Countdown ApprovalPopupWindow specs");
            foreach (var a in approvalSpecs)
            {
                assert(a.LightFileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                       && a.DarkFileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                       && !string.Equals(a.LightFileName, a.DarkFileName, StringComparison.OrdinalIgnoreCase),
                    $"ApprovalPopupWindow spec '{a.Id}' must define distinct Light and Dark PNG filenames");
            }

            var allFileNames = new List<string>();
            allFileNames.AddRange(routeSpecs.Select(r => r.FileName));
            foreach (var d in dialogSpecs)
            {
                allFileNames.Add(d.LightFileName);
                allFileNames.Add(d.DarkFileName);
            }
            foreach (var a in approvalSpecs)
            {
                allFileNames.Add(a.LightFileName);
                allFileNames.Add(a.DarkFileName);
            }
            allFileNames.Add("28-menu-and-snackbar-light.png");
            allFileNames.Add("26-menu-and-snackbar-dark.png");

            var uniqueNames = new HashSet<string>(allFileNames, StringComparer.OrdinalIgnoreCase);
            assert(uniqueNames.Count == allFileNames.Count,
                $"Duplicate QA PNG filenames detected ({allFileNames.Count - uniqueNames.Count} duplicate(s))");
            assert(allFileNames.Count >= MinQaScenarioPngCount,
                $"OffscreenRenderer must cover >= {MinQaScenarioPngCount} rendered PNGs (found {allFileNames.Count})");

            string repoWinRoot = ResolveAppsWindowsDirectory();
            string[] hardenedFiles =
            [
                Path.Combine(repoWinRoot, "src", "Portico.Windows", "QA", "OffscreenRenderer.cs"),
                Path.Combine(repoWinRoot, "src", "Portico.Windows", "QA", "OffscreenRenderer.Dialogs.cs"),
                Path.Combine(repoWinRoot, "src", "Portico.Windows", "QA", "OffscreenRenderer.Fixtures.cs"),
                Path.Combine(repoWinRoot, "tests", "Portico.Windows.Tests", "Program.cs"),
                Path.Combine(repoWinRoot, "tests", "Portico.Windows.Tests", "UiAutomationTests.cs"),
                Path.Combine(repoWinRoot, "tests", "Portico.Windows.Tests", "FullPageHitTestAndFlowTests.cs"),
                Path.Combine(repoWinRoot, "tests", "Portico.Windows.Tests", "CoreProtocolAndStorageTests.cs"),
                Path.Combine(repoWinRoot, "tests", "Portico.Windows.Tests", "DaemonSchemaAndSecurityTests.cs")
            ];
            foreach (string path in hardenedFiles)
            {
                assert(File.Exists(path), $"Missing hardened file: {path}");
                int lineCount = File.ReadAllLines(path).Length;
                assert(lineCount <= MaxHardenedFileLines,
                    $"{Path.GetFileName(path)} exceeds {MaxHardenedFileLines}-line limit ({lineCount} lines)");
            }

            return Task.CompletedTask;
        });
    }

    public static void RunOnSta(
        MainWindow win,
        Application app,
        DaemonClient dummyClient,
        Action<bool, string> assert)
    {
        VerifyAllPagesHitTestAndCoreFlows(win, assert);
        VerifyDialogModalHitTestAndAirspaceCallbacks(win, assert);
        VerifyDualModeApprovalAndRouteQaRenders(app, dummyClient, assert);
    }

    private static void VerifyAllPagesHitTestAndCoreFlows(MainWindow win, Action<bool, string> assert)
    {
        var nav = (NavigationView)win.FindName("RootNavigation")!;
        var sidebar = (SidebarView)win.FindName("Sidebar")!;
        var dialogContainer = (FrameworkElement)win.FindName("RootContentDialogContainer")!;

        assert(dialogContainer.Visibility == Visibility.Collapsed && !dialogContainer.IsHitTestVisible,
            "Idle RootContentDialogContainer must be Collapsed and non-hit-testable");

        // 0. Global TitleBar & NavigationView Rail HitTest
        AssertHitTestableNames(win, win, "TitleBar", ["BtnPaneToggle", "TitleSearchBox", "BtnThemeToggle"], assert);

        // 1. Route: Fleet Overview (Cards + List View)
        ActivateControl((ButtonBase)win.FindName("NavStatus")!, win);
        var fleetView = (FleetView)win.FindName("FleetView")!;
        assert(fleetView.Visibility == Visibility.Visible && !sidebar.IsContextDeviceSwitcherVisible,
            "Fleet Overview must be Visible and hide dynamic context device switcher");
        AssertHitTestableNames(win, win, "Fleet", ["BtnModeCard", "BtnModeList", "BtnHeaderImport", "BtnAddHost"], assert);

        var cardsGrid = (Panel)fleetView.FindName("CardsGrid")!;
        assert(cardsGrid.Children.Count >= 1 && cardsGrid.Children[0] is FrameworkElement,
            "FleetView CardsGrid must render host cards");
        AssertHitTestable(win, (FrameworkElement)cardsGrid.Children[0], "Fleet.FirstHostCard", assert);

        ActivateControl((ButtonBase)win.FindName("BtnModeList")!, win);
        var listCard = (FrameworkElement)fleetView.FindName("ListCard")!;
        var listPanel = (Panel)fleetView.FindName("ListPanel")!;
        assert(listCard.Visibility == Visibility.Visible, "Clicking BtnModeList must show Fleet ListCard");
        var firstListCard = UiAutomationTests.FindFirstVisualChild<Card>(listPanel);
        assert(firstListCard is not null, "Fleet ListPanel must render Fluent Card host rows");
        AssertHitTestable(win, firstListCard!, "Fleet.FirstListRowCard", assert);
        ActivateControl((ButtonBase)win.FindName("BtnModeCard")!, win);

        // 2. Route: Host Detail Overview + Dynamic Context Sidebar + 3-Subview SelectorBar
        win.OpenHostDetail("h-1", "overview");
        FlushDispatcher(win);
        var detailView = (HostDetailView)win.FindName("HostDetailView")!;
        var filesView = (FilesView)win.FindName("FilesView")!;
        var tunnelsView = (TunnelsView)win.FindName("TunnelsView")!;

        assert(detailView.Visibility == Visibility.Visible && sidebar.IsContextDeviceSwitcherVisible,
            "Host Detail Overview must be Visible and reveal dynamic context sidebar");
        AssertHitTestableNames(win, win, "HostDetail",
            ["DetailTabOverview", "DetailTabFiles", "DetailTabTunnels", "BtnDetailServices", "BtnDetailTerminal", "BtnDetailMore"], assert);
        AssertHitTestableNames(win, detailView, "HostDetail", ["RightTabServices", "RightTabContainers"], assert);
        AssertHitTestable(win, (FrameworkElement)sidebar.FindName("BtnBackOverview")!, "Sidebar.BtnBackOverview", assert);

        // 3. Route: Host Detail -> Files (SFTP BreadcrumbBar + Cross-Host Transfer Bar)
        ActivateControl((ButtonBase)win.FindName("DetailTabFiles")!, win);
        assert(filesView.Visibility == Visibility.Visible
               && detailView.Visibility == Visibility.Collapsed
               && tunnelsView.Visibility == Visibility.Collapsed
               && sidebar.IsContextDeviceSwitcherVisible,
            "Selecting DetailTabFiles must switch exclusively to FilesView while keeping dynamic context sidebar");

        var breadcrumbBar = (BreadcrumbBar)filesView.FindName("PathBreadcrumbBar")!;
        var segments = breadcrumbBar.ItemsSource?.Cast<BreadcrumbSegment>().ToList() ?? [];
        assert(segments.Count == 3 && segments[^1].Label == "portico-prod",
            $"MainWindow FilesView BreadcrumbBar must show 3 segments ending in 'portico-prod', got {segments.Count}");
        var btnBack = (ButtonBase)filesView.FindName("BtnBack")!;
        assert(!btnBack.IsEnabled, "Files.BtnBack must be disabled when navigation back-stack is empty");
        AssertHitTestableNames(win, filesView, "Files",
            ["BtnNavMenu", "BreadcrumbBorder", "BtnEditPath", "SearchBox", "BtnRecursiveToggle"], assert);

        var crumbItems = CollectVisualChildren<BreadcrumbBarItem>(breadcrumbBar)
            .OrderByDescending(i => i.ActualWidth)
            .ToList();
        assert(crumbItems.Count >= 1, "FilesView BreadcrumbBar must materialize BreadcrumbBarItem visuals");
        AssertHitTestable(win, crumbItems[0], "Files.WidestBreadcrumbItem", assert);

        ActivateControl((ButtonBase)filesView.FindName("BtnEditPath")!, win);
        assert(((UIElement)filesView.FindName("PathEditorPanel")!).Visibility == Visibility.Visible
               && ((TextBox)filesView.FindName("PathBox")!).Text == "/srv/portico-prod",
            "Clicking BtnEditPath must open inline PathEditorPanel pre-filled with current path");
        var cancelEditBtn = (ButtonBase)filesView.FindName("BtnCancelPathEdit")!;
        AssertHitTestable(win, cancelEditBtn, "Files.BtnCancelPathEdit", assert);
        ActivateControl(cancelEditBtn, win);
        assert(((UIElement)filesView.FindName("BreadcrumbBorder")!).Visibility == Visibility.Visible,
            "Clicking BtnCancelPathEdit must restore BreadcrumbBorder");

        var transferDrawer = (FrameworkElement)filesView.FindName("TransferDrawer")!;
        var transfersPanel = (Panel)filesView.FindName("TransfersPanel")!;
        assert(transferDrawer.Visibility == Visibility.Visible,
            "MainWindow FilesView TransferDrawer must be Visible when cross-host transfer fixture is active");
        AssertHitTestable(win, (FrameworkElement)filesView.FindName("BtnClearTransfers")!, "Files.BtnClearTransfers", assert);
        var pauseBtn = FindByAutomationId<ButtonBase>(transfersPanel, "BtnTransferPause_tr-1");
        assert(pauseBtn is not null, "Cross-host transfer bar must expose BtnTransferPause_tr-1");
        AssertHitTestable(win, pauseBtn!, "Files.BtnTransferPause_tr-1", assert);

        // 4. Route: Host Detail -> Tunnels
        ActivateControl((ButtonBase)win.FindName("DetailTabTunnels")!, win);
        assert(tunnelsView.Visibility == Visibility.Visible
               && filesView.Visibility == Visibility.Collapsed
               && detailView.Visibility == Visibility.Collapsed
               && sidebar.IsContextDeviceSwitcherVisible,
            "Selecting DetailTabTunnels must switch exclusively to TunnelsView while keeping dynamic context sidebar");
        AssertHitTestableNames(win, tunnelsView, "Tunnels",
            ["BtnReconnectAll", "BtnRefreshTunnels", "ModeLocalRadio", "ModeRemoteRadio", "ModeSocks5Radio", "BtnCreateTunnel"], assert);

        // 5. Route: Fullscreen Terminal Cockpit (Auto-Collapse Compact 48px Rail + Restore for Both Pre-States)
        assert(nav.IsPaneOpen, "RootNavigation should be expanded before fullscreen terminal test");
        win.OpenFullScreenTerminal("qa-term-1");
        var navStatus = (NavigationViewItem)win.FindName("NavStatus")!;
        PumpUntil(win, () => !nav.IsPaneOpen && navStatus.ActualWidth > 0 && navStatus.ActualWidth <= 52.0, TimeSpan.FromSeconds(2));
        assert(((UIElement)win.FindName("FullScreenTerminalContainer")!).Visibility == Visibility.Visible
               && !nav.IsPaneOpen
               && !sidebar.IsContextDeviceSwitcherVisible,
            "Fullscreen terminal must show FullScreenTerminalContainer, collapse nav to Compact rail, and hide context switcher");
        assert(navStatus.ActualWidth > 0 && navStatus.ActualWidth <= 52.0,
            $"Compact rail NavStatus width should be <= 52px in fullscreen terminal (got {navStatus.ActualWidth:F1})");

        AssertHitTestableNames(win, win.TerminalViewForTesting, "Terminal",
            ["BtnToggleSidebar", "BtnSplitPane", "BtnSftpDrawer", "BtnNewConPty", "BtnTermOverflow"], assert);
        AssertHitTestable(win, navStatus, "CompactRail.NavStatus", assert);

        ActivateControl(navStatus, win);
        PumpUntil(win, () => nav.IsPaneOpen && navStatus.ActualWidth >= 180.0, TimeSpan.FromSeconds(2));
        assert(nav.IsPaneOpen && fleetView.Visibility == Visibility.Visible,
            "Exiting fullscreen terminal must restore expanded RootNavigation pane");

        // Pre-collapsed preservation: when user already collapsed rail before fullscreen, exit keeps it collapsed.
        var paneToggle = (ButtonBase)win.FindName("BtnPaneToggle")!;
        ActivateControl(paneToggle, win);
        PumpUntil(win, () => !nav.IsPaneOpen && navStatus.ActualWidth <= 52.0, TimeSpan.FromSeconds(2));
        assert(!nav.IsPaneOpen, "BtnPaneToggle must collapse RootNavigation");
        win.OpenFullScreenTerminal("qa-term-1");
        FlushDispatcher(win);
        assert(!nav.IsPaneOpen, "Fullscreen terminal must keep rail collapsed when already collapsed");
        ActivateControl(navStatus, win);
        assert(!nav.IsPaneOpen, "Exiting fullscreen terminal must preserve pre-existing collapsed rail state");
        ActivateControl(paneToggle, win);
        PumpUntil(win, () => nav.IsPaneOpen && navStatus.ActualWidth >= 180.0, TimeSpan.FromSeconds(2));
        assert(nav.IsPaneOpen, "Restoring expanded rail via BtnPaneToggle must succeed");

        // 6. Route: Docker Containers & Structured Inspect Drawer
        ActivateControl((ButtonBase)win.FindName("NavContainers")!, win);
        var containersView = (ContainersView)win.FindName("ContainersView")!;
        var inspectDrawer = (FrameworkElement)containersView.FindName("InspectDrawer")!;
        assert(containersView.Visibility == Visibility.Visible
               && inspectDrawer.Visibility == Visibility.Visible
               && !sidebar.IsContextDeviceSwitcherVisible,
            "NavContainers must show ContainersView with InspectDrawer visible and context switcher hidden");
        AssertHitTestableNames(win, containersView, "Containers",
            ["RadAll", "RadRunning", "RadExited", "BtnRefresh", "FilterBox", "BtnCopyInspectJson"], assert);

        var closeInspectBtn = (ButtonBase)containersView.FindName("BtnCloseInspect")!;
        AssertHitTestable(win, closeInspectBtn, "Containers.BtnCloseInspect", assert);
        ActivateControl(closeInspectBtn, win);
        assert(inspectDrawer.Visibility == Visibility.Collapsed,
            "Clicking ContainersView BtnCloseInspect must collapse InspectDrawer");

        // 7. Route: Commands & Orchestration (All 3 Sub-Tabs)
        ActivateControl((ButtonBase)win.FindName("NavSnippets")!, win);
        var commandsView = (CommandsView)win.FindName("CommandsView")!;
        assert(commandsView.Visibility == Visibility.Visible, "NavSnippets must show CommandsView");
        AssertHitTestableNames(win, commandsView, "Commands",
            ["TabCommands", "TabPlaybooks", "TabPolicies", "HostPicker", "BtnBatchHostToggle", "BtnPrimaryAction", "BtnRefresh"], assert);

        ActivateControl((ButtonBase)commandsView.FindName("TabPlaybooks")!, win);
        assert(((UIElement)commandsView.FindName("PlaybooksScroll")!).Visibility == Visibility.Visible,
            "Clicking TabPlaybooks must show PlaybooksScroll");
        ActivateControl((ButtonBase)commandsView.FindName("TabPolicies")!, win);
        assert(((UIElement)commandsView.FindName("PoliciesScroll")!).Visibility == Visibility.Visible
               && ((UIElement)commandsView.FindName("PolicyQuickAddBar")!).Visibility == Visibility.Visible,
            "Clicking TabPolicies must show PoliciesScroll and PolicyQuickAddBar");
        AssertHitTestable(win, (FrameworkElement)commandsView.FindName("BtnQuickAddPolicy")!, "Commands.BtnQuickAddPolicy", assert);
        ActivateControl((ButtonBase)commandsView.FindName("TabCommands")!, win);

        // 8. Route: AI Center
        ActivateControl((ButtonBase)win.FindName("NavAi")!, win);
        var aiView = (AiCenterView)win.FindName("AiCenterView")!;
        assert(aiView.Visibility == Visibility.Visible, "NavAi must show AiCenterView");
        AssertHitTestableNames(win, aiView, "AiCenter",
            ["TabActivity", "TabAgents", "PolicyModeCombo", "BtnClearLog", "BtnRefresh", "ViewModeGrouped", "ViewModeTimeline"], assert);

        // 9. Route: Vault
        ActivateControl((ButtonBase)win.FindName("NavVault")!, win);
        var vaultView = (VaultView)win.FindName("VaultView")!;
        assert(vaultView.Visibility == Visibility.Visible, "NavVault must show VaultView");
        AssertHitTestableNames(win, vaultView, "Vault",
            ["BtnToggleLock", "BtnImportOnePassword", "BtnAddSecret", "BtnRefreshVault"], assert);

        // 10. Route: Settings
        ActivateControl((ButtonBase)win.FindName("NavSettings")!, win);
        var settingsView = (SettingsView)win.FindName("SettingsView")!;
        assert(settingsView.Visibility == Visibility.Visible, "NavSettings must show SettingsView");
        AssertHitTestableNames(win, settingsView, "Settings",
            ["RadSys", "RadLight", "RadDark", "ChkHotkey", "ChkLaunchAtLogin", "ChkSilentTrayMode"], assert);

        // 11. Dynamic Context Sidebar Back-to-Overview real click roundtrip
        win.OpenHostDetail("h-1", "overview");
        FlushDispatcher(win);
        var btnBackOverview = (ButtonBase)sidebar.FindName("BtnBackOverview")!;
        AssertHitTestable(win, btnBackOverview, "Sidebar.BtnBackOverview.Roundtrip", assert);
        ActivateControl(btnBackOverview, win);
        assert(fleetView.Visibility == Visibility.Visible && !sidebar.IsContextDeviceSwitcherVisible,
            "Clicking Sidebar.BtnBackOverview must return to FleetView and hide context device switcher");
    }

    private static void VerifyDialogModalHitTestAndAirspaceCallbacks(MainWindow win, Action<bool, string> assert)
    {
        var dialogContainer = (FrameworkElement)win.FindName("RootContentDialogContainer")!;
        var webViewHost = win.TerminalViewForTesting.FindName("WebViewHost") as Panel;
        assert(webViewHost is not null, "TerminalView must expose WebViewHost");

        var probeWebView = new WebView2 { Visibility = Visibility.Visible };
        webViewHost!.Children.Add(probeWebView);

        var transitions = new List<bool>();
        using var bridge = new TerminalBridge();
        bridge.OverlaySuspensionChanged += s => transitions.Add(s);
        using var reg = win.DialogService.RegisterTerminalBridge(bridge);

        try
        {
            var dlgTask = win.DialogService.ShowConfirmAsync("T-402 Modal HitTest", "Verify modal overlay isolation & Airspace callback");
            PumpUntil(win, () => win.DialogService.HasActiveDialog && dialogContainer.Visibility == Visibility.Visible, TimeSpan.FromSeconds(3));

            assert(transitions.Count == 1 && transitions[0],
                $"Opening ContentDialog must invoke TerminalBridge Airspace suspend callback once (got [{string.Join(",", transitions)}])");
            assert(probeWebView.Visibility == Visibility.Hidden && dialogContainer.IsHitTestVisible,
                "Active ContentDialog must hide visible WebView2 and enable modal RootContentDialogContainer hit-testing");

            var centerHit = win.InputHitTest(new Point(win.ActualWidth / 2.0, win.ActualHeight / 2.0)) as DependencyObject;
            assert(centerHit is not null && UiAutomationTests.IsDescendantOf(centerHit, dialogContainer),
                $"Active ContentDialog modal layer must capture window-center InputHitTest (hit {centerHit?.GetType().Name ?? "null"})");

            assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None),
                "TryDismissActiveDialog must dismiss active ContentDialog");
            PumpUntil(win, () => dlgTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));

            assert(transitions.SequenceEqual([true, false]),
                $"Closing ContentDialog must invoke TerminalBridge Airspace resume callback (got [{string.Join(",", transitions)}])");
            assert(probeWebView.Visibility == Visibility.Visible
                   && dialogContainer.Visibility == Visibility.Collapsed
                   && !dialogContainer.IsHitTestVisible,
                "Dismissing ContentDialog must restore WebView2 visibility and release modal RootContentDialogContainer");

            AssertHitTestable(win, (FrameworkElement)win.FindName("BtnAddHost")!, "Fleet.BtnAddHost.AfterDialogClose", assert);
        }
        finally
        {
            webViewHost.Children.Remove(probeWebView);
        }
    }

    private static void VerifyDualModeApprovalAndRouteQaRenders(
        Application app,
        DaemonClient dummyClient,
        Action<bool, string> assert)
    {
        var prevTheme = ThemeManager.Current;
        string tempDir = Path.Combine(Path.GetTempPath(), $"portico-t402-qa-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            foreach (var spec in OffscreenRenderer.BuildApprovalPopupSpecs())
            {
                foreach (var theme in new[] { AppThemeMode.Light, AppThemeMode.Dark })
                {
                    string file = theme == AppThemeMode.Light ? spec.LightFileName : spec.DarkFileName;
                    string outPath = Path.Combine(tempDir, file);
                    OffscreenRenderer.RenderApprovalPopupSnapshot(spec.CreateWindow(), spec.Width, outPath, app, theme);
                    AssertRenderedPngHasContrast(outPath, $"{spec.Id} ({theme})", 380, 180, assert);
                }
            }

            string[] spotCheckRouteIds =
            [
                "fleet-list-light",
                "host-detail-dark",
                "fullscreen-term-light",
                "tunnels-dark"
            ];
            var byId = OffscreenRenderer.BuildRouteScenarioSpecs().ToDictionary(s => s.Id, StringComparer.Ordinal);
            foreach (string id in spotCheckRouteIds)
            {
                var spec = byId[id];
                OffscreenRenderer.RenderRouteScenario(spec, tempDir, app, dummyClient);
                AssertRenderedPngHasContrast(Path.Combine(tempDir, spec.FileName), spec.Id, 1280, 800, assert);
            }
        }
        finally
        {
            ThemeManager.Apply(prevTheme, app);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void AssertHitTestableNames(
        Window win,
        FrameworkElement scope,
        string prefix,
        string[] names,
        Action<bool, string> assert)
    {
        foreach (string name in names)
        {
            var el = scope.FindName(name) as FrameworkElement;
            assert(el is not null, $"{prefix}.{name}: expected named control to exist");
            AssertHitTestable(win, el!, $"{prefix}.{name}", assert);
        }
    }

    internal static void AssertHitTestable(Window win, FrameworkElement target, string label, Action<bool, string> assert)
    {
        assert(target.Visibility == Visibility.Visible && target.IsHitTestVisible && target.IsEnabled,
            $"{label}: element must be Visible, IsHitTestVisible, and IsEnabled (vis={target.Visibility}, hit={target.IsHitTestVisible}, enabled={target.IsEnabled})");
        assert(target.ActualWidth >= 12 && target.ActualHeight >= 12,
            $"{label}: element must have valid hit area (got {target.ActualWidth:F1}x{target.ActualHeight:F1})");

        Point center = target.TransformToAncestor(win)
            .Transform(new Point(target.ActualWidth / 2.0, target.ActualHeight / 2.0));
        assert(center.X > 0 && center.X < win.ActualWidth && center.Y > 0 && center.Y < win.ActualHeight,
            $"{label}: center point ({center.X:F1},{center.Y:F1}) lies outside window ({win.ActualWidth:F0}x{win.ActualHeight:F0})");

        // Use real WPF mouse routing InputHitTest (honors Visibility.Collapsed & IsHitTestVisible, per P-001)
        var hit = win.InputHitTest(center) as DependencyObject;
        assert(hit is not null, $"{label}: InputHitTest at {center} returned null");
        assert(UiAutomationTests.IsDescendantOf(hit!, target),
            $"{label}: InputHitTest at {center} hit '{hit!.GetType().Name}' instead of '{target.Name}' (occluded by overlay!)");
    }

    internal static void ActivateControl(ButtonBase button, Window win)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(button);
        if (button is RadioButton && peer is ISelectionItemProvider selection)
            selection.Select();
        else if (peer is IInvokeProvider invoke)
            invoke.Invoke();
        else if (peer is IToggleProvider toggle)
            toggle.Toggle();
        else
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        FlushDispatcher(win);
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject =>
        UiAutomationTests.FindFirstVisualChild<T>(root, el => AutomationProperties.GetAutomationId(el) == automationId);

    private static List<T> CollectVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var q = new Queue<DependencyObject>();
        q.Enqueue(root);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (cur is T match) result.Add(match);
            int n = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < n; i++)
                q.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return result;
    }

    private static void AssertRenderedPngHasContrast(
        string pngPath,
        string label,
        int minWidth,
        int minHeight,
        Action<bool, string> assert)
    {
        assert(File.Exists(pngPath), $"{label}: expected rendered PNG at {pngPath}");
        assert(new FileInfo(pngPath).Length > 1024, $"{label}: rendered PNG too small");

        using var fs = File.OpenRead(pngPath);
        var decoder = new PngBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        assert(decoder.Frames.Count > 0, $"{label}: PNG has no frames");

        BitmapSource frame = decoder.Frames[0];
        assert(frame.PixelWidth >= minWidth && frame.PixelHeight >= minHeight,
            $"{label}: unexpected dimensions {frame.PixelWidth}x{frame.PixelHeight} (min {minWidth}x{minHeight})");

        var converted = frame.Format == PixelFormats.Pbgra32
            ? frame
            : new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);

        int w = converted.PixelWidth, h = converted.PixelHeight, stride = w * 4;
        byte[] px = new byte[stride * h];
        converted.CopyPixels(px, stride, 0);

        double sum = 0, sumSq = 0;
        int samples = 0;
        for (int y = 0; y < h; y += 4)
        {
            int row = y * stride;
            for (int x = 0; x < w; x += 4)
            {
                int i = row + (x * 4);
                double luma = (0.299 * px[i + 2]) + (0.587 * px[i + 1]) + (0.114 * px[i]);
                sum += luma;
                sumSq += luma * luma;
                samples++;
            }
        }
        double mean = sum / Math.Max(1, samples);
        double stdDev = Math.Sqrt(Math.Max(0, (sumSq / Math.Max(1, samples)) - (mean * mean)));
        assert(stdDev >= 5.0, $"{label}: rendered PNG appears blank/uniform (lumaStdDev={stdDev:F2})");
    }

    private static string ResolveAppsWindowsDirectory()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, "apps", "windows");
                if (Directory.Exists(Path.Combine(candidate, "src", "Portico.Windows")))
                    return candidate;
                if (Directory.Exists(Path.Combine(dir.FullName, "src", "Portico.Windows")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return Path.Combine(Environment.CurrentDirectory, "apps", "windows");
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
