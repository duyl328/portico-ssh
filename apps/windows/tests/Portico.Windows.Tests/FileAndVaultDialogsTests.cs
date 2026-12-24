using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Views;
using Wpf.Ui.Controls;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Portico.Windows.Tests;

internal static class FileAndVaultDialogsTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    public static async Task RunUnitTestsAsync(
        Func<string, Func<Task>, Task> runTest,
        Action<bool, string> assert)
    {
        await runTest("ChmodContent octal parser & POSIX symbolic formatter handle edge cases", () =>
        {
            assert(ChmodContent.TryParseOctal("0644", out uint b644) && b644 == 0x1A4, "0644 parse");
            assert(ChmodContent.TryParseOctal("755", out uint b755) && b755 == 0x1ED, "755 parse");
            assert(ChmodContent.TryParseOctal("0700", out uint b700) && b700 == 0x1C0, "0700 parse");
            assert(!ChmodContent.TryParseOctal("0899", out _), "digits 8/9 must fail octal parse");
            assert(!ChmodContent.TryParseOctal("64", out _), "2-digit octal must fail");
            assert(!ChmodContent.TryParseOctal("00644", out _), "5-digit octal must fail");
            assert(!ChmodContent.TryParseOctal("rwxr-xr-x", out _), "symbolic string must fail octal parse");

            assert(ChmodContent.ParsePermissions("-rwsr-sr-t") == 0x1ED, "special bits s/t map to execute bits");
            assert(ChmodContent.FormatSymbolic(0x180) == "rw-------", "0600 symbolic");
            assert(ChmodContent.FormatSymbolic(0x1C0) == "rwx------", "0700 symbolic");
            return Task.CompletedTask;
        });
    }

    public static void RunOnSta(
        MainWindow win,
        List<HostItem> hosts,
        DaemonClient client,
        Action<bool, string> assert)
    {
        // 1. TextPromptDialog native ContentDialog (standard + secret modes) & backward-compatible Mica Alt window
        var (tpCd, tpContent) = TextPromptDialog.CreateContentDialog(
            "新建文件夹",
            "文件夹名称:",
            initial: "",
            confirmLabel: "创建",
            requireNonEmpty: true,
            placeholder: "例如 releases");
        assert(!tpContent.TryValidate(out _), "TextPromptContent must reject blank input when requireNonEmpty=true");
        var tpInfoBar = (InfoBar)tpContent.FindName("ValidationInfoBar")!;
        assert(tpInfoBar.IsOpen && tpInfoBar.Visibility == Visibility.Visible,
            "TextPromptContent validation failure must open InfoBar");
        ((Wpf.Ui.Controls.TextBox)tpContent.FindName("InputBox")!).Text = "releases-v2";
        assert(tpContent.TryValidate(out _) && tpContent.Value == "releases-v2",
            "TextPromptContent must validate populated input");

        var tpTask = win.DialogService.ShowDialogAsync(tpCd);
        FlushDispatcher(win);
        VerifyTypeRampAndFontPurity(tpCd, "TextPromptDialog ContentDialog", [], assert);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Dismiss TextPromptDialog");
        PumpUntil(win, () => tpTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(tpTask.Result == ContentDialogResult.Primary, "TextPromptDialog must return Primary");

        var (_, tpSecret) = TextPromptDialog.CreateContentDialog(
            "备份密码", "请输入加密密码：", isSecret: true, requireNonEmpty: true);
        var secretBox = (Wpf.Ui.Controls.PasswordBox)tpSecret.FindName("SecretBox")!;
        assert(secretBox.Visibility == Visibility.Visible, "Secret TextPromptContent must display PasswordBox");
        secretBox.Password = "TempBackupPwd!";
        assert(tpSecret.TryValidate(out _) && tpSecret.Value == "TempBackupPwd!", "Secret TextPromptContent value");
        tpSecret.ClearSensitiveInput();
        assert(string.IsNullOrEmpty(tpSecret.Value), "ClearSensitiveInput must wipe PasswordBox");

        var legacyTp = new TextPromptDialog("重命名", "新名称:", "config.yaml");
        try
        {
            assert(legacyTp.WindowBackdropType == WindowBackdropType.Tabbed, "TextPromptDialog window must use Mica Alt");
            assert(legacyTp.Value == "config.yaml", "TextPromptDialog initial value");
            VerifyTypeRampAndFontPurity(legacyTp, "TextPromptDialog Window", [], assert);
        }
        finally { legacyTp.Close(); }

        // 2. ChmodDialog native ContentDialog (bitmask <-> octal sync + invalid octal validation + Phase 2 Font Purity)
        var (chmodCd, chmodContent) = ChmodDialog.CreateContentDialog("/srv/app/run.sh", 0x1A4, "-rw-r--r--");
        assert(chmodContent.ModeOctal == "644" && chmodContent.SymbolicPermissions == "rw-r--r--",
            $"Expected initial 644 / rw-r--r--, got {chmodContent.ModeOctal} / {chmodContent.SymbolicPermissions}");

        var octalBox = (Wpf.Ui.Controls.TextBox)chmodContent.FindName("OctalBox")!;
        // Regression lock: typing a 4-digit octal ("0" -> "07" -> "075" -> "0755") must never clobber text mid-entry
        octalBox.Text = "075";
        assert(octalBox.Text == "075", $"Typing '075' must not overwrite OctalBox.Text mid-entry (got '{octalBox.Text}')");
        octalBox.Text = "0755";
        assert(octalBox.Text == "0755" && chmodContent.ModeOctal == "755" && chmodContent.SymbolicPermissions == "rwxr-xr-x",
            $"Typing '0755' must keep text and sync 755 / rwxr-xr-x (got text='{octalBox.Text}', oct='{chmodContent.ModeOctal}')");

        octalBox.Text = "0999";
        assert(!chmodContent.TryValidate(out _), "ChmodContent must reject invalid octal 0999");
        var chmodInfoBar = (InfoBar)chmodContent.FindName("ValidationInfoBar")!;
        assert(chmodInfoBar.IsOpen && chmodInfoBar.Visibility == Visibility.Visible,
            "Invalid octal must open Chmod ValidationInfoBar");

        chmodContent.ApplyBits(0x1ED);
        assert(chmodContent.ModeOctal == "755" && chmodContent.SymbolicPermissions == "rwxr-xr-x",
            $"ApplyBits(0755) expected 755 / rwxr-xr-x, got {chmodContent.ModeOctal} / {chmodContent.SymbolicPermissions}");

        ((CheckBox)chmodContent.FindName("ChkOX")!).IsChecked = false;
        assert(chmodContent.ModeOctal == "754" && chmodContent.SymbolicPermissions == "rwxr-xr--",
            $"Unchecking ChkOX expected 754 / rwxr-xr--, got {chmodContent.ModeOctal} / {chmodContent.SymbolicPermissions}");
        assert(chmodContent.TryValidate(out _) && chmodContent.ToResult().ModeBits == 0x1EC, "ChmodContent ToResult");

        var chmodTask = win.DialogService.ShowDialogAsync(chmodCd);
        FlushDispatcher(win);
        VerifyTypeRampAndFontPurity(chmodCd, "ChmodDialog ContentDialog", ["ChmodSymbolicText"], assert);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Dismiss ChmodDialog");
        PumpUntil(win, () => chmodTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(chmodTask.Result == ContentDialogResult.Primary, "ChmodDialog must return Primary");

        var legacyChmod = new ChmodDialog("/srv/app/docker-compose.yml", 0x1A4, "-rw-r--r--");
        try
        {
            assert(legacyChmod.WindowBackdropType == WindowBackdropType.Tabbed, "ChmodDialog window must use Mica Alt");
            assert(legacyChmod.ModeOctal == "644", "Legacy ChmodDialog ModeOctal");
            VerifyTypeRampAndFontPurity(legacyChmod, "ChmodDialog Window", ["ChmodSymbolicText"], assert);
        }
        finally { legacyChmod.Close(); }

        // 3. CrossHostTransferDialog native ContentDialog (target filtering + direct mode + empty-target guard)
        var (xferCd, xferContent) = CrossHostTransferDialog.CreateContentDialog(
            hosts[0], "/srv/releases/app.tar.gz", hosts);
        assert(xferCd.IsPrimaryButtonEnabled && xferContent.AvailableTargetCount == hosts.Count - 1,
            $"CrossHostTransferContent must exclude source host (expected {hosts.Count - 1}, got {xferContent.AvailableTargetCount})");
        assert(xferContent.SelectedTarget?.Id == hosts[1].Id && xferContent.DirectPreferred && xferContent.TargetDir == ".",
            "CrossHostTransferContent default selection & direct preference");

        ((Wpf.Ui.Controls.TextBox)xferContent.FindName("TargetDirBox")!).Text = "/opt/deploy";
        ((CheckBox)xferContent.FindName("ChkDirect")!).IsChecked = false;
        assert(xferContent.TryValidate(out _), "CrossHostTransferContent validation");
        var xferRes = xferContent.ToResult();
        assert(xferRes.TargetHost.Id == hosts[1].Id && xferRes.TargetDir == "/opt/deploy" && !xferRes.DirectPreferred,
            "CrossHostTransferResult propagation");

        var xferTask = win.DialogService.ShowDialogAsync(xferCd);
        FlushDispatcher(win);
        VerifyTypeRampAndFontPurity(xferCd, "CrossHostTransferDialog ContentDialog", [], assert);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Dismiss CrossHostTransferDialog");
        PumpUntil(win, () => xferTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(xferTask.Result == ContentDialogResult.Primary, "CrossHostTransferDialog must return Primary");

        var (emptyXferCd, emptyXferContent) = CrossHostTransferDialog.CreateContentDialog(
            hosts[0], "/srv/file.bin", [hosts[0]]);
        assert(!emptyXferCd.IsPrimaryButtonEnabled && !emptyXferContent.TryValidate(out _),
            "CrossHostTransferDialog with no alternate hosts must disable PrimaryButton and fail validation");

        var legacyXfer = new CrossHostTransferDialog(hosts[0], "/srv/releases/app.tar.gz", hosts);
        try
        {
            assert(legacyXfer.WindowBackdropType == WindowBackdropType.Tabbed, "CrossHostTransferDialog window must use Mica Alt");
            VerifyTypeRampAndFontPurity(legacyXfer, "CrossHostTransferDialog Window", [], assert);
        }
        finally { legacyXfer.Close(); }

        // 4. VaultDialog native ContentDialog (QA fixtures, quiet unlocked vs warning locked, Add form, cleanup)
        var dummyKeyStore = new WindowsKeyStore(Path.Combine(Path.GetTempPath(), "portico-uia-vault-test"));
        var (vaultCd, vaultContent) = VaultDialog.CreateContentDialog(
            client, dummyKeyStore, openAddForm: false, autoRefreshOnOpen: false);
        assert(vaultContent.ShowInlineBackupActions, "Vault ContentDialog must enable inline backup actions");

        vaultContent.LoadLockedQaFixture();
        var statusInfoBar = (InfoBar)vaultContent.FindName("VaultStatusInfoBar")!;
        assert(!vaultContent.IsUnlocked && statusInfoBar.Severity == InfoBarSeverity.Warning,
            "Locked Vault state must surface Warning InfoBar");

        vaultContent.LoadQaFixture();
        assert(vaultContent.IsUnlocked && vaultContent.SecretCount == 3, "Vault QA fixture unlocked count");
        assert(statusInfoBar.Severity == InfoBarSeverity.Informational,
            "Phase 2 Healthy State is Quiet: unlocked Vault InfoBar must use Informational severity");
        var secretsPanel = (Panel)vaultContent.FindName("SecretsPanel")!;
        assert(secretsPanel.Children.Count == 3 && secretsPanel.Children.OfType<CardControl>().Count() == 3,
            $"Expected 3 native CardControl secret rows, got {secretsPanel.Children.Count}");

        // Exercise Add Secret panel & SSH key / password kind toggle
        ((UIElement)vaultContent.FindName("AddSecretCard")!).Visibility = Visibility.Visible;
        var kindCombo = (ComboBox)vaultContent.FindName("NewSecretKindCombo")!;
        kindCombo.SelectedIndex = 1;
        assert(((UIElement)vaultContent.FindName("NewPasswordInputs")!).Visibility == Visibility.Visible
               && ((UIElement)vaultContent.FindName("NewKeyInputs")!).Visibility == Visibility.Collapsed,
            "Switching NewSecretKindCombo to password must toggle password input block");
        kindCombo.SelectedIndex = 0;
        assert(((UIElement)vaultContent.FindName("NewKeyInputs")!).Visibility == Visibility.Visible,
            "Switching NewSecretKindCombo back to SSH key must restore key input block");

        ((Wpf.Ui.Controls.PasswordBox)vaultContent.FindName("PassBox")!).Password = "MasterSecret123";

        var vaultTask = win.DialogService.ShowDialogAsync(vaultCd);
        FlushDispatcher(win);
        VerifyTypeRampAndFontPurity(
            vaultCd,
            "VaultDialog ContentDialog",
            ["VaultKeyPemBox", "VaultRevealValueBox"],
            assert);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.None), "Dismiss VaultDialog");
        PumpUntil(win, () => vaultTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(string.IsNullOrEmpty(((Wpf.Ui.Controls.PasswordBox)vaultContent.FindName("PassBox")!).Password),
            "Closing Vault ContentDialog must invoke ClearSensitiveState and wipe master PasswordBox");

        var legacyVault = new VaultDialog(client, dummyKeyStore);
        try
        {
            legacyVault.LoadQaFixture();
            assert(legacyVault.WindowBackdropType == WindowBackdropType.Tabbed, "VaultDialog window must use Mica Alt");
            VerifyTypeRampAndFontPurity(
                legacyVault,
                "VaultDialog Window",
                ["VaultKeyPemBox", "VaultRevealValueBox"],
                assert);
        }
        finally { legacyVault.Close(); }

        // 5. Verify ShowAsync typed IFluentDialogService helpers & QA offscreen render factories across all 4 dialogs
        var showChmodTask = ChmodDialog.ShowAsync(win.DialogService, "/srv/app/run.sh", 0x1ED, "-rwxr-xr-x");
        FlushDispatcher(win);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Dismiss ChmodDialog.ShowAsync");
        PumpUntil(win, () => showChmodTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(showChmodTask.Result is { ModeOctal: "755", ModeBits: 0x1ED, SymbolicPermissions: "rwxr-xr-x" },
            "ChmodDialog.ShowAsync must return typed ChmodResult safely on dispatcher");

        var showXferTask = CrossHostTransferDialog.ShowAsync(win.DialogService, hosts[0], "/srv/a.tar.gz", hosts);
        FlushDispatcher(win);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Dismiss CrossHostTransferDialog.ShowAsync");
        PumpUntil(win, () => showXferTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(showXferTask.Result is { TargetDir: ".", DirectPreferred: true } && showXferTask.Result.TargetHost.Id == hosts[1].Id,
            "CrossHostTransferDialog.ShowAsync must return typed CrossHostTransferResult");

        var showSecretTask = TextPromptDialog.ShowAsync(
            win.DialogService, "密钥口令", "请输入备份密码：", initial: "SecretPass99!", isSecret: true, requireNonEmpty: true);
        FlushDispatcher(win);
        assert(win.DialogService.TryDismissActiveDialog(ContentDialogResult.Primary), "Dismiss TextPromptDialog.ShowAsync");
        PumpUntil(win, () => showSecretTask.IsCompleted && !win.DialogService.IsOverlaySuspended, TimeSpan.FromSeconds(3));
        assert(showSecretTask.Result == "SecretPass99!", "TextPromptDialog.ShowAsync must return secret value safely");

        assert(ChmodDialog.CreateQaRenderDialog("/srv/f", 0x1A4, "-rw-r--r--").Content is ChmodContent, "Chmod QA dialog factory");
        assert(CrossHostTransferDialog.CreateQaRenderDialog(hosts[0], "/srv/f", hosts).Content is CrossHostTransferContent, "CrossHost QA dialog factory");
        assert(TextPromptDialog.CreateQaRenderDialog("重命名", "新名称:", "a.txt").Content is TextPromptContent, "TextPrompt QA dialog factory");
        assert(VaultDialog.CreateQaRenderDialog(client, dummyKeyStore).Content is ScrollViewer { Content: VaultContent { SecretCount: 3 } }, "Vault QA dialog factory");

        var qaWindows = new Window[]
        {
            ChmodDialog.CreateQaRenderWindow("/srv/f", 0x1A4, "-rw-r--r--"),
            CrossHostTransferDialog.CreateQaRenderWindow(hosts[0], "/srv/f", hosts),
            TextPromptDialog.CreateQaRenderWindow("重命名", "新名称:", "a.txt"),
            VaultDialog.CreateQaRenderWindow(client, dummyKeyStore)
        };
        foreach (var qaWin in qaWindows)
        {
            try
            {
                assert(qaWin is FluentWindow { WindowBackdropType: WindowBackdropType.Tabbed },
                    $"QA render window {qaWin.GetType().Name} must preserve Mica Alt");
            }
            finally { qaWin.Close(); }
        }
    }

    private static void VerifyTypeRampAndFontPurity(
        DependencyObject root,
        string context,
        string[] allowedMonoAutomationIds,
        Action<bool, string> assert)
    {
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            if (tb.Visibility != Visibility.Visible || !IsEffectivelyVisible(tb) || string.IsNullOrWhiteSpace(tb.Text) || IsInsideIconElement(tb))
                continue;

            assert(AllowedTypeRampSizes.Any(s => Math.Abs(tb.FontSize - s) < 0.01),
                $"{context} TextBlock '{tb.Text}' has non-ramp FontSize={tb.FontSize}");

            bool isMono = tb.FontFamily?.Source?.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase) == true
                       || tb.FontFamily?.Source?.Contains("Consolas", StringComparison.OrdinalIgnoreCase) == true;
            if (isMono)
            {
                bool insideAllowedScope = allowedMonoAutomationIds.Any(id => IsInsideAutomationId(tb, id));
                assert(insideAllowedScope,
                    $"Phase 2 Font Purity violation ({context}): MonoFont TextBlock '{tb.Text}' outside allowed scopes [{string.Join(", ", allowedMonoAutomationIds)}]");
            }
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

    private static bool IsInsideAutomationId(DependencyObject node, string automationId)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (string.Equals(AutomationProperties.GetAutomationId(cur), automationId, StringComparison.Ordinal))
                return true;
            cur = GetParent(cur);
        }
        return false;
    }

    private static bool IsEffectivelyVisible(DependencyObject node)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (cur is UIElement ui && ui.Visibility != Visibility.Visible)
                return false;
            cur = GetParent(cur);
        }
        return true;
    }

    private static bool IsInsideIconElement(DependencyObject node)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (cur is SymbolIcon or FontIcon or IconElement or TitleBarButton)
                return true;
            cur = GetParent(cur);
        }
        return false;
    }

    private static List<T> CollectDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        visited.Add(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is T match && !ReferenceEquals(cur, root))
                list.Add(match);

            if (cur is Visual or Visual3D)
            {
                int vCount = VisualTreeHelper.GetChildrenCount(cur);
                for (int i = 0; i < vCount; i++)
                {
                    var child = VisualTreeHelper.GetChild(cur, i);
                    if (child is not null && visited.Add(child))
                        queue.Enqueue(child);
                }
            }

            foreach (var child in LogicalTreeHelper.GetChildren(cur))
            {
                if (child is DependencyObject dep && visited.Add(dep))
                    queue.Enqueue(dep);
            }
            if (cur is ContentControl cc && cc.Content is DependencyObject contentDep && visited.Add(contentDep))
                queue.Enqueue(contentDep);
        }
        return list;
    }

    private static void PumpUntil(Window win, Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            FlushDispatcher(win);
            if (!condition())
                Thread.Sleep(10);
        }
        FlushDispatcher(win);
    }

    private static void FlushDispatcher(Window win)
    {
        win.UpdateLayout();
        win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        win.UpdateLayout();
    }
}
