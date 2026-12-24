using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class KeyDetailDialog : WpfUi.FluentWindow
{
    private readonly KeyDetailDialogBody _body;

    // Preserved internal members for existing VaultView caller contract.
    internal Border EnrollResultBanner => _body.EnrollResultBanner;
    internal Border VerifiedBadge => _body.VerifiedBadge;

    public bool HasDeployedAndVerified => _body.HasDeployedAndVerified;
    public EnrollKeyResultModel? LastEnrollResult => _body.LastEnrollResult;
    public KeyDetailDialogBody Body => _body;

    public KeyDetailDialog(
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts)
        : this(policyService, secretId, secretName, secretKind, publicKey, fingerprint, hosts, enrollOverride: null)
    {
    }

    public KeyDetailDialog(
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts,
        Func<string, string, string?, bool, Task<EnrollKeyResultModel>>? enrollOverride)
    {
        InitializeComponent();
        Title = $"密钥详情 · {secretName}";
        _body = new KeyDetailDialogBody(
            policyService, secretId, secretName, secretKind, publicKey, fingerprint, hosts, enrollOverride)
        {
            ShowInlineHeader = true
        };
        BodyHost.Content = _body;
        BtnDeploy.IsEnabled = _body.HasDeployableHost;
        _body.PrimaryActionStateChanged += (enabled, text) =>
        {
            BtnDeploy.IsEnabled = enabled;
            BtnDeploy.Content = text;
        };

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
        Closed += (_, _) => _body.ClearSensitiveInputs();
    }

    public static WpfUi.ContentDialog CreateContentDialog(
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts,
        out KeyDetailDialogBody body,
        Func<string, string, string?, bool, Task<EnrollKeyResultModel>>? enrollOverride = null)
    {
        var innerBody = new KeyDetailDialogBody(
            policyService, secretId, secretName, secretKind, publicKey, fingerprint, hosts, enrollOverride)
        {
            ShowInlineHeader = false
        };
        body = innerBody;

        var dialog = new WpfUi.ContentDialog
        {
            Title = $"密钥详情 · {secretName}",
            Content = innerBody,
            PrimaryButtonText = "部署到主机",
            CloseButtonText = "完成",
            PrimaryButtonAppearance = WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Close,
            IsPrimaryButtonEnabled = innerBody.HasDeployableHost,
            IsFooterVisible = true,
            DialogMaxWidth = 560,
            DialogMaxHeight = 720
        };

        innerBody.PrimaryActionStateChanged += (enabled, text) =>
        {
            dialog.IsPrimaryButtonEnabled = enabled;
            dialog.PrimaryButtonText = text;
        };

        dialog.Closing += (sender, args) =>
        {
            if (args.Result == WpfUi.ContentDialogResult.Primary)
            {
                // Deploy in-place so the user can inspect the verified host/key fingerprint banner before closing.
                args.Cancel = true;
                _ = innerBody.DeployAsync();
            }
        };

        dialog.Closed += (_, _) => innerBody.ClearSensitiveInputs();
        return dialog;
    }

    public static async Task<KeyDetailDialogResult> ShowAsync(
        IFluentDialogService dialogService,
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts,
        CancellationToken cancellationToken = default,
        Func<string, string, string?, bool, Task<EnrollKeyResultModel>>? enrollOverride = null)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var dialog = CreateContentDialog(
            policyService, secretId, secretName, secretKind, publicKey, fingerprint, hosts,
            out var body, enrollOverride);
        var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken);
        return new KeyDetailDialogResult(result, body.HasDeployedAndVerified, body.LastEnrollResult);
    }

    public static WpfUi.ContentDialog CreateQaRenderDialog(
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts) =>
        CreateContentDialog(policyService, secretId, secretName, secretKind, publicKey, fingerprint, hosts, out _);

    public static Window CreateQaRenderWindow(
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts) =>
        new KeyDetailDialog(policyService, secretId, secretName, secretKind, publicKey, fingerprint, hosts);

    private async void OnDeployClick(object sender, RoutedEventArgs e)
    {
        await _body.DeployAsync();
    }

    private void OnDialogSurfaceDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is Border or Grid or TextBlock)
        {
            try { DragMove(); } catch { }
        }
    }
}
