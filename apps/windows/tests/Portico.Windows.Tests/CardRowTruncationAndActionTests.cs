using System.IO.Packaging;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Tests;

/// <summary>
/// Standalone STA regression suite for M2-GAP-1-2:
/// 1) Verifies all 7 M2 card row title layouts use a constrained Grid (not a horizontal StackPanel)
///    so >= 80-char titles trigger CharacterEllipsis truncation inside a 340px container without
///    squeezing trailing tags or right-side actions out of bounds.
/// 2) Verifies read-only service managers (!SupportsLifecycleActions with logCmd) render exactly
///    1 log entry button (no duplicate hover console icon), while lifecycle-capable services retain
///    their persistent '重启/启动' button plus the hover log icon.
/// </summary>
internal static class CardRowTruncationAndActionTests
{
    private const double NarrowWidth = 340.0;

    private static readonly string LongRuleName =
        "production-distributed-inference-gateway-tunnel-rule-with-extremely-long-descriptive-name-0123456789";
    private static readonly string LongContainerName =
        "vllm-deepseek-r1-distributed-tensor-parallel-inference-worker-container-replica-0123456789";
    private static readonly string LongServiceName =
        "portico-distributed-telemetry-and-metrics-aggregation-background-daemon-worker.service";
    private static readonly string LongReadOnlyServiceName =
        "homebrew-long-running-vector-database-embedding-indexer-background-service-instance-0123456789";
    private static readonly string LongWorkspaceName =
        "enterprise-monorepo-distributed-inference-orchestrator-workspace-environment-0123456789";
    private static readonly string LongEndpointLabel =
        "corporate-multi-region-tailscale-overlay-bastion-primary-ingress-endpoint-route-0123456789";
    private static readonly string LongPolicyPattern =
        "kubectl --namespace=production-inference-cluster rollout restart deployment/vllm-api-gateway --timeout=300s";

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
        if (!thread.Join(TimeSpan.FromSeconds(20)))
            throw new TimeoutException("CardRowTruncationAndActionTests STA thread timed out.");

        if (failure is not null)
            throw new Exception($"CardRow truncation/action test failed: {failure.Message}", failure);
    }

    private static void RunOnSta(Action<bool, string> assert)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        // Trigger Application static constructor (registers pack:// & PackWebRequestFactory) without
        // instantiating Application.Current, so UiAutomationTests can boot Application on its own STA thread.
        _ = Application.Current;
        _ = PackUriHelper.UriSchemePack;

        var root = CreateNarrowHostPanel();
        var hostWindow = new Window
        {
            Width = NarrowWidth + 100,
            Height = 1000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Content = new Grid { Children = { root } }
        };

        hostWindow.Show();
        try
        {
            VerifyPersistentTunnelRuleCard(root, assert);
            VerifyRemotePortContainerCard(root, assert);
            VerifyServiceCardsTruncationAndActions(root, assert);
            VerifyWorkspaceEndpointAndContainerCards(root, assert);
            VerifySecurityPolicyRuleCard(root, assert);
        }
        finally
        {
            hostWindow.Close();
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        }
    }

    private static StackPanel CreateNarrowHostPanel()
    {
        var panel = new StackPanel
        {
            Width = NarrowWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        panel.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary
        {
            Theme = Wpf.Ui.Appearance.ApplicationTheme.Light
        });
        panel.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
        panel.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Portico;component/Themes/LightTheme.xaml", UriKind.Absolute)
        });

        var uiFont = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
        var monoFont = new FontFamily("Cascadia Mono, Consolas, Courier New");
        panel.Resources["UiFont"] = uiFont;
        panel.Resources["MonoFont"] = monoFont;
        panel.Resources["FluentBodyStrongStyle"] = BuildTextStyle(uiFont, 14.0, FontWeights.SemiBold, tabular: false);
        panel.Resources["FluentTabularBodyStrongStyle"] = BuildTextStyle(uiFont, 14.0, FontWeights.SemiBold, tabular: true);
        panel.Resources["FluentMonoBodyStrongStyle"] = BuildTextStyle(monoFont, 14.0, FontWeights.SemiBold, tabular: true);
        panel.Resources["FluentBodyStyle"] = BuildTextStyle(uiFont, 14.0, FontWeights.Normal, tabular: false);
        panel.Resources["FluentTabularBodyStyle"] = BuildTextStyle(uiFont, 14.0, FontWeights.Normal, tabular: true);
        panel.Resources["FluentMonoBodyStyle"] = BuildTextStyle(monoFont, 14.0, FontWeights.Normal, tabular: true);
        panel.Resources["FluentCaptionStyle"] = BuildTextStyle(uiFont, 12.0, FontWeights.Normal, tabular: false);
        panel.Resources["FluentCaptionMutedStyle"] = BuildTextStyle(uiFont, 12.0, FontWeights.Normal, tabular: false);
        panel.Resources["FluentTabularCaptionStyle"] = BuildTextStyle(uiFont, 12.0, FontWeights.Normal, tabular: true);
        panel.Resources["FluentTabularCaptionMutedStyle"] = BuildTextStyle(uiFont, 12.0, FontWeights.Normal, tabular: true);
        panel.Resources["FluentMonoCaptionStyle"] = BuildTextStyle(monoFont, 12.0, FontWeights.Normal, tabular: true);
        panel.Resources["FluentMonoCaptionMutedStyle"] = BuildTextStyle(monoFont, 12.0, FontWeights.Normal, tabular: true);
        return panel;
    }

    private static Style BuildTextStyle(FontFamily font, double size, FontWeight weight, bool tabular)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.FontFamilyProperty, font));
        style.Setters.Add(new Setter(TextBlock.FontSizeProperty, size));
        style.Setters.Add(new Setter(TextBlock.FontWeightProperty, weight));
        if (tabular)
            style.Setters.Add(new Setter(Typography.NumeralAlignmentProperty, FontNumeralAlignment.Tabular));
        return style;
    }

    private static void VerifyPersistentTunnelRuleCard(StackPanel root, Action<bool, string> assert)
    {
        root.Children.Clear();
        var rule = new PortForwardRuleStatusModel
        {
            Rule = new PortForwardRuleModel
            {
                Id = "rule-long", HostId = "h-1", HostName = "gpu-5090", Kind = "local", Label = LongRuleName,
                BindAddress = "127.0.0.1", LocalPort = 8000, RemoteHost = "127.0.0.1", RemotePort = 8000, AutoStart = true
            },
            Active = true, ActiveConnections = 2, AccessUrl = "http://127.0.0.1:8000"
        };

        TunnelsRowBuilder.PopulatePersistentRules(
            root,
            [rule],
            new TunnelRuleCallbacks((_, _) => { }, (_, _) => { }, _ => { }, _ => { }));

        LayoutNarrow(root);

        var card = CollectDescendants<CardControl>(root).Single();
        var title = FindTextBlock(card, t => t == LongRuleName);
        AssertTitleTruncatesInGrid(card, title, "Tunnel persistent rule", assert);

        var kindTag = FindTextBlock(card, t => t == "-L");
        var autoTag = FindTextBlock(card, t => t == "自动恢复");
        var toggle = FindByAutomationId<ToggleSwitch>(card, "TunnelRuleToggle_rule-long");
        AssertVisibleInsideCard(card, kindTag, "Tunnel rule kind tag (-L)", assert);
        AssertVisibleInsideCard(card, autoTag, "Tunnel rule auto-start caption", assert);
        AssertVisibleInsideCard(card, toggle, "Tunnel rule ToggleSwitch", assert);
    }

    private static void VerifyRemotePortContainerCard(StackPanel root, Action<bool, string> assert)
    {
        root.Children.Clear();
        using var busyListener = new TcpListener(IPAddress.Loopback, 0);
        busyListener.Start();
        int busyPort = ((IPEndPoint)busyListener.LocalEndpoint).Port;

        var port = new ListeningPort { Proto = "tcp", BindAddress = "0.0.0.0", Port = busyPort, Container = LongContainerName, Pid = 4120 };

        TunnelsRowBuilder.PopulateRemotePorts(
            root,
            [port],
            hasHost: true,
            showSystemPorts: true,
            new RemotePortCallbacks(_ => { }, (_, _, _) => { }, (_, _, _) => { }));

        LayoutNarrow(root);

        var card = CollectDescendants<CardControl>(root).Single();
        var title = FindTextBlock(card, t => t.Contains(LongContainerName, StringComparison.Ordinal));
        AssertTitleTruncatesInGrid(card, title, "Remote port container", assert);

        var busyTag = FindTextBlock(card, t => t == "本机占用");
        var mapBtn = FindByAutomationId<UiButton>(card, $"BtnMapPort_{busyPort}");
        AssertVisibleInsideCard(card, busyTag, "Remote port busy tag (本机占用)", assert);
        AssertVisibleInsideCard(card, mapBtn, "Remote port quick-map button", assert);
    }

    private static void VerifyServiceCardsTruncationAndActions(StackPanel root, Action<bool, string> assert)
    {
        root.Children.Clear();
        var openedLogCmds = new List<string>();

        var callbacks = new HostServiceRowCallbacks(
            GetServiceKey: s => $"{s.Manager}|{s.Scope}|{s.Name}",
            FormatManagerLabel: (mgr, _) => mgr == "brew" ? "Homebrew" : mgr,
            GetSuggestedLogCommand: s => s.Manager switch
            {
                "systemd" => $"journalctl -u '{s.Name}' -n 100 -f",
                "brew" => $"brew services info '{s.Name}'",
                _ => null
            },
            GetSuggestedErrorLogCommand: _ => null,
            BuildFallbackSudoCommand: (s, act) => $"sudo systemctl {act} '{s.Name}'",
            SupportsReload: mgr => mgr == "systemd",
            OnToggleExpand: _ => { },
            OnRefreshInspect: _ => { },
            OnLifecycleAction: (_, _, _) => { },
            OnOpenTerminalCommand: cmd => openedLogCmds.Add(cmd),
            OnDismissPrivilegePrompt: _ => { },
            OnToggleUnitFileExpanded: _ => { },
            OnStatusMessage: _ => { });

        var drawerState = new HostServiceDrawerState(
            IsExpanded: false, InspectInfo: null, IsInspecting: false, InspectError: null,
            IsBusy: false, PrivilegePrompt: null, ActionError: null, IsUnitFileExpanded: false);

        var runningManaged = new HostServiceEntry
        {
            Name = LongServiceName, Manager = "systemd", Scope = "system", State = "running",
            AutoStart = true, Pid = 99, Description = "Distributed metrics background daemon"
        };
        var stoppedManaged = new HostServiceEntry
        {
            Name = "stopped-" + LongServiceName, Manager = "systemd", Scope = "system", State = "stopped", AutoStart = false
        };
        var readOnlyService = new HostServiceEntry
        {
            Name = LongReadOnlyServiceName, Manager = "brew", Scope = "user", State = "running",
            AutoStart = true, Description = "Read-only Homebrew managed formula"
        };

        assert(runningManaged.SupportsLifecycleActions, "systemd service must support lifecycle actions");
        assert(!readOnlyService.SupportsLifecycleActions, "brew service must be read-only (!SupportsLifecycleActions)");

        root.Children.Add(HostServicesRowBuilder.BuildServiceRowContainer(runningManaged, drawerState, callbacks));
        root.Children.Add(HostServicesRowBuilder.BuildServiceRowContainer(stoppedManaged, drawerState, callbacks));
        root.Children.Add(HostServicesRowBuilder.BuildServiceRowContainer(readOnlyService, drawerState, callbacks));

        LayoutNarrow(root);

        var cards = CollectDescendants<CardControl>(root);
        assert(cards.Count == 3, $"Expected 3 service CardControls, got {cards.Count}");

        // 1. Running lifecycle-capable service: truncated in Grid + persistent '重启' + hover log console icon
        var runningCard = cards[0];
        var runningTitle = FindTextBlock(runningCard, t => t == LongServiceName);
        AssertTitleTruncatesInGrid(runningCard, runningTitle, "Managed running service", assert);
        AssertVisibleInsideCard(runningCard, FindTextBlock(runningCard, t => t == "systemd"), "Service manager tag", assert);
        AssertVisibleInsideCard(runningCard, FindTextBlock(runningCard, t => t == "PID 99"), "Service PID caption", assert);
        AssertVisibleInsideCard(runningCard, FindTextBlock(runningCard, t => t == "运行中"), "Service running state badge", assert);

        var runningBtns = CollectDescendants<UiButton>(runningCard);
        var runningPersistent = runningBtns.Where(b => !IsInsideHoverOverlay(b)).ToList();
        var runningHover = runningBtns.Where(IsInsideHoverOverlay).ToList();
        assert(runningPersistent.Count == 1 && runningPersistent[0].Content?.ToString() == "重启",
            $"Running managed service must have 1 persistent '重启' button (got {runningPersistent.Count})");
        AssertVisibleInsideCard(runningCard, runningPersistent[0], "Running managed service primary button", assert);
        assert(runningHover.Count == 1,
            $"Running managed service with logCmd must retain 1 hover log icon button (got {runningHover.Count})");

        openedLogCmds.Clear();
        runningHover[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, runningHover[0]));
        assert(openedLogCmds.Count == 1 && openedLogCmds[0].Contains(LongServiceName, StringComparison.Ordinal),
            "Managed service hover log icon must invoke logCmd");

        // 2. Stopped lifecycle-capable service: persistent '启动' + hover log console icon
        var stoppedCard = cards[1];
        var stoppedBtns = CollectDescendants<UiButton>(stoppedCard);
        var stoppedPersistent = stoppedBtns.Where(b => !IsInsideHoverOverlay(b)).ToList();
        var stoppedHover = stoppedBtns.Where(IsInsideHoverOverlay).ToList();
        assert(stoppedPersistent.Count == 1 && stoppedPersistent[0].Content?.ToString() == "启动",
            $"Stopped managed service must have 1 persistent '启动' button (got {stoppedPersistent.Count})");
        AssertVisibleInsideCard(stoppedCard, stoppedPersistent[0], "Stopped managed service primary button", assert);
        assert(stoppedHover.Count == 1,
            $"Stopped managed service with logCmd must retain 1 hover log icon button (got {stoppedHover.Count})");

        // 3. Read-only service manager: truncated in Grid + EXACTLY 1 log button total (no duplicate hover icon!)
        var readOnlyCard = cards[2];
        var readOnlyTitle = FindTextBlock(readOnlyCard, t => t == LongReadOnlyServiceName);
        AssertTitleTruncatesInGrid(readOnlyCard, readOnlyTitle, "Read-only service", assert);
        AssertVisibleInsideCard(readOnlyCard, FindTextBlock(readOnlyCard, t => t == "Homebrew"), "Read-only manager tag", assert);

        var roBtns = CollectDescendants<UiButton>(readOnlyCard);
        var roPersistent = roBtns.Where(b => !IsInsideHoverOverlay(b)).ToList();
        var roHover = roBtns.Where(IsInsideHoverOverlay).ToList();
        assert(roBtns.Count == 1 && roPersistent.Count == 1 && roHover.Count == 0,
            $"Read-only service with logCmd must have exactly 1 log button and 0 hover log buttons (total={roBtns.Count}, persistent={roPersistent.Count}, hover={roHover.Count})");
        assert(roPersistent[0].Content?.ToString() == "日志",
            $"Read-only service sole button must be '日志', got '{roPersistent[0].Content}'");
        AssertVisibleInsideCard(readOnlyCard, roPersistent[0], "Read-only service sole log button", assert);

        openedLogCmds.Clear();
        roPersistent[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, roPersistent[0]));
        assert(openedLogCmds.Count == 1 && openedLogCmds[0].Contains(LongReadOnlyServiceName, StringComparison.Ordinal),
            "Read-only service sole '日志' button must invoke logCmd");
    }

    private static void VerifyWorkspaceEndpointAndContainerCards(StackPanel root, Action<bool, string> assert)
    {
        var host = new HostItem
        {
            Id = "h-narrow", Name = "gpu-5090", Username = "jimmy",
            Endpoints = [new HostEndpoint { Label = LongEndpointLabel, Address = "100.88.12.4", Port = 22, Priority = 0, Locked = true }],
            Profile = new HostProfile
            {
                Workspaces = [new HostWorkspace { Name = LongWorkspaceName, Root = "/srv/enterprise/workspaces/distributed-inference-orchestrator" }]
            }
        };
        var snap = new HostSnapshot
        {
            HostId = host.Id, HostName = host.Name, Reachable = true,
            ActiveEndpoint = new EndpointHit { Label = LongEndpointLabel, Address = "100.88.12.4", Port = 22, RttMs = 14 },
            Containers =
            [
                new ContainerSummary
                {
                    Id = "c-long", Name = LongContainerName, Image = "vllm/vllm-openai:latest",
                    State = "running", Status = "Up 3 days", CpuPercent = 12.4
                }
            ]
        };

        // Workspace card
        root.Children.Clear();
        var profilePanel = new StackPanel();
        var workspacesPanel = new StackPanel();
        root.Children.Add(workspacesPanel);
        HostDetailSectionsBuilder.RenderProfileAndWorkspaces(
            profilePanel, workspacesPanel, host, (_, _) => { }, (_, _) => { });
        LayoutNarrow(root);

        var wsCard = CollectDescendants<CardControl>(workspacesPanel).Single();
        var wsTitle = FindTextBlock(wsCard, t => t == LongWorkspaceName);
        AssertTitleTruncatesInGrid(wsCard, wsTitle, "Workspace row", assert);
        var wsBtn = FindByAutomationId<UiButton>(wsCard, $"BtnLaunchWorkspace_{LongWorkspaceName}");
        AssertVisibleInsideCard(wsCard, wsBtn, "Workspace terminal button", assert);

        // Multi-endpoint card
        root.Children.Clear();
        var fpText = new TextBlock();
        var endpointsPanel = new StackPanel();
        root.Children.Add(endpointsPanel);
        HostDetailSectionsBuilder.RenderEndpoints(
            fpText, endpointsPanel, host, snap, [host], (_, _) => { }, _ => { });
        LayoutNarrow(root);

        var epCard = CollectDescendants<CardControl>(endpointsPanel).Single();
        var epTitle = FindTextBlock(epCard, t => t == LongEndpointLabel);
        AssertTitleTruncatesInGrid(epCard, epTitle, "Multi-endpoint row", assert);
        AssertVisibleInsideCard(epCard, FindTextBlock(epCard, t => t == "已命中 · 14ms"), "Endpoint active RTT pill", assert);
        AssertVisibleInsideCard(epCard, FindTextBlock(epCard, t => t == "已锁定"), "Endpoint locked tag", assert);
        var sshBtn = CollectDescendants<UiButton>(epCard).Single(b => !IsInsideHoverOverlay(b));
        AssertVisibleInsideCard(epCard, sshBtn, "Endpoint SSH button", assert);

        // Right-pane Docker container card
        root.Children.Clear();
        var tabHdr = new TextBlock();
        var summaryHdr = new TextBlock();
        var containersPanel = new StackPanel();
        root.Children.Add(containersPanel);
        HostDetailSectionsBuilder.RenderRightContainers(
            tabHdr, summaryHdr, containersPanel, host, snap, (_, _) => { });
        LayoutNarrow(root);

        var cCard = CollectDescendants<CardControl>(containersPanel).Single();
        var cTitle = FindTextBlock(cCard, t => t == LongContainerName);
        AssertTitleTruncatesInGrid(cCard, cTitle, "Right-pane container row", assert);
        var shellBtn = CollectDescendants<UiButton>(cCard).Single(b => !IsInsideHoverOverlay(b));
        AssertVisibleInsideCard(cCard, shellBtn, "Container Shell button", assert);
    }

    private static void VerifySecurityPolicyRuleCard(StackPanel root, Action<bool, string> assert)
    {
        root.Children.Clear();
        var rule = new PolicyRuleItem
        {
            Id = "pol-long-1", Pattern = LongPolicyPattern, Effect = PolicyEffectHelper.Allow,
            Scope = PolicyScopeModel.ForHost("gpu-5090"), Reason = "日常巡检"
        };

        var card = HostSecurityPolicyRowBuilder.BuildRuleRowCard(rule, () => { });
        root.Children.Add(card);
        LayoutNarrow(root);

        var patTitle = FindTextBlock(card, t => t == LongPolicyPattern);
        AssertTitleTruncatesInGrid(card, patTitle, "Security policy rule row", assert);

        AssertVisibleInsideCard(card, FindTextBlock(card, t => t == "自动放行"), "Security policy effect badge", assert);
        AssertVisibleInsideCard(card, FindTextBlock(card, t => t == " · 日常巡检"), "Security policy reason caption", assert);
        var delBtn = CollectDescendants<UiButton>(card).Single();
        AssertVisibleInsideCard(card, delBtn, "Security policy delete button", assert);
    }

    private static void LayoutNarrow(Panel root)
    {
        root.Width = NarrowWidth;
        if (Window.GetWindow(root) is Window win)
        {
            win.UpdateLayout();
            win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            win.UpdateLayout();
            return;
        }

        root.Measure(new Size(NarrowWidth, double.PositiveInfinity));
        root.Arrange(new Rect(0, 0, NarrowWidth, Math.Max(1.0, root.DesiredSize.Height)));
        root.UpdateLayout();
        root.Measure(new Size(NarrowWidth, double.PositiveInfinity));
        root.Arrange(new Rect(0, 0, NarrowWidth, Math.Max(1.0, root.DesiredSize.Height)));
    }

    private static void AssertTitleTruncatesInGrid(
        CardControl card,
        TextBlock? title,
        string label,
        Action<bool, string> assert)
    {
        assert(title is not null, $"{label}: title TextBlock not found");
        assert(title!.Text.Length >= 80, $"{label}: fixture title must be >= 80 chars (got {title.Text.Length})");
        assert(title.TextTrimming == TextTrimming.CharacterEllipsis,
            $"{label}: title must enable TextTrimming.CharacterEllipsis");

        var parent = GetParent(title);
        assert(parent is Grid,
            $"{label}: title parent must be a constrained Grid (got {parent?.GetType().Name ?? "null"})");

        for (var cur = parent; cur is not null && !ReferenceEquals(cur, card); cur = GetParent(cur))
        {
            assert(cur is not StackPanel { Orientation: Orientation.Horizontal },
                $"{label}: title must not be hosted inside a horizontal StackPanel");
        }

        double unconstrainedWidth = MeasureUnconstrainedTextWidth(title);
        assert(unconstrainedWidth > NarrowWidth,
            $"{label}: 80+ char title should measure wider than {NarrowWidth}px unconstrained (got {unconstrainedWidth:F1}px)");
        assert(title.ActualWidth > 0.0 && title.ActualWidth < unconstrainedWidth && title.ActualWidth < NarrowWidth,
            $"{label}: title must be constrained below unconstrained width at {NarrowWidth}px (actual={title.ActualWidth:F1}px, full={unconstrainedWidth:F1}px)");
    }

    private static void AssertVisibleInsideCard(
        CardControl card,
        FrameworkElement? element,
        string label,
        Action<bool, string> assert)
    {
        assert(element is not null, $"{label}: element not found");
        assert(element!.ActualWidth > 0.0 && element.ActualHeight > 0.0,
            $"{label}: must remain visible with ActualWidth/ActualHeight > 0 at {NarrowWidth}px (got {element.ActualWidth:F1}x{element.ActualHeight:F1})");
        assert(card.IsAncestorOf(element),
            $"{label}: element must be mounted inside CardControl visual tree");

        var rightEdge = element.TransformToAncestor(card).Transform(new Point(element.ActualWidth, 0));
        assert(rightEdge.X <= NarrowWidth + 0.5,
            $"{label}: right edge ({rightEdge.X:F1}px) must not be pushed outside {NarrowWidth}px card");
    }

    private static double MeasureUnconstrainedTextWidth(TextBlock source)
    {
        var probe = new TextBlock
        {
            Text = source.Text,
            FontFamily = source.FontFamily,
            FontSize = source.FontSize,
            FontWeight = source.FontWeight,
            FontStyle = source.FontStyle
        };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static bool IsInsideHoverOverlay(DependencyObject node)
    {
        for (var cur = GetParent(node); cur is not null; cur = GetParent(cur))
        {
            if (cur is Border b && Panel.GetZIndex(b) >= 2 && Math.Abs(b.Opacity) < 0.01)
                return true;
        }
        return false;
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

    private static TextBlock? FindTextBlock(DependencyObject root, Func<string, bool> predicate)
        => CollectDescendants<TextBlock>(root).FirstOrDefault(tb => predicate(tb.Text));

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject
        => CollectDescendants<T>(root).FirstOrDefault(el => AutomationProperties.GetAutomationId(el) == automationId);

    private static List<T> CollectDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var visited = new HashSet<DependencyObject>();
        var queue = new Queue<DependencyObject>();
        if (visited.Add(root))
            queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match)
                result.Add(match);

            if (cur is Visual or Visual3D)
            {
                int childCount = VisualTreeHelper.GetChildrenCount(cur);
                for (int i = 0; i < childCount; i++)
                {
                    var visualChild = VisualTreeHelper.GetChild(cur, i);
                    if (visualChild is not null && visited.Add(visualChild))
                        queue.Enqueue(visualChild);
                }
            }

            if (cur is CardControl cc && cc.Header is DependencyObject cardHeader && visited.Add(cardHeader))
                queue.Enqueue(cardHeader);
            if (cur is CardExpander ce && ce.Header is DependencyObject expHeader && visited.Add(expHeader))
                queue.Enqueue(expHeader);

            if (cur is FrameworkElement fe)
            {
                foreach (object child in LogicalTreeHelper.GetChildren(fe))
                {
                    if (child is DependencyObject dep && visited.Add(dep))
                        queue.Enqueue(dep);
                }
            }
        }
        return result;
    }
}
