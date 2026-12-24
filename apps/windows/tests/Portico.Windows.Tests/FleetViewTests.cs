using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using Portico.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Views;
using Wpf.Ui.Controls;

namespace Portico.Windows.Tests;

internal static class FleetViewTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static void RunOnSta(Action<bool, string> assert)
    {
        var fleet = new FleetView { Width = 1120, Height = 720 };
        var (hosts, snaps) = BuildSampleFleet();

        string? selectedHostId = null;
        HostItem? filesHost = null;
        HostItem? terminalHost = null;
        HostItem? authHost = null;
        string? containersHostId = null;

        fleet.HostSelected += id => selectedHostId = id;
        fleet.FilesRequested += h => filesHost = h;
        fleet.TerminalRequested += h => terminalHost = h;
        fleet.AuthRequested += h => authHost = h;
        fleet.HostContainersRequested += id => containersHostId = id;
        fleet.SetHostMenuCallbacks(new HostMenuCallbacks
        {
            OpenTerminal = h => terminalHost = h,
            OpenFiles = h => filesHost = h,
            OpenAuth = h => authHost = h
        });

        // 1. Card Wall mode verification
        fleet.SetLayoutMode("grid");
        fleet.UpdateData(hosts, snaps);

        var cardsGrid = (UniformGrid)fleet.FindName("CardsGrid")!;
        var listCard = (UIElement)fleet.FindName("ListCard")!;
        var filterChips = (WrapPanel)fleet.FindName("FilterChipsPanel")!;
        assert(cardsGrid.Visibility == Visibility.Visible && listCard.Visibility == Visibility.Collapsed,
            "Grid mode must display CardsGrid and collapse ListCard");
        assert(cardsGrid.Children.Count == hosts.Count,
            $"CardsGrid must render all {hosts.Count} hosts, got {cardsGrid.Children.Count}");
        assert(filterChips.Children.Count >= 5,
            $"Filter bar must include All, Groups, Tiers, Alert, and Tags (got {filterChips.Children.Count})");

        // Legacy MetricRingControl permanently removed from assembly
        assert(typeof(FleetView).Assembly.GetType("Portico.Windows.Controls.MetricRingControl") is null,
            "MetricRingControl must remain permanently deleted from Portico.Windows");

        // Strict 5-level Fluent 2 Type Ramp across all rendered TextBlocks in Card mode
        VerifyTypeRamp(fleet, "Card mode", assert);

        // Online GPU host card: strictly 2 single-track 4px ProgressBars (CPU/GPU + Mem/VRAM), Tabular UI Sans values, cumulative traffic, hover overflow & ghost action group
        var gpuCard = FindByAutomationId<Card>(cardsGrid, "FleetCard_h-5090");
        assert(gpuCard is not null, "Online GPU host card must exist");
        assert(gpuCard!.ContextMenu is not null, "Host card must retain right-click ContextMenu");

        var gpuBars = CollectDescendants<ProgressBar>(gpuCard);
        assert(gpuBars.Count == 2,
            $"GPU host card must render strictly 2 single-track ProgressBars (CPU/GPU + Mem/VRAM, no double-stacked tracks), got {gpuBars.Count}");
        assert(gpuBars.All(b => b.Height is >= 3.0 and <= 4.0),
            "All Fleet card ProgressBars must be 3-4px tall");

        var gpuTexts = CollectDescendants<System.Windows.Controls.TextBlock>(gpuCard);
        var cpuValTb = gpuTexts.FirstOrDefault(tb => tb.Text == "28% · 42%");
        assert(cpuValTb is not null, "GPU host card must render combined CPU · GPU value (28% · 42%)");
        assert(Math.Abs(cpuValTb!.FontSize - 14.0) < 0.01 && cpuValTb.FontWeight == FontWeights.SemiBold,
            "Metric value must use BodyStrong (14px SemiBold)");
        assert(cpuValTb.Margin.Left >= 6.0,
            "Metric value must keep >= 6px left margin from label to prevent narrow-column collision");
        assert(!cpuValTb.FontFamily.Source.Contains("Consolas", StringComparison.OrdinalIgnoreCase)
               && !cpuValTb.FontFamily.Source.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
               && Typography.GetNumeralAlignment(cpuValTb) == FontNumeralAlignment.Tabular,
            "UI metric value must bind Segoe UI Variable Text + Tabular numerals (never Consolas/Cascadia Mono)");

        var subTb = FindByAutomationId<System.Windows.Controls.TextBlock>(gpuCard, "FleetCardSub_h-5090");
        assert(subTb is not null && subTb!.Text.Contains("RTX 5090", StringComparison.Ordinal),
            "Card subtitle must render full-width user@ip + hardware string outside the right-button grid");

        var cumulativeTb = gpuTexts.FirstOrDefault(tb => tb.Text.StartsWith("累计 ↓ ", StringComparison.Ordinal));
        assert(cumulativeTb is not null
               && cumulativeTb.Text.Contains("↑ ", StringComparison.Ordinal)
               && Math.Abs(cumulativeTb.FontSize - 12.0) < 0.01,
            "Online host card must render compact cumulative RX/TX traffic with space after arrows (↓ / ↑) at 12px Caption size");

        var hoverTools = FindByAutomationId<Panel>(gpuCard, "FleetCardHoverTools_h-5090");
        assert(hoverTools is not null && Math.Abs(hoverTools!.Opacity) < 0.01 && !hoverTools.IsHitTestVisible,
            "Secondary card overflow tools must start hidden (Opacity=0, IsHitTestVisible=false) until hover");
        assert(LogicalTreeHelper.GetParent(hoverTools!) is Border overlayBorder
               && Math.Abs(overlayBorder.Opacity) < 0.01
               && !overlayBorder.IsHitTestVisible,
            "Card hover tools must sit inside a zero-footprint floating overlay Border");

        var ghostButtons = CollectDescendants<Wpf.Ui.Controls.Button>(gpuCard)
            .Where(b => !IsDescendantOf(b, hoverTools!))
            .ToList();
        assert(ghostButtons.Count == 2 && ghostButtons.All(b => b.Appearance == ControlAppearance.Transparent),
            $"Online card header must expose borderless transparent ghost actions (SFTP + Terminal), got {ghostButtons.Count}");

        var btnTerm = FindByAutomationId<Wpf.Ui.Controls.Button>(gpuCard, "BtnFleetTerm_h-5090")!;
        btnTerm.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnTerm));
        assert(terminalHost?.Id == "h-5090", "Clicking card terminal button must raise TerminalRequested");

        var btnFiles = FindByAutomationId<Wpf.Ui.Controls.Button>(gpuCard, "BtnFleetFiles_h-5090")!;
        btnFiles.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnFiles));
        assert(filesHost?.Id == "h-5090", "Invoking card files action must raise FilesRequested");

        // Alert cards (Fingerprint conflict & 2FA Pending Auth): embedded native ui:InfoBar + 1-click repair
        var fpCard = FindByAutomationId<Card>(cardsGrid, "FleetCard_h-fp");
        var authCard = FindByAutomationId<Card>(cardsGrid, "FleetCard_h-auth");
        assert(fpCard is not null && authCard is not null, "Fingerprint and Auth alert cards must exist");

        var fpInfoBar = FindByAutomationId<InfoBar>(fpCard!, "FleetInfoBar_h-fp");
        var authInfoBar = FindByAutomationId<InfoBar>(authCard!, "FleetInfoBar_h-auth");
        assert(fpInfoBar is { IsOpen: true, IsClosable: false },
            "Fingerprint conflict card must embed an open non-closable ui:InfoBar");
        assert(authInfoBar is { IsOpen: true, IsClosable: false },
            "2FA / pending auth card must embed an open non-closable ui:InfoBar");

        var btnFpRepair = FindByAutomationId<Wpf.Ui.Controls.Button>(fpCard!, "BtnFleetRepair_h-fp")!;
        btnFpRepair.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnFpRepair));
        assert(selectedHostId == "h-fp", "Fingerprint repair button must open host detail for verification");

        var btnAuthRepair = FindByAutomationId<Wpf.Ui.Controls.Button>(authCard!, "BtnFleetRepair_h-auth")!;
        btnAuthRepair.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnAuthRepair));
        assert(authHost?.Id == "h-auth", "Auth repair button must raise AuthRequested");

        // 2. List View mode verification
        fleet.SetLayoutMode("list");
        var listPanel = (StackPanel)fleet.FindName("ListPanel")!;
        assert(cardsGrid.Visibility == Visibility.Collapsed && listCard.Visibility == Visibility.Visible,
            "List mode must display ListCard and collapse CardsGrid");
        assert(listPanel.Children.Count == hosts.Count,
            $"ListPanel must render {hosts.Count} independent Card rows, got {listPanel.Children.Count}");
        assert(typeof(FleetView).Assembly.GetType("Portico.Windows.Controls.MetricRingControl") is null,
            "FleetView list mode must never reintroduce MetricRingControl");

        VerifyTypeRamp(fleet, "List mode", assert);

        var gpuRow = FindByAutomationId<Card>(listPanel, "FleetRow_h-5090");
        assert(gpuRow is not null && gpuRow.ContextMenu is not null,
            "List row must be a Card with preserved right-click ContextMenu");
        var rowTitleGrid = FindByAutomationId<Grid>(gpuRow!, "FleetRowTitle_h-5090");
        assert(rowTitleGrid is not null && rowTitleGrid!.ColumnDefinitions.Count == 3,
            "List row identity title must use a 3-column Grid so long host names ellipsis without clipping group labels");
        var rowBars = CollectDescendants<ProgressBar>(gpuRow!);
        assert(rowBars.Count == 3 && rowBars.All(b => b.Height is >= 3.0 and <= 4.0),
            $"Online list row must render 3 slim ProgressBars (CPU, Mem, Disk), got {rowBars.Count}");

        var rowHover = FindByAutomationId<Panel>(gpuRow!, "FleetRowHoverTools_h-5090");
        assert(rowHover is not null && Math.Abs(rowHover!.Opacity) < 0.01 && !rowHover.IsHitTestVisible,
            "List row secondary actions must stay hidden until hover");
        var rowPersistentButtons = CollectDescendants<Wpf.Ui.Controls.Button>(gpuRow!)
            .Where(b => !IsDescendantOf(b, rowHover!))
            .ToList();
        assert(rowPersistentButtons.Count == 1,
            $"Online list row must have at most 1 persistent action button, got {rowPersistentButtons.Count}");

        var fpRowInfoBar = FindByAutomationId<InfoBar>(listPanel, "FleetInfoBar_h-fp");
        var authRowInfoBar = FindByAutomationId<InfoBar>(listPanel, "FleetInfoBar_h-auth");
        assert(fpRowInfoBar is { IsOpen: true } && authRowInfoBar is { IsOpen: true },
            "List mode must embed ui:InfoBar for fingerprint conflict and 2FA pending hosts");
        assert(fpRowInfoBar!.Padding.Top <= 6.0 && fpRowInfoBar.Padding.Bottom <= 6.0,
            "List alert row InfoBar must apply compact vertical padding to match online row height");

        // 3. Verify static IsAuthPending classification & search/filter edge cases
        assert(!FleetView.IsAuthPending(snaps["h-5090"]), "Reachable host must not be auth-pending");
        assert(!FleetView.IsAuthPending(snaps["h-fp"]), "Fingerprint conflict host must not be classified as auth-pending");
        assert(FleetView.IsAuthPending(snaps["h-auth"]), "Host with AuthGuidance must be classified as auth-pending");

        fleet.SetSearchQuery("5090");
        assert(listPanel.Children.Count == 1,
            $"Search query '5090' must narrow fleet to 1 host, got {listPanel.Children.Count}");
        fleet.SetSearchQuery("no-such-host-xyz");
        var filterEmptyCard = (UIElement)fleet.FindName("FilterEmptyCard")!;
        assert(filterEmptyCard.Visibility == Visibility.Visible,
            "Unmatched search query must show FilterEmptyCard");
        fleet.SetSearchQuery("");
        assert(listPanel.Children.Count == hosts.Count,
            "Clearing search query must restore all hosts");
        assert(containersHostId is null, "Unexpected container navigation before clicking exited pill");
    }

    private static void VerifyTypeRamp(DependencyObject root, string context, Action<bool, string> assert)
    {
        foreach (var tb in CollectDescendants<System.Windows.Controls.TextBlock>(root))
        {
            bool allowed = AllowedTypeRampSizes.Any(sz => Math.Abs(tb.FontSize - sz) < 0.01);
            assert(allowed, $"{context}: TextBlock '{tb.Text}' has non-ramp FontSize={tb.FontSize} (allowed: 12/14/16/20)");
        }
    }

    private static (List<HostItem>, Dictionary<string, HostSnapshot>) BuildSampleFleet()
    {
        var hosts = new List<HostItem>
        {
            new()
            {
                Id = "h-5090", Name = "5090-gpu-lab", Group = "Workstations", Username = "jimmy", Tier = "prod",
                Tags = ["rtx-5090", "cuda"],
                Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.142", Port = 22, Priority = 0 }],
                Profile = new HostProfile { Hardware = "RTX 5090 32GB", OsHint = "Ubuntu 26.04.1 LTS" }
            },
            new()
            {
                Id = "h-fp", Name = "mt6000-home", Group = "Network", Username = "root",
                Tags = ["openwrt"],
                Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.1", Port = 22, Priority = 0 }],
                Profile = new HostProfile { OsHint = "OpenWrt 24.10", Purpose = "Home router" }
            },
            new()
            {
                Id = "h-auth", Name = "mt6000-office", Group = "Network", Username = "root", Tier = "staging",
                Tags = ["openwrt"],
                Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.2", Port = 22, Priority = 0 }],
                Profile = new HostProfile { OsHint = "OpenWrt 24.10", Purpose = "Office router" }
            }
        };

        var snaps = new Dictionary<string, HostSnapshot>
        {
            ["h-5090"] = new()
            {
                HostId = "h-5090", HostName = "5090-gpu-lab", Reachable = true,
                ActiveEndpoint = new EndpointHit { Label = "LAN", Address = "192.168.8.142", Port = 22, RttMs = 14 },
                System = new SystemInfo { OsName = "Ubuntu 26.04.1 LTS", CpuCores = 24, UptimeSecs = 824100 },
                CpuPercent = 28.4,
                Memory = new UsageBytes { UsedBytes = 19_800_000_000, TotalBytes = 64_424_509_440, Percent = 30.7 },
                Disks =
                [
                    new DiskUsage { Mount = "/", UsedBytes = 612_000_000_000, TotalBytes = 1_000_000_000_000, Percent = 61.2 },
                    new DiskUsage { Mount = "/data", UsedBytes = 1_420_000_000_000, TotalBytes = 4_000_000_000_000, Percent = 35.5 }
                ],
                Gpus = [new GpuUsage { Name = "RTX 5090", UtilizationPercent = 42, TemperatureC = 54, MemoryUsedMb = 11240, MemoryTotalMb = 32607 }],
                Network = new NetworkThroughput { RxBytesPerSec = 18_400_000, TxBytesPerSec = 4_250_000, RxBytesTotal = 148_200_000_000, TxBytesTotal = 62_800_000_000 },
                Containers =
                [
                    new ContainerSummary { Id = "c1", Name = "vllm", State = "running" },
                    new ContainerSummary { Id = "c2", Name = "eval", State = "exited" }
                ]
            },
            ["h-fp"] = new()
            {
                HostId = "h-fp", HostName = "mt6000-home", Reachable = false,
                Error = "host fingerprint mismatch for 'mt6000-home': expected SHA256:AAAA1111, got SHA256:BBBB2222"
            },
            ["h-auth"] = new()
            {
                HostId = "h-auth", HostName = "mt6000-office", Reachable = false,
                AuthGuidance = new AuthFailureGuidance { Summary = "需要输入 2FA / 密码完成认证" }
            }
        };

        return (hosts, snaps);
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject
        => CollectDescendants<T>(root).FirstOrDefault(el => AutomationProperties.GetAutomationId(el) == automationId);

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static List<T> CollectDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match)
                result.Add(match);

            if (cur is FrameworkElement fe)
            {
                foreach (object child in LogicalTreeHelper.GetChildren(fe))
                {
                    if (child is DependencyObject dep)
                        queue.Enqueue(dep);
                }
            }
        }
        return result;
    }
}
