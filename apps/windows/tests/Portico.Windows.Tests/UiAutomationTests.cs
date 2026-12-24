using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Portico.Windows.Views;
using Wpf.Ui.Controls;

namespace Portico.Windows.Tests;

/// <summary>
/// Real STA WPF UI automation & hit-testing orchestrator that boots the real App resource dictionary
/// and MainWindow visual tree, verifies Fluent 2 theme contracts, runs full-page zero-occlusion HitTest
/// & integrated shell flows, and executes every per-view and ContentDialog STA regression suite.
/// </summary>
public static class UiAutomationTests
{
    private const string SampleDockerInspectJson = """
    {
      "container_id": "c1a2b3",
      "full_id": "c1a2b3d4e5f67890abcdef1234567890",
      "image": "vllm/vllm-openai:latest",
      "working_dir": "/workspace",
      "command": "python3 -m vllm.entrypoints.openai.api_server --model /models/Qwen3-32B",
      "compose_project": "llm-serving",
      "compose_dir": "/srv/portico-prod",
      "size_display": "1.24GB (virtual 14.8GB)",
      "restart_policy": "unless-stopped",
      "started_at": "2026-12-15T08:12:04Z",
      "gpu_memory_mb": 11240,
      "port_bindings": [{ "host_ip": "127.0.0.1", "host_port": 8000, "container_port": "8000/tcp" }],
      "mounts": [{ "mount_type": "bind", "source": "/data/models", "destination": "/models", "read_write": false }],
      "network_endpoints": [{ "network": "llm-serving_default", "ip_address": "172.22.0.4", "gateway": "172.22.0.1" }]
    }
    """;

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

        var (hosts, snaps) = BuildPrimaryHostsAndSnapshots();
        LoadRichMainWindowFixture(win, hosts, snaps);

        // Show off-screen so real WPF HwndSource, control templates, VisualTreeHelper.HitTest, and AutomationPeers are active.
        win.Show();
        FlushDispatcher(win);

        try
        {
            VerifyPrimaryNavAndHeaderControls(win, app, assert);
            VerifyHostDetailSplitAndPopups(win, assert);

            // T-402 Full-page HitTest zero-occlusion, integrated sidebar/Compact rail/SelectorBar/SFTP/Docker flows,
            // modal ContentDialog HitTest + Airspace callbacks, and dual-mode Approval/route QA pixel renders.
            FullPageHitTestAndFlowTests.RunOnSta(win, app, dummyClient, assert);

            // Focused per-view, layout, dialog & wiring regression suites
            TitleBarAndCompactRailLayoutTests.RunOnSta(win, assert);
            SidebarAndTransitionTests.RunOnSta(assert);
            FleetViewTests.RunOnSta(assert);
            HostDetailViewTests.RunOnSta(assert);
            FilesAndTunnelsViewTests.RunOnSta(assert);
            TerminalViewTests.RunOnSta(app, assert);
            FilesBreadcrumbLifecycleTests.RunOnSta(assert);
            ContainersViewTests.RunOnSta(assert);
            CommandsViewTests.RunOnSta(assert);
            AiCenterViewTests.RunOnSta(assert);
            ApprovalPopupWindowTests.RunOnSta(assert);
            ApprovalPopupWindowTests.VerifyMainWindowQueueWiringOnSta(win, assert);
            VaultAndSettingsViewTests.RunOnSta(assert);
            CoreDialogsTests.RunOnSta(win, hosts, snaps, dummyClient, assert);
            SecurityAuthDialogsTests.RunOnSta(assert);
            WaitForStaTask(win, SecurityAuthDialogsTests.VerifyFluentDialogServiceIntegrationAsync(assert), TimeSpan.FromSeconds(15));
            VisualTreeSafetyAndAuthDialogStaTests.RunOnSta(win, app, hosts, dummyClient, assert);
            FileAndVaultDialogsTests.RunOnSta(win, hosts, dummyClient, assert);
            MainShellContentDialogWiringTests.RunOnSta(win, hosts, assert);
            FilesCommandsDialogAndQaRenderTests.RunOnSta(win, hosts, dummyClient, assert);
        }
        finally
        {
            win.Close();
        }
    }

    private static (List<HostItem> Hosts, Dictionary<string, HostSnapshot> Snapshots) BuildPrimaryHostsAndSnapshots()
    {
        var hosts = new List<HostItem>
        {
            new()
            {
                Id = "h-1", Name = "prod-api", Group = "Servers", Username = "ops", Tier = "prod",
                Tags = ["docker", "prod"],
                Profile = new HostProfile
                {
                    Purpose = "US ingress gateway",
                    Architecture = "Nginx:443 SNI -> Caddy -> 3x-ui",
                    KeyServices = ["nginx", "caddy"],
                    DossierUpdatedBy = "agent"
                },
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
                Memory = new UsageBytes { UsedBytes = 4_000_000_000, TotalBytes = 16_000_000_000 },
                Containers =
                [
                    new ContainerSummary { Id = "c1a2b3", Name = "vllm-inference", Image = "vllm/vllm-openai:latest", State = "running", Status = "Up 6 days", CpuPercent = 12.4, MemoryUsage = "4.2 GiB" },
                    new ContainerSummary { Id = "c3f4a5", Name = "nightly-eval", Image = "pytorch/pytorch:2.6", State = "exited", Status = "Exited (0) 4h ago" }
                ]
            }
        };
        return (hosts, snaps);
    }

    private static void LoadRichMainWindowFixture(
        MainWindow win,
        List<HostItem> hosts,
        Dictionary<string, HostSnapshot> snaps)
    {
        var sampleFiles = new List<RemoteFileEntry>
        {
            new() { Name = "crates", Path = "/srv/portico-prod/crates", IsDir = true, Permissions = "drwxr-xr-x", ModifiedAt = "2026-12-21T10:12:00Z" },
            new() { Name = "docker-compose.yml", Path = "/srv/portico-prod/docker-compose.yml", Size = 4812, Permissions = "-rw-r--r--", ModifiedAt = "2026-12-21T09:40:00Z" }
        };
        var sampleTransfers = new List<TransferJob>
        {
            new() { Id = "tr-1", FileName = "porticod-release.tar.gz", SourceLabel = "prod-api", TargetLabel = "stg-web", Status = "running", CompletedBytes = 6_420_000, TotalBytes = 8_942_120, SpeedBytesPerSec = 28_400_000 }
        };
        var sampleActivity = new AiActivitySnapshot
        {
            TotalCalls = 3,
            ActiveSessions =
            [
                new AiClientSession { SessionId = "ai_1111aaaa", ClientName = "Antigravity", AgentKind = "antigravity", SessionLabel = "portico-ssh", Transport = "mcp", CallCount = 2 },
                new AiClientSession { SessionId = "ai_2222bbbb", ClientName = "codex-cli", AgentKind = "codex", SessionLabel = "api-srv", Transport = "mcp", CallCount = 1 }
            ],
            RecentEvents =
            [
                new AiActivityEvent { Id = "e1", Timestamp = "2026-12-23T08:05:00Z", SessionId = "ai_1111aaaa", Source = "Antigravity", AgentKind = "antigravity", SessionLabel = "portico-ssh", Host = "prod-api", Action = "exec_poll", Command = "poll job_1", Status = "ok", DurationMs = 11, ResultSummary = "running" },
                new AiActivityEvent { Id = "e2", Timestamp = "2026-12-23T08:04:00Z", SessionId = "ai_2222bbbb", Source = "codex-cli", AgentKind = "codex", SessionLabel = "api-srv", Task = "检查生产 API 服务状态", Host = "prod-api", Action = "exec", Command = "systemctl status api", Status = "ok", DurationMs = 39, ResultSummary = "active (running)" }
            ]
        };
        var sampleCommands = new List<AtomicCommandItem>
        {
            new() { Id = "cmd-1", Name = "gpu-health", Description = "Query GPU load", RiskLevel = "read_only", CommandTemplate = "nvidia-smi" }
        };
        var samplePlaybooks = new List<PlaybookItem>
        {
            new() { Id = "pb-1", Name = "daily-audit", Description = "Daily health check", Steps = [new() { CommandId = "cmd-1" }] }
        };
        var samplePolicies = new List<PolicyRuleItem>
        {
            new() { Id = "pol-1", Pattern = "systemctl stop", RiskLevel = "high_risk", Scope = PolicyScopeModel.ForHost("prod-api"), Effect = "ask", Reason = "Production guard" }
        };
        var sampleTunnelRules = new List<PortForwardRuleStatusModel>
        {
            new()
            {
                Rule = new PortForwardRuleModel { Id = "r1", HostId = "h-1", HostName = "prod-api", Kind = "local", Label = "API", BindAddress = "127.0.0.1", LocalPort = 8000, RemoteHost = "127.0.0.1", RemotePort = 8000, AutoStart = true },
                Active = true, ActiveConnections = 2, AccessUrl = "http://127.0.0.1:8000"
            }
        };
        var samplePorts = new List<ListeningPort>
        {
            new() { Proto = "tcp", BindAddress = "0.0.0.0", Port = 8000, Container = "vllm-inference", Pid = 4120 }
        };
        var sampleServices = new HostServicesReport
        {
            HostId = "h-1", HostName = "prod-api", Managers = ["systemd"], Platform = "linux",
            Summary = new HostServicesSummary { Total = 1, Running = 1, AutoStartEnabled = 1 },
            Services = [new HostServiceEntry { Name = "docker.service", Description = "Docker Engine", Manager = "systemd", Scope = "system", State = "running", AutoStart = true, AutoStartState = "enabled", Pid = 1482 }]
        };

        win.LoadQaFixture(
            hosts, snaps, null, "status", "overview", false, false,
            sampleFiles, sampleTransfers, [], sampleActivity, sampleCommands, samplePlaybooks, samplePolicies, [],
            SampleDockerInspectJson, sampleTunnelRules, [], samplePorts, null, sampleServices);
    }

    private static void VerifyPrimaryNavAndHeaderControls(MainWindow win, Application app, Action<bool, string> assert)
    {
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
            FullPageHitTestAndFlowTests.AssertHitTestable(win, navItem!, $"NavRail.{navName}", assert);
            FullPageHitTestAndFlowTests.ActivateControl(navItem!, win);

            var targetView = win.FindName(viewName) as UIElement;
            assert(targetView is not null && targetView.Visibility == Visibility.Visible,
                $"Clicking '{navName}' must make '{viewName}' Visible (actual: {targetView?.Visibility})");
            assert(navItem!.IsActive, $"Clicking '{navName}' must mark '{navName}.IsActive == true'");
        }

        MainWindowShellTests.VerifyShellAndAirspace(win, app, assert);

        var paneBtn = (ButtonBase)win.FindName("BtnPaneToggle")!;
        var nav = (NavigationView)win.FindName("RootNavigation")!;
        bool wasOpen = nav.IsPaneOpen;
        FullPageHitTestAndFlowTests.ActivateControl(paneBtn, win);
        assert(nav.IsPaneOpen != wasOpen, "Clicking BtnPaneToggle must toggle RootNavigation.IsPaneOpen");
        FullPageHitTestAndFlowTests.ActivateControl(paneBtn, win);
        assert(nav.IsPaneOpen == wasOpen, "Clicking BtnPaneToggle again must restore RootNavigation.IsPaneOpen");

        var themeBtn = (ButtonBase)win.FindName("BtnThemeToggle")!;
        var addBtn = (ButtonBase)win.FindName("BtnAddHost")!;
        var headerStandardBar = (DependencyObject)win.FindName("HeaderStandardBar")!;
        var titleBar = (TitleBar)win.FindName("RootTitleBar")!;
        assert(IsDescendantOf(addBtn, headerStandardBar) && !IsDescendantOf(addBtn, titleBar),
            "Primary BtnAddHost CTA must be placed in HeaderStandardBar rather than TitleBar");

        ThemeManager.SyncTitleBarsInTree(win, ThemeManager.Current, null);
        FlushDispatcher(win);
        var captionBtn = FindFirstVisualChild<TitleBarButton>(titleBar, b => b.Visibility == Visibility.Visible && b.ActualWidth > 0);
        assert(captionBtn is not null, "TitleBar must contain visible TitleBarButton caption controls");
        double themeCenterY = themeBtn.TransformToAncestor(win).Transform(new Point(themeBtn.ActualWidth / 2, themeBtn.ActualHeight / 2)).Y;
        double capCenterY = captionBtn!.TransformToAncestor(win).Transform(new Point(captionBtn.ActualWidth / 2, captionBtn.ActualHeight / 2)).Y;
        assert(Math.Abs(themeCenterY - capCenterY) <= 1.5,
            $"TitleBar trailing buttons (Y={themeCenterY:F1}) must align vertically with caption buttons (Y={capCenterY:F1})");

        var beforeTheme = ThemeManager.Current;
        FullPageHitTestAndFlowTests.ActivateControl(themeBtn, win);
        assert(ThemeManager.Current != beforeTheme, "Clicking BtnThemeToggle must toggle Light/Dark theme");
        FullPageHitTestAndFlowTests.ActivateControl(themeBtn, win);
    }

    private static void VerifyHostDetailSplitAndPopups(MainWindow win, Action<bool, string> assert)
    {
        var nav = (NavigationView)win.FindName("RootNavigation")!;
        var sidebar = (SidebarView)win.FindName("Sidebar")!;

        win.OpenHostDetail("h-1", "overview");
        FlushDispatcher(win);
        var detailShell = (UIElement)win.FindName("HostDetailShell")!;
        var detailView = (HostDetailView)win.FindName("HostDetailView")!;
        var filesView = (UIElement)win.FindName("FilesView")!;
        assert(detailShell.Visibility == Visibility.Visible && detailView.Visibility == Visibility.Visible,
            "OpenHostDetail must show HostDetailShell and HostDetailView");
        assert(detailView.FindName("SecurityPolicySection") is UIElement && detailView.FindName("ServicesSection") is UIElement,
            "HostDetailView must host SecurityPolicySection & ServicesSection");
        var profilePanel = detailView.FindName("ProfilePanel") as Panel;
        assert(profilePanel is not null && profilePanel.Children.Count >= 3,
            "HostDetailView ProfilePanel must render living dossier architecture, services, and metadata");
        var archBlock = FindFirstVisualChild<System.Windows.Controls.TextBlock>(
            profilePanel!, tb => tb.Text.Contains("Nginx:443 SNI -> Caddy", StringComparison.Ordinal));
        assert(archBlock is not null, "HostDetailView ProfilePanel must display HostProfile.Architecture");

        var rightPane = (UIElement)detailView.FindName("RightInspectorPane")!;
        var detailGrip = (UIElement)detailView.FindName("DetailSplitGrip")!;
        assert(rightPane.Visibility == Visibility.Visible && detailGrip.Visibility == Visibility.Visible,
            "Wide HostDetailView must default to Left Detail + Right Services/Containers split layout");

        var rightTabContainers = (RadioButton)detailView.FindName("RightTabContainers")!;
        FullPageHitTestAndFlowTests.ActivateControl(rightTabContainers, win);
        assert(((UIElement)detailView.FindName("RightContainersHost")!).Visibility == Visibility.Visible,
            "Selecting RightTabContainers must show RightContainersHost");
        FullPageHitTestAndFlowTests.ActivateControl((RadioButton)detailView.FindName("RightTabServices")!, win);

        var btnDetailServices = (ButtonBase)win.FindName("BtnDetailServices")!;
        FullPageHitTestAndFlowTests.ActivateControl(btnDetailServices, win);
        assert(rightPane.Visibility == Visibility.Collapsed, "Clicking BtnDetailServices must collapse right split pane");
        FullPageHitTestAndFlowTests.ActivateControl(btnDetailServices, win);
        assert(rightPane.Visibility == Visibility.Visible, "Clicking BtnDetailServices again must re-open right split pane");

        MainWindowShellTests.VerifyDetailTunnelsCompactRailAndNarrowServicesToggle(
            win, nav, sidebar, detailShell, rightPane, filesView, assert);

        var sudoPopup = new ApprovalPopupWindow(new ApprovalRecord
        {
            Id = "apr-sudo", HostName = "prod-api", HostTier = "prod", Effect = "ask", RequiresTouchId = true,
            Command = "sudo systemctl restart nginx", Risk = "high_risk", Reason = "sudo", State = "pending"
        });
        assert(((UIElement)sudoPopup.FindName("SudoPasswordPanel")!).Visibility == Visibility.Visible
               && ((UIElement)sudoPopup.FindName("BtnApprove")!).Visibility == Visibility.Collapsed,
            "ApprovalPopupWindow must show SudoPasswordPanel and hide plain Approve button in sudo mode");

        var stgPopup = new ApprovalPopupWindow(new ApprovalRecord
        {
            Id = "apr-stg", HostName = "stg-web", HostTier = "staging", Effect = "countdown_auto", CountdownSecs = 10,
            Command = "docker restart web", Risk = "controlled", Reason = "stg l2", State = "pending",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });
        assert(((UIElement)stgPopup.FindName("CountdownBanner")!).Visibility == Visibility.Visible
               && ((UIElement)stgPopup.FindName("BtnApproveJit")!).Visibility == Visibility.Visible,
            "ApprovalPopupWindow must show CountdownBanner and 15m JIT button for STG L2");
        sudoPopup.Close();
        stgPopup.Close();

        var kbiDlg = new KbiChallengeDialog(new KbiChallengeModel
        {
            ChallengeId = "kbi-1", HostName = "bastion", Username = "ops",
            Prompts = [new KbiPromptModel { Prompt = "Username confirm", Echo = true }, new KbiPromptModel { Prompt = "OTP Code", Echo = false }],
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
        });
        assert(kbiDlg.FindName("PromptsPanel") is Panel promptsPanel && promptsPanel.Children.Count == 2,
            "KbiChallengeDialog must render 2 prompt rows");
        kbiDlg.Close();

        if (win.FindName("CommandsView") is CommandsView cmdView)
        {
            var banner = cmdView.FindName("SuggestionsBanner") as CommandSuggestionsBanner;
            assert(banner is not null && banner.Visibility == Visibility.Collapsed,
                "CommandSuggestionsBanner must be Collapsed when there are no pending suggestions");
            cmdView.LoadSuggestionsFixture([
                new CommandSuggestionItem
                {
                    Id = "sug-1", SuggestedName = "cmd-dotnet-build", Description = "构建 Windows Release 客户端",
                    HostName = "主 windows", OsFamily = "windows", SkeletonTemplate = "dotnet build {{path}} -c {{config}}",
                    InferredRisk = "controlled", SuccessCount = 4, PreventedRetries = 3, FrictionScore = 18, Status = "pending"
                }
            ]);
            FlushDispatcher(win);
            assert(banner!.Visibility == Visibility.Visible && banner.PendingCount == 1,
                "CommandSuggestionsBanner must become Visible when pending suggestions exist");
            FullPageHitTestAndFlowTests.ActivateControl((ButtonBase)banner.FindName("BtnToggleExpand")!, win);
            assert(!banner.IsExpanded, "CommandSuggestionsBanner should collapse on toggle click");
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
        foreach (string themeUri in new[]
        {
            "pack://application:,,,/Portico;component/Themes/LightTheme.xaml",
            "pack://application:,,,/Portico;component/Themes/DarkTheme.xaml"
        })
        {
            var dict = new ResourceDictionary { Source = new Uri(themeUri, UriKind.Absolute) };
            foreach (string protectedKey in ThemeManager.ProtectedWpfUiResourceKeys)
                assert(!dict.Contains(protectedKey), $"Theme dictionary '{themeUri}' must NOT override official WPF-UI key '{protectedKey}'");
        }

        string[] requiredStyles =
        [
            "FluentTitleStyle", "FluentSubtitleStyle", "FluentBodyStrongStyle", "FluentBodyStyle",
            "FluentCaptionStyle", "FluentCaptionMutedStyle",
            "FluentTabularTitleStyle", "FluentTabularBodyStrongStyle", "FluentTabularBodyStyle",
            "FluentTabularCaptionStyle", "FluentTabularCaptionMutedStyle",
            "FluentMonoBodyStrongStyle", "FluentMonoBodyStyle", "FluentMonoCaptionStyle", "FluentMonoCaptionMutedStyle",
            "FluentPivotBarBorder", "FluentPivotTab", "FluentSegmentedBorder", "FluentSegmentedButton",
            "FluentLayerContainer", "FluentSurfaceCard", "FluentSubtleTag", "ModernProgressBar"
        ];
        foreach (string styleKey in requiredStyles)
            assert(app.TryFindResource(styleKey) is Style, $"Missing required Fluent 2 Style '{styleKey}'");

        var pb = new ProgressBar { Style = (Style)app.FindResource("ModernProgressBar") };
        assert(Math.Abs(pb.Height - 4.0) < 0.01, $"ModernProgressBar must be 4px tall, got {pb.Height}");

        string[] requiredBrushes =
        [
            "ControlElevationBorderBrush", "LayerFillColorDefaultBrush", "CardBackgroundFillColorDefaultBrush",
            "TextFillColorPrimaryBrush", "TextFillColorSecondaryBrush", "TextFillColorTertiaryBrush",
            "SubtleFillColorSecondaryBrush", "AccentFillColorDefaultBrush",
            "StatusOnlineBrush", "StatusWarnBrush", "StatusDangerBrush", "StatusMutedBrush",
            "GpuAccentBrush", "HandoverBrush", "HandoverSoftBrush", "TerminalBgBrush", "TerminalFgBrush", "MetricTrackBrush"
        ];

        ThemeManager.Apply(AppThemeMode.Light, app);
        var lightOnline = (app.TryFindResource("StatusOnlineBrush") as SolidColorBrush)?.Color;
        var lightGpu = (app.TryFindResource("GpuAccentBrush") as SolidColorBrush)?.Color;
        foreach (string key in requiredBrushes)
            assert(app.TryFindResource(key) is Brush, $"Light theme missing brush '{key}'");

        ThemeManager.Apply(AppThemeMode.Dark, app);
        var darkOnline = (app.TryFindResource("StatusOnlineBrush") as SolidColorBrush)?.Color;
        var darkGpu = (app.TryFindResource("GpuAccentBrush") as SolidColorBrush)?.Color;
        foreach (string key in requiredBrushes)
            assert(app.TryFindResource(key) is Brush, $"Dark theme missing brush '{key}'");

        assert(lightOnline != darkOnline && lightGpu != darkGpu, "Semantic brushes must adapt between Light and Dark themes");
        ThemeManager.Apply(AppThemeMode.Light, app);

        Fluent2CleanupAndTierBadgeTests.RunOnSta(app, assert);
        ControlsDynamicBrushAndPhase2PurityTests.RunOnSta(app, assert);
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
