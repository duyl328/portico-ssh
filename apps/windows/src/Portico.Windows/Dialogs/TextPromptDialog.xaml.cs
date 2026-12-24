using System.Windows;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Text/secret prompt dialog providing native <see cref="WpfUi.ContentDialog"/> factories
/// via <see cref="CreateContentDialog"/> / <see cref="ShowAsync"/> while retaining backward-compatible window APIs.
/// </summary>
public partial class TextPromptDialog : WpfUi.FluentWindow
{
    private string? _capturedValue;

    public TextPromptContent FormContent { get; }

    public string Value => _capturedValue ?? FormContent.Value;

    public TextPromptDialog(string title, string prompt, string initial = "")
        : this(title, prompt, initial, "确定", isSecret: false, requireNonEmpty: false, placeholder: null)
    {
    }

    public TextPromptDialog(
        string title,
        string prompt,
        string initial,
        string confirmLabel,
        bool isSecret = false,
        bool requireNonEmpty = false,
        string? placeholder = null)
    {
        InitializeComponent();
        Title = title;
        DlgTitleBar.Title = title;
        BtnOk.Content = string.IsNullOrWhiteSpace(confirmLabel) ? "确定" : confirmLabel;
        if (isSecret)
            TitleIcon.Symbol = WpfUi.SymbolRegular.Key20;

        FormContent = new TextPromptContent(prompt, initial, isSecret, requireNonEmpty, placeholder);
        FormHost.Content = FormContent;

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            FormContent.FocusPrimaryInput();
        };
        Closed += (_, _) => FormContent.ClearSensitiveInput();
    }

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> hosting
    /// <see cref="TextPromptContent"/> with inline closing validation.
    /// </summary>
    public static (WpfUi.ContentDialog Dialog, TextPromptContent Content) CreateContentDialog(
        string title,
        string prompt,
        string initial = "",
        string confirmLabel = "确定",
        string cancelLabel = "取消",
        bool isSecret = false,
        bool requireNonEmpty = false,
        string? placeholder = null)
    {
        var content = new TextPromptContent(prompt, initial, isSecret, requireNonEmpty, placeholder);
        var dialog = new WpfUi.ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = string.IsNullOrWhiteSpace(confirmLabel) ? "确定" : confirmLabel,
            CloseButtonText = string.IsNullOrWhiteSpace(cancelLabel) ? "取消" : cancelLabel,
            PrimaryButtonAppearance = WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Primary,
            IsFooterVisible = true,
            DialogMaxWidth = 460
        };

        dialog.Opened += (_, _) => content.FocusPrimaryInput();
        dialog.Closing += (_, args) =>
        {
            if (args.Result == WpfUi.ContentDialogResult.Primary && !content.TryValidate(out string? _))
                args.Cancel = true;
        };

        return (dialog, content);
    }

    /// <summary>
    /// Presents the text/secret prompt as a native Fluent 2 <see cref="WpfUi.ContentDialog"/>
    /// through <see cref="IFluentDialogService"/>. Returns <c>null</c> when canceled.
    /// </summary>
    public static async Task<string?> ShowAsync(
        IFluentDialogService dialogService,
        string title,
        string prompt,
        string initial = "",
        string confirmLabel = "确定",
        string cancelLabel = "取消",
        bool isSecret = false,
        bool requireNonEmpty = false,
        string? placeholder = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var (dialog, content) = CreateContentDialog(
            title, prompt, initial, confirmLabel, cancelLabel, isSecret, requireNonEmpty, placeholder);
        try
        {
            var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken);
            if (result != WpfUi.ContentDialogResult.Primary)
                return null;

            return content.Dispatcher.CheckAccess()
                ? content.Value
                : content.Dispatcher.Invoke(() => content.Value);
        }
        finally
        {
            if (content.Dispatcher.CheckAccess())
                content.ClearSensitiveInput();
            else
                content.Dispatcher.Invoke(content.ClearSensitiveInput);
        }
    }

    public static WpfUi.ContentDialog CreateQaRenderDialog(
        string title,
        string prompt,
        string initial = "",
        string confirmLabel = "确定",
        bool isSecret = false,
        string? placeholder = null) =>
        CreateContentDialog(
            title, prompt, initial, confirmLabel, "取消", isSecret, requireNonEmpty: false, placeholder).Dialog;

    public static Window CreateQaRenderWindow(
        string title,
        string prompt,
        string initial = "",
        string confirmLabel = "确定",
        bool isSecret = false,
        string? placeholder = null) =>
        new TextPromptDialog(title, prompt, initial, confirmLabel, isSecret, requireNonEmpty: false, placeholder);

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (!FormContent.TryValidate(out _))
            return;
        _capturedValue = FormContent.Value;
        DialogResult = true;
        Close();
    }
}
