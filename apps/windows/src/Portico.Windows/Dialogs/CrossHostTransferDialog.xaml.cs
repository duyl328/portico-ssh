using System.Windows;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

/// <summary>
/// Cross-host SFTP transfer dialog providing native <see cref="WpfUi.ContentDialog"/> factories
/// via <see cref="CreateContentDialog"/> / <see cref="ShowAsync"/> while retaining backward-compatible window APIs.
/// </summary>
public partial class CrossHostTransferDialog : WpfUi.FluentWindow
{
    public CrossHostTransferContent FormContent { get; }

    public HostItem? SelectedTarget => FormContent.SelectedTarget;
    public string TargetDir => FormContent.TargetDir;
    public bool DirectPreferred => FormContent.DirectPreferred;

    public CrossHostTransferDialog(HostItem sourceHost, string sourcePath, List<HostItem> allHosts)
    {
        InitializeComponent();
        FormContent = new CrossHostTransferContent(sourceHost, sourcePath, allHosts);
        FormHost.Content = FormContent;
        BtnStart.IsEnabled = FormContent.AvailableTargetCount > 0;
        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    /// <summary>
    /// Creates a native WPF-UI 4.3.0 Fluent 2 <see cref="WpfUi.ContentDialog"/> hosting
    /// <see cref="CrossHostTransferContent"/> with target-host validation on close.
    /// </summary>
    public static (WpfUi.ContentDialog Dialog, CrossHostTransferContent Content) CreateContentDialog(
        HostItem sourceHost,
        string sourcePath,
        IReadOnlyList<HostItem> allHosts)
    {
        var content = new CrossHostTransferContent(sourceHost, sourcePath, allHosts);
        var dialog = new WpfUi.ContentDialog
        {
            Title = "跨主机文件直传",
            Content = content,
            PrimaryButtonText = "开始传输",
            CloseButtonText = "取消",
            PrimaryButtonAppearance = WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = content.AvailableTargetCount > 0,
            IsFooterVisible = true,
            DialogMaxWidth = 520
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
    /// Presents the cross-host transfer form as a native Fluent 2 <see cref="WpfUi.ContentDialog"/>
    /// through <see cref="IFluentDialogService"/>.
    /// </summary>
    public static async Task<CrossHostTransferResult?> ShowAsync(
        IFluentDialogService dialogService,
        HostItem sourceHost,
        string sourcePath,
        IReadOnlyList<HostItem> allHosts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var (dialog, content) = CreateContentDialog(sourceHost, sourcePath, allHosts);
        var result = await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken);
        if (result != WpfUi.ContentDialogResult.Primary)
            return null;

        return content.Dispatcher.CheckAccess()
            ? content.ToResult()
            : content.Dispatcher.Invoke(content.ToResult);
    }

    public static WpfUi.ContentDialog CreateQaRenderDialog(
        HostItem sourceHost,
        string sourcePath,
        IReadOnlyList<HostItem> allHosts) =>
        CreateContentDialog(sourceHost, sourcePath, allHosts).Dialog;

    public static Window CreateQaRenderWindow(
        HostItem sourceHost,
        string sourcePath,
        List<HostItem> allHosts) =>
        new CrossHostTransferDialog(sourceHost, sourcePath, allHosts);

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (!FormContent.TryValidate(out _))
            return;
        DialogResult = true;
        Close();
    }
}
