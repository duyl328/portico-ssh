using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.QA;

public static partial class OffscreenRenderer
{
    internal sealed record QaDialogRenderSpec(
        string Id,
        string LightFileName,
        string DarkFileName,
        int PreferredWidth,
        int PreferredHeight,
        Func<WpfUi.ContentDialog> CreateDialog);

    internal static IReadOnlyList<QaDialogRenderSpec> BuildNativeContentDialogSpecs(
        DaemonClient dummyClient,
        WindowsKeyStore keyStore) =>
        BuildNativeContentDialogSpecs(dummyClient, keyStore, BuildSampleFixtures());

    private static IReadOnlyList<QaDialogRenderSpec> BuildNativeContentDialogSpecs(
        DaemonClient dummyClient,
        WindowsKeyStore keyStore,
        QaFixture fx) =>
    [
        new(
            "auth-assistant",
            "18-dialog-auth-light.png",
            "18b-dialog-auth-dark.png",
            560,
            0,
            () => AuthAssistantDialog.CreateQaRenderDialog(dummyClient, fx.Hosts[0])),
        new(
            "host-form",
            "19b-dialog-hostform-light.png",
            "19-dialog-hostform-dark.png",
            660,
            640,
            () =>
            {
                var (dialog, content) = HostFormDialog.CreateContentDialog(dummyClient, fx.Hosts[0]);
                content.LoadVaultSecrets(
                [
                    ("s1", "portico-5090-ed25519", "ssh_private_key"),
                    ("s2", "portico-win11-ed25519", "ssh_private_key"),
                    ("s3", "portico-gomami-ed25519", "ssh_private_key")
                ],
                selectedSecretId: "s1");
                return dialog;
            }),
        new(
            "confirm",
            "22-dialog-confirm-light.png",
            "22b-dialog-confirm-dark.png",
            440,
            0,
            () => ConfirmDialog.CreateContentDialog(
                "移除主机",
                "确定从 Portico 移除主机「5090-gpu-lab」？\n（不会改动远端服务器或 ~/.ssh/config）",
                "移除主机",
                isConfirm: true,
                isDestructive: true)),
        new(
            "chmod",
            "23b-dialog-chmod-light.png",
            "23-dialog-chmod-dark.png",
            460,
            0,
            () => ChmodDialog.CreateQaRenderDialog("/srv/portico-prod/docker-compose.yml", 0x1A4, "-rw-r--r--")),
        new(
            "quick-jump",
            "24b-dialog-quickjump-light.png",
            "24-dialog-quickjump-dark.png",
            580,
            480,
            () => QuickJumpDialog.CreateContentDialog(fx.Hosts, fx.Snapshots).Dialog),
        new(
            "cross-host-transfer",
            "25-dialog-crosshost-light.png",
            "25b-dialog-crosshost-dark.png",
            520,
            0,
            () => CrossHostTransferDialog.CreateQaRenderDialog(
                fx.Hosts[0],
                "/srv/portico-prod/porticod-release.tar.gz",
                fx.Hosts)),
        new(
            "vault",
            "27b-dialog-vault-light.png",
            "27-dialog-vault-dark.png",
            660,
            580,
            () => VaultDialog.CreateQaRenderDialog(dummyClient, keyStore, loadQaFixture: true)),
        new(
            "kbi-challenge",
            "29b-dialog-kbi-light.png",
            "29-dialog-kbi-dark.png",
            480,
            0,
            () => KbiChallengeDialog.CreateQaRenderDialog(fx.KbiChallenge)),
        new(
            "key-detail",
            "30-dialog-keydetail-light.png",
            "30b-dialog-keydetail-dark.png",
            560,
            0,
            () => KeyDetailDialog.CreateQaRenderDialog(
                new SecurityPolicyService(dummyClient),
                "s1",
                "portico-5090-ed25519",
                "ssh_private_key",
                "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAI9fA4kLxQ2pR8vC7eT1nW portico-managed",
                "SHA256:9fA4kLxQ2pR8vC7eT1nW0zH5mJ3yB6dU4sE8gK2wN1o",
                fx.Hosts)),
        new(
            "1password-import",
            "31b-dialog-1password-light.png",
            "31-dialog-1password-dark.png",
            560,
            520,
            () => OnePasswordImportDialog.CreateQaRenderDialog(dummyClient)),
        new(
            "workspace-form",
            "33-dialog-workspace-light.png",
            "33b-dialog-workspace-dark.png",
            480,
            0,
            () => WorkspaceFormDialog.CreateContentDialog(
                "5090-gpu-lab",
                "portico-linux",
                "/home/dev/src/portico-linux").Dialog),
        new(
            "atomic-command",
            "34-dialog-atomic-cmd-light.png",
            "34b-dialog-atomic-cmd-dark.png",
            560,
            0,
            () => AtomicCommandDialog.CreateContentDialog().Dialog),
        new(
            "text-prompt",
            "35-dialog-textprompt-light.png",
            "35b-dialog-textprompt-dark.png",
            460,
            0,
            () => TextPromptDialog.CreateQaRenderDialog("重命名", "新名称:", "docker-compose.yml"))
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

    private static void RenderAllDialogs(
        string outputDir,
        Application app,
        DaemonClient dummyClient,
        QaFixture fx)
    {
        var keyStore = new WindowsKeyStore(Path.Combine(Path.GetTempPath(), "portico-qa-dummy"));
        var specs = BuildNativeContentDialogSpecs(dummyClient, keyStore, fx);
        var approvalSpecs = BuildApprovalPopupSpecs(fx);

        // Light theme pass: 13 native ContentDialogs + dual-mode Mica Alt ApprovalPopupWindow + Menu/Snackbar
        ThemeManager.Apply(AppThemeMode.Light, app);
        foreach (var spec in specs)
        {
            RenderContentDialogSnapshot(
                spec.CreateDialog(),
                spec.PreferredWidth,
                spec.PreferredHeight,
                Path.Combine(outputDir, spec.LightFileName),
                app,
                AppThemeMode.Light);
        }

        foreach (var approvalSpec in approvalSpecs)
        {
            RenderDialogSnapshot(
                approvalSpec.CreateWindow(),
                approvalSpec.Width,
                0,
                Path.Combine(outputDir, approvalSpec.LightFileName),
                app);
        }
        RenderMenuAndSnackbarShowcase(Path.Combine(outputDir, "28-menu-and-snackbar-light.png"), app, fx.Hosts);

        // Dark theme pass: 13 native ContentDialogs + dual-mode Mica Alt ApprovalPopupWindow + Menu/Snackbar
        ThemeManager.Apply(AppThemeMode.Dark, app);
        foreach (var spec in specs)
        {
            RenderContentDialogSnapshot(
                spec.CreateDialog(),
                spec.PreferredWidth,
                spec.PreferredHeight,
                Path.Combine(outputDir, spec.DarkFileName),
                app,
                AppThemeMode.Dark);
        }

        foreach (var approvalSpec in approvalSpecs)
        {
            RenderDialogSnapshot(
                approvalSpec.CreateWindow(),
                approvalSpec.Width,
                0,
                Path.Combine(outputDir, approvalSpec.DarkFileName),
                app);
        }
        RenderMenuAndSnackbarShowcase(Path.Combine(outputDir, "26-menu-and-snackbar-dark.png"), app, fx.Hosts);
    }

    internal static void RenderContentDialogSnapshot(
        WpfUi.ContentDialog dialog,
        int preferredWidth,
        int preferredHeight,
        string outPath,
        Application app,
        AppThemeMode theme)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        ArgumentNullException.ThrowIfNull(app);

        string? outDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        int canvasWidth = Math.Clamp(Math.Max(preferredWidth + 120, 620), 620, 960);
        int initialHeight = preferredHeight > 0
            ? Math.Clamp(preferredHeight + 120, 440, 740)
            : 720;

        var bgBrush = ResolveMicaBackdropBrush(app);
        var fgBrush = ResolveBrush(app, "TextFillColorPrimaryBrush", "TextPrimaryBrush");

        // Match MainWindow.xaml & FluentDialogService.AttachHost contract exactly:
        // parent container MUST be named "RootContentDialogContainer" so FluentDialogService
        // toggles it to Visibility.Visible when presenting a native ContentDialog.
        var dialogHost = new WpfUi.ContentDialogHost { Name = "RootContentDialogHost" };
        var dialogContainer = new Grid
        {
            Name = "RootContentDialogContainer",
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        dialogContainer.Children.Add(dialogHost);

        var rootGrid = new Grid
        {
            Width = canvasWidth,
            Height = initialHeight,
            Background = bgBrush
        };
        TextOptions.SetTextFormattingMode(rootGrid, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(rootGrid, TextRenderingMode.Grayscale);
        TextElement.SetForeground(rootGrid, fgBrush);
        rootGrid.Children.Add(dialogContainer);

        var hostWindow = new Window
        {
            Width = canvasWidth,
            Height = initialHeight,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Background = bgBrush,
            Content = rootGrid
        };

        var dialogService = new FluentDialogService();
        Task<WpfUi.ContentDialogResult>? showTask = null;

        hostWindow.Show();
        try
        {
            hostWindow.UpdateLayout();
            dialogService.AttachHost(dialogHost);
            showTask = dialogService.ShowDialogAsync(dialog);

            double measuredCardHeight = PumpDialogLayout(hostWindow, dialogContainer, dialogHost, dialog);

            int targetHeight = preferredHeight > 0
                ? Math.Clamp(Math.Max(preferredHeight + 80, (int)Math.Ceiling(measuredCardHeight) + 96), 360, 740)
                : Math.Clamp((int)Math.Ceiling(measuredCardHeight) + 96, 360, 740);

            if (targetHeight != initialHeight)
            {
                hostWindow.Height = targetHeight;
                rootGrid.Height = targetHeight;
                PumpSettleFrames(hostWindow, frames: 3, sleepMs: 20);
            }

            FluentDialogService.SyncDialogScrollBarClearance(dialog);
            hostWindow.UpdateLayout();

            bool visualsReady = AreDialogVisualsReady(dialogContainer, dialogHost, dialog, out double finalCardHeight);
            int visibleScrollViewers = FluentDialogService.CountVisibleDialogScrollViewers(dialog);
            if (dialogContainer.Visibility != Visibility.Visible
                || !dialog.IsLoaded
                || dialog.ActualWidth <= 0
                || dialog.ActualHeight <= 0
                || finalCardHeight <= 80
                || !visualsReady
                || visibleScrollViewers > 1)
            {
                throw new InvalidOperationException(
                    $"Native ContentDialog failed to mount/settle for QA snapshot '{Path.GetFileName(outPath)}': " +
                    $"containerVisibility={dialogContainer.Visibility}, hostVisibility={dialogHost.Visibility}, " +
                    $"dialogLoaded={dialog.IsLoaded}, dialogSize={dialog.ActualWidth:F0}x{dialog.ActualHeight:F0}, " +
                    $"cardHeight={finalCardHeight:F0}, visualsReady={visualsReady}, visibleScrollViewers={visibleScrollViewers}.");
            }

            ThemeManager.SyncTitleBarsInTree(rootGrid, theme, fgBrush);
            rootGrid.UpdateLayout();

            var rtb = new RenderTargetBitmap(canvasWidth, targetHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(rootGrid);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(outPath);
            encoder.Save(fs);
        }
        finally
        {
            try
            {
                dialogService.TryDismissActiveDialog(WpfUi.ContentDialogResult.None);
                if (showTask is not null)
                    PumpUntilDismissed(hostWindow, showTask);
            }
            finally
            {
                hostWindow.Close();
            }
        }
    }

    private static double PumpDialogLayout(
        Window hostWindow,
        FrameworkElement dialogContainer,
        WpfUi.ContentDialogHost dialogHost,
        WpfUi.ContentDialog dialog)
    {
        double cardHeight = 0;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 1500)
        {
            hostWindow.UpdateLayout();
            hostWindow.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            hostWindow.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            hostWindow.UpdateLayout();

            if (AreDialogVisualsReady(dialogContainer, dialogHost, dialog, out cardHeight))
            {
                // Allow WPF-UI 4.3.0 ContentDialog entrance fade/scale storyboard frames to finish cleanly.
                PumpSettleFrames(hostWindow, frames: 4, sleepMs: 25);
                AreDialogVisualsReady(dialogContainer, dialogHost, dialog, out cardHeight);
                return cardHeight;
            }

            Thread.Sleep(15);
        }

        hostWindow.UpdateLayout();
        AreDialogVisualsReady(dialogContainer, dialogHost, dialog, out cardHeight);
        return cardHeight;
    }

    private static void PumpSettleFrames(Window hostWindow, int frames, int sleepMs)
    {
        for (int i = 0; i < frames; i++)
        {
            Thread.Sleep(sleepMs);
            hostWindow.UpdateLayout();
            hostWindow.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            hostWindow.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            hostWindow.UpdateLayout();
        }
    }

    private static void PumpUntilDismissed(Window hostWindow, Task showTask)
    {
        var sw = Stopwatch.StartNew();
        while (!showTask.IsCompleted && sw.ElapsedMilliseconds < 600)
        {
            hostWindow.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(10);
        }
    }

    private static bool AreDialogVisualsReady(
        FrameworkElement dialogContainer,
        WpfUi.ContentDialogHost dialogHost,
        WpfUi.ContentDialog dialog,
        out double cardHeight)
    {
        cardHeight = MeasureContentDialogCardHeight(dialog);
        if (dialogContainer.Visibility != Visibility.Visible || dialogContainer.Opacity < 0.99)
            return false;
        if (dialogHost.Visibility != Visibility.Visible || dialogHost.Opacity < 0.99)
            return false;
        if (!dialog.IsLoaded || dialog.Visibility != Visibility.Visible || dialog.ActualWidth <= 0 || dialog.ActualHeight <= 0)
            return false;
        if (cardHeight <= 80)
            return false;

        var cardBorder = FindFirstVisualChild<FrameworkElement>(
            dialog,
            fe => string.Equals(fe.Name, "ContentDialogBorder", StringComparison.Ordinal));
        if (cardBorder is not null && (cardBorder.Visibility != Visibility.Visible || cardBorder.Opacity < 0.99 || cardBorder.ActualHeight <= 80))
            return false;

        var anchor = dialog.Content as DependencyObject ?? FindFirstVisualChild<ContentPresenter>(dialog);
        if (anchor is null)
            return false;

        DependencyObject? cur = anchor;
        while (cur is not null)
        {
            if (cur is UIElement ue && (ue.Visibility != Visibility.Visible || ue.Opacity < 0.99))
                return false;
            if (ReferenceEquals(cur, dialog))
                break;
            cur = VisualTreeHelper.GetParent(cur);
        }

        return true;
    }

    internal static double MeasureContentDialogCardHeight(WpfUi.ContentDialog dialog)
    {
        if (!dialog.IsLoaded || dialog.ActualHeight <= 0)
            return 0;

        var namedCard = FindFirstVisualChild<FrameworkElement>(
            dialog,
            fe => string.Equals(fe.Name, "ContentDialogBorder", StringComparison.Ordinal));
        if (namedCard is not null && namedCard.ActualHeight > 0)
            return namedCard.ActualHeight;

        double bestCardHeight = 0;
        var anchor = dialog.Content as DependencyObject ?? FindFirstVisualChild<ContentPresenter>(dialog);
        DependencyObject? cur = anchor;
        while (cur is not null && !ReferenceEquals(cur, dialog))
        {
            if (cur is Border b
                && b.ActualHeight > 0
                && b.CornerRadius.TopLeft > 0
                && b.ActualWidth >= 200
                && b.ActualWidth < dialog.ActualWidth - 4)
            {
                bestCardHeight = Math.Max(bestCardHeight, b.ActualHeight);
            }
            else if (cur is FrameworkElement fe
                && fe.ActualHeight > 0
                && fe.VerticalAlignment == VerticalAlignment.Center
                && fe.ActualHeight < dialog.ActualHeight - 2)
            {
                bestCardHeight = Math.Max(bestCardHeight, fe.ActualHeight);
            }

            cur = VisualTreeHelper.GetParent(cur);
        }

        if (bestCardHeight > 0)
            return bestCardHeight;

        if (dialog.Content is FrameworkElement contentFe && contentFe.ActualHeight > 0)
            return contentFe.ActualHeight + (dialog.IsFooterVisible ? 120 : 24);

        return 0;
    }

    private static T? FindFirstVisualChild<T>(DependencyObject root, Func<T, bool>? predicate = null)
        where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match && (predicate is null || predicate(match)))
                return match;

            int count = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < count; i++)
                queue.Enqueue(VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }
}
