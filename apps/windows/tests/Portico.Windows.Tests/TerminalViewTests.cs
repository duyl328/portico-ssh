using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Portico.Windows.Models;
using Portico.Windows.Themes;
using Portico.Windows.Views;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;

namespace Portico.Windows.Tests;

internal static class TerminalViewTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static void RunOnSta(Application app, Action<bool, string> assert)
    {
        var originalTheme = ThemeManager.Current;
        var term = new TerminalView { Width = 1180, Height = 760 };
        var (host, snap, forwards) = BuildSampleData();

        var tierRequests = new List<(string HostId, string Tier)>();
        var containerShells = new List<(string HostId, string ContainerId)>();
        var sftpToggles = new List<(string HostId, bool Open)>();

        term.QuickTierChangeRequested += (hid, tier) => tierRequests.Add((hid, tier));
        term.OpenContainerShellRequested += (hid, cid) => containerShells.Add((hid, cid));
        term.SftpDrawerToggled += (hid, open) => sftpToggles.Add((hid, open));

        try
        {
            // 1. Follow Theme ("auto") automatically adapts canvas + chrome to Light / Dark system switches
            ThemeManager.Apply(AppThemeMode.Dark, app);
            term.LoadQaFixture(host, "auto");
            term.UpdateHostTelemetry(
                new Dictionary<string, HostItem> { [host.Id] = host },
                new Dictionary<string, HostSnapshot> { [host.Id] = snap },
                forwards);
            term.SetDrawerMode(isDockedDrawer: false);

            assert(term.ResolvedPalette.Id == "obsidian" && !term.ResolvedChrome.IsLight,
                $"Follow Theme in Dark mode must resolve obsidian dark chrome, got {term.ResolvedPalette.Id} (isLight={term.ResolvedChrome.IsLight})");

            ThemeManager.Apply(AppThemeMode.Light, app);
            assert(term.ResolvedPalette.Id == "paper_light" && term.ResolvedChrome.IsLight,
                $"Follow Theme must reactively switch to paper_light light chrome on Light theme change, got {term.ResolvedPalette.Id} (isLight={term.ResolvedChrome.IsLight})");
            var surfaceBgLight = ((SolidColorBrush)((Panel)term.FindName("TerminalSurface")!).Background).Color;
            assert(surfaceBgLight == TerminalPalettes.Resolve("paper_light", AppThemeMode.Light).Background,
                "TerminalSurface background must update live to Paper Light when Follow Theme switches to Light");

            // Explicit dark theme stays dark chrome even when app is in Light mode
            term.ApplyTerminalAppearance("obsidian", 12.5);
            assert(term.ResolvedPalette.Id == "obsidian" && !term.ResolvedChrome.IsLight,
                "Explicit obsidian palette must preserve dark chrome even in Light app mode");

            // Return to Follow Theme in Dark mode for cockpit assertions
            term.ApplyTerminalAppearance("auto", 12.5);
            ThemeManager.Apply(AppThemeMode.Dark, app);
            assert(term.ResolvedPalette.Id == "obsidian" && !term.ResolvedChrome.IsLight,
                "Follow Theme must return to obsidian dark chrome on Dark theme change");

            // 2. Strict 5-level Type Ramp across TerminalView chrome & TerminalHostInfoSidebar (excluding terminal canvas TextBoxes)
            assert(term.FindName("CmdBox") is Wpf.Ui.Controls.TextBox,
                "QuickExecStrip CmdBox must use native Wpf.Ui.Controls.TextBox (no hand-rolled ControlTemplate)");
            VerifyTypeRamp(term, "TerminalView + HostInfoSidebar (vertical)", assert);

            // 3. Bottom status bar: CONPTY semantic badge, Mono/Tabular endpoint & dims, and 4-tier AI permission switcher
            var txtConPty = (TextBlock)term.FindName("TxtConPtyLabel")!;
            var txtEndpoint = (TextBlock)term.FindName("TxtStatusEndpoint")!;
            var txtDims = (TextBlock)term.FindName("TxtStatusDims")!;
            assert(txtConPty.Text == "CONPTY", $"Expected CONPTY semantic status badge, got '{txtConPty.Text}'");
            assert(txtEndpoint.Text.Contains("192.168.8.142:22", StringComparison.Ordinal)
                   && txtEndpoint.Text.Contains("14ms", StringComparison.Ordinal)
                   && Typography.GetNumeralAlignment(txtEndpoint) == FontNumeralAlignment.Tabular,
                $"Status endpoint must display address, RTT & Tabular numerals, got '{txtEndpoint.Text}'");
            assert(txtDims.Text == "120 × 32"
                   && Typography.GetNumeralAlignment(txtDims) == FontNumeralAlignment.Tabular,
                $"Status dims must show 120 × 32 with Tabular numerals, got '{txtDims.Text}'");

            foreach (var (btnName, expectedTier) in new[]
            {
                ("BtnStatusTierDev", HostTierHelper.Dev),
                ("BtnStatusTierStg", HostTierHelper.Staging),
                ("BtnStatusTierProd", HostTierHelper.Prod),
                ("BtnStatusTierRo", HostTierHelper.ReadOnly)
            })
            {
                var btn = (UiButton)term.FindName(btnName)!;
                btn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btn));
                assert(tierRequests.LastOrDefault() == (host.Id, expectedTier),
                    $"Clicking {btnName} must invoke QuickTierChangeRequested({host.Id}, {expectedTier})");
            }

            // 4. Mini telemetry drawer: AI 4-tier card, CPU/RAM/Disk 3px bars, dedicated blue GPU & VRAM bars, forwards & Docker containers
            var sidebar = (TerminalHostInfoSidebar)term.FindName("HostInfoSidebar")!;
            assert(sidebar.Visibility == Visibility.Visible, "HostInfoSidebar must be visible at 1180px fullscreen width");

            var barCpu = (ProgressBar)sidebar.FindName("BarCpu")!;
            var barRam = (ProgressBar)sidebar.FindName("BarRam")!;
            var barGpu = (ProgressBar)sidebar.FindName("BarGpu")!;
            var barGpuVram = (ProgressBar)sidebar.FindName("BarGpuVram")!;
            assert(Math.Abs(barCpu.Height - 3.0) < 0.01 && Math.Abs(barRam.Height - 3.0) < 0.01
                   && Math.Abs(barGpu.Height - 3.0) < 0.01 && Math.Abs(barGpuVram.Height - 3.0) < 0.01,
                "All sidebar telemetry bars (CPU/RAM/GPU/VRAM) must use 3px Fluent ModernProgressBar");
            assert(((TextBlock)sidebar.FindName("TxtGpuVal")!).Text.Contains("54°C", StringComparison.Ordinal)
                   && ((TextBlock)sidebar.FindName("TxtGpuVram")!).Text.Contains("GiB", StringComparison.Ordinal)
                   && ((UIElement)sidebar.FindName("GpuVramSection")!).Visibility == Visibility.Visible,
                "GPU monitor must render utilization, temperature (°C), and VRAM GiB bar");
            assert(((TextBlock)sidebar.FindName("TxtForwardsCount")!).Text == "1",
                "Sidebar must display active port forward count for current host");
            assert(((TextBlock)sidebar.FindName("TxtContainersCount")!).Text == "1/2",
                "Sidebar must display running/total Docker container ratio");

            // Click DEV tier chip in sidebar card (active host is prod)
            var devChip = FindByAutomationId<Border>(sidebar, "SidebarTierChip_dev");
            assert(devChip is not null, "Sidebar 4-tier card must render DEV chip");
            tierRequests.Clear();
            devChip!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                Source = devChip
            });
            assert(tierRequests.Count == 1 && tierRequests[0] == (host.Id, HostTierHelper.Dev),
                "Clicking sidebar AI tier chip must invoke QuickTierChangeRequested");

            // Click running Docker container row to trigger container shell
            var containerRow = FindByAutomationId<Border>(sidebar, "SidebarContainerRow_vllm-inference");
            assert(containerRow is not null, "Sidebar must render clickable running Docker container row");
            containerRow!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                Source = containerRow
            });
            assert(containerShells.Count == 1 && containerShells[0] == (host.Id, "ctr-1"),
                "Clicking running container row must invoke OpenContainerShellRequested");

            // Verify compact horizontal mode also obeys strict 5-level Type Ramp
            sidebar.SetCompactHorizontalMode(true);
            VerifyTypeRamp(sidebar, "TerminalHostInfoSidebar (compact horizontal)", assert);
            sidebar.SetCompactHorizontalMode(false);

            // 5. Split pane & SFTP drawer toggles + docked drawer mode toolbar reduction
            var btnSplit = (UiButton)term.FindName("BtnSplitPane")!;
            btnSplit.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnSplit));
            assert(((UIElement)term.FindName("SplitPaneHost")!).Visibility == Visibility.Visible
                   && ((UIElement)term.FindName("BadgeSplitActive")!).Visibility == Visibility.Visible,
                "Toggling split pane must reveal SplitPaneHost and status bar split indicator");
            btnSplit.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnSplit));
            assert(((UIElement)term.FindName("SplitPaneHost")!).Visibility == Visibility.Collapsed,
                "Toggling split pane again must cleanly close SplitPaneHost");

            var btnSftp = (UiButton)term.FindName("BtnSftpDrawer")!;
            btnSftp.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btnSftp));
            assert(sftpToggles.LastOrDefault() == (host.Id, true)
                   && ((UIElement)term.FindName("SftpDrawerPanel")!).Visibility == Visibility.Visible,
                "Toggling SFTP drawer must open SftpDrawerPanel and invoke SftpDrawerToggled");

            term.SetDrawerMode(isDockedDrawer: true);
            assert(((UIElement)term.FindName("BtnExpandFull")!).Visibility == Visibility.Visible
                   && ((UIElement)term.FindName("BtnToggleSidebar")!).Visibility == Visibility.Collapsed
                   && sidebar.Visibility == Visibility.Collapsed,
                "Docked drawer mode must show ExpandFull and hide fullscreen-only sidebar/actions");
        }
        finally
        {
            term.DisposeSessions();
            ThemeManager.Apply(originalTheme, app);
        }
    }

    private static void VerifyTypeRamp(DependencyObject root, string context, Action<bool, string> assert)
    {
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            bool allowed = AllowedTypeRampSizes.Any(sz => Math.Abs(tb.FontSize - sz) < 0.01);
            assert(allowed, $"{context}: TextBlock '{tb.Text}' has non-ramp FontSize={tb.FontSize} (allowed: 12/14/16/20)");
        }
    }

    private static (HostItem, HostSnapshot, List<PortForwardRuleStatusModel>) BuildSampleData()
    {
        var host = new HostItem
        {
            Id = "h-5090", Name = "5090-gpu-lab", Group = "Workstations", Username = "jimmy", Tier = "prod",
            Endpoints = [new HostEndpoint { Label = "LAN", Address = "192.168.8.142", Port = 22, Priority = 0 }],
            Profile = new HostProfile { OsHint = "Ubuntu 26.04.1 LTS", WorkDir = "/srv/vllm" }
        };
        var snap = new HostSnapshot
        {
            HostId = host.Id, HostName = host.Name, Reachable = true,
            ActiveEndpoint = new EndpointHit { Label = "LAN", Address = "192.168.8.142", Port = 22, RttMs = 14 },
            System = new SystemInfo { OsName = "Ubuntu 26.04.1 LTS", Arch = "x86_64", CpuCores = 24 },
            CpuPercent = 28.0,
            Memory = new UsageBytes { UsedBytes = 19_800_000_000, TotalBytes = 64_424_509_440, Percent = 30.7 },
            Disks = [new DiskUsage { Mount = "/", UsedBytes = 612_000_000_000, TotalBytes = 1_000_000_000_000, Percent = 61.2 }],
            Gpus = [new GpuUsage { Name = "NVIDIA GeForce RTX 5090", UtilizationPercent = 42, TemperatureC = 54, MemoryUsedMb = 11240, MemoryTotalMb = 32607 }],
            Containers =
            [
                new ContainerSummary { Id = "ctr-1", Name = "vllm-inference", Image = "vllm/vllm-openai:latest", State = "running", Status = "Up 6 days" },
                new ContainerSummary { Id = "ctr-2", Name = "eval-worker", Image = "python:3.12", State = "exited", Status = "Exited (0)" }
            ]
        };
        var forwards = new List<PortForwardRuleStatusModel>
        {
            new()
            {
                Active = true,
                Rule = new PortForwardRuleModel
                {
                    Id = "pf-1", HostId = host.Id, Kind = "local", LocalPort = 8080, RemoteHost = "127.0.0.1", RemotePort = 8000
                }
            }
        };
        return (host, snap, forwards);
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject
        => CollectDescendants<T>(root).FirstOrDefault(el => AutomationProperties.GetAutomationId(el) == automationId);

    private static List<T> CollectDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match) result.Add(match);
            if (cur is FrameworkElement fe)
            {
                foreach (object child in LogicalTreeHelper.GetChildren(fe))
                    if (child is DependencyObject dep) queue.Enqueue(dep);
            }
        }
        return result;
    }
}
