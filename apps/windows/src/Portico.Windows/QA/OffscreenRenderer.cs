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

    public static void RenderAll(string outputDir, Application app)
    {
        Controls.ViewTransitionHelper.SuppressAnimations = true;
        Directory.CreateDirectory(outputDir);
        var fx = BuildSampleFixtures();
        var dummyClient = new DaemonClient(Path.Combine(Path.GetTempPath(), "portico-qa-dummy"), @"\\.\pipe\portico-qa-dummy");

        var scenarios = new (string FileName, AppThemeMode Theme, string Section, string? HostId, string DetailTab, bool DockedTerm, bool FullTerm, bool EmptyHosts, string Layout, string? DockerInspect)[]
        {
            ("01-status-cards-light.png", AppThemeMode.Light, "status", null, "overview", false, false, false, "grid", null),
            ("02-status-cards-dark.png", AppThemeMode.Dark, "status", null, "overview", false, false, false, "grid", null),
            ("03-status-empty-light.png", AppThemeMode.Light, "status", null, "overview", false, false, true, "grid", null),
            ("04-status-list-dark.png", AppThemeMode.Dark, "status", null, "overview", false, false, false, "list", null),
            ("05-host-detail-light.png", AppThemeMode.Light, "status", "h-5090", "overview", false, false, false, "grid", null),
            ("06-host-detail-docked-term-dark.png", AppThemeMode.Dark, "status", "h-5090", "overview", true, false, false, "grid", null),
            ("07-host-files-dark.png", AppThemeMode.Dark, "status", "h-5090", "files", false, false, false, "grid", null),
            ("08-vault-light.png", AppThemeMode.Light, "vault", null, "overview", false, false, false, "grid", null),
            ("09-fullscreen-term-dark.png", AppThemeMode.Dark, "status", "h-5090", "overview", false, true, false, "grid", null),
            ("10-fingerprint-conflict-dark.png", AppThemeMode.Dark, "status", "h-router", "overview", false, false, false, "grid", null),
            ("11-containers-dark.png", AppThemeMode.Dark, "containers", null, "overview", false, false, false, "grid", fx.DockerInspect),
            ("11b-containers-light.png", AppThemeMode.Light, "containers", null, "overview", false, false, false, "grid", fx.DockerInspect),
            ("12-commands-light.png", AppThemeMode.Light, "snippets", null, "overview", false, false, false, "grid", null),
            ("12b-commands-dark.png", AppThemeMode.Dark, "snippets", null, "overview", false, false, false, "grid", null),
            ("13-ai-center-dark.png", AppThemeMode.Dark, "ai", null, "overview", false, false, false, "grid", null),
            ("13b-ai-center-light.png", AppThemeMode.Light, "ai", null, "overview", false, false, false, "grid", null),
            ("14-tunnels-light.png", AppThemeMode.Light, "status", "h-5090", "tunnels", false, false, false, "grid", null),
            ("15-settings-dark.png", AppThemeMode.Dark, "settings", null, "overview", false, false, false, "grid", null),
            ("15b-settings-light.png", AppThemeMode.Light, "settings", null, "overview", false, false, false, "grid", null),
            ("16-auth-guidance-light.png", AppThemeMode.Light, "status", "h-auth", "overview", false, false, false, "grid", null),
            ("17-host-files-light.png", AppThemeMode.Light, "status", "h-5090", "files", false, false, false, "grid", null),
            ("08b-vault-dark.png", AppThemeMode.Dark, "vault", null, "overview", false, false, false, "grid", null)
        };

        foreach (var (fileName, theme, section, hostId, detailTab, dockedTerm, fullTerm, emptyHosts, layout, dockerInspect) in scenarios)
        {
            ThemeManager.Apply(theme, app);
            var prefs = new UiPreferences
            {
                Appearance = theme == AppThemeMode.Light ? "light" : "dark",
                TerminalTheme = "obsidian",
                TerminalFontSize = 12.5,
                SidebarWidth = 216.0,
                FleetLayout = layout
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
                emptyHosts ? [] : fx.Hosts,
                emptyHosts ? new() : fx.Snapshots,
                hostId,
                section,
                detailTab,
                dockedTerm,
                fullTerm,
                fx.Files,
                fx.Transfers,
                fx.Approvals,
                fx.Activity,
                fx.Commands,
                fx.Playbooks,
                fx.Policies,
                fx.Logs,
                dockerInspect,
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
            ThemeManager.SyncTitleBarsInTree(hostBorder, theme, fgBrush);
            hostBorder.UpdateLayout();

            var rtb = new RenderTargetBitmap(1280, 800, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(hostBorder);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(outputDir, fileName));
            encoder.Save(fs);
        }

        // Render ALL Fluent 2 dialogs (auto-sized height so nothing is artificially clipped)
        ThemeManager.Apply(AppThemeMode.Light, app);
        RenderDialogSnapshot(new AuthAssistantDialog(dummyClient, fx.Hosts[0]), 540, 0, Path.Combine(outputDir, "18-dialog-auth-light.png"), app);
        RenderDialogSnapshot(new ApprovalPopupWindow(fx.Approvals[0]), 460, 0, Path.Combine(outputDir, "21-dialog-approval-light.png"), app);
        RenderDialogSnapshot(new ConfirmDialog("移除主机", "确定从 Portico 移除主机「5090-gpu-lab」？\n（不会改动远端服务器或 ~/.ssh/config）", "移除主机", isConfirm: true, isDestructive: true), 420, 0, Path.Combine(outputDir, "22-dialog-confirm-light.png"), app);
        RenderDialogSnapshot(new WorkspaceFormDialog("5090-gpu-lab", "portico-linux", "/home/dev/src/portico-linux"), 460, 0, Path.Combine(outputDir, "33-dialog-workspace-light.png"), app);
        RenderDialogSnapshot(new AtomicCommandDialog(), 520, 0, Path.Combine(outputDir, "34-dialog-atomic-cmd-light.png"), app);
        RenderDialogSnapshot(new HostFormDialog(dummyClient, fx.Hosts[0]), 640, 700, Path.Combine(outputDir, "19b-dialog-hostform-light.png"), app);
        RenderDialogSnapshot(new CrossHostTransferDialog(fx.Hosts[0], "/srv/portico-prod/porticod-release.tar.gz", fx.Hosts), 500, 0, Path.Combine(outputDir, "25-dialog-crosshost-light.png"), app);
        RenderMenuAndSnackbarShowcase(Path.Combine(outputDir, "28-menu-and-snackbar-light.png"), app, fx.Hosts);

        ThemeManager.Apply(AppThemeMode.Dark, app);
        RenderDialogSnapshot(new ConfirmDialog("移除主机", "确定从 Portico 移除主机「5090-gpu-lab」？\n（不会改动远端服务器或 ~/.ssh/config）", "移除主机", isConfirm: true, isDestructive: true), 420, 0, Path.Combine(outputDir, "22b-dialog-confirm-dark.png"), app);
        RenderDialogSnapshot(new HostFormDialog(dummyClient, fx.Hosts[0]), 640, 700, Path.Combine(outputDir, "19-dialog-hostform-dark.png"), app);
        RenderDialogSnapshot(new ApprovalPopupWindow(fx.Approvals[0]), 460, 0, Path.Combine(outputDir, "20-dialog-approval-dark.png"), app);
        RenderDialogSnapshot(new ChmodDialog("/srv/portico-prod/docker-compose.yml", 0x1A4, "-rw-r--r--"), 420, 0, Path.Combine(outputDir, "23-dialog-chmod-dark.png"), app);
        RenderDialogSnapshot(new QuickJumpDialog(fx.Hosts, fx.Snapshots), 540, 480, Path.Combine(outputDir, "24-dialog-quickjump-dark.png"), app);
        var vaultDlg = new VaultDialog(dummyClient, new WindowsKeyStore(Path.Combine(Path.GetTempPath(), "portico-qa-dummy")));
        vaultDlg.LoadQaFixture();
        RenderDialogSnapshot(vaultDlg, 620, 560, Path.Combine(outputDir, "27-dialog-vault-dark.png"), app);

        // Render new v3 parity dialogs (KBI 2FA, KeyDetail+Enroll, 1Password Import, Sudo/JIT Approval)
        RenderDialogSnapshot(new KbiChallengeDialog(fx.KbiChallenge), 460, 0, Path.Combine(outputDir, "29-dialog-kbi-dark.png"), app);
        RenderDialogSnapshot(new OnePasswordImportDialog(dummyClient), 560, 500, Path.Combine(outputDir, "31-dialog-1password-dark.png"), app);

        ThemeManager.Apply(AppThemeMode.Light, app);
        RenderDialogSnapshot(
            new KeyDetailDialog(new SecurityPolicyService(dummyClient), "s1", "portico-5090-ed25519", "ssh_private_key",
                "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI9fA4kLxQ2pR8vC7eT1nW portico-managed",
                "SHA256:9fA4kLxQ2pR8vC7eT1nW0zH5mJ3yB6dU4sE8gK2wN1o", fx.Hosts),
            560, 0, Path.Combine(outputDir, "30-dialog-keydetail-light.png"), app);
        RenderDialogSnapshot(new ApprovalPopupWindow(fx.Approvals[1]), 460, 0, Path.Combine(outputDir, "32-dialog-approval-stg-light.png"), app);

        // Render Fluent 2 Menu + Submenu + Snackbar showcase on dark canvas
        ThemeManager.Apply(AppThemeMode.Dark, app);
        RenderMenuAndSnackbarShowcase(Path.Combine(outputDir, "26-menu-and-snackbar-dark.png"), app, fx.Hosts);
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
