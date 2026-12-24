using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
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
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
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

            // 2. Verify Fluent 2 MainWindow shell contract (Mica Alt, AutoSuggestBox, FadeInWithSlide, ContentDialogHost, Airspace)
            MainWindowShellTests.VerifyShellAndAirspace(win, app, assert);

            var paneBtn = win.FindName("BtnPaneToggle") as ButtonBase;
            var nav = win.FindName("RootNavigation") as NavigationView;
            var sidebar = win.FindName("Sidebar") as SidebarView;
            assert(paneBtn is not null && nav is not null && sidebar is not null,
                "BtnPaneToggle, RootNavigation and Sidebar must exist");

            bool wasOpen = nav!.IsPaneOpen;
            InvokeButtonBase(paneBtn!);
            FlushDispatcher(win);
            assert(nav.IsPaneOpen != wasOpen, "Clicking BtnPaneToggle must toggle RootNavigation.IsPaneOpen");
            InvokeButtonBase(paneBtn!);
            FlushDispatcher(win);
            assert(nav.IsPaneOpen == wasOpen, "Clicking BtnPaneToggle again must restore RootNavigation.IsPaneOpen");

            // 3. Verify TitleBar trailing button (🌙) shares the exact vertical centerline with Minimize/Maximize/Close caption buttons,
            //    and primary '+ 添加主机' CTA (BtnAddHost) lives in HeaderStandardBar next to '导入 SSH Config'.
            var themeBtn = win.FindName("BtnThemeToggle") as ButtonBase;
            var addBtn = win.FindName("BtnAddHost") as ButtonBase;
            var headerStandardBar = win.FindName("HeaderStandardBar") as DependencyObject;
            var titleBar = win.FindName("RootTitleBar") as TitleBar;
            assert(themeBtn is not null && addBtn is not null && titleBar is not null && headerStandardBar is not null, "TitleBar and header buttons must exist");
            assert(IsDescendantOf(addBtn!, headerStandardBar!) && !IsDescendantOf(addBtn!, titleBar!),
                "Primary BtnAddHost CTA must be placed in HeaderStandardBar rather than TitleBar");
            ThemeManager.SyncTitleBarsInTree(win, ThemeManager.Current, null);
            FlushDispatcher(win);
            var captionBtn = FindFirstVisualChild<TitleBarButton>(titleBar!, b => b.Visibility == Visibility.Visible && b.ActualWidth > 0);
            assert(captionBtn is not null, "TitleBar must contain visible TitleBarButton caption controls");
            double themeCenterY = themeBtn!.TransformToAncestor(win).Transform(new Point(themeBtn.ActualWidth / 2, themeBtn.ActualHeight / 2)).Y;
            double capCenterY = captionBtn!.TransformToAncestor(win).Transform(new Point(captionBtn.ActualWidth / 2, captionBtn.ActualHeight / 2)).Y;
            assert(Math.Abs(themeCenterY - capCenterY) <= 1.5,
                $"TitleBar trailing buttons (Y={themeCenterY:F1}) must align vertically with window caption buttons (Y={capCenterY:F1}, h={captionBtn.ActualHeight:F1})");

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
            tabFiles!.IsChecked = true;
            FlushDispatcher(win);
            assert(filesView?.Visibility == Visibility.Visible && detailView.Visibility == Visibility.Collapsed,
                "Checking DetailTabFiles must switch to FilesView");

            // Switch back to overview to verify 920-1039px docked-terminal -> services toggle, Tunnels Pivot, and Compact fullscreen rail
            ((RadioButton)win.FindName("DetailTabOverview")!).IsChecked = true;
            FlushDispatcher(win);
            MainWindowShellTests.VerifyDetailTunnelsCompactRailAndNarrowServicesToggle(
                win, nav, sidebar!, detailShell!, rightPane, filesView!, assert);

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

            // 7. Verify narrow 920px TitleBar layout, Ctrl+K hint clearance, and Compact 48px vs Expanded 216px nav rail
            TitleBarAndCompactRailLayoutTests.RunOnSta(win, assert);

            // 8. Verify Fluent 2 SidebarView context switching, tokens, and ViewTransitionHelper guards
            SidebarAndTransitionTests.RunOnSta(assert);

            // 9. Verify Fluent 2 FleetView card wall & list view (zero MetricRingControl, 3px ProgressBars, InfoBars, Type Ramp)
            FleetViewTests.RunOnSta(assert);

            // 10. Verify Fluent 2 HostDetailView dual-pane workbench, CardExpander, CardControl services, InfoBars & security policy
            HostDetailViewTests.RunOnSta(assert);

            // 11. Verify Fluent 2 FilesView (BreadcrumbBar, inspector, cross-host transfer bar) & TunnelsView (3 panels, CardControl + ToggleSwitch)
            FilesAndTunnelsViewTests.RunOnSta(assert);

            // 12. Verify Fluent 2 TerminalView cockpit, CONPTY status bar + 4-tier AI switcher, GPU mini-telemetry drawer & Follow Theme live sync
            TerminalViewTests.RunOnSta(app, assert);

            // 13. Verify FilesView BreadcrumbBar Collapsed/Loaded/Visible/PathEdit/HostSwitch lifecycle regression
            FilesBreadcrumbLifecycleTests.RunOnSta(assert);

            // 14. Verify Fluent 2 ContainersView per-host collapsible cards, quiet healthy tags, hover subtle actions & structured Inspect drawer
            ContainersViewTests.RunOnSta(assert);

            // 15. Verify Fluent 2 CommandsView 3 sub-tabs (Atomic / Playbooks / Policies), CardControl stacks, macOS purpose parity & Font Purity
            CommandsViewTests.RunOnSta(assert);

            // 16. Verify Fluent 2 AiCenterView native P-002 JIT InfoBar, 3px left risk bar approvals & multi-Agent attribution
            AiCenterViewTests.RunOnSta(assert);

            // 17. Verify Fluent 2 ApprovalPopupWindow Mica Alt, dual-mode (L3 SUDO & STG L2 InfoBar pause/resume + JIT + Learn), batch queue & Font Purity
            ApprovalPopupWindowTests.RunOnSta(assert);
            ApprovalPopupWindowTests.VerifyMainWindowQueueWiringOnSta(win, assert);

            // 18. Verify T-304 VaultView (P-002 InfoBar + 60px CardControl rows) & SettingsView (CardControl/CardExpander stacks + macOS parity switches)
            VaultAndSettingsViewTests.RunOnSta(assert);

            // 19. Verify T-305a core business dialogs as native Fluent 2 ContentDialogs + backward-compatible Mica Alt windows
            CoreDialogsTests.RunOnSta(win, hosts, snaps, dummyClient, assert);

            // 20. Verify T-305b Security & Auth ContentDialogs (KeyDetail, KbiChallenge, OnePasswordImport, AuthAssistant)
            //     including FluentDialogService + TerminalBridge Airspace routing under initialized LightTheme/FluentStyles context
            SecurityAuthDialogsTests.RunOnSta(assert);
            WaitForStaTask(win, SecurityAuthDialogsTests.VerifyFluentDialogServiceIntegrationAsync(assert), TimeSpan.FromSeconds(15));
            VisualTreeSafetyAndAuthDialogStaTests.RunOnSta(win, app, hosts, dummyClient, assert);

            // 21. Verify T-305c file & Vault dialogs as native Fluent 2 ContentDialogs + backward-compatible Mica Alt windows
            FileAndVaultDialogsTests.RunOnSta(win, hosts, dummyClient, assert);

            // 22. Verify M3-GAP-1-2 MainWindow & core/security/vault/settings/AI production ContentDialog wiring + Airspace sync
            MainShellContentDialogWiringTests.RunOnSta(win, hosts, assert);

            // 23. Verify M3-GAP-1-3 Commands/Files ContentDialog wiring + OffscreenRenderer 13-dialog pixel-verified QA snapshots
            FilesCommandsDialogAndQaRenderTests.RunOnSta(win, hosts, dummyClient, assert);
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

    internal static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = GetParent(cur);
        }
        return false;
    }

    internal static DependencyObject? GetParent(DependencyObject node)
    {
        if (node is Visual or Visual3D)
        {
            var visualParent = VisualTreeHelper.GetParent(node);
            if (visualParent is not null)
                return visualParent;
        }
        return LogicalTreeHelper.GetParent(node);
    }

    internal static T? FindFirstVisualChild<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        var q = new Queue<DependencyObject>();
        q.Enqueue(root);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (cur is T match && (predicate is null || predicate(match))) return match;
            if (cur is Visual or Visual3D)
            {
                int n = VisualTreeHelper.GetChildrenCount(cur);
                for (int i = 0; i < n; i++)
                    q.Enqueue(VisualTreeHelper.GetChild(cur, i));
            }
        }
        return null;
    }

    private static void WaitForStaTask(Window win, Task task, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.Elapsed < timeout)
        {
            FlushDispatcher(win);
            if (!task.IsCompleted)
                Thread.Sleep(10);
        }
        FlushDispatcher(win);
        if (!task.IsCompleted)
            throw new TimeoutException($"STA async task did not complete within {timeout.TotalSeconds:F1}s");
        task.GetAwaiter().GetResult();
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

        // 2. Verify locked 5-level Type Ramp, Tabular Sans, Mono, Pivot, Segmented, and 4px ModernProgressBar styles exist
        string[] requiredStyles =
        [
            "FluentTitleStyle",
            "FluentSubtitleStyle",
            "FluentBodyStrongStyle",
            "FluentBodyStyle",
            "FluentCaptionStyle",
            "FluentCaptionMutedStyle",
            "FluentTabularTitleStyle",
            "FluentTabularBodyStrongStyle",
            "FluentTabularBodyStyle",
            "FluentTabularCaptionStyle",
            "FluentTabularCaptionMutedStyle",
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
        assert(Math.Abs(pb.Height - 4.0) < 0.01, $"ModernProgressBar must be 4px tall, got {pb.Height}");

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

        // 4. Verify T-401 legacy cleanup (MetricRingControl & deprecated segmented aliases removed) + quiet HostTierBadgeFactory
        Fluent2CleanupAndTierBadgeTests.RunOnSta(app, assert);
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
