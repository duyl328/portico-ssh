using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Portico.Windows.Models;
using Portico.Windows.Services;
using Portico.Windows.Themes;
using WpfUi = Wpf.Ui.Controls;

namespace Portico.Windows.Dialogs;

public partial class AuthAssistantDialog : WpfUi.FluentWindow
{
    private readonly AuthAssistantDialogBody _body;

    public bool AuthChanged => _body.AuthChanged;
    public AuthAssistantDialogBody Body => _body;

    public AuthAssistantDialog(DaemonClient client, HostItem host)
        : this(client, host, autoLoadVaultKeys: true)
    {
    }

    public AuthAssistantDialog(DaemonClient client, HostItem host, bool autoLoadVaultKeys)
    {
        InitializeComponent();
        Title = $"智能认证助手 · {host.Name}";
        _body = new AuthAssistantDialogBody(client, host, autoLoadVaultKeys)
        {
            ShowInlineHeader = true
        };
        BodyHost.Content = _body;

        Loaded += (_, _) => ThemeManager.ApplyWindowChrome(this, ThemeManager.Current);
        Closed += (_, _) => _body.ClearSensitiveInputs();
    }

    public static WpfUi.ContentDialog CreateContentDialog(
        DaemonClient client,
        HostItem host,
        out AuthAssistantDialogBody body,
        bool autoLoadVaultKeys = true)
    {
        var innerBody = new AuthAssistantDialogBody(client, host, autoLoadVaultKeys)
        {
            ShowInlineHeader = false
        };
        body = innerBody;

        var dialog = new WpfUi.ContentDialog
        {
            Title = $"智能认证助手 · {host.Name}",
            Content = innerBody,
            PrimaryButtonText = string.Empty,
            SecondaryButtonText = string.Empty,
            CloseButtonText = "关闭",
            CloseButtonAppearance = WpfUi.ControlAppearance.Secondary,
            DefaultButton = WpfUi.ContentDialogButton.Close,
            IsFooterVisible = true,
            DialogMaxWidth = 560,
            DialogMaxHeight = 680
        };

        dialog.Closed += (_, _) => innerBody.ClearSensitiveInputs();
        return dialog;
    }

    public static async Task<bool> ShowAsync(
        IFluentDialogService dialogService,
        DaemonClient client,
        HostItem host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        var dialog = CreateContentDialog(client, host, out var body, autoLoadVaultKeys: true);
        await dialogService.ShowDialogAsync(dialog, allowEscapeCancel: true, cancellationToken);
        return body.AuthChanged;
    }

    public static WpfUi.ContentDialog CreateQaRenderDialog(DaemonClient client, HostItem host) =>
        CreateContentDialog(client, host, out _, autoLoadVaultKeys: false);

    public static Window CreateQaRenderWindow(DaemonClient client, HostItem host) =>
        new AuthAssistantDialog(client, host, autoLoadVaultKeys: false);

    private void OnDialogSurfaceDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is Border or Grid or TextBlock)
        {
            try { DragMove(); } catch { }
        }
    }
}
