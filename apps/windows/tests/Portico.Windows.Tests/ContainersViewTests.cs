using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using System.Windows.Threading;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Tests;

internal static class ContainersViewTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    private const string SampleInspectJson = """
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
      "port_bindings": [
        { "host_ip": "127.0.0.1", "host_port": 8000, "container_port": "8000/tcp" }
      ],
      "mounts": [
        { "mount_type": "bind", "source": "/data/models", "destination": "/models", "read_write": false },
        { "mount_type": "volume", "source": "vllm-cache", "destination": "/root/.cache", "read_write": true }
      ],
      "network_endpoints": [
        { "network": "llm-serving_default", "ip_address": "172.22.0.4", "gateway": "172.22.0.1" }
      ]
    }
    """;

    public static void RunOnSta(Action<bool, string> assert)
    {
        var view = new ContainersView { Width = 1120, Height = 720 };

        var hostGpu = new HostItem
        {
            Id = "h-5090",
            Name = "5090-gpu-lab",
            Username = "jimmy",
            Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.88", Port = 22 }]
        };
        var hostJp = new HostItem
        {
            Id = "h-jp",
            Name = "gomami-jp",
            Username = "root",
            Endpoints = [new HostEndpoint { Label = "Public", Address = "45.77.21.88", Port = 22 }]
        };

        string longName = "very-long-production-container-name-for-narrow-truncation-verification-1234567890-abcdef";
        var snaps = new Dictionary<string, HostSnapshot>
        {
            ["h-5090"] = new()
            {
                HostId = "h-5090",
                HostName = "5090-gpu-lab",
                Reachable = true,
                ActiveEndpoint = new EndpointHit { Label = "LAN", Address = "192.168.8.88", Port = 22, RttMs = 3 },
                System = new SystemInfo { OsName = "Ubuntu 26.04.1 LTS" },
                Containers =
                [
                    new ContainerSummary { Id = "c1a2b3", Name = "vllm-inference", Image = "vllm/vllm-openai:latest", State = "running", Status = "Up 6 days", CpuPercent = 12.4, MemoryUsage = "4.2 GiB", Ports = "8000/tcp" },
                    new ContainerSummary { Id = "c3f4a5", Name = "nightly-eval", Image = "pytorch/pytorch:2.6", State = "exited", Status = "Exited (0) 4h ago" },
                    new ContainerSummary { Id = "c9err1", Name = "oom-worker", Image = "worker:1.0", State = "exited", Status = "Exited (137) 10m ago" }
                ]
            },
            ["h-jp"] = new()
            {
                HostId = "h-jp",
                HostName = "gomami-jp",
                Reachable = true,
                ActiveEndpoint = new EndpointHit { Label = "Public", Address = "45.77.21.88", Port = 22, RttMs = 42 },
                System = new SystemInfo { OsName = "Debian 12 Bookworm" },
                Containers =
                [
                    new ContainerSummary { Id = "c5", Name = longName, Image = "ghcr.io/portico/trace:1.4", State = "running", Status = "Up 18 days", CpuPercent = 1.2, MemoryUsage = "128 MiB" }
                ]
            }
        };

        view.LoadQaInspect("容器详情 · vllm-inference", SampleInspectJson);
        view.UpdateData([hostGpu, hostJp], snaps);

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
            // 1. Independent Fluent Surface Cards for each container + per-host grouping
            var vllmCard = FindByAutomationId<Card>(view, "DockerContainerCard_vllm-inference");
            var exitedCard = FindByAutomationId<Card>(view, "DockerContainerCard_nightly-eval");
            var oomCard = FindByAutomationId<Card>(view, "DockerContainerCard_oom-worker");
            var longCard = FindByAutomationId<Card>(view, $"DockerContainerCard_{longName}");
            assert(vllmCard is not null && exitedCard is not null && oomCard is not null && longCard is not null,
                "All 4 containers across 2 host groups must render as independent ui:Card rows");

            // 2. Single 6px status dot + neutral quiet GPU/status tags on running card + max 1 frameless ghost primary button
            var vllmDots = CollectDescendants<Ellipse>(vllmCard!).ToList();
            assert(vllmDots.Count == 1 && Math.Abs(vllmDots[0].Width - 6.0) < 0.1,
                $"Running container card must have exactly 1 6px status dot, got {vllmDots.Count}");

            var vllmTexts = CollectDescendants<TextBlock>(vllmCard!).Select(t => t.Text).ToList();
            assert(vllmTexts.Any(t => t.Contains("GPU 11240 MiB", StringComparison.Ordinal)),
                "Running GPU container should surface neutral GPU memory tag when inspect GPU memory is cached");
            assert(vllmTexts.Any(t => t == "运行中"), "Running container should show quiet status tag");

            var primaryBtn = FindByAutomationId<UiButton>(vllmCard!, "BtnContainerPrimary_vllm-inference");
            assert(primaryBtn is not null
                   && primaryBtn.Content?.ToString() == "Shell"
                   && primaryBtn.Appearance == ControlAppearance.Transparent
                   && primaryBtn.BorderThickness == new Thickness(0),
                "Running container card right action must be a single frameless Transparent 'Shell' ghost button");

            var hoverOverlay = FindByAutomationId<Border>(vllmCard!, "ContainerHoverOverlay_vllm-inference");
            assert(hoverOverlay is not null && hoverOverlay.Opacity == 0.0 && !hoverOverlay.IsHitTestVisible,
                "Secondary hover action overlay must remain hidden at rest (Opacity=0, IsHitTestVisible=false)");

            var hoverBtns = CollectDescendants<UiButton>(hoverOverlay!).ToList();
            assert(hoverBtns.Count == 3
                   && hoverBtns.All(b => b.Appearance == ControlAppearance.Transparent && b.BorderThickness == new Thickness(0)),
                $"Running container hover overlay must contain 3 frameless Subtle buttons (日志/重启/停止), got {hoverBtns.Count}");

            assert(vllmCard!.ContextMenu is not null && vllmCard.ContextMenu.Items.Count >= 9,
                "Container card must retain full ContextMenu actions");

            // Stopped container: single frameless ghost primary button (启动) + hover 日志 button
            var stoppedPrimary = FindByAutomationId<UiButton>(exitedCard!, "BtnContainerPrimary_nightly-eval");
            assert(stoppedPrimary is not null
                   && stoppedPrimary.Content?.ToString() == "启动"
                   && stoppedPrimary.Appearance == ControlAppearance.Transparent,
                "Stopped container card right action must be a single frameless Transparent '启动' ghost button");

            // Abnormal exit (Exited 137) gets distinct danger state tag
            var oomTexts = CollectDescendants<TextBlock>(oomCard!).Select(t => t.Text).ToList();
            assert(oomTexts.Any(t => t == "异常退出"), "Non-zero exited container should show '异常退出' tag");

            // 3. Host group collapse toggle hides & restores cards cleanly
            var hostHeader = FindByAutomationId<Border>(view, "DockerHostHeader_h-5090");
            assert(hostHeader is not null, "Host group header must exist for h-5090");
            hostHeader!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                Source = hostHeader
            });
            FlushDispatcher(win);
            assert(FindByAutomationId<Card>(view, "DockerContainerCard_vllm-inference") is null,
                "Clicking host group header must collapse its container cards");

            hostHeader = FindByAutomationId<Border>(view, "DockerHostHeader_h-5090");
            hostHeader!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                Source = hostHeader
            });
            FlushDispatcher(win);
            assert(FindByAutomationId<Card>(view, "DockerContainerCard_vllm-inference") is not null,
                "Clicking host group header again must expand its container cards");

            // 4. Right Structured Container Inspect Drawer verification
            var inspectDrawer = view.FindName("InspectDrawer") as Card;
            assert(inspectDrawer is not null && inspectDrawer.Visibility == Visibility.Visible,
                "InspectDrawer must be Visible after LoadQaInspect");

            var inspectTexts = CollectDescendants<TextBlock>(inspectDrawer!).Select(t => t.Text).ToList();
            string[] expectedSnippets =
            [
                "重启策略: unless-stopped",
                "磁盘: 1.24GB (virtual 14.8GB)",
                "GPU 显存: 11240 MiB",
                "vllm/vllm-openai:latest",
                "c1a2b3d4e5f67890abcd",
                "python3 -m vllm.entrypoints.openai.api_server --model /models/Qwen3-32B",
                "/workspace",
                "2026-12-15T08:12:04Z",
                "llm-serving (/srv/portico-prod)",
                "127.0.0.1:8000 → 8000/tcp",
                "RO",
                "RW",
                "/data/models",
                "172.22.0.4 · 网关 172.22.0.1"
            ];
            foreach (string expected in expectedSnippets)
            {
                assert(inspectTexts.Any(t => t.Contains(expected, StringComparison.Ordinal)),
                    $"Container Inspect Drawer missing expected field '{expected}'");
            }

            assert(FindByAutomationId<UiButton>(inspectDrawer!, "BtnInspectComposeTerminal") is not null,
                "Inspect Drawer must preserve '在编排目录打开终端' button when host + ComposeDir exist");
            assert(FindByAutomationId<UiButton>(inspectDrawer!, "BtnInspectPortForward") is not null,
                "Inspect Drawer must preserve '配置端口转发…' button when host + PortBindings exist");

            // 5. Phase 2 Type Ramp & Strict Font Purity across entire ContainersView
            var startupCmdText = FindByAutomationId<TextBlock>(inspectDrawer!, "InspectStartupCommandText");
            assert(startupCmdText is not null && IsMonoFont(startupCmdText!.FontFamily),
                "Docker startup command code block must bind MonoFont (Cascadia Mono)");

            var longNameText = CollectDescendants<TextBlock>(longCard!).FirstOrDefault(t => t.Text == longName);
            assert(longNameText is not null
                   && longNameText!.TextTrimming == TextTrimming.CharacterEllipsis
                   && longNameText.ActualWidth < longCard!.ActualWidth,
                "Long container name must constrain inside Grid Star column with CharacterEllipsis");

            foreach (var tb in CollectDescendants<TextBlock>(view))
            {
                if (tb.Visibility != Visibility.Visible || string.IsNullOrWhiteSpace(tb.Text) || IsInsideIconElement(tb))
                    continue;

                assert(AllowedTypeRampSizes.Any(s => Math.Abs(tb.FontSize - s) < 0.1),
                    $"ContainersView TextBlock '{tb.Text}' violates locked 5-level Type Ramp with FontSize={tb.FontSize}");

                if (!ReferenceEquals(tb, startupCmdText))
                {
                    assert(!IsMonoFont(tb.FontFamily),
                        $"Phase 2 Font Purity violation: only Docker startup command may use MonoFont, but '{tb.Text}' used '{tb.FontFamily?.Source}'");
                }
            }

            // 6. FilterByHost (exitedOnly) filters cleanly to stopped containers on target host
            view.FilterByHost("5090-gpu-lab", exitedOnly: true);
            FlushDispatcher(win);
            assert(FindByAutomationId<Card>(view, "DockerContainerCard_vllm-inference") is null
                   && FindByAutomationId<Card>(view, "DockerContainerCard_nightly-eval") is not null
                   && FindByAutomationId<Card>(view, "DockerContainerCard_oom-worker") is not null,
                "FilterByHost(..., exitedOnly: true) must show only stopped/exited containers for that host");

            // 7. Close inspect button collapses InspectDrawer
            var closeBtn = view.FindName("BtnCloseInspect") as ButtonBase;
            assert(closeBtn is not null, "BtnCloseInspect must exist");
            closeBtn!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeBtn));
            FlushDispatcher(win);
            assert(inspectDrawer!.Visibility == Visibility.Collapsed,
                "Clicking BtnCloseInspect must collapse InspectDrawer");
        }
        finally
        {
            win.Close();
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

    private static bool IsMonoFont(FontFamily? family)
    {
        string src = family?.Source ?? "";
        return src.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
               || src.Contains("Consolas", StringComparison.OrdinalIgnoreCase);
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject =>
        CollectDescendants<T>(root).FirstOrDefault(el => AutomationProperties.GetAutomationId(el) == automationId);

    private static IEnumerable<T> CollectDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        visited.Add(root);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match && !ReferenceEquals(cur, root))
                yield return match;

            if (cur is Visual or Visual3D)
            {
                int vCount = VisualTreeHelper.GetChildrenCount(cur);
                for (int i = 0; i < vCount; i++)
                {
                    var child = VisualTreeHelper.GetChild(cur, i);
                    if (child is not null && visited.Add(child)) queue.Enqueue(child);
                }
            }

            foreach (var logicalChild in LogicalTreeHelper.GetChildren(cur))
            {
                if (logicalChild is DependencyObject dep && visited.Add(dep))
                    queue.Enqueue(dep);
            }
        }
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
