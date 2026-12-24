using System.Windows;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Atomic command editor dialog providing native <see cref="WpfUi.ContentDialog"/> factories
/// via <see cref="CreateContentDialog"/> / <see cref="ShowAsync"/> while retaining backward-compatible window APIs.
/// </summary>
public partial class AtomicCommandDialog : WpfUi.FluentWindow
{
    public AtomicCommandContent FormContent { get; }

    public string CommandName => FormContent.CommandName;
    public string CommandTemplate => FormContent.CommandTemplate;
    public string CommandDescription => FormContent.CommandDescription;
    public string RiskLevel => FormContent.RiskLevel;
    public IReadOnlyList<string> DetectedParameters => FormContent.DetectedParameters;

    public AtomicCommandDialog(AtomicCommandItem? existing = null)
    {
        InitializeComponent();
        FormContent = new AtomicCommandContent(existing);
        FormHost.Content = FormContent;

        if (existing is not null)
        {
            string title = $"编辑原子指令 · {existing.Name}";
            Title = title;
            DlgTitleBar.Title = title;
            BtnSave.Content = "更新指令";
        }

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            FormContent.FocusPrimaryInput();
        };
    }

    public static AtomicCommandDialog ForSuggestion(CommandSuggestionItem suggestion)
    {
        var draft = AtomicCommandContent.BuildDraftFromSuggestion(suggestion);
        var dlg = new AtomicCommandDialog(draft);
        dlg.Title = "确认固化为原子指令";
        dlg.DlgTitleBar.Title = "确认固化为原子指令";
        dlg.BtnSave.Content = "确认入库";
        return dlg;
    }

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> for creating or editing an atomic command.
    /// </summary>
    public static (WpfUi.ContentDialog Dialog, AtomicCommandContent Content) CreateContentDialog(
        AtomicCommandItem? existing = null)
    {
        string title = existing is not null ? $"编辑原子指令 · {existing.Name}" : "新建原子指令";
        string primaryText = existing is not null ? "更新指令" : "保存指令";
        return BuildContentDialog(existing, title, primaryText);
    }

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> prefilled from a self-evolving command suggestion.
    /// </summary>
    public static (WpfUi.ContentDialog Dialog, AtomicCommandContent Content) CreateSuggestionContentDialog(
        CommandSuggestionItem suggestion)
    {
        var draft = AtomicCommandContent.BuildDraftFromSuggestion(suggestion);
        return BuildContentDialog(draft, "确认固化为原子指令", "确认入库");
    }

    /// <summary>
    /// Presents the atomic command editor as a native Fluent 2 <see cref="WpfUi.ContentDialog"/>
    /// through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task<AtomicCommandDraft?> ShowAsync(
        IFluentDialogService dialogService,
        AtomicCommandItem? existing = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var (dialog, content) = CreateContentDialog(existing);
        var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken).ConfigureAwait(false);
        return result == WpfUi.ContentDialogResult.Primary ? content.ToDraft() : null;
    }

    /// <summary>
    /// Presents a suggestion confirmation form as a native Fluent 2 <see cref="WpfUi.ContentDialog"/>
    /// through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task<AtomicCommandDraft?> ShowForSuggestionAsync(
        IFluentDialogService dialogService,
        CommandSuggestionItem suggestion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var (dialog, content) = CreateSuggestionContentDialog(suggestion);
        var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken).ConfigureAwait(false);
        return result == WpfUi.ContentDialogResult.Primary ? content.ToDraft() : null;
    }

    private static (WpfUi.ContentDialog Dialog, AtomicCommandContent Content) BuildContentDialog(
        AtomicCommandItem? initial,
        string title,
        string primaryButtonText)
    {
        var content = new AtomicCommandContent(initial);
        var dialog = new WpfUi.ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "取消",
            PrimaryButtonAppearance = WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Primary,
            IsFooterVisible = true,
            DialogMaxWidth = 560,
            DialogMaxHeight = 680
        };

        dialog.Opened += (_, _) => content.FocusPrimaryInput();
        dialog.Closing += (_, args) =>
        {
            if (args.Result == WpfUi.ContentDialogResult.Primary && !content.TryValidate(out string? _))
                args.Cancel = true;
        };

        return (dialog, content);
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!FormContent.TryValidate(out _))
            return;
        DialogResult = true;
    }
}
