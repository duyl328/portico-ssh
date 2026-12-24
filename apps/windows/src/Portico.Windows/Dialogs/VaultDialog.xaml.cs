using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Vault credential management dialog providing native <see cref="WpfUi.ContentDialog"/> factories
/// via <see cref="CreateContentDialog"/> / <see cref="ShowAsync"/> while retaining backward-compatible window
/// and <see cref="LoadQaFixture"/> APIs.
/// </summary>
public partial class VaultDialog : WpfUi.FluentWindow
{
    public VaultContent FormContent { get; }

    public VaultDialog(DaemonClient client, WindowsKeyStore keyStore, bool openAddForm = false)
    {
        InitializeComponent();
        FormContent = new VaultContent(client, keyStore, openAddForm, showInlineBackupActions: false);
        FormHost.Content = FormContent;

        Loaded += async (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            await FormContent.RefreshAsync();
        };
        Closed += (_, _) => FormContent.ClearSensitiveState();
    }

    public void LoadQaFixture() => FormContent.LoadQaFixture();

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> hosting
    /// <see cref="VaultContent"/> with inline backup actions, automatic RPC refresh on open,
    /// and sensitive memory cleanup on close.
    /// </summary>
    public static (WpfUi.ContentDialog Dialog, VaultContent Content) CreateContentDialog(
        DaemonClient client,
        WindowsKeyStore keyStore,
        bool openAddForm = false,
        bool autoRefreshOnOpen = true)
    {
        var content = new VaultContent(client, keyStore, openAddForm, showInlineBackupActions: true);
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 560,
            Padding = new Thickness(0, 0, 4, 0),
            Content = content
        };

        var dialog = new WpfUi.ContentDialog
        {
            Title = "加密凭据库 Vault",
            Content = scroller,
            PrimaryButtonText = string.Empty,
            SecondaryButtonText = string.Empty,
            CloseButtonText = "完成",
            CloseButtonAppearance = WpfUi.ControlAppearance.Primary,
            DefaultButton = WpfUi.ContentDialogButton.Close,
            IsFooterVisible = true,
            DialogMaxWidth = 660,
            DialogMaxHeight = 740
        };

        if (autoRefreshOnOpen)
        {
            dialog.Opened += async (_, _) => await content.RefreshAsync();
        }
        dialog.Closed += (_, _) => content.ClearSensitiveState();

        return (dialog, content);
    }

    /// <summary>
    /// Presents the Vault manager as a native Fluent 2 <see cref="WpfUi.ContentDialog"/>
    /// through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task ShowAsync(
        IFluentDialogService dialogService,
        DaemonClient client,
        WindowsKeyStore keyStore,
        bool openAddForm = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var (dialog, _) = CreateContentDialog(client, keyStore, openAddForm);
        await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken);
    }

    public static WpfUi.ContentDialog CreateQaRenderDialog(
        DaemonClient client,
        WindowsKeyStore keyStore,
        bool loadQaFixture = true,
        bool openAddForm = false)
    {
        var (dialog, content) = CreateContentDialog(client, keyStore, openAddForm, autoRefreshOnOpen: false);
        if (loadQaFixture)
            content.LoadQaFixture();
        return dialog;
    }

    public static Window CreateQaRenderWindow(
        DaemonClient client,
        WindowsKeyStore keyStore,
        bool loadQaFixture = true,
        bool openAddForm = false)
    {
        var window = new VaultDialog(client, keyStore, openAddForm);
        if (loadQaFixture)
            window.LoadQaFixture();
        return window;
    }

    private void OnExportClick(object sender, RoutedEventArgs e) => FormContent.BeginExportBackup();

    private void OnImportClick(object sender, RoutedEventArgs e) => FormContent.BeginImportBackup();
}
