using System.Windows;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// POSIX file permission (chmod) dialog providing native <see cref="WpfUi.ContentDialog"/> factories
/// via <see cref="CreateContentDialog"/> / <see cref="ShowAsync"/> while retaining backward-compatible window APIs.
/// </summary>
public partial class ChmodDialog : WpfUi.FluentWindow
{
    public ChmodContent FormContent { get; }

    public string ModeOctal => FormContent.ModeOctal;
    public uint ModeBits => FormContent.ModeBits;
    public string SymbolicPermissions => FormContent.SymbolicPermissions;

    public ChmodDialog(string targetLabel, uint? currentMode = null, string? currentPermString = null)
    {
        InitializeComponent();
        FormContent = new ChmodContent(targetLabel, currentMode, currentPermString);
        FormHost.Content = FormContent;
        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    public static uint ParsePermissions(string? perm) => ChmodContent.ParsePermissions(perm);

    public static string FormatSymbolic(uint bits) => ChmodContent.FormatSymbolic(bits);

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> hosting
    /// <see cref="ChmodContent"/> with inline octal validation on close.
    /// </summary>
    public static (WpfUi.ContentDialog Dialog, ChmodContent Content) CreateContentDialog(
        string targetLabel,
        uint? currentMode = null,
        string? currentPermString = null)
    {
        var content = new ChmodContent(targetLabel, currentMode, currentPermString);
        var dialog = new WpfUi.ContentDialog
        {
            Title = "修改权限 (chmod)",
            Content = content,
            PrimaryButtonText = "应用权限",
            CloseButtonText = "取消",
            PrimaryButtonAppearance = WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Primary,
            IsFooterVisible = true,
            DialogMaxWidth = 460
        };

        dialog.Closing += (_, args) =>
        {
            if (args.Result == WpfUi.ContentDialogResult.Primary && !content.TryValidate(out string? _))
                args.Cancel = true;
        };

        return (dialog, content);
    }

    /// <summary>
    /// Presents the chmod permission editor as a native Fluent 2 <see cref="WpfUi.ContentDialog"/>
    /// through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task<ChmodResult?> ShowAsync(
        IFluentDialogService dialogService,
        string targetLabel,
        uint? currentMode = null,
        string? currentPermString = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var (dialog, content) = CreateContentDialog(targetLabel, currentMode, currentPermString);
        var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken);
        if (result != WpfUi.ContentDialogResult.Primary)
            return null;

        return content.Dispatcher.CheckAccess()
            ? content.ToResult()
            : content.Dispatcher.Invoke(content.ToResult);
    }

    public static WpfUi.ContentDialog CreateQaRenderDialog(
        string targetLabel,
        uint? currentMode = null,
        string? currentPermString = null) =>
        CreateContentDialog(targetLabel, currentMode, currentPermString).Dialog;

    public static Window CreateQaRenderWindow(
        string targetLabel,
        uint? currentMode = null,
        string? currentPermString = null) =>
        new ChmodDialog(targetLabel, currentMode, currentPermString);

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!FormContent.TryValidate(out _))
            return;
        DialogResult = true;
        Close();
    }
}
