using System.Windows;
using System.Windows.Input;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Global command palette and host quick-jump dialog providing native <see cref="WpfUi.ContentDialog"/>
/// factories via <see cref="CreateContentDialog"/> / <see cref="ShowAsync"/> alongside backward-compatible window APIs.
/// </summary>
public partial class QuickJumpDialog : WpfUi.FluentWindow
{
    public QuickJumpContent PaletteContent { get; }

    public HostItem? ChosenHost { get; private set; }
    public string? SelectedHostId => ChosenHost?.Id;
    public bool OpenTerminal { get; private set; } = true;
    public QuickJumpAction SelectedAction { get; private set; } = QuickJumpAction.Terminal;
    public string? SelectedCommandId { get; private set; }

    public QuickJumpDialog(List<HostItem> hosts, Dictionary<string, HostSnapshot>? snapshots = null)
    {
        InitializeComponent();
        PaletteContent = new QuickJumpContent(hosts, snapshots);
        PaletteHost.Content = PaletteContent;

        PaletteContent.SelectionCommitted += result =>
        {
            ChosenHost = result.Host;
            SelectedAction = result.Action;
            SelectedCommandId = result.CommandId;
            OpenTerminal = result.OpenTerminal;
            DialogResult = true;
            Close();
        };

        PaletteContent.CancelRequested += () =>
        {
            DialogResult = false;
            Close();
        };

        PaletteContent.HeaderDragRequested += _ =>
        {
            if (Mouse.LeftButton == MouseButtonState.Pressed)
                DragMove();
        };

        Loaded += (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            PaletteContent.FocusSearchInput();
        };
    }

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> hosting
    /// <see cref="QuickJumpContent"/> without a redundant footer button row.
    /// </summary>
    public static (WpfUi.ContentDialog Dialog, QuickJumpContent Content) CreateContentDialog(
        List<HostItem> hosts,
        Dictionary<string, HostSnapshot>? snapshots = null)
    {
        var content = new QuickJumpContent(hosts, snapshots)
        {
            MinWidth = 460,
            Height = 440,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var dialog = new WpfUi.ContentDialog
        {
            Title = null,
            Content = content,
            IsFooterVisible = false,
            Padding = new Thickness(0),
            DialogWidth = 580,
            DialogMaxWidth = 600,
            DialogMaxHeight = 520
        };

        bool isOpen = false;
        dialog.Opened += (_, _) =>
        {
            isOpen = true;
            content.FocusSearchInput();
        };
        dialog.Closed += (_, _) => isOpen = false;
        content.SelectionCommitted += _ =>
        {
            if (isOpen)
                dialog.Hide(WpfUi.ContentDialogResult.Primary);
        };
        content.CancelRequested += () =>
        {
            if (isOpen)
                dialog.Hide(WpfUi.ContentDialogResult.None);
        };

        return (dialog, content);
    }

    /// <summary>
    /// Presents the global command palette as a native Fluent 2 <see cref="WpfUi.ContentDialog"/>
    /// through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task<QuickJumpResult?> ShowAsync(
        IFluentDialogService dialogService,
        List<HostItem> hosts,
        Dictionary<string, HostSnapshot>? snapshots = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var (dialog, content) = CreateContentDialog(hosts, snapshots);
        var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken).ConfigureAwait(false);
        return result == WpfUi.ContentDialogResult.Primary ? content.Result : null;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (PaletteContent.HandleShortcutKey(e.Key, Keyboard.Modifiers))
            e.Handled = true;
    }
}
