using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class OnePasswordImportDialog : WpfUi.FluentWindow
{
    private readonly OnePasswordImportDialogBody _body;

    public int ImportedCount => _body.ImportedCount;
    public OnePasswordImportDialogBody Body => _body;

    public OnePasswordImportDialog(DaemonClient daemon)
        : this(daemon, autoScan: true)
    {
    }

    public OnePasswordImportDialog(DaemonClient daemon, bool autoScan)
    {
        InitializeComponent();
        _body = new OnePasswordImportDialogBody(daemon, autoScan)
        {
            ShowInlineHeader = true,
            ShowInlineStatusFooter = false
        };
        BodyHost.Content = _body;

        _body.PrimaryActionStateChanged += (canImport, text) =>
        {
            BtnImportSelected.IsEnabled = canImport;
            BtnImportSelected.Content = text;
        };
        _body.FooterStatusChanged += status => TxtFooterStatus.Text = status;
        _body.ImportCompletedCloseRequested += () =>
        {
            try { DialogResult = true; } catch { }
            Close();
        };

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
    }

    public void LoadQaFixture(
        IReadOnlyList<OnePasswordKeyItem>? items = null,
        bool vaultUnlocked = true,
        string cliVersion = "2.30.0") =>
        _body.LoadQaFixture(items, vaultUnlocked, cliVersion);

    public static WpfUi.ContentDialog CreateContentDialog(
        DaemonClient daemon,
        out OnePasswordImportDialogBody body,
        bool autoScan = true)
    {
        var innerBody = new OnePasswordImportDialogBody(daemon, autoScan)
        {
            ShowInlineHeader = false,
            ShowInlineStatusFooter = true
        };
        body = innerBody;

        bool allowClose = false;
        var dialog = new WpfUi.ContentDialog
        {
            Title = "从 1Password 导入 SSH 密钥",
            Content = innerBody,
            PrimaryButtonText = innerBody.GetPrimaryButtonText(),
            CloseButtonText = "取消",
            PrimaryButtonAppearance = WpfUi.ControlAppearance.Primary,
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = innerBody.CanImport,
            IsFooterVisible = true,
            DialogMaxWidth = 560,
            DialogMaxHeight = 680
        };

        innerBody.PrimaryActionStateChanged += (canImport, text) =>
        {
            dialog.IsPrimaryButtonEnabled = canImport;
            dialog.PrimaryButtonText = text;
        };

        innerBody.ImportCompletedCloseRequested += () =>
        {
            allowClose = true;
            dialog.Hide(WpfUi.ContentDialogResult.Primary);
        };

        dialog.Closing += (sender, args) =>
        {
            if (allowClose)
                return;

            if (args.Result == WpfUi.ContentDialogResult.Primary)
            {
                args.Cancel = true;
                _ = innerBody.ImportSelectedAsync();
            }
        };

        return dialog;
    }

    public static async Task<int> ShowAsync(
        IFluentDialogService dialogService,
        DaemonClient daemon,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var dialog = CreateContentDialog(daemon, out var body, autoScan: true);
        await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken);
        return body.ImportedCount;
    }

    public static WpfUi.ContentDialog CreateQaRenderDialog(
        DaemonClient daemon,
        IReadOnlyList<OnePasswordKeyItem>? qaFixtureItems = null,
        bool vaultUnlocked = true)
    {
        var dialog = CreateContentDialog(daemon, out var body, autoScan: false);
        body.LoadQaFixture(qaFixtureItems, vaultUnlocked);
        return dialog;
    }

    public static Window CreateQaRenderWindow(
        DaemonClient daemon,
        IReadOnlyList<OnePasswordKeyItem>? qaFixtureItems = null,
        bool vaultUnlocked = true)
    {
        var win = new OnePasswordImportDialog(daemon, autoScan: false);
        win.LoadQaFixture(qaFixtureItems, vaultUnlocked);
        return win;
    }

    private async void OnImportSelectedClick(object sender, RoutedEventArgs e)
    {
        await _body.ImportSelectedAsync();
    }

    private void OnDialogSurfaceDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is Border or Grid or TextBlock)
        {
            try { DragMove(); } catch { }
        }
    }
}
