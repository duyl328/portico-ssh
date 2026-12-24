using System.Windows;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Workspace registration dialog providing native <see cref="WpfUi.ContentDialog"/> creation via
/// <see cref="CreateContentDialog"/> / <see cref="ShowAsync"/> alongside backward-compatible window usage.
/// </summary>
public partial class WorkspaceFormDialog : WpfUi.FluentWindow
{
    public WorkspaceFormContent FormContent { get; }

    public string WorkspaceName => FormContent.WorkspaceName;
    public string WorkspaceRoot => FormContent.WorkspaceRoot;

    public WorkspaceFormDialog(string? hostName = null, string? defaultName = null, string? defaultRoot = null)
    {
        InitializeComponent();
        string resolvedTitle = BuildTitle(hostName);
        Title = resolvedTitle;
        DlgTitleBar.Title = resolvedTitle;

        FormContent = new WorkspaceFormContent(defaultName, defaultRoot);
        FormHost.Content = FormContent;

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            FormContent.FocusPrimaryInput();
        };
    }

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> hosting
    /// <see cref="WorkspaceFormContent"/> with inline closing validation.
    /// </summary>
    public static (WpfUi.ContentDialog Dialog, WorkspaceFormContent Content) CreateContentDialog(
        string? hostName = null,
        string? defaultName = null,
        string? defaultRoot = null)
    {
        var content = new WorkspaceFormContent(defaultName, defaultRoot);
        var dialog = new WpfUi.ContentDialog
        {
            Title = BuildTitle(hostName),
            Content = content,
            PrimaryButtonText = "登记工作区",
            CloseButtonText = "取消",
            PrimaryButtonAppearance = WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Primary,
            IsFooterVisible = true,
            DialogMaxWidth = 480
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
    /// Presents the workspace registration form as a native Fluent 2 <see cref="WpfUi.ContentDialog"/>
    /// through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task<WorkspaceFormResult?> ShowAsync(
        IFluentDialogService dialogService,
        string? hostName = null,
        string? defaultName = null,
        string? defaultRoot = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var (dialog, content) = CreateContentDialog(hostName, defaultName, defaultRoot);
        var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken).ConfigureAwait(false);
        return result == WpfUi.ContentDialogResult.Primary ? content.ToResult() : null;
    }

    private static string BuildTitle(string? hostName) =>
        string.IsNullOrWhiteSpace(hostName) ? "登记工作区" : $"登记工作区 · {hostName}";

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!FormContent.TryValidate(out _))
            return;
        DialogResult = true;
    }
}
