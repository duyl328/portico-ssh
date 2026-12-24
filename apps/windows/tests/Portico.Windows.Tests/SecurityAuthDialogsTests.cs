using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Portico.Windows.Dialogs;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using UiButton = Wpf.Ui.Controls.Button;
using UiPasswordBox = Wpf.Ui.Controls.PasswordBox;
using UiTextBox = Wpf.Ui.Controls.TextBox;

namespace Portico.Windows.Tests;

/// <summary>
/// STA & FluentDialogService verification suite for T-305b security & authentication dialogs:
/// - KeyDetailDialog (native ContentDialog, SHA256 fingerprint fallback, burn-after-reading password clear, VaultView compat)
/// - KbiChallengeDialog (native ContentDialog, live TOTP countdown, echo/masked prompts, P-002 ErrorInfoBar, expiry disable)
/// - OnePasswordImportDialog (native ContentDialog, Loading/Guidance/Keys states, SelectAll/None, VaultLocked InfoBar, MonoFont purity)
/// - AuthAssistantDialog (native ContentDialog, all 6 auth actions, whitespace warn, P-002 ResultInfoBar, memory clear)
/// - Unified SecurityAuthDialogFactory QA render windows & strict 5-level Type Ramp + Phase 2 Font Purity.
/// </summary>
internal static class SecurityAuthDialogsTests
{
    private static readonly double[] AllowedTypeRampSizes = [12.0, 14.0, 16.0, 20.0];

    private static DaemonClient CreateDummyClient() =>
        new(Path.Combine(Path.GetTempPath(), "portico-test-auth-dialogs"), @"\\.\pipe\portico-test-auth-dialogs");

    private static List<HostItem> CreateSampleHosts() =>
    [
        new HostItem
        {
            Id = "h-5090",
            Name = "5090-gpu-lab",
            Endpoints = [new HostEndpoint { Label = "LAN", Address = "10.0.0.50", Port = 22 }],
            Username = "dev",
            Tier = "dev"
        }
    ];

    public static void RunOnSta(Action<bool, string> assert)
    {
        VerifyKeyDetailDialog(assert);
        VerifyKbiChallengeDialog(assert);
        VerifyOnePasswordImportDialog(assert);
        VerifyAuthAssistantDialog(assert);
    }

    public static async Task VerifyFluentDialogServiceIntegrationAsync(Action<bool, string> assert)
    {
        assert(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA,
            "VerifyFluentDialogServiceIntegrationAsync must execute on an initialized WPF STA thread");
        assert(Application.Current is not null,
            "VerifyFluentDialogServiceIntegrationAsync requires an active Application.Current with LightTheme/FluentStyles resources");

        var client = CreateDummyClient();
        var hosts = CreateSampleHosts();
        var policy = new SecurityPolicyService(client);
        var presentedTitles = new List<string>();
        int suspendCount = 0;
        int resumeCount = 0;

        var svc = new FluentDialogService((opts, dlg, _) =>
        {
            assert(opts is null && dlg is ContentDialog,
                "T-305b ShowAsync must present a genuine native Wpf.Ui.Controls.ContentDialog instance");
            assert(dlg!.IsFooterVisible, "Security/auth ContentDialog must expose standard Fluent 2 footer bar");
            presentedTitles.Add(dlg.Title?.ToString() ?? "");
            if (dlg.Content is KbiChallengeDialogBody kbiBody)
                kbiBody.StopExpiryTimer();
            return Task.FromResult(ContentDialogResult.None);
        });

        using var bridge = new TerminalBridge();
        using var sub = svc.RegisterTerminalBridge(bridge);
        bridge.OverlaySuspensionChanged += s =>
        {
            if (s) suspendCount++;
            else resumeCount++;
        };

        var keyRes = await KeyDetailDialog.ShowAsync(
            svc, policy, "s1", "portico-5090-ed25519", "ssh_private_key",
            "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl portico-managed",
            null, hosts);
        assert(keyRes.ButtonResult == ContentDialogResult.None && !keyRes.DeployedAndVerified,
            "KeyDetailDialog.ShowAsync should return typed KeyDetailDialogResult");

        var kbiRes = await KbiChallengeDialog.ShowAsync(
            svc,
            new KbiChallengeModel
            {
                ChallengeId = "kbi-svc",
                HostName = "bastion-prod",
                Username = "ops",
                Prompts = [new KbiPromptModel { Prompt = "OTP", Echo = false }],
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
            });
        assert(kbiRes == ContentDialogResult.None, "KbiChallengeDialog.ShowAsync should return ContentDialogResult");

        int imported = await OnePasswordImportDialog.ShowAsync(svc, client);
        assert(imported == 0, "OnePasswordImportDialog.ShowAsync should return imported count");

        bool authChanged = await AuthAssistantDialog.ShowAsync(svc, client, hosts[0]);
        assert(!authChanged, "AuthAssistantDialog.ShowAsync should return AuthChanged state");

        assert(presentedTitles.Count == 4, $"All 4 T-305b dialogs must route through FluentDialogService (got {presentedTitles.Count})");
        assert(suspendCount == 4 && resumeCount == 4 && !bridge.IsSuspendedForOverlay,
            $"Each ContentDialog presentation must suspend and cleanly resume TerminalBridge (suspend={suspendCount}, resume={resumeCount})");
    }

    private static void VerifyKeyDetailDialog(Action<bool, string> assert)
    {
        var client = CreateDummyClient();
        var hosts = CreateSampleHosts();
        var policy = new SecurityPolicyService(client);
        const string pubKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl portico-managed";

        string? capturedPassword = null;
        var dlg = SecurityAuthDialogFactory.CreateKeyDetailContentDialog(
            policy, "s1", "portico-5090-ed25519", "ssh_private_key", pubKey, null, hosts,
            out var body,
            enrollOverride: (hostId, password, keyName, trustFp) =>
            {
                capturedPassword = password;
                return Task.FromResult(new EnrollKeyResultModel
                {
                    HostId = hostId,
                    HostName = "5090-gpu-lab",
                    SecretId = "s2",
                    SecretName = keyName ?? "portico-5090-ed25519",
                    PublicKey = pubKey,
                    HostFingerprint = "SHA256:HostFpExample1234567890",
                    Verified = true
                });
            });

        assert(dlg.PrimaryButtonText == "部署到主机" && dlg.CloseButtonText == "完成" && dlg.IsFooterVisible,
            "KeyDetail ContentDialog must configure standard primary/close footer buttons");
        assert(!body.ShowInlineHeader, "ContentDialog mode must suppress duplicate inline title");

        var win = HostOffscreen(body, 560, 680);
        try
        {
            var txtFp = body.FindName("TxtFingerprint") as TextBlock;
            assert(txtFp is not null && txtFp.Text.StartsWith("SHA256:", StringComparison.Ordinal),
                $"KeyDetailDialog must compute SHA256 fingerprint fallback from public key, got '{txtFp?.Text}'");

            // Ephemeral password deploy + burn-after-reading clear verification
            var pwBox = body.FindName("EnrollPasswordBox") as UiPasswordBox;
            assert(pwBox is not null, "KeyDetailDialog must expose EnrollPasswordBox");
            pwBox!.Password = "ephemeral-one-time-pass";

            var deployTask = body.DeployAsync();
            FlushDispatcher(win);
            bool ok = deployTask.GetAwaiter().GetResult();
            FlushDispatcher(win);

            assert(ok && body.HasDeployedAndVerified, "KeyDetailDialog DeployAsync must succeed and mark verified");
            assert(capturedPassword == "ephemeral-one-time-pass", "DeployAsync must pass temporary password to enroll service");
            assert(string.IsNullOrEmpty(pwBox.Password),
                "KeyDetailDialog must immediately purge EnrollPasswordBox password from memory after deployment");
            assert(body.EnrollResultBanner.Visibility == Visibility.Visible && body.VerifiedBadge.Visibility == Visibility.Visible,
                "KeyDetailDialog must preserve EnrollResultBanner & VerifiedBadge visibility contract for VaultView");

            var detailTxt = body.FindName("TxtEnrollResultDetail") as TextBlock;
            assert(detailTxt is not null && detailTxt.Text.Contains("SHA256:HostFpExample1234567890", StringComparison.Ordinal),
                "KeyDetailDialog must render deployed host & key SHA256 fingerprints");

            // Font Purity: MonoFont restricted strictly to fingerprint/public-key controls
            VerifyMonoScope(body, ["TxtFingerprint", "PublicKeyBox", "TxtEnrollResultDetail"], assert, "KeyDetailDialog");
            VerifyTypeRamp(body, assert, "KeyDetailDialog");
        }
        finally
        {
            win.Close();
        }

        // QA offscreen render factory compatibility
        var qaWin = SecurityAuthDialogFactory.CreateKeyDetailQaWindow(
            policy, "s1", "portico-5090-ed25519", "ssh_private_key", pubKey, null, hosts);
        try
        {
            assert(qaWin is KeyDetailDialog kd && kd.Body.ShowInlineHeader,
                "KeyDetail QA render window must return configured KeyDetailDialog");
        }
        finally
        {
            qaWin.Close();
        }
    }

    private static void VerifyKbiChallengeDialog(Action<bool, string> assert)
    {
        List<string>? submittedResponses = null;
        string? submittedId = null;

        var challenge = new KbiChallengeModel
        {
            ChallengeId = "kbi-2fa",
            HostName = "prod-bastion",
            Username = "ops",
            Name = "Duo / TOTP Two-Factor Authentication",
            Instructions = "Enter your 6-digit TOTP authenticator code to continue SSH login.",
            Prompts =
            [
                new KbiPromptModel { Prompt = "Username confirm:", Echo = true },
                new KbiPromptModel { Prompt = "Verification code:", Echo = false }
            ],
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(95)
        };

        var dlg = SecurityAuthDialogFactory.CreateKbiChallengeContentDialog(
            challenge,
            out var body,
            onSubmit: (id, responses) =>
            {
                submittedId = id;
                submittedResponses = responses;
                return Task.CompletedTask;
            });

        assert(dlg.PrimaryButtonText == "提交验证" && dlg.CloseButtonText == "取消验证" && dlg.IsFooterVisible,
            "KbiChallenge ContentDialog must configure standard primary/close footer buttons");

        var win = HostOffscreen(body, 480, 520);
        try
        {
            var txtExpiry = body.FindName("TxtExpiry") as TextBlock;
            assert(txtExpiry is not null && txtExpiry.Text.StartsWith("剩余 ", StringComparison.Ordinal),
                $"KbiChallengeDialog must display live countdown, got '{txtExpiry?.Text}'");
            assert(body.PromptControls.Count == 2 && body.PromptControls[0] is UiTextBox && body.PromptControls[1] is UiPasswordBox,
                "KbiChallengeDialog must build Echo TextBox and masked PasswordBox matching prompts");

            // Empty submit must surface P-002 ErrorInfoBar (Content == null)
            var errorBar = body.FindName("ErrorInfoBar") as InfoBar;
            assert(errorBar is not null && errorBar.Content is null,
                "P-002: KbiChallenge ErrorInfoBar must keep Content null");

            bool emptyOk = body.SubmitAsync().GetAwaiter().GetResult();
            FlushDispatcher(win);
            assert(!emptyOk && errorBar!.IsOpen, "Empty KBI submission must be rejected and open ErrorInfoBar");

            // Valid submit clears password box and invokes callback
            var tb = (UiTextBox)body.PromptControls[0];
            var pb = (UiPasswordBox)body.PromptControls[1];
            tb.Text = "ops";
            pb.Password = "592041";

            bool ok = body.SubmitAsync().GetAwaiter().GetResult();
            FlushDispatcher(win);
            assert(ok && submittedId == "kbi-2fa" && submittedResponses is ["ops", "592041"],
                "KbiChallengeDialog SubmitAsync must deliver entered responses");
            assert(string.IsNullOrEmpty(pb.Password),
                "KbiChallengeDialog must clear masked OTP PasswordBox immediately on submit");

            // Expired challenge must disable primary action
            body.SetChallenge(new KbiChallengeModel
            {
                ChallengeId = "kbi-expired",
                HostName = "prod-bastion",
                Prompts = [new KbiPromptModel { Prompt = "OTP", Echo = false }],
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-5)
            });
            FlushDispatcher(win);
            assert(body.IsExpired && !dlg.IsPrimaryButtonEnabled && errorBar!.IsOpen,
                "Expired KBI challenge must disable primary ContentDialog submit button and show timeout error");

            VerifyMonoScope(body, [], assert, "KbiChallengeDialog");
            VerifyTypeRamp(body, assert, "KbiChallengeDialog");
        }
        finally
        {
            body.StopExpiryTimer();
            win.Close();
        }

        // Backward compat FindName("PromptsPanel") on KbiChallengeDialog Window
        var qaWin = (KbiChallengeDialog)SecurityAuthDialogFactory.CreateKbiChallengeQaWindow(challenge);
        try
        {
            var promptsPanel = qaWin.FindName("PromptsPanel") as Panel;
            assert(promptsPanel is not null && promptsPanel.Children.Count == 2,
                $"KbiChallengeDialog QA Window must preserve FindName(\"PromptsPanel\") with 2 rows (got {promptsPanel?.Children.Count})");
        }
        finally
        {
            qaWin.Close();
        }
    }

    private static void VerifyOnePasswordImportDialog(Action<bool, string> assert)
    {
        var client = CreateDummyClient();
        var dlg = SecurityAuthDialogFactory.CreateOnePasswordImportContentDialog(client, out var body, autoScan: false);
        assert(dlg.CloseButtonText == "取消" && dlg.IsFooterVisible && !dlg.IsPrimaryButtonEnabled,
            "OnePasswordImport ContentDialog must start with primary import button disabled until scan completes");

        var win = HostOffscreen(body, 560, 560);
        try
        {
            var vaultBar = body.FindName("VaultLockedInfoBar") as InfoBar;
            var guidanceBar = body.FindName("GuidanceInfoBar") as InfoBar;
            var feedbackBar = body.FindName("ImportFeedbackInfoBar") as InfoBar;
            assert(vaultBar?.Content is null && guidanceBar?.Content is null && feedbackBar?.Content is null,
                "P-002: All OnePasswordImport InfoBars must keep Content null");

            // Guidance state
            body.LoadGuidanceQaFixture("尚未检测到 1Password CLI（op.exe）", "op.exe not found in PATH");
            FlushDispatcher(win);
            assert(((UIElement)body.FindName("GuidancePanel")!).Visibility == Visibility.Visible,
                "OnePasswordImportDialog must display GuidancePanel when op.exe is unavailable");
            VerifyMonoScope(body, ["TxtInstallCmd"], assert, "OnePasswordImportDialog(Guidance)");

            // Discovered keys state
            body.LoadQaFixture(vaultUnlocked: true);
            FlushDispatcher(win);
            assert(((UIElement)body.FindName("KeysCard")!).Visibility == Visibility.Visible,
                "OnePasswordImportDialog must display KeysCard when keys are discovered");
            assert(dlg.IsPrimaryButtonEnabled && (dlg.PrimaryButtonText?.Contains("（2）", StringComparison.Ordinal) == true),
                $"Primary button must sync selected count (enabled={dlg.IsPrimaryButtonEnabled}, text='{dlg.PrimaryButtonText}')");

            body.SelectNone();
            assert(!dlg.IsPrimaryButtonEnabled, "SelectNone must disable primary import button");
            body.SelectAll();
            assert(dlg.IsPrimaryButtonEnabled, "SelectAll must re-enable primary import button");

            // Locked Vault blocks import and shows P-002 Warning InfoBar
            body.LoadQaFixture(vaultUnlocked: false);
            FlushDispatcher(win);
            assert(vaultBar!.IsOpen && !dlg.IsPrimaryButtonEnabled,
                "Locked Vault must open VaultLockedInfoBar and disable primary import button");

            VerifyTypeRamp(body, assert, "OnePasswordImportDialog");
        }
        finally
        {
            win.Close();
        }

        var qaWin = SecurityAuthDialogFactory.CreateOnePasswordImportQaWindow(client);
        try
        {
            assert(qaWin is OnePasswordImportDialog, "OnePasswordImport QA factory must return OnePasswordImportDialog");
        }
        finally
        {
            qaWin.Close();
        }
    }

    private static void VerifyAuthAssistantDialog(Action<bool, string> assert)
    {
        var client = CreateDummyClient();
        var host = CreateSampleHosts()[0];
        var dlg = SecurityAuthDialogFactory.CreateAuthAssistantContentDialog(client, host, out var body, autoLoadVaultKeys: false);

        assert(string.IsNullOrEmpty(dlg.PrimaryButtonText) && dlg.CloseButtonText == "关闭" && dlg.IsFooterVisible,
            "AuthAssistant ContentDialog must expose single Close button in standard Fluent 2 footer");

        var win = HostOffscreen(body, 560, 660);
        try
        {
            body.LoadQaVaultKeysFixture([("k1", "portico-5090-ed25519", "ssh_private_key")]);
            FlushDispatcher(win);

            foreach (string btnName in new[]
                     {
                         "BtnOnePasswordAuth", "BtnAutoAuth", "BtnUpgradeKey",
                         "BtnPasswordConnect", "BtnBindVaultKey", "BtnBindLocalKeyFile"
                     })
            {
                assert(body.FindName(btnName) is UiButton, $"AuthAssistantDialog must preserve {btnName}");
            }

            var chkEnroll = body.FindName("ChkAutoEnroll") as CheckBox;
            assert(chkEnroll?.IsChecked == true, "AuthAssistantDialog ChkAutoEnroll must default to checked");

            var pwBox = body.FindName("PasswordBox") as UiPasswordBox;
            var warnTxt = body.FindName("TxtWhitespaceWarn") as TextBlock;
            assert(pwBox is not null && warnTxt is not null, "AuthAssistantDialog must contain PasswordBox & TxtWhitespaceWarn");

            pwBox!.Password = " secret ";
            FlushDispatcher(win);
            assert(warnTxt!.Visibility == Visibility.Visible,
                "AuthAssistantDialog must show whitespace warning for leading/trailing spaces");

            body.ClearSensitiveInputs();
            FlushDispatcher(win);
            assert(string.IsNullOrEmpty(pwBox.Password) && warnTxt.Visibility == Visibility.Collapsed,
                "AuthAssistantDialog ClearSensitiveInputs must purge password and hide whitespace warning");

            var infoBar = body.FindName("ResultInfoBar") as InfoBar;
            assert(infoBar is not null && infoBar.Content is null,
                "P-002: AuthAssistant ResultInfoBar must keep Content null");

            VerifyMonoScope(body, [], assert, "AuthAssistantDialog");
            VerifyTypeRamp(body, assert, "AuthAssistantDialog");
        }
        finally
        {
            win.Close();
        }

        var qaWin = SecurityAuthDialogFactory.CreateAuthAssistantQaWindow(client, host);
        try
        {
            assert(qaWin is AuthAssistantDialog, "AuthAssistant QA factory must return AuthAssistantDialog");
        }
        finally
        {
            qaWin.Close();
        }
    }

    private static void VerifyMonoScope(
        FrameworkElement root,
        string[] allowedMonoNames,
        Action<bool, string> assert,
        string scope)
    {
        var allowed = new HashSet<string>(allowedMonoNames, StringComparer.Ordinal);
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            if (tb.Visibility != Visibility.Visible || !IsEffectivelyVisible(tb) || string.IsNullOrWhiteSpace(tb.Text) || IsInsideIconElement(tb))
                continue;
            bool isMono = tb.FontFamily?.Source?.Contains("Cascadia Mono", StringComparison.OrdinalIgnoreCase) == true
                          || tb.FontFamily?.Source?.Contains("Consolas", StringComparison.OrdinalIgnoreCase) == true;
            if (!isMono)
                continue;

            bool permitted = allowed.Contains(tb.Name) || tb.Text.StartsWith("SHA256:", StringComparison.Ordinal);
            assert(permitted,
                $"{scope}: MonoFont violation on TextBlock '{tb.Name}' text='{tb.Text}' (Phase 2 Font Purity)");
        }
    }

    private static void VerifyTypeRamp(FrameworkElement root, Action<bool, string> assert, string scope)
    {
        foreach (var tb in CollectDescendants<TextBlock>(root))
        {
            if (tb.Visibility != Visibility.Visible || !IsEffectivelyVisible(tb) || string.IsNullOrWhiteSpace(tb.Text) || IsInsideIconElement(tb))
                continue;
            bool allowed = AllowedTypeRampSizes.Any(s => Math.Abs(tb.FontSize - s) < 0.01);
            assert(allowed,
                $"{scope}: TextBlock '{tb.Name}' text='{tb.Text}' has FontSize={tb.FontSize} outside 5-level Type Ramp {{12,14,16,20}}");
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

    private static Window HostOffscreen(FrameworkElement content, double width, double height)
    {
        var win = new Window
        {
            Width = width,
            Height = height,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.None,
            Content = content
        };
        win.Show();
        FlushDispatcher(win);
        return win;
    }

    private static void FlushDispatcher(DispatcherObject obj)
    {
        obj.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        obj.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
    }

    private static List<T> CollectDescendants<T>(DependencyObject? root) where T : DependencyObject
    {
        var results = new List<T>();
        if (root is null)
            return results;

        var visited = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current))
                continue;
            if (current is T match)
                results.Add(match);

            if (current is Visual or Visual3D)
            {
                int count = VisualTreeHelper.GetChildrenCount(current);
                for (int i = 0; i < count; i++)
                    stack.Push(VisualTreeHelper.GetChild(current, i));
            }
            foreach (object child in LogicalTreeHelper.GetChildren(current))
            {
                if (child is DependencyObject d)
                    stack.Push(d);
            }
        }

        return results;
    }
}
