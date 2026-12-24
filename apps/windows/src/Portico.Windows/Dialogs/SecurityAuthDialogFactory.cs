using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Typed outcome returned when presenting <see cref="KeyDetailDialog"/> via <see cref="IFluentDialogService"/>.
/// </summary>
public sealed record KeyDetailDialogResult(
    ContentDialogResult ButtonResult,
    bool DeployedAndVerified,
    EnrollKeyResultModel? EnrollResult);

/// <summary>
/// Unified factory for all 4 T-305b security & authentication Fluent 2 dialogs:
/// exposes native WPF-UI 4.3.0 <see cref="ContentDialog"/> instances, <see cref="IFluentDialogService"/>
/// async presentation entrypoints, and QA offscreen render factories.
/// </summary>
public static class SecurityAuthDialogFactory
{
    public static ContentDialog CreateKeyDetailContentDialog(
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts,
        out KeyDetailDialogBody body,
        Func<string, string, string?, bool, Task<EnrollKeyResultModel>>? enrollOverride = null) =>
        KeyDetailDialog.CreateContentDialog(
            policyService, secretId, secretName, secretKind, publicKey, fingerprint, hosts,
            out body, enrollOverride);

    public static Task<KeyDetailDialogResult> ShowKeyDetailAsync(
        IFluentDialogService dialogService,
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts,
        CancellationToken cancellationToken = default) =>
        KeyDetailDialog.ShowAsync(
            dialogService, policyService, secretId, secretName, secretKind, publicKey, fingerprint, hosts,
            cancellationToken);

    public static Window CreateKeyDetailQaWindow(
        SecurityPolicyService policyService,
        string secretId,
        string secretName,
        string secretKind,
        string? publicKey,
        string? fingerprint,
        IReadOnlyList<HostItem> hosts) =>
        KeyDetailDialog.CreateQaRenderWindow(
            policyService, secretId, secretName, secretKind, publicKey, fingerprint, hosts);

    public static ContentDialog CreateKbiChallengeContentDialog(
        KbiChallengeModel challenge,
        out KbiChallengeDialogBody body,
        Func<string, List<string>, Task>? onSubmit = null,
        Func<string, Task>? onCancel = null) =>
        KbiChallengeDialog.CreateContentDialog(challenge, out body, onSubmit, onCancel);

    public static Task<ContentDialogResult> ShowKbiChallengeAsync(
        IFluentDialogService dialogService,
        KbiChallengeModel challenge,
        Func<string, List<string>, Task>? onSubmit = null,
        Func<string, Task>? onCancel = null,
        CancellationToken cancellationToken = default) =>
        KbiChallengeDialog.ShowAsync(dialogService, challenge, onSubmit, onCancel, cancellationToken);

    public static Window CreateKbiChallengeQaWindow(KbiChallengeModel challenge) =>
        KbiChallengeDialog.CreateQaRenderWindow(challenge);

    public static ContentDialog CreateOnePasswordImportContentDialog(
        DaemonClient daemon,
        out OnePasswordImportDialogBody body,
        bool autoScan = true) =>
        OnePasswordImportDialog.CreateContentDialog(daemon, out body, autoScan);

    public static Task<int> ShowOnePasswordImportAsync(
        IFluentDialogService dialogService,
        DaemonClient daemon,
        CancellationToken cancellationToken = default) =>
        OnePasswordImportDialog.ShowAsync(dialogService, daemon, cancellationToken);

    public static Window CreateOnePasswordImportQaWindow(
        DaemonClient daemon,
        IReadOnlyList<OnePasswordKeyItem>? qaFixtureItems = null,
        bool vaultUnlocked = true) =>
        OnePasswordImportDialog.CreateQaRenderWindow(daemon, qaFixtureItems, vaultUnlocked);

    public static ContentDialog CreateAuthAssistantContentDialog(
        DaemonClient client,
        HostItem host,
        out AuthAssistantDialogBody body,
        bool autoLoadVaultKeys = true) =>
        AuthAssistantDialog.CreateContentDialog(client, host, out body, autoLoadVaultKeys);

    public static Task<bool> ShowAuthAssistantAsync(
        IFluentDialogService dialogService,
        DaemonClient client,
        HostItem host,
        CancellationToken cancellationToken = default) =>
        AuthAssistantDialog.ShowAsync(dialogService, client, host, cancellationToken);

    public static Window CreateAuthAssistantQaWindow(DaemonClient client, HostItem host) =>
        AuthAssistantDialog.CreateQaRenderWindow(client, host);

    internal static Border CreateNeutralPill(string text, bool tabular = false)
    {
        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        pill.SetResourceReference(Border.BackgroundProperty, "QuietTierBgBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");

        var txt = new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center
        };
        txt.SetResourceReference(FrameworkElement.StyleProperty, tabular ? "FluentTabularCaptionStyle" : "FluentCaptionStyle");
        txt.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        pill.Child = txt;
        return pill;
    }

    internal static void ApplyNeutralPillBrushes(Border pill, TextBlock text)
    {
        pill.SetResourceReference(Border.BackgroundProperty, "QuietLatencyBgBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "QuietTierBorderBrush");
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
    }

    internal static void ApplyWarnPillBrushes(Border pill, TextBlock text)
    {
        pill.SetResourceReference(Border.BackgroundProperty, "StatusWarnBgBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "StatusWarnBorderBrush");
        text.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarnBrush");
    }

    internal static void ApplyDangerPillBrushes(Border pill, TextBlock text)
    {
        pill.SetResourceReference(Border.BackgroundProperty, "StatusDangerBgBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "StatusDangerBorderBrush");
        text.SetResourceReference(TextBlock.ForegroundProperty, "StatusDangerBrush");
    }
}
