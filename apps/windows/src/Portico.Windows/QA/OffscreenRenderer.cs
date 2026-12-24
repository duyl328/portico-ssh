using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Portico.Windows.Views;

namespace Portico.Windows.QA;

/// <summary>
/// Headless STA offscreen WPF renderer producing 1280x800 Light and Dark visual QA screenshots
/// across all Portico Windows views without disturbing the user's desktop.
/// Simulates Light/Dark Windows 11 Mica Alt gradient backdrops in DWM-less Session 0 containers
/// so all three Z-axis Fluent 2 material layers can be audited accurately.
/// </summary>
public static partial class OffscreenRenderer
{
    public static Brush ResolveMicaBackdropBrush(Application app)
    {
        return app.TryFindResource("MicaFallbackBrush") as Brush
            ?? app.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush
            ?? Brushes.Transparent;
    }

    private static Brush ResolveBrush(Application app, string primaryKey, string fallbackKey)
    {
        return app.TryFindResource(primaryKey) as Brush
            ?? app.TryFindResource(fallbackKey) as Brush
            ?? Brushes.Transparent;
    }

    internal sealed record QaRouteScenarioSpec(
        string Id,
        string RouteGroup,
        string FileName,
        AppThemeMode Theme,
        string Section,
        string? HostId,
        string DetailTab,
        bool DockedTerm,
        bool FullTerm,
        bool EmptyHosts,
        string Layout,
        bool WithDockerInspect,
        string TerminalTheme = "obsidian");

    internal static IReadOnlyList<QaRouteScenarioSpec> BuildRouteScenarioSpecs() =>
    [
        // 1. Fleet Overview (Cards Light/Dark, Empty Light, List Dark/Light)
        new("fleet-cards-light", "fleet", "01-status-cards-light.png", AppThemeMode.Light, "status", null, "overview", false, false, false, "grid", false),
        new("fleet-cards-dark", "fleet", "02-status-cards-dark.png", AppThemeMode.Dark, "status", null, "overview", false, false, false, "grid", false),
        new("fleet-empty-light", "fleet", "03-status-empty-light.png", AppThemeMode.Light, "status", null, "overview", false, false, true, "grid", false),
        new("fleet-list-dark", "fleet", "04-status-list-dark.png", AppThemeMode.Dark, "status", null, "overview", false, false, false, "list", false),
        new("fleet-list-light", "fleet", "04b-status-list-light.png", AppThemeMode.Light, "status", null, "overview", false, false, false, "list", false),

        // 2. Host Detail Workbench (Split Services Light/Dark, Docked Terminal Dark, Fingerprint Conflict, Auth Guidance)
        new("host-detail-light", "host-detail", "05-host-detail-light.png", AppThemeMode.Light, "status", "h-5090", "overview", false, false, false, "grid", false),
        new("host-detail-dark", "host-detail", "05b-host-detail-dark.png", AppThemeMode.Dark, "status", "h-5090", "overview", false, false, false, "grid", false),
        new("host-detail-docked-term-dark", "host-detail", "06-host-detail-docked-term-dark.png", AppThemeMode.Dark, "status", "h-5090", "overview", true, false, false, "grid", false),
        new("host-detail-fingerprint-dark", "host-detail", "10-fingerprint-conflict-dark.png", AppThemeMode.Dark, "status", "h-router", "overview", false, false, false, "grid", false),
        new("host-detail-auth-light", "host-detail", "16-auth-guidance-light.png", AppThemeMode.Light, "status", "h-auth", "overview", false, false, false, "grid", false),

        // 3. SFTP Files & Cross-Host Transfer Drawer (Dark/Light)
        new("files-dark", "files", "07-host-files-dark.png", AppThemeMode.Dark, "status", "h-5090", "files", false, false, false, "grid", false),
        new("files-light", "files", "17-host-files-light.png", AppThemeMode.Light, "status", "h-5090", "files", false, false, false, "grid", false),

        // 4. Port Forwarding & Sniffer Tunnels (Light/Dark)
        new("tunnels-light", "tunnels", "14-tunnels-light.png", AppThemeMode.Light, "status", "h-5090", "tunnels", false, false, false, "grid", false),
        new("tunnels-dark", "tunnels", "14b-tunnels-dark.png", AppThemeMode.Dark, "status", "h-5090", "tunnels", false, false, false, "grid", false),

        // 5. Fullscreen ConPTY Terminal Cockpit (Dark Obsidian / Light Follow-Theme)
        new("fullscreen-term-dark", "terminal", "09-fullscreen-term-dark.png", AppThemeMode.Dark, "status", "h-5090", "overview", false, true, false, "grid", false, "obsidian"),
        new("fullscreen-term-light", "terminal", "09b-fullscreen-term-light.png", AppThemeMode.Light, "status", "h-5090", "overview", false, true, false, "grid", false, "auto"),

        // 6. Docker Containers & Structured Inspect Drawer (Dark/Light)
        new("containers-dark", "containers", "11-containers-dark.png", AppThemeMode.Dark, "containers", null, "overview", false, false, false, "grid", true),
        new("containers-light", "containers", "11b-containers-light.png", AppThemeMode.Light, "containers", null, "overview", false, false, false, "grid", true),

        // 7. Commands, Playbooks & Security Policies (Light/Dark)
        new("commands-light", "commands", "12-commands-light.png", AppThemeMode.Light, "snippets", null, "overview", false, false, false, "grid", false),
        new("commands-dark", "commands", "12b-commands-dark.png", AppThemeMode.Dark, "snippets", null, "overview", false, false, false, "grid", false),

        // 8. AI Center & Multi-Agent Attribution (Dark/Light)
        new("ai-center-dark", "ai", "13-ai-center-dark.png", AppThemeMode.Dark, "ai", null, "overview", false, false, false, "grid", false),
        new("ai-center-light", "ai", "13b-ai-center-light.png", AppThemeMode.Light, "ai", null, "overview", false, false, false, "grid", false),

        // 9. Vault DPAPI Keystore (Light/Dark)
        new("vault-light", "vault", "08-vault-light.png", AppThemeMode.Light, "vault", null, "overview", false, false, false, "grid", false),
        new("vault-dark", "vault", "08b-vault-dark.png", AppThemeMode.Dark, "vault", null, "overview", false, false, false, "grid", false),

        // 10. Settings & Diagnostics (Dark/Light)
        new("settings-dark", "settings", "15-settings-dark.png", AppThemeMode.Dark, "settings", null, "overview", false, false, false, "grid", false),
        new("settings-light", "settings", "15b-settings-light.png", AppThemeMode.Light, "settings", null, "overview", false, false, false, "grid", false)
    ];

    internal sealed record QaApprovalPopupSpec(
        string Id,
        string Mode,
        string LightFileName,
        string DarkFileName,
        int Width,
        Func<ApprovalPopupWindow> CreateWindow);

    internal static IReadOnlyList<QaApprovalPopupSpec> BuildApprovalPopupSpecs() =>
        BuildApprovalPopupSpecs(BuildSampleFixtures());

    private static IReadOnlyList<QaApprovalPopupSpec> BuildApprovalPopupSpecs(QaFixture fx) =>
    [
        new(
            "approval-sudo",
            "l3_sudo",
            "21-dialog-approval-light.png",
            "20-dialog-approval-dark.png",
            460,
            () => new ApprovalPopupWindow(fx.Approvals[0])),
        new(
            "approval-stg-countdown",
            "stg_countdown",
            "32-dialog-approval-stg-light.png",
            "32b-dialog-approval-stg-dark.png",
            460,
            () => new ApprovalPopupWindow(fx.Approvals[1]))
    ];

    internal static void RenderApprovalPopupSnapshot(
        ApprovalPopupWindow popup,
        int width,
        string outPath,
        Application app,
        AppThemeMode theme)
    {
        ArgumentNullException.ThrowIfNull(popup);
        ArgumentNullException.ThrowIfNull(app);

        string? outDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        ThemeManager.Apply(theme, app);
        RenderDialogSnapshot(popup, width, 0, outPath, app);
    }

    public static void RenderAll(string outputDir, Application app)
    {
        Controls.ViewTransitionHelper.SuppressAnimations = true;
        Directory.CreateDirectory(outputDir);
        var fx = BuildSampleFixtures();
        var dummyClient = new DaemonClient(Path.Combine(Path.GetTempPath(), "portico-qa-dummy"), @"\\.\pipe\portico-qa-dummy");

        foreach (var spec in BuildRouteScenarioSpecs())
        {
            RenderRouteScenario(spec, outputDir, app, dummyClient, fx);
        }

        // Render all 13 main-window Fluent 2 native ContentDialogs (Light & Dark),
        // independent Mica Alt ApprovalPopupWindow renders, and Menu/Snackbar showcases.
        RenderAllDialogs(outputDir, app, dummyClient, fx);

        // Complete dual-mode ApprovalPopupWindow Dark coverage (STG L2 countdown in Dark theme).
        var stgSpec = BuildApprovalPopupSpecs(fx).First(s => s.Mode == "stg_countdown");
        RenderApprovalPopupSnapshot(
            stgSpec.CreateWindow(),
            stgSpec.Width,
            Path.Combine(outputDir, stgSpec.DarkFileName),
            app,
            AppThemeMode.Dark);
    }

    internal static void RenderRouteScenario(
        QaRouteScenarioSpec spec,
        string outputDir,
        Application app,
        DaemonClient dummyClient) =>
        RenderRouteScenario(spec, outputDir, app, dummyClient, BuildSampleFixtures());

    private static void RenderRouteScenario(
        QaRouteScenarioSpec spec,
        string outputDir,
        Application app,
        DaemonClient dummyClient,
        QaFixture fx)
    {
        Directory.CreateDirectory(outputDir);
        ThemeManager.Apply(spec.Theme, app);
        var prefs = new UiPreferences
        {
            Appearance = spec.Theme == AppThemeMode.Light ? "light" : "dark",
            TerminalTheme = spec.TerminalTheme,
            TerminalFontSize = 12.5,
            SidebarWidth = 216.0,
            FleetLayout = spec.Layout
        };
        var win = new MainWindow(dummyClient, prefs, offlineDemoMode: true)
        {
            Width = 1280,
            Height = 800,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowBackdropType = Wpf.Ui.Controls.WindowBackdropType.None
        };
        win.LoadQaFixture(
            spec.EmptyHosts ? [] : fx.Hosts,
            spec.EmptyHosts ? new() : fx.Snapshots,
            spec.HostId,
            spec.Section,
            spec.DetailTab,
            spec.DockedTerm,
            spec.FullTerm,
            fx.Files,
            fx.Transfers,
            fx.Approvals,
            fx.Activity,
            fx.Commands,
            fx.Playbooks,
            fx.Policies,
            fx.Logs,
            spec.WithDockerInspect ? fx.DockerInspect : null,
            fx.TunnelRules,
            fx.Tunnels,
            fx.Ports,
            fx.JitGrants,
            fx.Services);

        // Show offscreen at (-32000,-32000) so WPF-UI 4.3.0 controls (AutoSuggestBox.AcquireTemplateResources)
        // have a live Window + HwndSource during OnApplyTemplate(), and NavigationView settles its pane width.
        var bgBrush = ResolveMicaBackdropBrush(app);
        var fgBrush = ResolveBrush(app, "TextFillColorPrimaryBrush", "TextPrimaryBrush");

        FrameworkElement root;
        win.Show();
        try
        {
            PumpUntilNavigationSettled(win);
            root = (FrameworkElement)win.Content;
            win.Content = null;
        }
        finally
        {
            win.Close();
        }

        // Re-parent into a brand-new 1280x800 Border after closing Session 0's 1024x768-clamped HWND
        // so WPF performs a fresh unconstrained 1280x800 Measure/Arrange pass with zero right/bottom clipping.
        var hostBorder = new Border
        {
            Width = 1280,
            Height = 800,
            Background = bgBrush,
            Child = root
        };
        TextOptions.SetTextFormattingMode(hostBorder, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(hostBorder, TextRenderingMode.Grayscale);
        TextElement.SetForeground(hostBorder, fgBrush);
        hostBorder.Measure(new Size(1280, 800));
        hostBorder.Arrange(new Rect(0, 0, 1280, 800));
        hostBorder.UpdateLayout();
        ThemeManager.SyncTitleBarsInTree(hostBorder, spec.Theme, fgBrush);
        hostBorder.UpdateLayout();

        var rtb = new RenderTargetBitmap(1280, 800, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(hostBorder);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(outputDir, spec.FileName));
        encoder.Save(fs);
    }

    private static void PumpUntilNavigationSettled(MainWindow win)
    {
        var nav = win.FindName("RootNavigation") as Wpf.Ui.Controls.NavigationView;
        var sampleItem = win.FindName("NavStatus") as FrameworkElement;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 450)
        {
            win.UpdateLayout();
            win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            win.UpdateLayout();
            if (nav is null || sampleItem is null)
                break;
            bool settled = nav.IsPaneOpen
                ? sampleItem.ActualWidth >= 180.0
                : sampleItem.ActualWidth > 0 && sampleItem.ActualWidth <= 52.0;
            if (settled)
                break;
            Thread.Sleep(15);
        }
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }

    private static void RenderDialogSnapshot(Window dlg, int width, int height, string outPath, Application app)
    {
        try
        {
            var root = (FrameworkElement)dlg.Content;
            dlg.Content = null;

            int resolvedHeight = height;
            if (resolvedHeight <= 0)
            {
                root.Measure(new Size(width, 960));
                resolvedHeight = Math.Clamp((int)Math.Ceiling(root.DesiredSize.Height) + 2, 180, 760);
            }

            var fgBrush = ResolveBrush(app, "TextFillColorPrimaryBrush", "TextPrimaryBrush");
            var wrapper = new Border
            {
                Width = width,
                Height = resolvedHeight,
                CornerRadius = new CornerRadius(8),
                BorderBrush = ResolveBrush(app, "ControlElevationBorderBrush", "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Background = ResolveMicaBackdropBrush(app),
                ClipToBounds = true,
                Child = root
            };
            TextOptions.SetTextFormattingMode(wrapper, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(wrapper, TextRenderingMode.Grayscale);
            TextElement.SetForeground(wrapper, fgBrush);
            dlg.Content = wrapper;
            wrapper.Measure(new Size(width, resolvedHeight));
            wrapper.Arrange(new Rect(0, 0, width, resolvedHeight));
            wrapper.UpdateLayout();
            ThemeManager.SyncTitleBarsInTree(wrapper, ThemeManager.Current, fgBrush);
            wrapper.UpdateLayout();

            var rtb = new RenderTargetBitmap(width, resolvedHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(wrapper);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(outPath);
            encoder.Save(fs);
        }
        finally
        {
            dlg.Close();
        }
    }

    private static void RenderMenuAndSnackbarShowcase(string outPath, Application app, List<HostItem> hosts)
    {
        var fgBrush = ResolveBrush(app, "TextFillColorPrimaryBrush", "TextPrimaryBrush");
        var canvas = new Grid
        {
            Width = 760,
            Height = 460,
            Background = ResolveMicaBackdropBrush(app)
        };
        TextOptions.SetTextFormattingMode(canvas, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(canvas, TextRenderingMode.Grayscale);
        TextElement.SetForeground(canvas, fgBrush);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24) };

        // Left: Official WPF-UI ContextMenu content (Host context menu with submenu)
        var cb = new Controls.HostMenuCallbacks
        {
            OpenTerminal = _ => { }, OpenExternalTerminal = _ => { }, OpenFiles = _ => { },
            OpenTunnels = _ => { }, CopySshCommand = _ => { }, CopyAddress = _ => { },
            ProbeHost = _ => { }, OpenAuth = _ => { }, EditHost = _ => { },
            GetAllHosts = () => hosts, MergeIntoHost = (_, _) => { }, DeleteHost = _ => { }
        };
        var menu = Controls.HostContextMenuFactory.Build(canvas, hosts[0], cb);
        var menuItemsHost = new StackPanel { Width = 240 };
        foreach (var item in menu.Items.Cast<object>().ToList())
        {
            menu.Items.Remove(item);
            if (item is UIElement ue) menuItemsHost.Children.Add(ue);
        }
        row.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4),
            Background = ResolveBrush(app, "CardBackgroundFillColorDefaultBrush", "CardSurfaceBgBrush"),
            BorderBrush = ResolveBrush(app, "ControlElevationBorderBrush", "CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 24, 0),
            Child = menuItemsHost
        });

        // Right: Official WPF-UI Fluent 2 InfoBars + Snackbar appearance preview
        var rightStack = new StackPanel { Width = 440, VerticalAlignment = VerticalAlignment.Top };
        rightStack.Children.Add(new Wpf.Ui.Controls.InfoBar
        {
            Title = "操作成功",
            Message = "已将 5090-gpu-lab 权限更新为 0644 并同步回传",
            Severity = Wpf.Ui.Controls.InfoBarSeverity.Success,
            IsOpen = true,
            IsClosable = true,
            Margin = new Thickness(0, 0, 0, 12)
        });
        rightStack.Children.Add(new Wpf.Ui.Controls.InfoBar
        {
            Title = "需要注意",
            Message = "本机端口 :8080 已被占用，已自动切换为空闲端口 :8081",
            Severity = Wpf.Ui.Controls.InfoBarSeverity.Warning,
            IsOpen = true,
            IsClosable = true,
            Margin = new Thickness(0, 0, 0, 12)
        });
        rightStack.Children.Add(new Wpf.Ui.Controls.InfoBar
        {
            Title = "操作失败",
            Message = "SSH 连接超时（1200ms），请检查局域网或 VPN 连通性",
            Severity = Wpf.Ui.Controls.InfoBarSeverity.Error,
            IsOpen = true,
            IsClosable = true
        });
        row.Children.Add(rightStack);
        canvas.Children.Add(row);

        canvas.Measure(new Size(760, 460));
        canvas.Arrange(new Rect(0, 0, 760, 460));
        canvas.UpdateLayout();

        var rtb = new RenderTargetBitmap(760, 460, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(canvas);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outPath);
        encoder.Save(fs);
    }
}
