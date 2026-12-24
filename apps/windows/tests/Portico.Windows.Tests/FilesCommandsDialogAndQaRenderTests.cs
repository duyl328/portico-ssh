using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.QA;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using Portico.Windows.Views;
using Wpf.Ui.Controls;

namespace Portico.Windows.Tests;

/// <summary>
/// Regression suite for M3-GAP-1-3:
/// 1) Static contract guard proving Commands/Files views eliminate legacy business dialog Windows,
///    retain system file dialogs, stay <= 600 lines, and enforce OffscreenRenderer's native container contract.
/// 2) Live STA verification on MainWindow.DialogService (RootContentDialogHost) proving production
///    Commands/Files single-step and multi-step flows mount native ContentDialogs and sync WebView2 Airspace.
/// 3) Full 13-dialog x Light/Dark OffscreenRenderer native ContentDialog rendering & PNG pixel verification.
/// </summary>
internal static class FilesCommandsDialogAndQaRenderTests
{
    private const int MaxFileLines = 600;
    private const int ExpectedNativeDialogCount = 13;

    private static readonly string[] MigratedViewFiles =
    [
        "CommandsView.Actions.cs",
        "CommandsExecutionCoordinator.cs",
        "CommandSuggestionsBanner.xaml.cs",
        "FilesView.Actions.cs",
        "FilesView.Transfer.cs"
    ];

    private static readonly Regex AnyShowDialogRegex = new(@"\.ShowDialog\s*\(", RegexOptions.Compiled);
    private static readonly Regex LegacySyncConfirmRegex = new(@"\bConfirmDialog\.(?:ShowConfirm|ShowInfo)\s*\(", RegexOptions.Compiled);
    private static readonly Regex LegacyBusinessDialogCtorRegex = new(
        @"\bnew\s+(?:Dialogs\.)?(?:AtomicCommand|TextPrompt|Confirm|Chmod|CrossHostTransfer)Dialog\s*\(",
        RegexOptions.Compiled);
    private static readonly Regex LegacySuggestionDialogRegex = new(@"\bAtomicCommandDialog\.ForSuggestion\s*\(", RegexOptions.Compiled);

    public static async Task RunUnitTestsAsync(Func<string, Func<Task>, Task> runTest, Action<bool, string> assert)
    {
        await runTest("M3-GAP-1-3: 5 Commands/Files views eliminate legacy business dialogs, keep system file dialogs, <=600 lines, and QA renderer contract holds", () =>
        {
            string srcRoot = ResolveWinSrcDirectory();
            string viewsDir = Path.Combine(srcRoot, "Views");
            string qaDir = Path.Combine(srcRoot, "QA");
            assert(Directory.Exists(viewsDir), $"Could not locate Views directory: {viewsDir}");
            assert(Directory.Exists(qaDir), $"Could not locate QA directory: {qaDir}");

            var srcByFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string fileName in MigratedViewFiles)
            {
                string fullPath = Path.Combine(viewsDir, fileName);
                assert(File.Exists(fullPath), $"Missing migrated view file: {fullPath}");

                string content = File.ReadAllText(fullPath);
                srcByFile[fileName] = content;

                int lineCount = content.Split('\n').Length;
                assert(lineCount <= MaxFileLines, $"{fileName} exceeds {MaxFileLines}-line limit ({lineCount} lines)");
                assert(!LegacyBusinessDialogCtorRegex.IsMatch(content), $"{fileName} still instantiates a legacy business dialog Window");
                assert(!LegacySuggestionDialogRegex.IsMatch(content), $"{fileName} still calls legacy AtomicCommandDialog.ForSuggestion()");
                assert(!LegacySyncConfirmRegex.IsMatch(content), $"{fileName} still calls legacy ConfirmDialog.ShowConfirm/ShowInfo()");
            }

            foreach (string f in new[] { "CommandsView.Actions.cs", "CommandsExecutionCoordinator.cs", "FilesView.Actions.cs" })
                assert(!AnyShowDialogRegex.IsMatch(srcByFile[f]), $"{f} must contain zero .ShowDialog() calls");

            string bannerSrc = srcByFile["CommandSuggestionsBanner.xaml.cs"];
            int bannerShowDialogs = AnyShowDialogRegex.Matches(bannerSrc).Count;
            assert(bannerShowDialogs == 1 && bannerSrc.Contains("new SaveFileDialog", StringComparison.Ordinal),
                $"CommandSuggestionsBanner.xaml.cs must keep only system SaveFileDialog (found {bannerShowDialogs} .ShowDialog calls)");

            string transferSrc = srcByFile["FilesView.Transfer.cs"];
            int transferShowDialogs = AnyShowDialogRegex.Matches(transferSrc).Count;
            assert(transferShowDialogs == 3
                   && transferSrc.Contains("SaveFileDialog", StringComparison.Ordinal)
                   && transferSrc.Contains("OpenFolderDialog", StringComparison.Ordinal)
                   && transferSrc.Contains("OpenFileDialog", StringComparison.Ordinal),
                $"FilesView.Transfer.cs must keep only the 3 system file/folder dialogs (found {transferShowDialogs} .ShowDialog calls)");

            assert(srcByFile["CommandsView.Actions.cs"].Contains("AtomicCommandDialog.ShowAsync", StringComparison.Ordinal)
                   && srcByFile["CommandsView.Actions.cs"].Contains("TextPromptDialog.ShowAsync", StringComparison.Ordinal),
                "CommandsView.Actions.cs must use AtomicCommandDialog.ShowAsync and TextPromptDialog.ShowAsync");
            assert(srcByFile["CommandsExecutionCoordinator.cs"].Contains("TextPromptDialog.ShowAsync", StringComparison.Ordinal),
                "CommandsExecutionCoordinator.cs must use TextPromptDialog.ShowAsync");
            assert(bannerSrc.Contains("AtomicCommandDialog.ShowForSuggestionAsync", StringComparison.Ordinal),
                "CommandSuggestionsBanner.xaml.cs must use AtomicCommandDialog.ShowForSuggestionAsync");
            assert(transferSrc.Contains("CrossHostTransferDialog.ShowAsync", StringComparison.Ordinal),
                "FilesView.Transfer.cs must use CrossHostTransferDialog.ShowAsync");

            string filesActionsSrc = srcByFile["FilesView.Actions.cs"];
            foreach (string api in new[] { "ConfirmDialog.ShowInfoAsync", "ConfirmDialog.ShowConfirmAsync", "TextPromptDialog.ShowAsync", "ChmodDialog.ShowAsync" })
                assert(filesActionsSrc.Contains(api, StringComparison.Ordinal), $"FilesView.Actions.cs must use native {api}");

            foreach (string qaFile in new[] { "OffscreenRenderer.cs", "OffscreenRenderer.Dialogs.cs" })
            {
                string qaPath = Path.Combine(qaDir, qaFile);
                assert(File.Exists(qaPath), $"Missing QA renderer file: {qaPath}");
                int qaLines = File.ReadAllText(qaPath).Split('\n').Length;
                assert(qaLines <= MaxFileLines, $"{qaFile} exceeds {MaxFileLines}-line limit ({qaLines} lines)");
            }

            string qaDialogsSrc = File.ReadAllText(Path.Combine(qaDir, "OffscreenRenderer.Dialogs.cs"));
            assert(qaDialogsSrc.Contains("Name = \"RootContentDialogContainer\"", StringComparison.Ordinal)
                   && qaDialogsSrc.Contains("RenderContentDialogSnapshot", StringComparison.Ordinal)
                   && qaDialogsSrc.Contains("InvalidOperationException", StringComparison.Ordinal)
                   && qaDialogsSrc.Contains("new ApprovalPopupWindow", StringComparison.Ordinal),
                "OffscreenRenderer.Dialogs.cs must name RootContentDialogContainer, enforce non-blank InvalidOperationException guard, and keep ApprovalPopupWindow independent");

            foreach (string relPath in new[]
            {
                Path.Combine("Dialogs", "HostFormContent.xaml"),
                Path.Combine("Dialogs", "HostFormContent.xaml.cs"),
                Path.Combine("Services", "FluentDialogService.cs")
            })
            {
                string fullPath = Path.Combine(srcRoot, relPath);
                assert(File.Exists(fullPath), $"Missing dialog/service file: {fullPath}");
                int lines = File.ReadAllText(fullPath).Split('\n').Length;
                assert(lines <= MaxFileLines, $"{relPath} exceeds {MaxFileLines}-line limit ({lines} lines)");
            }

            return Task.CompletedTask;
        });
    }

    public static void RunOnSta(MainWindow win, List<HostItem> hosts, DaemonClient dummyClient, Action<bool, string> assert)
    {
        VerifyCommandsAndFilesLiveDialogWiring(win, hosts, dummyClient, assert);
        VerifyOffscreenRendererNativeContentDialogFactory(dummyClient, assert);
    }

    private static void VerifyCommandsAndFilesLiveDialogWiring(
        MainWindow win,
        List<HostItem> hosts,
        DaemonClient dummyClient,
        Action<bool, string> assert)
    {
        var dialogHost = win.FindName("RootContentDialogHost") as ContentDialogHost;
        var dialogContainer = win.FindName("RootContentDialogContainer") as FrameworkElement;
        var webViewHost = win.TerminalViewForTesting.FindName("WebViewHost") as Panel;
        var commandsView = win.FindName("CommandsView") as CommandsView;
        var filesView = win.FindName("FilesView") as FilesView;

        assert(dialogHost is not null && dialogContainer is not null && win.DialogService.IsHostAttached,
            "MainWindow must expose attached RootContentDialogHost and RootContentDialogContainer");
        assert(webViewHost is not null && commandsView is not null && filesView is not null,
            "MainWindow must expose WebViewHost, CommandsView, and FilesView");

        var probeWebView = new WebView2 { Visibility = Visibility.Visible };
        webViewHost!.Children.Add(probeWebView);

        using var bridge = new TerminalBridge();
        using var bridgeReg = win.DialogService.RegisterTerminalBridge(bridge);

        try
        {
            // Exercise production Window.GetWindow(this) -> MainWindow.DialogService resolution (no test overrides).
            commandsView!.Attach(dummyClient);

            var sampleCmd = new AtomicCommandItem
            {
                Id = "cmd-test-1",
                Name = "svc-tail",
                Description = "Tail service logs",
                CommandTemplate = "journalctl -u {{service}} -n {{lines}}",
                RiskLevel = "read_only",
                Params =
                [
                    new AtomicParamSpec { Name = "service", Description = "Systemd unit", DefaultValue = "nginx" },
                    new AtomicParamSpec { Name = "lines", Description = "Line count", DefaultValue = "100" }
                ]
            };

            VerifySingleStepFlow(win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "CommandsView.AddCommand", () => commandsView.AddCommandForTestingAsync(), "新建原子指令", assert);
            VerifySingleStepFlow(win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "CommandsView.EditCommand", () => commandsView.EditCommandForTestingAsync(sampleCmd), "编辑原子指令", assert);

            // Multi-step TextPromptDialog flow: AddPolicy step 1 -> Primary -> step 2 -> cancel
            {
                var policyTask = commandsView.AddPolicyForTestingAsync();
                PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
                AssertDialogMountedAndAirspaceSuspended(win, dialogHost!, dialogContainer!, probeWebView, bridge, "CommandsView.AddPolicy step 1", assert);
                var step1Dialog = (ContentDialog)dialogHost!.Content!;
                assert(step1Dialog.Title?.ToString()?.Contains("新建安全策略规则", StringComparison.Ordinal) == true,
                    $"Unexpected AddPolicy step 1 title: {step1Dialog.Title}");
                var step1Box = ((TextPromptContent)step1Dialog.Content!).FindName("InputBox") as Wpf.Ui.Controls.TextBox;
                assert(step1Box is not null, "TextPromptContent InputBox must exist");
                step1Box!.Text = "rm -rf /tmp/portico-test";
                assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "AddPolicy step 1 must advance on Primary");

                PumpUntil(win, () => dialogHost.Content is ContentDialog d && !ReferenceEquals(d, step1Dialog), TimeSpan.FromSeconds(3));
                AssertDialogMountedAndAirspaceSuspended(win, dialogHost, dialogContainer!, probeWebView, bridge, "CommandsView.AddPolicy step 2", assert);
                var step2Dialog = (ContentDialog)dialogHost.Content!;
                assert(step2Dialog.Title?.ToString()?.Contains("拦截说明", StringComparison.Ordinal) == true,
                    $"Unexpected AddPolicy step 2 title: {step2Dialog.Title}");
                assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None), "AddPolicy step 2 must cancel cleanly");
                PumpUntil(win, () => policyTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
                assert(policyTask.IsCompletedSuccessfully, "AddPolicy multi-step flow must complete cleanly");
                AssertDialogDismissedAndAirspaceResumed(win, dialogContainer!, probeWebView, bridge, "CommandsView.AddPolicy", assert);
            }

            // CommandsExecutionCoordinator multi-parameter sequential TextPromptDialog flow via OutputCard's parent MainWindow
            {
                var outputCard = commandsView.FindName("OutputCard") as UIElement ?? new Border();
                var targets = new ExecutionOutputTargets(
                    win.Dispatcher, outputCard, new Border(), new Border(), new StackPanel(),
                    new System.Windows.Controls.TextBlock(), new System.Windows.Controls.TextBox(), _ => { });

                var runTask = CommandsExecutionCoordinator.RunAtomicAsync(dummyClient, [hosts[0]], sampleCmd, targets);
                PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
                AssertDialogMountedAndAirspaceSuspended(win, dialogHost!, dialogContainer!, probeWebView, bridge, "Coordinator param 1", assert);
                var p1Dialog = (ContentDialog)dialogHost!.Content!;
                assert(p1Dialog.Title?.ToString() == "参数：service", $"Expected '参数：service', got '{p1Dialog.Title}'");
                assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Param 1 must advance on Primary");

                PumpUntil(win, () => dialogHost.Content is ContentDialog d && !ReferenceEquals(d, p1Dialog), TimeSpan.FromSeconds(3));
                AssertDialogMountedAndAirspaceSuspended(win, dialogHost, dialogContainer!, probeWebView, bridge, "Coordinator param 2", assert);
                var p2Dialog = (ContentDialog)dialogHost.Content!;
                assert(p2Dialog.Title?.ToString() == "参数：lines", $"Expected '参数：lines', got '{p2Dialog.Title}'");
                assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None), "Param 2 must cancel cleanly");
                PumpUntil(win, () => runTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
                assert(runTask.IsCompletedSuccessfully, "RunAtomicAsync canceled parameter flow must complete cleanly");
                AssertDialogDismissedAndAirspaceResumed(win, dialogContainer!, probeWebView, bridge, "Coordinator", assert);
            }

            // CommandSuggestionsBanner -> AtomicCommandDialog.ShowForSuggestionAsync
            {
                var banner = commandsView.FindName("SuggestionsBanner") as CommandSuggestionsBanner;
                assert(banner is not null, "CommandsView must expose SuggestionsBanner");
                var suggestion = new CommandSuggestionItem
                {
                    Id = "sug-1", SuggestedName = "cmd-docker-ps", Description = "列出运行中容器",
                    HostName = hosts[0].Name, OsFamily = "linux", SkeletonTemplate = "docker ps --format '{{fmt}}'",
                    InferredRisk = "read_only", Status = "pending"
                };
                VerifySingleStepFlow(win, dialogHost!, dialogContainer!, probeWebView, bridge,
                    "CommandSuggestionsBanner.AcceptSuggestion", () => banner!.AcceptSuggestionForTestingAsync(suggestion), "确认固化为原子指令", assert);
            }

            // FilesView.Actions & FilesView.Transfer: TextPrompt, Chmod, destructive Confirm, CrossHostTransfer
            filesView!.Attach(dummyClient, win.EditWatcherForTesting);
            filesView.SetHost(hosts[0], hosts);
            var sampleEntry = new RemoteFileEntry
            {
                Name = "docker-compose.yml", Path = "/srv/portico-prod/docker-compose.yml",
                Size = 2048, Mode = 0x1A4, Permissions = "-rw-r--r--"
            };

            VerifySingleStepFlow(win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "FilesView.NewFile", () => filesView.NewFileForTestingAsync(), "新建空文件", assert);
            VerifySingleStepFlow(win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "FilesView.ChmodEntry", () => filesView.ChmodEntryForTestingAsync(sampleEntry), "修改权限", assert);
            VerifySingleStepFlow(win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "FilesView.DeleteEntries", () => filesView.DeleteEntriesForTestingAsync([sampleEntry]), "确认删除", assert);
            VerifySingleStepFlow(win, dialogHost!, dialogContainer!, probeWebView, bridge,
                "FilesView.CrossHostTransfer", () => filesView.CrossHostTransferForTestingAsync(sampleEntry), "跨主机文件直传", assert);
        }
        finally
        {
            webViewHost.Children.Remove(probeWebView);
        }
    }

    private static void VerifyOffscreenRendererNativeContentDialogFactory(DaemonClient dummyClient, Action<bool, string> assert)
    {
        var app = Application.Current;
        assert(app is not null, "WPF Application.Current must be available on STA thread");

        var previousTheme = ThemeManager.Current;
        var keyStore = new WindowsKeyStore(Path.Combine(Path.GetTempPath(), "portico-qa-test-ks"));
        var specs = OffscreenRenderer.BuildNativeContentDialogSpecs(dummyClient, keyStore);
        assert(specs.Count == ExpectedNativeDialogCount,
            $"OffscreenRenderer must define all {ExpectedNativeDialogCount} native ContentDialog specs (found {specs.Count})");

        string tempOutDir = Path.Combine(Path.GetTempPath(), $"portico-qa-dialogs-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempOutDir);
        try
        {
            foreach (var theme in new[] { AppThemeMode.Light, AppThemeMode.Dark })
            {
                ThemeManager.Apply(theme, app!);
                foreach (var spec in specs)
                {
                    var dialog = spec.CreateDialog();
                    assert(dialog is not null && dialog.Content is not null,
                        $"QA spec '{spec.Id}' ({theme}) must construct a native ContentDialog with Content");

                    string fileName = theme == AppThemeMode.Light ? spec.LightFileName : spec.DarkFileName;
                    string outPath = Path.Combine(tempOutDir, fileName);
                    OffscreenRenderer.RenderContentDialogSnapshot(dialog!, spec.PreferredWidth, spec.PreferredHeight, outPath, app!, theme);

                    assert(dialog!.Content is not ScrollViewer,
                        $"QA spec '{spec.Id}' ({theme}) must not leave a redundant top-level ScrollViewer after FluentDialogService normalization");
                    if (dialog.Content is UserControl bodyUc && bodyUc.Content is ScrollViewer rootSv)
                    {
                        assert(rootSv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled,
                            $"QA spec '{spec.Id}' ({theme}) root UserControl ScrollViewer must be disabled to prevent nested scrollbars");
                    }

                    if (spec.Id == "host-form")
                    {
                        assert(dialog.Content is HostFormContent,
                            $"QA spec 'host-form' ({theme}) must unwrap directly to HostFormContent");
                        var hf = (HostFormContent)dialog.Content!;
                        assert(hf.Padding.Right >= FluentDialogService.ScrollBarSafeRightPadding,
                            $"HostFormContent must reserve >= {FluentDialogService.ScrollBarSafeRightPadding}px right padding for scrollbar clearance");
                        var vaultCombo = hf.FindName("VaultSecretCombo") as System.Windows.Controls.ComboBox;
                        assert(vaultCombo is not null && vaultCombo.Items.Count >= 1 && vaultCombo.SelectedItem is ComboBoxItem sel
                               && !string.IsNullOrWhiteSpace(sel.Content?.ToString()),
                            $"QA spec 'host-form' ({theme}) VaultSecretCombo must have a populated selected Vault credential");
                    }

                    AssertPngIsNotBlankBackground(outPath, $"{spec.Id} ({theme})", assert);
                }
            }
        }
        finally
        {
            ThemeManager.Apply(previousTheme, app!);
            try { if (Directory.Exists(tempOutDir)) Directory.Delete(tempOutDir, recursive: true); } catch { }
        }
    }

    private static void AssertPngIsNotBlankBackground(string pngPath, string label, Action<bool, string> assert)
    {
        assert(File.Exists(pngPath), $"{label}: expected PNG output at {pngPath}");
        var info = new FileInfo(pngPath);
        assert(info.Length > 1024, $"{label}: PNG file too small ({info.Length} bytes)");

        using var fs = File.OpenRead(pngPath);
        var decoder = new PngBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        assert(decoder.Frames.Count > 0, $"{label}: PNG contains zero frames");

        BitmapSource frame = decoder.Frames[0];
        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        assert(width >= 400 && height >= 300, $"{label}: unexpected PNG dimensions {width}x{height}");

        var converted = frame.Format == PixelFormats.Pbgra32
            ? frame
            : new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);

        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);

        // Sample outer backdrop corners (outside the centered ContentDialog card).
        int tl = (4 * stride) + (4 * 4);
        int tr = (4 * stride) + ((width - 5) * 4);
        int bgB = (pixels[tl] + pixels[tr]) / 2;
        int bgG = (pixels[tl + 1] + pixels[tr + 1]) / 2;
        int bgR = (pixels[tl + 2] + pixels[tr + 2]) / 2;

        int sampledTotal = 0;
        int diffPixels = 0;
        int centerSamples = 0;
        double centerLumaSum = 0;
        double centerLumaSqSum = 0;

        int cx0 = width / 4;
        int cx1 = (width * 3) / 4;
        int cy0 = height / 4;
        int cy1 = (height * 3) / 4;

        for (int y = 0; y < height; y += 2)
        {
            int rowOffset = y * stride;
            for (int x = 0; x < width; x += 2)
            {
                int idx = rowOffset + (x * 4);
                int b = pixels[idx], g = pixels[idx + 1], r = pixels[idx + 2];

                sampledTotal++;
                if (Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB) >= 18)
                    diffPixels++;

                if (x >= cx0 && x <= cx1 && y >= cy0 && y <= cy1)
                {
                    double luma = (0.299 * r) + (0.587 * g) + (0.114 * b);
                    centerLumaSum += luma;
                    centerLumaSqSum += luma * luma;
                    centerSamples++;
                }
            }
        }

        double diffRatio = sampledTotal > 0 ? (double)diffPixels / sampledTotal : 0;
        double meanLuma = centerSamples > 0 ? centerLumaSum / centerSamples : 0;
        double lumaStdDev = Math.Sqrt(centerSamples > 0 ? Math.Max(0, (centerLumaSqSum / centerSamples) - (meanLuma * meanLuma)) : 0);

        assert(diffRatio >= 0.05,
            $"{label}: PNG appears blank/uniform backdrop (diffRatio={diffRatio:P2}, threshold=5.00%, size={width}x{height})");
        assert(lumaStdDev >= 5.0,
            $"{label}: PNG center region lacks rendered dialog contrast (centerLumaStdDev={lumaStdDev:F2}, threshold=5.00, size={width}x{height})");
    }

    private static void VerifySingleStepFlow(
        MainWindow win,
        ContentDialogHost dialogHost,
        FrameworkElement dialogContainer,
        WebView2 probeWebView,
        TerminalBridge bridge,
        string label,
        Func<Task> openAction,
        string expectedTitleFragment,
        Action<bool, string> assert)
    {
        var openTask = openAction();
        PumpUntil(win, () => win.DialogService.HasActiveDialog, TimeSpan.FromSeconds(3));
        AssertDialogMountedAndAirspaceSuspended(win, dialogHost, dialogContainer, probeWebView, bridge, label, assert);

        var activeDialog = (ContentDialog)dialogHost.Content!;
        assert(activeDialog.Title?.ToString()?.Contains(expectedTitleFragment, StringComparison.Ordinal) == true,
            $"{label}: expected ContentDialog title containing '{expectedTitleFragment}', got '{activeDialog.Title}'");

        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None), $"{label}: TryDismissActiveDialog failed");
        PumpUntil(win, () => openTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(openTask.IsCompletedSuccessfully,
            $"{label}: async dialog flow failed (status={openTask.Status}, err={openTask.Exception?.GetBaseException().Message})");
        AssertDialogDismissedAndAirspaceResumed(win, dialogContainer, probeWebView, bridge, label, assert);
    }

    private static void AssertDialogMountedAndAirspaceSuspended(
        MainWindow win,
        ContentDialogHost dialogHost,
        FrameworkElement dialogContainer,
        WebView2 probeWebView,
        TerminalBridge bridge,
        string label,
        Action<bool, string> assert)
    {
        assert(win.DialogService.HasActiveDialog && win.DialogService.IsOverlaySuspended,
            $"{label}: MainWindow.DialogService must report active dialog and suspended overlay");
        assert(dialogContainer.Visibility == Visibility.Visible && dialogContainer.IsHitTestVisible,
            $"{label}: RootContentDialogContainer must be visible and hit-testable");
        assert(dialogHost.Content is ContentDialog, $"{label}: RootContentDialogHost.Content must host a native ContentDialog");
        assert(bridge.IsSuspendedForOverlay, $"{label}: TerminalBridge must suspend for overlay");
        assert(probeWebView.Visibility == Visibility.Hidden, $"{label}: Visible WebView2 must be hidden during ContentDialog");
    }

    private static void AssertDialogDismissedAndAirspaceResumed(
        MainWindow win,
        FrameworkElement dialogContainer,
        WebView2 probeWebView,
        TerminalBridge bridge,
        string label,
        Action<bool, string> assert)
    {
        assert(!win.DialogService.HasActiveDialog && !win.DialogService.IsOverlaySuspended,
            $"{label}: MainWindow.DialogService must clear active/suspended state after close");
        assert(dialogContainer.Visibility == Visibility.Collapsed && !dialogContainer.IsHitTestVisible,
            $"{label}: RootContentDialogContainer must collapse and release hit-testing after close");
        assert(!bridge.IsSuspendedForOverlay, $"{label}: TerminalBridge must resume after ContentDialog closes");
        assert(probeWebView.Visibility == Visibility.Visible, $"{label}: WebView2 must restore to Visible after ContentDialog closes");
    }

    private static string ResolveWinSrcDirectory()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, "apps", "windows", "src", "Portico.Windows");
                if (Directory.Exists(candidate)) return candidate;
                string altCandidate = Path.Combine(dir.FullName, "src", "Portico.Windows");
                if (Directory.Exists(altCandidate)) return altCandidate;
                dir = dir.Parent;
            }
        }
        return Path.Combine(Environment.CurrentDirectory, "apps", "windows", "src", "Portico.Windows");
    }

    private static void PumpUntil(Window win, Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(10);
        }
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
    }
}
