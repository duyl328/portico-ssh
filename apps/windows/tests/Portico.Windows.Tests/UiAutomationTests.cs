using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Portico.Windows;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Portico.Windows.Views;
using Wpf.Ui.Controls;

namespace Portico.Windows.Tests;

/// <summary>
/// Real STA WPF UI automation & hit-testing suite that boots the real App resource dictionary
/// and MainWindow visual tree, verifies that no visual overlay blocks clicks (VisualTreeHelper.HitTest),
/// and invokes real ButtonBase / AutomationPeer interactions across every navigation tab and key flow.
/// </summary>
public static class UiAutomationTests
{
    public static void RunAll(Action<bool, string> assert)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                RunOnSta(assert);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Exception($"WPF UI automation test failed: {failure}", failure);
    }

    private static void RunOnSta(Action<bool, string> assert)
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Clear();
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary { Theme = Wpf.Ui.Appearance.ApplicationTheme.Light });
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Portico;component/Themes/CommonStyles.xaml", UriKind.Absolute)
        });
        ThemeManager.Apply(AppThemeMode.Light, app);
        VerifyFluent2ThemeContract(app, assert);

        var dummyClient = new DaemonClient(Path.Combine(Path.GetTempPath(), "portico-uia-test"), @"\\.\pipe\portico-uia-test");
        var prefs = new UiPreferences { Appearance = "light", FleetLayout = "grid", SidebarOpen = true };
        var win = new MainWindow(dummyClient, prefs, offlineDemoMode: true)
        {
            Width = 1280,
            Height = 800,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false
        };

        var hosts = new List<HostItem>
        {
            new()
            {
                Id = "h-1", Name = "prod-api", Group = "Servers", Username = "ops", Tier = "prod",
                Tags = ["docker", "prod"],
                Endpoints = [new HostEndpoint { Label = "LAN", Address = "10.0.0.10", Port = 22 }]
            },
            new()
            {
                Id = "h-2", Name = "stg-web", Group = "Servers", Username = "ops", Tier = "staging",
                Tags = ["web"],
                Endpoints = [new HostEndpoint { Label = "LAN", Address = "10.0.0.11", Port = 22 }]
            }
        };
        var snaps = new Dictionary<string, HostSnapshot>
        {
            ["h-1"] = new()
            {
                HostId = "h-1", HostName = "prod-api", Reachable = true, CpuPercent = 22,
                ActiveEndpoint = new EndpointHit { Label = "LAN", Address = "10.0.0.10", Port = 22, RttMs = 5 },
                Memory = new UsageBytes { UsedBytes = 4_000_000_000, TotalBytes = 16_000_000_000 }
            }
        };

        var sampleActivity = new AiActivitySnapshot
        {
            TotalCalls = 3,
            ActiveSessions =
            [
                new AiClientSession
                {
                    SessionId = "ai_1111aaaa",
                    ClientName = "Antigravity",
                    AgentKind = "antigravity",
                    SessionLabel = "portico-ssh",
                    Transport = "mcp",
                    CallCount = 2
                },
                new AiClientSession
                {
                    SessionId = "ai_2222bbbb",
                    ClientName = "codex-cli",
                    AgentKind = "codex",
                    SessionLabel = "api-srv",
                    Transport = "mcp",
                    CallCount = 1
                }
            ],
            RecentEvents =
            [
                new AiActivityEvent
                {
                    Id = "e1",
                    Timestamp = "2026-12-23T08:05:00Z",
                    SessionId = "ai_1111aaaa",
                    Source = "Antigravity",
                    AgentKind = "antigravity",
                    SessionLabel = "portico-ssh",
                    Host = "prod-api",
                    Action = "exec_poll",
                    Command = "poll job_1",
                    Status = "ok",
                    DurationMs = 11,
                    ResultSummary = "running"
                },
                new AiActivityEvent
                {
                    Id = "e2",
                    Timestamp = "2026-12-23T08:04:55Z",
                    SessionId = "ai_1111aaaa",
                    Source = "Antigravity",
                    AgentKind = "antigravity",
                    SessionLabel = "portico-ssh",
                    Host = "prod-api",
                    Action = "exec_poll",
                    Command = "poll job_1",
                    Status = "ok",
                    DurationMs = 14,
                    ResultSummary = "running"
                },
                new AiActivityEvent
                {
                    Id = "e3",
                    Timestamp = "2026-12-23T08:04:00Z",
                    SessionId = "ai_2222bbbb",
                    Source = "codex-cli",
                    AgentKind = "codex",
                    SessionLabel = "api-srv",
                    Task = "检查生产 API 服务状态",
                    Host = "prod-api",
                    Action = "exec",
                    Command = "systemctl status api",
                    Status = "ok",
                    DurationMs = 39,
                    ResultSummary = "active (running)"
                }
            ]
        };

        win.LoadQaFixture(
            hosts, snaps, null, "status", "overview", false, false,
            [], [], [], sampleActivity, [], [], [], []);

        // Show off-screen so real WPF HwndSource, control templates, VisualTreeHelper.HitTest, and AutomationPeers are active!
        win.Show();
        FlushDispatcher(win);

        try
        {
            // 1. Verify EVERY left NavigationViewItem is hit-testable (not obscured by overlay/chrome) AND clicking switches the visible view!
            var navCases = new (string NavName, string ExpectedViewName)[]
            {
                ("NavContainers", "ContainersView"),
                ("NavSnippets", "CommandsView"),
                ("NavAi", "AiCenterView"),
                ("NavVault", "VaultView"),
                ("NavSettings", "SettingsView"),
                ("NavStatus", "FleetView")
            };

            foreach (var (navName, viewName) in navCases)
            {
                var navItem = win.FindName(navName) as NavigationViewItem;
                assert(navItem is not null, $"NavigationViewItem '{navName}' must exist");
                assert(navItem!.ActualWidth >= 32 && navItem.ActualHeight >= 20,
                    $"'{navName}' must have non-zero hit area (got {navItem.ActualWidth}x{navItem.ActualHeight})");

                // Real geometric HitTest at the center of the nav item inside the window!
                Point centerInWin = navItem.TransformToAncestor(win)
                    .Transform(new Point(navItem.ActualWidth / 2.0, navItem.ActualHeight / 2.0));
                var hit = VisualTreeHelper.HitTest(win, centerInWin);
                assert(hit?.VisualHit is not null, $"HitTest at {centerInWin} for '{navName}' returned null");
                assert(IsDescendantOf(hit!.VisualHit, navItem),
                    $"HitTest for '{navName}' at {centerInWin} hit '{hit.VisualHit.GetType().Name}' instead of '{navName}' (something is blocking clicks!)");

                // Invoke via real WPF Click / AutomationPeer (same path as user mouse click!)
                InvokeButtonBase(navItem);
                FlushDispatcher(win);

                var targetView = win.FindName(viewName) as UIElement;
                assert(targetView is not null && targetView.Visibility == Visibility.Visible,
                    $"Clicking '{navName}' must make '{viewName}' Visible (actual: {targetView?.Visibility})");
                assert(navItem.IsActive, $"Clicking '{navName}' must mark '{navName}.IsActive == true'");
            }

            // 2. Verify Fluent 2 MainWindow shell contract (Mica Alt, AutoSuggestBox, FadeInWithSlide, ContentDialogHost, Layer 1 canvas)
            assert(win.WindowBackdropType == WindowBackdropType.Tabbed,
                $"MainWindow must use Mica Alt (Tabbed), got {win.WindowBackdropType}");
            assert(win.Background is SolidColorBrush bg && bg.Color.A == 0,
                "MainWindow Background must be Transparent so Mica Alt shines through");
            assert(win.FindName("SearchBoxShell") is null,
                "Hand-crafted SearchBoxShell must be removed in favor of native AutoSuggestBox");
            var searchBox = win.FindName("TitleSearchBox") as AutoSuggestBox;
            assert(searchBox is not null, "TitleSearchBox must be a native WPF-UI AutoSuggestBox");
            assert(win.ResolveSearchTarget("10.0.0.10")?.Id == "h-1",
                "AutoSuggestBox search resolution must match hosts by IP address");
            assert(win.ResolveSearchTarget("web")?.Id == "h-2",
                "AutoSuggestBox search resolution must match hosts by tag");

            var dialogHost = win.FindName("RootContentDialogHost") as ContentDialogHost;
            assert(dialogHost is not null && win.DialogService.IsHostAttached,
                "RootContentDialogHost must be mounted and attached to MainWindow.DialogService");
            assert(win.FindName("WorkspaceCanvas") is Border,
                "WorkspaceCanvas must wrap the right-side LayerFillColorDefaultBrush workspace");

            var paneBtn = win.FindName("BtnPaneToggle") as ButtonBase;
            var nav = win.FindName("RootNavigation") as NavigationView;
            assert(paneBtn is not null && nav is not null, "BtnPaneToggle and RootNavigation must exist");
            assert(nav!.Transition == Wpf.Ui.Animations.Transition.FadeInWithSlide,
                $"RootNavigation must enable Transition.FadeInWithSlide, got {nav.Transition}");

            var sidebar = win.FindName("Sidebar") as SidebarView;
            assert(sidebar is not null && !sidebar.IsContextDeviceSwitcherVisible,
                "Sidebar context device switcher must be hidden on Hosts Overview");

            bool wasOpen = nav.IsPaneOpen;
            InvokeButtonBase(paneBtn!);
            FlushDispatcher(win);
            assert(nav.IsPaneOpen != wasOpen, "Clicking BtnPaneToggle must toggle RootNavigation.IsPaneOpen");
            InvokeButtonBase(paneBtn!);
            FlushDispatcher(win);
            assert(nav.IsPaneOpen == wasOpen, "Clicking BtnPaneToggle again must restore RootNavigation.IsPaneOpen");

            // 3. Verify TitleBar trailing buttons (🌙 ↻ +) share the exact vertical centerline with Minimize/Maximize/Close caption buttons!
            var themeBtn = win.FindName("BtnThemeToggle") as ButtonBase;
            var addBtn = win.FindName("BtnAddHost") as ButtonBase;
            var titleBar = win.FindName("RootTitleBar") as TitleBar;
            assert(themeBtn is not null && addBtn is not null && titleBar is not null, "TitleBar buttons must exist");
            ThemeManager.SyncTitleBarsInTree(win, ThemeManager.Current, null);
            FlushDispatcher(win);
            var captionBtn = FindFirstVisualChild<TitleBarButton>(titleBar!, b => b.Visibility == Visibility.Visible && b.ActualWidth > 0);
            assert(captionBtn is not null, "TitleBar must contain visible TitleBarButton caption controls");
            double addCenterY = addBtn!.TransformToAncestor(win).Transform(new Point(addBtn.ActualWidth / 2, addBtn.ActualHeight / 2)).Y;
            double capCenterY = captionBtn!.TransformToAncestor(win).Transform(new Point(captionBtn.ActualWidth / 2, captionBtn.ActualHeight / 2)).Y;
            assert(Math.Abs(addCenterY - capCenterY) <= 1.5,
                $"TitleBar trailing buttons (Y={addCenterY:F1}) must align vertically with window caption buttons (Y={capCenterY:F1}, h={captionBtn.ActualHeight:F1})");

            var beforeTheme = ThemeManager.Current;
            InvokeButtonBase(themeBtn!);
            FlushDispatcher(win);
            assert(ThemeManager.Current != beforeTheme, "Clicking BtnThemeToggle must toggle Light/Dark theme");
            InvokeButtonBase(themeBtn!);
            FlushDispatcher(win);

            // 4. Verify Host Detail opens in macOS-style Left-Detail + Right-Services/Containers Split Mode on wide desktop!
            win.OpenHostDetail("h-1", "overview");
            FlushDispatcher(win);
            var detailShell = win.FindName("HostDetailShell") as UIElement;
            var detailView = win.FindName("HostDetailView") as HostDetailView;
            var filesView = win.FindName("FilesView") as UIElement;
            assert(detailShell?.Visibility == Visibility.Visible && detailView?.Visibility == Visibility.Visible,
                "OpenHostDetail must show HostDetailShell and HostDetailView");
            var secPolicy = detailView!.FindName("SecurityPolicySection") as UIElement;
            var svcSection = detailView.FindName("ServicesSection") as UIElement;
            assert(secPolicy is not null && svcSection is not null, "HostDetailView must host SecurityPolicySection & ServicesSection");

            var rightPane = detailView.FindName("RightInspectorPane") as UIElement;
            var detailGrip = detailView.FindName("DetailSplitGrip") as UIElement;
            assert(rightPane?.Visibility == Visibility.Visible && detailGrip?.Visibility == Visibility.Visible,
                "Wide HostDetailView must default to Left Detail + Right Services/Containers split layout with draggable splitter");

            // Switch right pane tab to Docker Containers and verify visibility
            var rightTabContainers = detailView.FindName("RightTabContainers") as RadioButton;
            assert(rightTabContainers is not null, "RightTabContainers must exist");
            rightTabContainers!.IsChecked = true;
            FlushDispatcher(win);
            assert(((UIElement)detailView.FindName("RightContainersHost")!).Visibility == Visibility.Visible,
                "Checking RightTabContainers must show RightContainersHost");

            // Toggle top-bar Services split button off & back on
            var btnDetailServices = win.FindName("BtnDetailServices") as ButtonBase;
            assert(btnDetailServices is not null, "BtnDetailServices must exist");
            InvokeButtonBase(btnDetailServices!);
            FlushDispatcher(win);
            assert(rightPane!.Visibility == Visibility.Collapsed, "Clicking BtnDetailServices must collapse right split pane");
            InvokeButtonBase(btnDetailServices!);
            FlushDispatcher(win);
            assert(rightPane.Visibility == Visibility.Visible, "Clicking BtnDetailServices again must re-open right split pane");

            var tabFiles = win.FindName("DetailTabFiles") as RadioButton;
            assert(tabFiles is not null, "DetailTabFiles must exist");
            assert(sidebar!.IsContextDeviceSwitcherVisible,
                "Sidebar context device switcher must expand when entering Host Detail");
            tabFiles!.IsChecked = true;
            FlushDispatcher(win);
            assert(filesView?.Visibility == Visibility.Visible && detailView.Visibility == Visibility.Collapsed,
                "Checking DetailTabFiles must switch to FilesView");
            assert(sidebar.IsContextDeviceSwitcherVisible,
                "Sidebar context device switcher must remain visible on Files subview");

            var tabTunnels = win.FindName("DetailTabTunnels") as RadioButton;
            var tunnelsView = win.FindName("TunnelsView") as UIElement;
            assert(tabTunnels is not null && tunnelsView is not null, "DetailTabTunnels and TunnelsView must exist");
            tabTunnels!.IsChecked = true;
            FlushDispatcher(win);
            assert(tunnelsView!.Visibility == Visibility.Visible && filesView!.Visibility == Visibility.Collapsed,
                "Checking DetailTabTunnels must switch to TunnelsView");
            assert(sidebar.IsContextDeviceSwitcherVisible,
                "Sidebar context device switcher must remain visible on Tunnels subview");

            // Fullscreen terminal cockpit must auto-collapse NavigationView to Compact rail and restore on exit
            assert(nav.IsPaneOpen, "NavigationView pane should be expanded before entering fullscreen terminal");
            win.OpenFullScreenTerminal("qa-term-1");
            FlushDispatcher(win);
            assert(!nav.IsPaneOpen, "Entering fullscreen terminal must auto-collapse IsPaneOpen to false (Compact rail)");
            assert(!sidebar.IsContextDeviceSwitcherVisible,
                "Sidebar context device switcher must hide in fullscreen terminal");

            // Clicking NavStatus from fullscreen terminal must restore expanded pane and return cleanly to FleetView
            InvokeButtonBase((ButtonBase)win.FindName("NavStatus")!);
            FlushDispatcher(win);
            assert(nav.IsPaneOpen, "Leaving fullscreen terminal must automatically restore IsPaneOpen");
            assert(((UIElement)win.FindName("FleetView")!).Visibility == Visibility.Visible
                && detailShell!.Visibility == Visibility.Collapsed,
                "Clicking NavStatus must return to FleetView");
            assert(!sidebar.IsContextDeviceSwitcherVisible,
                "Returning to Hosts Overview must hide Sidebar context device switcher");

            // Verify OffscreenRenderer resolves Light & Dark Mica Alt gradient backdrops
            ThemeManager.Apply(AppThemeMode.Light, app);
            assert(Portico.Windows.QA.OffscreenRenderer.ResolveMicaBackdropBrush(app) is LinearGradientBrush,
                "OffscreenRenderer Light Mica Alt backdrop must resolve a LinearGradientBrush");
            ThemeManager.Apply(AppThemeMode.Dark, app);
            assert(Portico.Windows.QA.OffscreenRenderer.ResolveMicaBackdropBrush(app) is RadialGradientBrush,
                "OffscreenRenderer Dark Mica Alt backdrop must resolve a RadialGradientBrush");
            ThemeManager.Apply(AppThemeMode.Light, app);

            // 5. Verify ApprovalPopupWindow renders both Sudo and STG Countdown states cleanly
            var sudoPopup = new ApprovalPopupWindow(new ApprovalRecord
            {
                Id = "apr-sudo", HostName = "prod-api", HostTier = "prod", Effect = "ask", RequiresTouchId = true,
                Command = "sudo systemctl restart nginx", Risk = "high_risk", Reason = "sudo", State = "pending"
            });
            assert(((UIElement)sudoPopup.FindName("SudoPasswordPanel")!).Visibility == Visibility.Visible,
                "ApprovalPopupWindow must show SudoPasswordPanel for sudo commands");
            assert(((UIElement)sudoPopup.FindName("BtnApprove")!).Visibility == Visibility.Collapsed,
                "ApprovalPopupWindow must hide plain Approve button in sudo mode");

            var stgPopup = new ApprovalPopupWindow(new ApprovalRecord
            {
                Id = "apr-stg", HostName = "stg-web", HostTier = "staging", Effect = "countdown_auto", CountdownSecs = 10,
                Command = "docker restart web", Risk = "controlled", Reason = "stg l2", State = "pending",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            assert(((UIElement)stgPopup.FindName("CountdownBanner")!).Visibility == Visibility.Visible,
                "ApprovalPopupWindow must show CountdownBanner for STG countdown_auto");
            assert(((UIElement)stgPopup.FindName("BtnApproveJit")!).Visibility == Visibility.Visible,
                "ApprovalPopupWindow must show 15m JIT button for L2 controlled non-sudo command");
            sudoPopup.Close();
            stgPopup.Close();

            // 6. Verify KbiChallengeDialog builds masked/echo inputs matching prompt count
            var kbiDlg = new KbiChallengeDialog(new KbiChallengeModel
            {
                ChallengeId = "kbi-1", HostName = "bastion", Username = "ops",
                Prompts =
                [
                    new KbiPromptModel { Prompt = "Username confirm", Echo = true },
                    new KbiPromptModel { Prompt = "OTP Code", Echo = false }
                ],
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
            });
            var promptsPanel = kbiDlg.FindName("PromptsPanel") as Panel;
            assert(promptsPanel is not null && promptsPanel.Children.Count == 2,
                $"KbiChallengeDialog must render 2 prompt rows, got {promptsPanel?.Children.Count}");
            kbiDlg.Close();

            // Verify CommandSuggestionsBanner stays collapsed when empty and surfaces pending items cleanly
            if (win.FindName("CommandsView") is CommandsView cmdView)
            {
                var banner = cmdView.FindName("SuggestionsBanner") as CommandSuggestionsBanner;
                assert(banner is not null && banner.Visibility == Visibility.Collapsed,
                    "CommandSuggestionsBanner must be Collapsed when there are no pending suggestions");
                cmdView.LoadSuggestionsFixture([
                    new CommandSuggestionItem
                    {
                        Id = "sug-1",
                        SuggestedName = "cmd-dotnet-build",
                        Description = "构建 Windows Release 客户端",
                        HostName = "主 windows",
                        OsFamily = "windows",
                        SkeletonTemplate = "dotnet build {{path}} -c {{config}}",
                        InferredRisk = "controlled",
                        SuccessCount = 4,
                        PreventedRetries = 3,
                        FrictionScore = 18,
                        Status = "pending"
                    }
                ]);
                FlushDispatcher(win);
                assert(banner!.Visibility == Visibility.Visible && banner.PendingCount == 1,
                    "CommandSuggestionsBanner must become Visible when pending suggestions exist");
                var toggleBtn = banner.FindName("BtnToggleExpand") as ButtonBase;
                assert(toggleBtn is not null, "CommandSuggestionsBanner must expose collapse toggle");
                InvokeButtonBase(toggleBtn!);
                FlushDispatcher(win);
                assert(!banner.IsExpanded, "CommandSuggestionsBanner should collapse on toggle click");
            }

            // 7. Verify Fluent 2 SidebarView context switching, tokens, and ViewTransitionHelper guards
            SidebarAndTransitionTests.RunOnSta(assert);
        }
        finally
        {
            win.Close();
        }
    }

    private static void InvokeButtonBase(ButtonBase button)
    {
        if (UIElementAutomationPeer.CreatePeerForElement(button) is IInvokeProvider provider)
        {
            provider.Invoke();
        }
        else
        {
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        }
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static T? FindFirstVisualChild<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        var q = new Queue<DependencyObject>();
        q.Enqueue(root);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (cur is T match && (predicate is null || predicate(match))) return match;
            int n = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < n; i++)
                q.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }

    private static void VerifyFluent2ThemeContract(Application app, Action<bool, string> assert)
    {
        // 1. Verify LightTheme.xaml & DarkTheme.xaml never override WPF-UI 4.3.0 official surface/elevation/text brushes
        foreach (string themeUri in new[]
        {
            "pack://application:,,,/Portico;component/Themes/LightTheme.xaml",
            "pack://application:,,,/Portico;component/Themes/DarkTheme.xaml"
        })
        {
            var dict = new ResourceDictionary { Source = new Uri(themeUri, UriKind.Absolute) };
            foreach (string protectedKey in ThemeManager.ProtectedWpfUiResourceKeys)
            {
                assert(!dict.Contains(protectedKey),
                    $"Theme dictionary '{themeUri}' must NOT override official WPF-UI key '{protectedKey}'");
            }
        }

        // 2. Verify locked 5-level Type Ramp, Mono/Tabular, Pivot, Segmented, and 3px ModernProgressBar styles exist
        string[] requiredStyles =
        [
            "FluentTitleStyle",
            "FluentSubtitleStyle",
            "FluentBodyStrongStyle",
            "FluentBodyStyle",
            "FluentCaptionStyle",
            "FluentCaptionMutedStyle",
            "FluentMonoBodyStrongStyle",
            "FluentMonoBodyStyle",
            "FluentMonoCaptionStyle",
            "FluentMonoCaptionMutedStyle",
            "FluentPivotBarBorder",
            "FluentPivotTab",
            "FluentSegmentedBorder",
            "FluentSegmentedButton",
            "FluentLayerContainer",
            "FluentSurfaceCard",
            "FluentSubtleTag",
            "ModernProgressBar"
        ];
        foreach (string styleKey in requiredStyles)
        {
            assert(app.TryFindResource(styleKey) is Style, $"Missing required Fluent 2 Style '{styleKey}'");
        }

        var pb = new ProgressBar { Style = (Style)app.FindResource("ModernProgressBar") };
        assert(Math.Abs(pb.Height - 3.0) < 0.01, $"ModernProgressBar must be 3px tall, got {pb.Height}");

        // 3. Verify native WPF-UI 4.3.0 brushes & Portico semantic tokens resolve and switch cleanly Light <-> Dark
        string[] requiredNativeKeys =
        [
            "ControlElevationBorderBrush",
            "LayerFillColorDefaultBrush",
            "CardBackgroundFillColorDefaultBrush",
            "TextFillColorPrimaryBrush",
            "TextFillColorSecondaryBrush",
            "TextFillColorTertiaryBrush",
            "SubtleFillColorSecondaryBrush",
            "AccentFillColorDefaultBrush"
        ];
        string[] requiredSemanticKeys =
        [
            "StatusOnlineBrush",
            "StatusWarnBrush",
            "StatusDangerBrush",
            "StatusMutedBrush",
            "GpuAccentBrush",
            "HandoverBrush",
            "HandoverSoftBrush",
            "TerminalBgBrush",
            "TerminalFgBrush",
            "MetricTrackBrush"
        ];

        ThemeManager.Apply(AppThemeMode.Light, app);
        var lightOnline = (app.TryFindResource("StatusOnlineBrush") as SolidColorBrush)?.Color;
        var lightGpu = (app.TryFindResource("GpuAccentBrush") as SolidColorBrush)?.Color;
        foreach (string key in requiredNativeKeys.Concat(requiredSemanticKeys))
            assert(app.TryFindResource(key) is Brush, $"Light theme missing brush '{key}'");

        ThemeManager.Apply(AppThemeMode.Dark, app);
        var darkOnline = (app.TryFindResource("StatusOnlineBrush") as SolidColorBrush)?.Color;
        var darkGpu = (app.TryFindResource("GpuAccentBrush") as SolidColorBrush)?.Color;
        foreach (string key in requiredNativeKeys.Concat(requiredSemanticKeys))
            assert(app.TryFindResource(key) is Brush, $"Dark theme missing brush '{key}'");

        assert(lightOnline != darkOnline, "StatusOnlineBrush must adapt between Light and Dark themes");
        assert(lightGpu != darkGpu, "GpuAccentBrush must adapt between Light and Dark themes");

        // Restore Light mode for the subsequent UI automation flow
        ThemeManager.Apply(AppThemeMode.Light, app);
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
