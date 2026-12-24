using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class KbiChallengeDialog : WpfUi.FluentWindow
{
    private readonly KbiChallengeDialogBody _body;

    public string? CurrentChallengeId => _body.CurrentChallengeId;
    public KbiChallengeDialogBody Body => _body;

    public event Func<string, List<string>, Task>? SubmitRequested
    {
        add => _body.SubmitRequested += value;
        remove => _body.SubmitRequested -= value;
    }

    public event Func<string, Task>? CancelRequested
    {
        add => _body.CancelRequested += value;
        remove => _body.CancelRequested -= value;
    }

    public KbiChallengeDialog()
    {
        InitializeComponent();
        _body = new KbiChallengeDialogBody { ShowInlineHeader = true };
        BodyHost.Content = _body;

        // Preserve FindName("PromptsPanel") lookup compatibility for existing automation callers.
        RegisterName("PromptsPanel", _body.PromptsPanel);

        _body.ActionStateChanged += (canSubmit, canCancel, submitLabel) =>
        {
            BtnSubmit.IsEnabled = canSubmit;
            BtnCancel.IsEnabled = canCancel;
            BtnSubmit.Content = submitLabel;
        };
        _body.CompletedCloseRequested += _ => Close();

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _body.StopExpiryTimer();
            _body.ClearAllPasswordBoxes();
        };
    }

    public KbiChallengeDialog(KbiChallengeModel challenge) : this()
    {
        SetChallenge(challenge);
    }

    public void SetChallenge(KbiChallengeModel challenge) => _body.SetChallenge(challenge);

    public static WpfUi.ContentDialog CreateContentDialog(
        KbiChallengeModel challenge,
        out KbiChallengeDialogBody body,
        Func<string, List<string>, Task>? onSubmit = null,
        Func<string, Task>? onCancel = null)
    {
        var innerBody = new KbiChallengeDialogBody(challenge) { ShowInlineHeader = false };
        if (onSubmit is not null) innerBody.SubmitRequested += onSubmit;
        if (onCancel is not null) innerBody.CancelRequested += onCancel;
        body = innerBody;

        bool allowClose = false;
        var dialog = new WpfUi.ContentDialog
        {
            Title = "SSH 二次验证 (2FA / KBI)",
            Content = innerBody,
            PrimaryButtonText = innerBody.GetSubmitLabel(),
            CloseButtonText = "取消验证",
            PrimaryButtonAppearance = WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = !innerBody.IsExpired,
            IsFooterVisible = true,
            DialogMaxWidth = 480,
            DialogMaxHeight = 640
        };

        innerBody.ActionStateChanged += (canSubmit, _, submitLabel) =>
        {
            dialog.IsPrimaryButtonEnabled = canSubmit;
            dialog.PrimaryButtonText = submitLabel;
        };

        innerBody.CompletedCloseRequested += submitted =>
        {
            allowClose = true;
            dialog.Hide(submitted ? WpfUi.ContentDialogResult.Primary : WpfUi.ContentDialogResult.None);
        };

        dialog.Closing += (sender, args) =>
        {
            if (allowClose)
                return;

            if (args.Result == WpfUi.ContentDialogResult.Primary)
            {
                args.Cancel = true;
                _ = innerBody.SubmitAsync();
                return;
            }

            innerBody.HandleDismissedWithoutCompletion();
        };

        dialog.Closed += (_, _) =>
        {
            innerBody.StopExpiryTimer();
            innerBody.ClearAllPasswordBoxes();
        };

        return dialog;
    }

    public static Task<WpfUi.ContentDialogResult> ShowAsync(
        IFluentDialogService dialogService,
        KbiChallengeModel challenge,
        Func<string, List<string>, Task>? onSubmit = null,
        Func<string, Task>? onCancel = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var dialog = CreateContentDialog(challenge, out _, onSubmit, onCancel);
        return dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken);
    }

    public static WpfUi.ContentDialog CreateQaRenderDialog(KbiChallengeModel challenge) =>
        CreateContentDialog(challenge, out _);

    public static Window CreateQaRenderWindow(KbiChallengeModel challenge) =>
        new KbiChallengeDialog(challenge);

    private async void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        await _body.SubmitAsync();
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        await _body.CancelAsync();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        _body.HandleDismissedWithoutCompletion();
    }

    private void OnDialogSurfaceDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is Border or Grid or TextBlock)
        {
            try { DragMove(); } catch { }
        }
    }
}
