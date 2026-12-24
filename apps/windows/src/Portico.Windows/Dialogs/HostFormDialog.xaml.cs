using System.Windows;
using System.Windows.Controls;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// SSH host configuration dialog providing native <see cref="WpfUi.ContentDialog"/> factories
/// via <see cref="CreateContentDialog"/> / <see cref="ShowAsync"/> while retaining backward-compatible window APIs.
/// </summary>
public partial class HostFormDialog : WpfUi.FluentWindow
{
    public HostFormContent FormContent { get; }

    public HostFormDialog(DaemonClient client, HostItem? existing = null)
    {
        InitializeComponent();
        string title = BuildTitle(existing);
        Title = title;
        DlgTitleBar.Title = title;

        FormContent = new HostFormContent(client, existing);
        FormHost.Content = FormContent;

        Loaded += async (_, _) =>
        {
            ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
            await FormContent.LoadVaultSecretsAsync();
        };
    }

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> hosting
    /// <see cref="HostFormContent"/> with asynchronous RPC save wired into <see cref="WpfUi.ContentDialog.Closing"/>.
    /// </summary>
    public static (WpfUi.ContentDialog Dialog, HostFormContent Content) CreateContentDialog(
        DaemonClient client,
        HostItem? existing = null)
    {
        var content = new HostFormContent(client, existing);
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 560,
            Padding = new Thickness(0, 0, 4, 0),
            Content = content
        };

        var dialog = new WpfUi.ContentDialog
        {
            Title = BuildTitle(existing),
            Content = scroller,
            PrimaryButtonText = "保存主机",
            CloseButtonText = "取消",
            PrimaryButtonAppearance = WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Primary,
            IsFooterVisible = true,
            DialogMaxWidth = 660,
            DialogMaxHeight = 760
        };

        bool saveSucceeded = false;
        bool saving = false;

        dialog.Opened += async (_, _) =>
        {
            content.FocusPrimaryInput();
            await content.LoadVaultSecretsAsync();
        };

        dialog.Closing += (sender, args) =>
        {
            if (args.Result != WpfUi.ContentDialogResult.Primary || saveSucceeded)
                return;

            args.Cancel = true;
            if (saving)
                return;

            if (!content.TryValidate(out _))
                return;

            saving = true;
            dialog.IsPrimaryButtonEnabled = false;
            _ = CompleteAsyncSaveAsync();
        };

        async Task CompleteAsyncSaveAsync()
        {
            try
            {
                bool saved = await content.SaveAsync();
                if (saved)
                {
                    saveSucceeded = true;
                    dialog.Hide(WpfUi.ContentDialogResult.Primary);
                    return;
                }
            }
            finally
            {
                saving = false;
                if (!saveSucceeded)
                    dialog.IsPrimaryButtonEnabled = true;
            }
        }

        return (dialog, content);
    }

    /// <summary>
    /// Presents the host editor as a native Fluent 2 <see cref="WpfUi.ContentDialog"/>
    /// through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task<bool> ShowAsync(
        IFluentDialogService dialogService,
        DaemonClient client,
        HostItem? existing = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var (dialog, _) = CreateContentDialog(client, existing);
        var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken).ConfigureAwait(false);
        return result == WpfUi.ContentDialogResult.Primary;
    }

    private static string BuildTitle(HostItem? existing) =>
        existing is not null ? $"编辑主机 · {existing.Name}" : "添加 SSH 主机";

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        BtnSave.IsEnabled = false;
        try
        {
            if (await FormContent.SaveAsync())
            {
                DialogResult = true;
                Close();
            }
            else
            {
                BtnSave.IsEnabled = true;
            }
        }
        catch
        {
            BtnSave.IsEnabled = true;
        }
    }
}
